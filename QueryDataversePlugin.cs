using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace PluginFiltrageDataverse
{
    /// <summary>
    /// Plug-in générique de requêtage, pagination serveur (>10k) et agrégation SQL Dataverse.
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

        private static readonly Dictionary<string, string> Operators =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["eq"] = "eq", ["ne"] = "ne", ["gt"] = "gt", ["ge"] = "ge",
                ["lt"] = "lt", ["le"] = "le",
                ["startswith"] = "begins-with", ["endswith"] = "ends-with"
            };

        private static readonly HashSet<string> Aggregates =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "count", "countdistinct", "sum", "avg", "min", "max"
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

                XElement fetchEl = BuildFetchXml(tableName, GetParam("Columns"), GetParam("OrderBy"), spec, isAggregate);
                var entities = ExecuteFetch(service, fetchEl, isAggregate, out bool moreRecords);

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

        // --- 1. Construction unifiée de la requête FetchXML (standard ou agrégée) ---
        private static XElement BuildFetchXml(string tableName, string columns, string orderBy, QuerySpecDto spec, bool isAggregate)
        {
            var entityEl = new XElement("entity", new XAttribute("name", tableName));

            if (isAggregate)
            {
                var groups = SplitClean(spec.Distinct).Concat(SplitClean(spec.GroupBy))
                                                      .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (string col in groups)
                {
                    entityEl.Add(new XElement("attribute",
                        new XAttribute("name", col),
                        new XAttribute("alias", col),
                        new XAttribute("groupby", "true")));
                }

                foreach (var m in spec.Metrics ?? Enumerable.Empty<MetricDto>())
                {
                    if (string.IsNullOrWhiteSpace(m?.Op)) continue;
                    string op = m.Op.Trim().ToLowerInvariant();
                    if (!Aggregates.Contains(op))
                        throw new InvalidPluginExecutionException($"Agrégation non supportée : '{m.Op}'.");

                    string field = string.IsNullOrWhiteSpace(m.Field)
                        ? (op == "count" ? "createdon" : throw new InvalidPluginExecutionException($"'field' est requis pour '{op}'."))
                        : m.Field.Trim();
                    string alias = string.IsNullOrWhiteSpace(m.Alias) ? $"{op}_{field}" : m.Alias.Trim();

                    var attr = new XElement("attribute", new XAttribute("name", field), new XAttribute("alias", alias));
                    if (op == "countdistinct")
                        attr.Add(new XAttribute("aggregate", "countcolumn"), new XAttribute("distinct", "true"));
                    else
                        attr.Add(new XAttribute("aggregate", op));

                    entityEl.Add(attr);
                }
            }
            else
            {
                var cols = SplitClean(columns);
                if (cols.Length == 0)
                    entityEl.Add(new XElement("all-attributes"));
                else
                    foreach (string col in cols)
                        entityEl.Add(new XElement("attribute", new XAttribute("name", col)));
            }

            if (spec.Conditions != null && spec.Conditions.Count > 0)
                entityEl.Add(BuildFilterElement(spec));

            foreach (string item in SplitClean(orderBy))
            {
                var parts = item.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                bool desc = parts.Length > 1 && parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase);
                entityEl.Add(new XElement("order",
                    new XAttribute(isAggregate ? "alias" : "attribute", parts[0]),
                    new XAttribute("descending", desc ? "true" : "false")));
            }

            var fetchEl = new XElement("fetch", entityEl);
            if (isAggregate)
                fetchEl.SetAttributeValue("aggregate", "true");
            return fetchEl;
        }

        private static XElement BuildFilterElement(QuerySpecDto spec)
        {
            string logic = string.Equals(spec.Logic, "or", StringComparison.OrdinalIgnoreCase) ? "or" : "and";
            var filterEl = new XElement("filter", new XAttribute("type", logic));

            foreach (var c in spec.Conditions)
            {
                if (string.IsNullOrWhiteSpace(c?.Field)) continue;
                string field = c.Field.Trim();
                string op = (c.Op ?? "eq").Trim().ToLowerInvariant();
                string val = NormalizeFilterValue(c.Value, c.Type);

                if (Operators.TryGetValue(op, out string fetchOp))
                    filterEl.Add(new XElement("condition",
                        new XAttribute("attribute", field),
                        new XAttribute("operator", fetchOp),
                        new XAttribute("value", val)));
                else if (op == "contains")
                    filterEl.Add(new XElement("condition",
                        new XAttribute("attribute", field),
                        new XAttribute("operator", "like"),
                        new XAttribute("value", $"%{c.Value}%")));
                else if (op == "null" || op == "notnull")
                    filterEl.Add(new XElement("condition",
                        new XAttribute("attribute", field),
                        new XAttribute("operator", op == "null" ? "null" : "not-null")));
                else if (op == "in")
                {
                    var list = (c.Values != null && c.Values.Count > 0) ? c.Values : SplitClean(c.Value).ToList();
                    if (list.Count > 0)
                    {
                        var condEl = new XElement("condition", new XAttribute("attribute", field), new XAttribute("operator", "in"));
                        foreach (string v in list) condEl.Add(new XElement("value", NormalizeFilterValue(v, c.Type)));
                        filterEl.Add(condEl);
                    }
                }
                else
                    throw new InvalidPluginExecutionException($"Opérateur non supporté : '{c.Op}'.");
            }
            return filterEl;
        }

        private static string NormalizeFilterValue(string val, string type)
        {
            if (val == null) return "";
            if (string.Equals(type, "bool", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type, "boolean", StringComparison.OrdinalIgnoreCase))
                return bool.TryParse(val, out bool b) ? (b ? "1" : "0") : val;
            return val;
        }

        // --- 2. Exécution & boucle serveur PagingCookie (> 5 000 / > 10 000 lignes) ---
        private static List<Entity> ExecuteFetch(IOrganizationService service, XElement fetchEl, bool isAggregate, out bool moreRecords)
        {
            if (isAggregate || ACTIVER_PAGINATION)
            {
                if (!isAggregate)
                {
                    fetchEl.SetAttributeValue("page", NUMERO_PAGE_DEFAUT);
                    fetchEl.SetAttributeValue("count", TAILLE_PAGE);
                }
                var res = service.RetrieveMultiple(new FetchExpression(fetchEl.ToString(SaveOptions.DisableFormatting)));
                moreRecords = res.MoreRecords;
                return res.Entities.ToList();
            }

            var results = new List<Entity>();
            int page = 1;
            fetchEl.SetAttributeValue("page", page);
            fetchEl.SetAttributeValue("count", Math.Min(TAILLE_LOT_SERVEUR, LIMITE_MAX_SECURITE));

            while (true)
            {
                var batch = service.RetrieveMultiple(new FetchExpression(fetchEl.ToString(SaveOptions.DisableFormatting)));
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

                page++;
                fetchEl.SetAttributeValue("page", page);
                fetchEl.SetAttributeValue("paging-cookie", batch.PagingCookie);
                fetchEl.SetAttributeValue("count", Math.Min(TAILLE_LOT_SERVEUR, LIMITE_MAX_SECURITE - results.Count));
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
            // Raccourci filtre unique {"field":"...", "op":"...", "value":"..."}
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
