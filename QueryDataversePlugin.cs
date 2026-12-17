using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace PluginFiltrageDataverse
{
    /// <summary>
    /// Plug-in générique de requêtage, pagination serveur (>10k) et agrégation SQL Dataverse.
    /// 100 % objets C# du SDK Dataverse (QueryExpression + XrmAttributeExpression, zéro XML).
    /// Custom API : test1_QueryDataverse
    /// Entrées    : TableName (requis), Columns, FilterJson, OrderBy, AggregateJson
    /// Sorties    : ResultJson, TotalCount, MoreRecords
    /// </summary>
    public class QueryDataversePlugin : IPlugin
    {
        // Configuration pagination (mode standard)
        private static readonly bool ACTIVER_PAGINATION = false;
        private static readonly int TAILLE_PAGE = 500;
        private static readonly int NUMERO_PAGE_DEFAUT = 1;
        private static readonly int LIMITE_MAX_SECURITE = 50000;
        private const int TAILLE_LOT_SERVEUR = 5000;

        private static readonly Dictionary<string, ConditionOperator> Operators =
            new Dictionary<string, ConditionOperator>(StringComparer.OrdinalIgnoreCase)
            {
                ["eq"] = ConditionOperator.Equal,
                ["ne"] = ConditionOperator.NotEqual,
                ["gt"] = ConditionOperator.GreaterThan,
                ["ge"] = ConditionOperator.GreaterEqual,
                ["lt"] = ConditionOperator.LessThan,
                ["le"] = ConditionOperator.LessEqual,
                ["startswith"] = ConditionOperator.BeginsWith,
                ["endswith"] = ConditionOperator.EndsWith
            };

        private static readonly Dictionary<string, XrmAggregateType> Aggregates =
            new Dictionary<string, XrmAggregateType>(StringComparer.OrdinalIgnoreCase)
            {
                ["count"] = XrmAggregateType.Count,
                ["countdistinct"] = XrmAggregateType.CountColumn,
                ["sum"] = XrmAggregateType.Sum,
                ["avg"] = XrmAggregateType.Avg,
                ["min"] = XrmAggregateType.Min,
                ["max"] = XrmAggregateType.Max
            };

        public void Execute(IServiceProvider serviceProvider)
        {
            var trace = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(context.UserId);

            try
            {
                string GetParam(string key) =>
                    context.InputParameters.Contains(key) ? context.InputParameters[key]?.ToString()?.Trim() ?? "" : "";

                string tableName = GetParam("TableName");
                if (string.IsNullOrEmpty(tableName))
                    throw new InvalidPluginExecutionException("Le paramètre obligatoire 'TableName' est vide.");

                var spec = ParseSpec(GetParam("FilterJson"), GetParam("AggregateJson"));
                bool isAggregate = spec.IsAggregate;

                var query = BuildQuery(tableName, GetParam("Columns"), GetParam("OrderBy"), spec, isAggregate);
                var entities = ExecuteQuery(service, query, isAggregate, out bool moreRecords);

                trace.Trace($"Table={tableName} | Aggregate={isAggregate} | Count={entities.Count} | More={moreRecords}");

                context.OutputParameters["ResultJson"] = EntitiesToJson(entities);
                context.OutputParameters["TotalCount"] = entities.Count;
                context.OutputParameters["MoreRecords"] = moreRecords;
            }
            catch (InvalidPluginExecutionException) { throw; }
            catch (Exception ex)
            {
                trace.Trace($"Erreur QueryDataversePlugin : {ex}");
                throw new InvalidPluginExecutionException($"Erreur Dataverse : {ex.Message}", ex);
            }
        }

        // --- 1. Construction 100 % objets SDK (QueryExpression + XrmAttributeExpression) ---
        private static QueryExpression BuildQuery(string tableName, string columns, string orderBy, QuerySpecDto spec, bool isAggregate)
        {
            var query = new QueryExpression(tableName);

            if (isAggregate)
            {
                query.ColumnSet = new ColumnSet(false);

                var groups = SplitClean(spec.Distinct).Concat(SplitClean(spec.GroupBy))
                                                      .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (string col in groups)
                {
                    query.ColumnSet.AttributeExpressions.Add(new XrmAttributeExpression
                    {
                        AttributeName = col,
                        Alias = col,
                        AggregateType = XrmAggregateType.None,
                        HasGroupBy = true
                    });
                }

                foreach (var m in spec.Metrics ?? Enumerable.Empty<MetricDto>())
                {
                    if (string.IsNullOrWhiteSpace(m?.Op)) continue;
                    string op = m.Op.Trim().ToLowerInvariant();
                    if (!Aggregates.TryGetValue(op, out var aggType))
                        throw new InvalidPluginExecutionException($"Agrégation non supportée : '{m.Op}'.");

                    string field = string.IsNullOrWhiteSpace(m.Field)
                        ? (op == "count" ? "createdon" : throw new InvalidPluginExecutionException($"'field' est requis pour '{op}'."))
                        : m.Field.Trim();
                    string alias = string.IsNullOrWhiteSpace(m.Alias) ? $"{op}_{field}" : m.Alias.Trim();

                    if (op == "countdistinct")
                        query.Distinct = true;

                    query.ColumnSet.AttributeExpressions.Add(new XrmAttributeExpression
                    {
                        AttributeName = field,
                        Alias = alias,
                        AggregateType = aggType
                    });
                }
            }
            else
            {
                var cols = SplitClean(columns);
                query.ColumnSet = cols.Length > 0 ? new ColumnSet(cols) : new ColumnSet(true);
            }

            if (spec.Conditions != null && spec.Conditions.Count > 0)
                query.Criteria = BuildFilter(spec);

            foreach (string item in SplitClean(orderBy))
            {
                var parts = item.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var dir = (parts.Length > 1 && parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase))
                    ? OrderType.Descending
                    : OrderType.Ascending;

                query.Orders.Add(isAggregate
                    ? new OrderExpression { Alias = parts[0], OrderType = dir }
                    : new OrderExpression(parts[0], dir));
            }

            return query;
        }

        private static FilterExpression BuildFilter(QuerySpecDto spec)
        {
            var filter = new FilterExpression(
                string.Equals(spec.Logic, "or", StringComparison.OrdinalIgnoreCase)
                    ? LogicalOperator.Or
                    : LogicalOperator.And);

            foreach (var c in spec.Conditions)
            {
                if (string.IsNullOrWhiteSpace(c?.Field)) continue;
                string field = c.Field.Trim();
                string op = (c.Op ?? "eq").Trim().ToLowerInvariant();

                if (Operators.TryGetValue(op, out var condOp))
                    filter.AddCondition(field, condOp, ConvertValue(c.Value, c.Type));
                else if (op == "contains")
                    filter.AddCondition(field, ConditionOperator.Like, $"%{c.Value}%");
                else if (op == "null")
                    filter.AddCondition(field, ConditionOperator.Null);
                else if (op == "notnull")
                    filter.AddCondition(field, ConditionOperator.NotNull);
                else if (op == "in")
                {
                    var list = (c.Values != null && c.Values.Count > 0) ? c.Values : SplitClean(c.Value).ToList();
                    if (list.Count > 0)
                        filter.AddCondition(field, ConditionOperator.In, list.Select(v => ConvertValue(v, c.Type)).ToArray());
                }
                else
                    throw new InvalidPluginExecutionException($"Opérateur non supporté : '{c.Op}'.");
            }
            return filter;
        }

        private static object ConvertValue(string val, string type) =>
            val == null ? null : (type ?? "string").Trim().ToLowerInvariant() switch
            {
                "int" or "integer" or "optionset" => int.Parse(val, CultureInfo.InvariantCulture),
                "decimal" or "money" => decimal.Parse(val, CultureInfo.InvariantCulture),
                "double" or "float" => double.Parse(val, CultureInfo.InvariantCulture),
                "bool" or "boolean" => bool.Parse(val),
                "date" or "datetime" => DateTime.Parse(val, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                "guid" or "lookup" => Guid.Parse(val),
                _ => (object)val
            };

        // --- 2. Exécution & boucle serveur PagingCookie (> 5 000 / > 10 000 lignes) ---
        private static List<Entity> ExecuteQuery(IOrganizationService service, QueryExpression query, bool isAggregate, out bool moreRecords)
        {
            if (isAggregate || ACTIVER_PAGINATION)
            {
                if (!isAggregate)
                    query.PageInfo = new PagingInfo { PageNumber = NUMERO_PAGE_DEFAUT, Count = TAILLE_PAGE };

                var res = service.RetrieveMultiple(query);
                moreRecords = res.MoreRecords;
                return res.Entities.ToList();
            }

            var results = new List<Entity>();
            query.PageInfo = new PagingInfo { PageNumber = 1, Count = Math.Min(TAILLE_LOT_SERVEUR, LIMITE_MAX_SECURITE) };

            while (true)
            {
                var batch = service.RetrieveMultiple(query);
                results.AddRange(batch.Entities);

                if (!batch.MoreRecords)
                {
                    moreRecords = false;
                    return results;
                }

                if (results.Count >= LIMITE_MAX_SECURITE)
                {
                    if (results.Count > LIMITE_MAX_SECURITE)
                        results.RemoveRange(LIMITE_MAX_SECURITE, results.Count - LIMITE_MAX_SECURITE);
                    moreRecords = true;
                    return results;
                }

                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = batch.PagingCookie;
                query.PageInfo.Count = Math.Min(TAILLE_LOT_SERVEUR, LIMITE_MAX_SECURITE - results.Count);
            }
        }

        // --- 3. Sérialisation JSON optimisée pour Power Apps (ParseJSON) ---
        private static string EntitiesToJson(List<Entity> entities)
        {
            var sb = new StringBuilder(Math.Max(16, entities.Count * 96));
            sb.Append('[');

            for (int i = 0; i < entities.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var e = entities[i];
                sb.Append('{');
                bool first = true;

                if (e.Id != Guid.Empty)
                {
                    sb.Append("\"id\":").Append(JsonStr(e.Id.ToString()));
                    first = false;
                }

                foreach (var kv in e.Attributes)
                {
                    if (!first) sb.Append(',');
                    first = false;

                    object val = kv.Value is AliasedValue av ? av.Value : kv.Value;
                    sb.Append(JsonStr(kv.Key)).Append(':').Append(ToJsonValue(val));

                    if (val is EntityReference er && !string.IsNullOrEmpty(er.Name))
                        sb.Append(',').Append(JsonStr(kv.Key + "_name")).Append(':').Append(JsonStr(er.Name));
                    else if (val is OptionSetValue && e.FormattedValues.Contains(kv.Key))
                        sb.Append(',').Append(JsonStr(kv.Key + "_label")).Append(':').Append(JsonStr(e.FormattedValues[kv.Key]));
                }
                sb.Append('}');
            }
            return sb.Append(']').ToString();
        }

        private static string ToJsonValue(object val) => val switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            string s => JsonStr(s),
            Money m => m.Value.ToString(CultureInfo.InvariantCulture),
            OptionSetValue o => o.Value.ToString(CultureInfo.InvariantCulture),
            EntityReference r => JsonStr(r.Id.ToString()),
            DateTime d => JsonStr(d.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)),
            IFormattable f when val is int || val is long || val is decimal || val is double || val is float
                => f.ToString(null, CultureInfo.InvariantCulture),
            OptionSetValueCollection c => "[" + string.Join(",", c.Select(x => x.Value)) + "]",
            _ => JsonStr(val.ToString())
        };

        private static string JsonStr(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder("\"", s.Length + 2);
            foreach (char c in s)
            {
                sb.Append(c switch
                {
                    '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t",
                    _ when c < ' ' => "\\u" + ((int)c).ToString("x4"),
                    _ => c.ToString()
                });
            }
            return sb.Append('"').ToString();
        }

        // --- 4. Parsing JSON d'entrée (1 seul modèle unifié pour filtres + agrégations) ---
        private static QuerySpecDto ParseSpec(string filterJson, string aggregateJson)
        {
            var spec = new QuerySpecDto();

            if (!string.IsNullOrEmpty(filterJson))
            {
                if (filterJson.StartsWith("["))
                    spec.Conditions = ParseJson<List<ConditionDto>>(filterJson);
                else
                {
                    spec = ParseJson<QuerySpecDto>(filterJson) ?? new QuerySpecDto();
                    if (spec.Conditions == null && !string.IsNullOrWhiteSpace(spec.Field))
                        spec.Conditions = new List<ConditionDto>
                        {
                            new ConditionDto { Field = spec.Field, Op = spec.Op, Value = spec.Value, Values = spec.Values, Type = spec.Type }
                        };
                }
            }

            if (!string.IsNullOrEmpty(aggregateJson))
            {
                var agg = ParseJson<QuerySpecDto>(aggregateJson);
                if (agg != null)
                {
                    spec.Distinct = agg.Distinct ?? spec.Distinct;
                    spec.GroupBy = agg.GroupBy ?? spec.GroupBy;
                    spec.Metrics = agg.Metrics ?? spec.Metrics;
                }
            }
            return spec;
        }

        private static string[] SplitClean(string input) =>
            (input ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

        private static T ParseJson<T>(string json)
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
        }

        [DataContract]
        private class QuerySpecDto
        {
            [DataMember(Name = "logic")] public string Logic { get; set; }
            [DataMember(Name = "conditions")] public List<ConditionDto> Conditions { get; set; }
            [DataMember(Name = "distinct")] public string Distinct { get; set; }
            [DataMember(Name = "groupBy")] public string GroupBy { get; set; }
            [DataMember(Name = "metrics")] public List<MetricDto> Metrics { get; set; }
            [DataMember(Name = "field")] public string Field { get; set; }
            [DataMember(Name = "op")] public string Op { get; set; }
            [DataMember(Name = "value")] public string Value { get; set; }
            [DataMember(Name = "values")] public List<string> Values { get; set; }
            [DataMember(Name = "type")] public string Type { get; set; }

            public bool IsAggregate =>
                !string.IsNullOrWhiteSpace(Distinct) ||
                !string.IsNullOrWhiteSpace(GroupBy) ||
                (Metrics != null && Metrics.Count > 0);
        }

        [DataContract]
        private class ConditionDto
        {
            [DataMember(Name = "field")] public string Field { get; set; }
            [DataMember(Name = "op")] public string Op { get; set; }
            [DataMember(Name = "value")] public string Value { get; set; }
            [DataMember(Name = "values")] public List<string> Values { get; set; }
            [DataMember(Name = "type")] public string Type { get; set; }
        }

        [DataContract]
        private class MetricDto
        {
            [DataMember(Name = "op")] public string Op { get; set; }
            [DataMember(Name = "field")] public string Field { get; set; }
            [DataMember(Name = "alias")] public string Alias { get; set; }
        }
    }
}
