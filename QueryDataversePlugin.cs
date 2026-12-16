using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml.Linq;
// SDK officiel Dataverse :
// - Microsoft.Xrm.Sdk       : contient IPlugin, Entity, Money, OptionSetValue, AliasedValue, etc.
// - Microsoft.Xrm.Sdk.Query : contient QueryExpression, FetchExpression, FilterExpression, ColumnSet
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace PluginFiltrageDataverse
{
    /// <summary>
    /// Plug-in générique de requêtage & d'agrégation Dataverse lié à la Custom API "test1_QueryDataverse".
    ///
    /// Entrées :
    ///   - TableName     (String, obligatoire) : nom logique de la table (ex: "new_compteclient")
    ///   - Columns       (String, facultatif)  : colonnes à renvoyer séparées par des virgules
    ///   - FilterJson    (String, facultatif)  : critères de filtre en JSON (tableau, groupe AND/OR, ou objet unique)
    ///   - OrderBy       (String, facultatif)  : tri (ex: "new_nomduclient asc" ou "total_ca desc")
    ///   - AggregateJson (String, facultatif)  : mode DISTINCT / GROUP BY / COUNT / SUM / AVG / MIN / MAX côté serveur
    ///
    /// Sorties :
    ///   - ResultJson  (String)  : tableau JSON des résultats
    ///   - TotalCount  (Integer) : nombre de lignes renvoyées
    ///   - MoreRecords (Boolean) : true s'il reste d'autres enregistrements non renvoyés
    /// </summary>
    public class QueryDataversePlugin : IPlugin
    {
        // =========================================================================
        // CONFIGURATION PAGINATION (mode requêtage standard)
        // =========================================================================
        private static readonly bool ACTIVER_PAGINATION = false;
        private static readonly int TAILLE_PAGE = 500;
        private static readonly int NUMERO_PAGE_DEFAUT = 1;
        private static readonly int LIMITE_MAX_SECURITE = 50000; // Garde-fou (50 000 lignes) bien au-delà de la limite Power Apps (10 000)
        private const int TAILLE_LOT_SERVEUR = 5000;             // Limite interne Dataverse par appel RetrieveMultiple

        // Correspondance entre nos opérateurs JSON et les opérateurs QueryExpression (mode standard)
        private static readonly Dictionary<string, ConditionOperator> SimpleOperators =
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

        // Correspondance entre nos opérateurs JSON et les opérateurs FetchXML (mode agrégation/distinct)
        private static readonly Dictionary<string, string> FetchOperators =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["eq"] = "eq", ["ne"] = "ne", ["gt"] = "gt", ["ge"] = "ge", ["lt"] = "lt", ["le"] = "le",
                ["startswith"] = "begins-with", ["endswith"] = "ends-with"
            };

        private static readonly HashSet<string> AllowedAggregates =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "count", "countdistinct", "sum", "avg", "min", "max" };

        public void Execute(IServiceProvider serviceProvider)
        {
            var trace = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(context.UserId); // Respecte les droits de l'utilisateur

            try
            {
                string GetParam(string key) =>
                    context.InputParameters.Contains(key) ? context.InputParameters[key]?.ToString() ?? "" : "";

                string tableName = GetParam("TableName").Trim();
                if (string.IsNullOrEmpty(tableName))
                    throw new InvalidPluginExecutionException("Le paramètre obligatoire 'TableName' est vide.");

                string filterJson = GetParam("FilterJson").Trim();
                string orderBy = GetParam("OrderBy").Trim();
                string aggregateJson = GetParam("AggregateJson").Trim();

                // Fallback pratique : accepte aussi tout paramètre finissant par "AggregateJson" (ex: préfixe solution)
                // OU les options d'agrégation ("distinct", "groupBy", "metrics") passées directement dans FilterJson !
                if (string.IsNullOrEmpty(aggregateJson))
                {
                    var prefixedKey = context.InputParameters.Keys
                        .FirstOrDefault(k => k.EndsWith("AggregateJson", StringComparison.OrdinalIgnoreCase));
                    if (prefixedKey != null)
                        aggregateJson = GetParam(prefixedKey).Trim();
                }
                if (string.IsNullOrEmpty(aggregateJson) && filterJson.StartsWith("{"))
                {
                    var maybeAgg = ParseJson<AggregateRequestDto>(filterJson);
                    if (!string.IsNullOrWhiteSpace(maybeAgg?.Distinct) ||
                        !string.IsNullOrWhiteSpace(maybeAgg?.GroupBy) ||
                        (maybeAgg?.Metrics != null && maybeAgg.Metrics.Count > 0))
                    {
                        aggregateJson = filterJson;
                    }
                }

                List<Entity> entities;
                bool moreRecords;

                if (!string.IsNullOrEmpty(aggregateJson))
                {
                    // --- MODE AGRÉGATION / DISTINCT (exécuté directement par le moteur SQL de Dataverse) ---
                    string fetchXml = BuildAggregateFetchXml(tableName, filterJson, orderBy, aggregateJson);
                    trace.Trace($"FetchXML agrégé : {fetchXml}");

                    var result = service.RetrieveMultiple(new FetchExpression(fetchXml));
                    entities = result.Entities.ToList();
                    moreRecords = result.MoreRecords;
                }
                else
                {
                    // --- MODE REQUÊTAGE STANDARD (QueryExpression + boucle serveur > 2 000 / 10 000 lignes) ---
                    var cols = SplitClean(GetParam("Columns"));
                    var query = new QueryExpression(tableName)
                    {
                        ColumnSet = cols.Length > 0 ? new ColumnSet(cols) : new ColumnSet(true)
                    };

                    if (!string.IsNullOrEmpty(filterJson))
                        query.Criteria = BuildFilter(ParseFilterGroup(filterJson));

                    foreach (string item in SplitClean(orderBy))
                    {
                        var parts = item.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        bool desc = parts.Length > 1 && parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase);
                        query.AddOrder(parts[0], desc ? OrderType.Descending : OrderType.Ascending);
                    }

                    entities = FetchEntities(service, query, out moreRecords);
                }

                trace.Trace($"Table={tableName} | Count={entities.Count} | More={moreRecords}");

                context.OutputParameters["ResultJson"] = EntitiesToJson(entities);
                context.OutputParameters["TotalCount"] = entities.Count;
                context.OutputParameters["MoreRecords"] = moreRecords;
            }
            catch (InvalidPluginExecutionException) { throw; }
            catch (Exception ex)
            {
                string keys = string.Join(",", context.InputParameters.Keys);
                trace.Trace($"Erreur QueryDataversePlugin [v1.0.0.2 | Keys={keys}] : {ex}");
                throw new InvalidPluginExecutionException($"[v1.0.0.2 | Keys={keys}] Erreur lors du requêtage Dataverse : {ex.Message}", ex);
            }
        }

        // =========================================================================
        // 1. RÉCUPÉRATION STANDARD (BOUCLE SERVEUR PagingCookie)
        // =========================================================================
        private static List<Entity> FetchEntities(IOrganizationService service, QueryExpression query, out bool moreRecords)
        {
            if (ACTIVER_PAGINATION)
            {
                query.PageInfo = new PagingInfo { PageNumber = NUMERO_PAGE_DEFAUT, Count = TAILLE_PAGE };
                var page = service.RetrieveMultiple(query);
                moreRecords = page.MoreRecords;
                return page.Entities.ToList();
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

        // =========================================================================
        // 2. MODE DISTINCT / GROUP BY / AGRÉGATIONS (FetchXML aggregate="true")
        // =========================================================================
        private static string BuildAggregateFetchXml(string tableName, string filterJson, string orderBy, string aggregateJson)
        {
            var agg = ParseJson<AggregateRequestDto>(aggregateJson);
            if (agg == null)
                throw new InvalidPluginExecutionException("Le paramètre 'AggregateJson' est invalide.");

            var entityEl = new XElement("entity", new XAttribute("name", tableName));
            var groupFields = new List<string>();

            // Support de "distinct": "col1" ou "col1,col2" (équivalent à un GROUP BY sans métriques)
            if (!string.IsNullOrWhiteSpace(agg.Distinct))
                groupFields.AddRange(SplitClean(agg.Distinct));

            // Support de "groupBy": "col1" ou "col1,col2"
            if (!string.IsNullOrWhiteSpace(agg.GroupBy))
                groupFields.AddRange(SplitClean(agg.GroupBy));

            foreach (string col in groupFields.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                entityEl.Add(new XElement("attribute",
                    new XAttribute("name", col),
                    new XAttribute("alias", col),
                    new XAttribute("groupby", "true")));
            }

            // Ajout des métriques : count, countdistinct, sum, avg, min, max
            foreach (var m in agg.Metrics ?? Enumerable.Empty<AggregateMetricDto>())
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Op)) continue;

                string op = m.Op.Trim().ToLowerInvariant();
                if (!AllowedAggregates.Contains(op))
                    throw new InvalidPluginExecutionException($"Agrégation non supportée : '{m.Op}'.");

                // Pour "count", si aucune colonne n'est précisée, on compte sur "createdon" (toujours renseigné sur toute table Dataverse)
                string field = string.IsNullOrWhiteSpace(m.Field)
                    ? (op == "count" ? "createdon" : throw new InvalidPluginExecutionException($"Le champ 'field' est obligatoire pour '{op}'."))
                    : m.Field.Trim();

                string alias = string.IsNullOrWhiteSpace(m.Alias) ? $"{op}_{field}" : m.Alias.Trim();

                var attrEl = new XElement("attribute",
                    new XAttribute("name", field),
                    new XAttribute("alias", alias));

                if (op == "countdistinct")
                {
                    attrEl.Add(new XAttribute("aggregate", "countcolumn"), new XAttribute("distinct", "true"));
                }
                else
                {
                    attrEl.Add(new XAttribute("aggregate", op));
                }

                entityEl.Add(attrEl);
            }

            if (!entityEl.Elements("attribute").Any())
                throw new InvalidPluginExecutionException("AggregateJson doit contenir au moins 'distinct', 'groupBy' ou 'metrics'.");

            // Ajout optionnel du filtre (WHERE) avant l'agrégation
            if (!string.IsNullOrEmpty(filterJson))
                entityEl.Add(BuildFetchFilter(ParseFilterGroup(filterJson)));

            // Ajout optionnel du tri (en FetchXML agrégé, on trie sur l'alias)
            foreach (string item in SplitClean(orderBy))
            {
                var parts = item.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                bool desc = parts.Length > 1 && parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase);
                entityEl.Add(new XElement("order",
                    new XAttribute("alias", parts[0]),
                    new XAttribute("descending", desc ? "true" : "false")));
            }

            var fetchEl = new XElement("fetch", new XAttribute("aggregate", "true"), entityEl);
            return fetchEl.ToString(SaveOptions.DisableFormatting);
        }

        private static XElement BuildFetchFilter(FilterGroupDto group)
        {
            string logic = string.Equals(group?.Logic, "or", StringComparison.OrdinalIgnoreCase) ? "or" : "and";
            var filterEl = new XElement("filter", new XAttribute("type", logic));

            foreach (var c in group?.Conditions ?? Enumerable.Empty<FilterConditionDto>())
            {
                if (string.IsNullOrWhiteSpace(c?.Field)) continue;
                string field = c.Field.Trim();
                string op = (c.Op ?? "eq").Trim().ToLowerInvariant();

                if (FetchOperators.TryGetValue(op, out var fetchOp))
                {
                    filterEl.Add(new XElement("condition",
                        new XAttribute("attribute", field),
                        new XAttribute("operator", fetchOp),
                        new XAttribute("value", c.Value ?? "")));
                }
                else if (op == "contains")
                {
                    filterEl.Add(new XElement("condition",
                        new XAttribute("attribute", field),
                        new XAttribute("operator", "like"),
                        new XAttribute("value", $"%{c.Value}%")));
                }
                else if (op == "null" || op == "notnull")
                {
                    filterEl.Add(new XElement("condition",
                        new XAttribute("attribute", field),
                        new XAttribute("operator", op == "null" ? "null" : "not-null")));
                }
                else if (op == "in")
                {
                    var rawList = (c.Values != null && c.Values.Count > 0) ? c.Values : SplitClean(c.Value).ToList();
                    if (rawList.Count > 0)
                    {
                        var condEl = new XElement("condition",
                            new XAttribute("attribute", field),
                            new XAttribute("operator", "in"));
                        foreach (var v in rawList) condEl.Add(new XElement("value", v));
                        filterEl.Add(condEl);
                    }
                }
                else
                {
                    throw new InvalidPluginExecutionException($"Opérateur de filtre non supporté : '{c.Op}'.");
                }
            }

            return filterEl;
        }

        // =========================================================================
        // 3. LECTURE DE FilterJson (commun aux modes standard et agrégation)
        // =========================================================================
        private static FilterGroupDto ParseFilterGroup(string json)
        {
            if (json.StartsWith("["))
                return new FilterGroupDto { Logic = "and", Conditions = ParseJson<List<FilterConditionDto>>(json) };

            var group = ParseJson<FilterGroupDto>(json);
            if (group?.Conditions != null)
                return group;

            // Format ultra-court pour 1 seul filtre sans Table(...) : {"field":"...", "op":"...", "value":"..."}
            var single = ParseJson<FilterConditionDto>(json);
            return new FilterGroupDto
            {
                Logic = "and",
                Conditions = single != null && !string.IsNullOrWhiteSpace(single.Field)
                    ? new List<FilterConditionDto> { single }
                    : new List<FilterConditionDto>()
            };
        }

        private static FilterExpression BuildFilter(FilterGroupDto group)
        {
            var filter = new FilterExpression(
                string.Equals(group?.Logic, "or", StringComparison.OrdinalIgnoreCase) ? LogicalOperator.Or : LogicalOperator.And);

            foreach (var c in group?.Conditions ?? Enumerable.Empty<FilterConditionDto>())
            {
                if (string.IsNullOrWhiteSpace(c?.Field)) continue;
                string field = c.Field.Trim();
                string op = (c.Op ?? "eq").Trim().ToLowerInvariant();

                if (SimpleOperators.TryGetValue(op, out var condOp))
                    filter.AddCondition(field, condOp, ConvertValue(c.Value, c.Type));
                else if (op == "contains")
                    filter.AddCondition(field, ConditionOperator.Like, $"%{c.Value}%");
                else if (op == "null")
                    filter.AddCondition(field, ConditionOperator.Null);
                else if (op == "notnull")
                    filter.AddCondition(field, ConditionOperator.NotNull);
                else if (op == "in")
                {
                    var rawList = (c.Values != null && c.Values.Count > 0) ? c.Values : SplitClean(c.Value).ToList();
                    if (rawList.Count > 0)
                        filter.AddCondition(field, ConditionOperator.In, rawList.Select(v => ConvertValue(v, c.Type)).ToArray());
                }
                else
                    throw new InvalidPluginExecutionException($"Opérateur de filtre non supporté : '{c.Op}'.");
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

        // =========================================================================
        // 4. SÉRIALISATION JSON POUR POWER APPS (ParseJSON)
        // =========================================================================
        private static string EntitiesToJson(List<Entity> entities)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < entities.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var e = entities[i];
                sb.Append('{');
                bool firstProp = true;

                // En mode agrégation/distinct, e.Id vaut Guid.Empty : on n'ajoute "id" que pour de vrais enregistrements
                if (e.Id != Guid.Empty)
                {
                    sb.Append("\"id\":").Append(JsonStr(e.Id.ToString()));
                    firstProp = false;
                }

                foreach (var kv in e.Attributes)
                {
                    if (!firstProp) sb.Append(',');
                    firstProp = false;

                    // Déballage automatique si c'est un résultat agrégé (AliasedValue)
                    object rawVal = kv.Value is AliasedValue av ? av.Value : kv.Value;

                    sb.Append(JsonStr(kv.Key)).Append(':').Append(ToJsonValue(rawVal));

                    if (rawVal is EntityReference er && !string.IsNullOrEmpty(er.Name))
                        sb.Append(',').Append(JsonStr(kv.Key + "_name")).Append(':').Append(JsonStr(er.Name));
                    else if (rawVal is OptionSetValue && e.FormattedValues.Contains(kv.Key))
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

        // =========================================================================
        // 5. UTILITAIRES & MODÈLES JSON (DTOs)
        // =========================================================================
        private static string[] SplitClean(string input) =>
            (input ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

        private static T ParseJson<T>(string json)
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
        }

        [DataContract]
        private class FilterGroupDto
        {
            [DataMember(Name = "logic")] public string Logic { get; set; }
            [DataMember(Name = "conditions")] public List<FilterConditionDto> Conditions { get; set; }
        }

        [DataContract]
        private class FilterConditionDto
        {
            [DataMember(Name = "field")] public string Field { get; set; }
            [DataMember(Name = "op")] public string Op { get; set; }
            [DataMember(Name = "value")] public string Value { get; set; }
            [DataMember(Name = "values")] public List<string> Values { get; set; }
            [DataMember(Name = "type")] public string Type { get; set; }
        }

        [DataContract]
        private class AggregateRequestDto
        {
            [DataMember(Name = "distinct")] public string Distinct { get; set; }
            [DataMember(Name = "groupBy")] public string GroupBy { get; set; }
            [DataMember(Name = "metrics")] public List<AggregateMetricDto> Metrics { get; set; }
        }

        [DataContract]
        private class AggregateMetricDto
        {
            [DataMember(Name = "op")] public string Op { get; set; }
            [DataMember(Name = "field")] public string Field { get; set; }
            [DataMember(Name = "alias")] public string Alias { get; set; }
        }
    }
}
