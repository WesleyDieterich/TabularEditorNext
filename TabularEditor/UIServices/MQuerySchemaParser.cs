using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TabularEditor.TOMWrapper;

namespace TabularEditor.UIServices
{
    public enum MTransformKind
    {
        SelectColumns,
        RemoveColumns,
        RenameColumns,
        TransformColumnTypes,
        AddColumn
    }

    public sealed class MColumnTransform
    {
        public MTransformKind Kind { get; set; }
        public List<string> Columns { get; } = new List<string>();
        public List<KeyValuePair<string, string>> Pairs { get; } = new List<KeyValuePair<string, string>>();
        public string AddedColumnName { get; set; }
        public string AddedColumnType { get; set; }
    }

    public sealed class MQueryParseResult
    {
        public string Server { get; set; }
        public string Database { get; set; }
        public string SqlQuery { get; set; }
        public string OneLakeBaseUrl { get; set; }
        public string SchemaName { get; set; }
        public string ObjectName { get; set; }
        public bool IsNativeQuery { get; set; }
        public List<MColumnTransform> Transforms { get; } = new List<MColumnTransform>();
        public List<string> Warnings { get; } = new List<string>();

        public bool IsOneLake => !string.IsNullOrWhiteSpace(OneLakeBaseUrl);
        public bool HasConnectionInfo => !string.IsNullOrWhiteSpace(Server) && !string.IsNullOrWhiteSpace(Database);
        public bool CanAutoQuery => HasConnectionInfo && !string.IsNullOrWhiteSpace(SqlQuery);
    }

    /// <summary>
    /// Parses common Power Query (M) expressions targeting SQL Server to extract
    /// server, database, SQL query / table navigation, and post-query column transforms.
    /// </summary>
    public static class MQuerySchemaParser
    {
        public static MQueryParseResult Parse(MPartition partition)
        {
            if (partition == null) return new MQueryParseResult();
            return Parse(partition.Expression, partition.Model);
        }

        public static MQueryParseResult ParseEntityPartition(EntityPartition partition)
        {
            if (partition == null) return new MQueryParseResult();
            var exprM = partition.ExpressionSource?.Expression;
            return ParseEntityPartition(exprM, partition.SchemaName, partition.EntityName, partition.Model);
        }

        public static MQueryParseResult ParseEntityPartition(
            string expressionSourceM,
            string schemaName,
            string entityName,
            Model model = null)
        {
            var result = Parse(expressionSourceM, model);
            ApplyEntityPartitionTarget(result, schemaName, entityName);
            return result;
        }

        internal static MQueryParseResult ParseEntityPartition(
            string expressionSourceM,
            string schemaName,
            string entityName,
            IDictionary<string, string> modelParameters,
            IDictionary<string, Tuple<string, string>> structuredSqlSources)
        {
            var result = Parse(expressionSourceM, modelParameters, structuredSqlSources);
            ApplyEntityPartitionTarget(result, schemaName, entityName);
            return result;
        }

        private static void ApplyEntityPartitionTarget(MQueryParseResult result, string schemaName, string entityName)
        {
            if (!string.IsNullOrWhiteSpace(schemaName)) result.SchemaName = schemaName.Trim();
            if (!string.IsNullOrWhiteSpace(entityName)) result.ObjectName = entityName.Trim();

            if (!result.IsOneLake && !string.IsNullOrWhiteSpace(result.ObjectName))
            {
                result.SqlQuery = !string.IsNullOrWhiteSpace(result.SchemaName)
                    ? $"SELECT * FROM {QuoteSqlIdentifier(result.SchemaName)}.{QuoteSqlIdentifier(result.ObjectName)}"
                    : $"SELECT * FROM {QuoteSqlIdentifier(result.ObjectName)}";
                result.IsNativeQuery = false;
            }
        }

        public static MQueryParseResult Parse(string mExpression, Model model = null)
        {
            var result = new MQueryParseResult();
            if (string.IsNullOrWhiteSpace(mExpression)) return result;

            var modelParams = BuildModelParameters(model);
            var structuredSources = BuildStructuredSqlSources(model);

            return Parse(mExpression, modelParams, structuredSources);
        }

        internal static MQueryParseResult Parse(
            string mExpression,
            IDictionary<string, string> modelParameters,
            IDictionary<string, Tuple<string, string>> structuredSqlSources)
        {
            var result = new MQueryParseResult();
            if (string.IsNullOrWhiteSpace(mExpression)) return result;

            var cleaned = StripComments(mExpression);
            var steps = ParseLetSteps(cleaned);
            if (steps.Count == 0)
            {
                // Might be a single expression without let..in
                steps.Add(new KeyValuePair<string, string>("__root", cleaned.Trim()));
            }

            var stringVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (modelParameters != null)
            {
                foreach (var kvp in modelParameters)
                    stringVars[kvp.Key] = kvp.Value;
            }

            // Track step expressions and SQL discovery
            string lastNavStepName = null;
            string lastNavSqlObject = null;

            foreach (var step in steps)
            {
                var stepName = step.Key;
                var expr = step.Value.Trim();

                // 0. Check if this step invokes a previously navigated SQL Table-Valued Function:
                //    e.g. dimensoes_fn_Clientes(1, "abc", null)
                if (!string.IsNullOrWhiteSpace(lastNavStepName) &&
                    !string.IsNullOrWhiteSpace(lastNavSqlObject) &&
                    TryExtractFunctionArgs(expr, lastNavStepName, out var tvfArgs))
                {
                    var sqlArgs = tvfArgs.Select(a => ConvertMArgToSqlLiteral(a, stringVars)).ToList();
                    result.SqlQuery = $"SELECT * FROM {lastNavSqlObject}({string.Join(", ", sqlArgs)})";
                    result.IsNativeQuery = false;
                    continue;
                }

                // 1. Check if step is a simple string binding (e.g., Server = "myserver", Query = "SELECT ...")
                if (TryEvaluateStringExpression(expr, stringVars, out var strVal))
                {
                    stringVars[stepName] = strVal;
                    continue;
                }

                // 2. Check reference to a StructuredDataSource (e.g. Source = #"SQL/srv;db")
                var unquotedRef = UnquoteIdentifier(expr);
                if (structuredSqlSources != null && structuredSqlSources.TryGetValue(unquotedRef, out var tdsInfo))
                {
                    if (string.IsNullOrWhiteSpace(result.Server)) result.Server = tdsInfo.Item1;
                    if (string.IsNullOrWhiteSpace(result.Database)) result.Database = tdsInfo.Item2;
                    continue;
                }

                // 3. Sql.Database(server, database [, options])
                if (TryExtractFunctionArgs(expr, "Sql.Database", out var sqlDbArgs) && sqlDbArgs.Count >= 2)
                {
                    if (TryEvaluateStringExpression(sqlDbArgs[0], stringVars, out var srv))
                        result.Server = srv;
                    if (TryEvaluateStringExpression(sqlDbArgs[1], stringVars, out var db))
                        result.Database = db;

                    if (sqlDbArgs.Count >= 3)
                    {
                        var queryOpt = ExtractRecordField(sqlDbArgs[2], "Query");
                        if (!string.IsNullOrWhiteSpace(queryOpt) && TryEvaluateStringExpression(queryOpt, stringVars, out var inlineQuery))
                        {
                            result.SqlQuery = inlineQuery;
                            result.IsNativeQuery = true;
                        }
                    }
                    continue;
                }

                // 4. Sql.Databases(server)
                if (TryExtractFunctionArgs(expr, "Sql.Databases", out var sqlDbsArgs) && sqlDbsArgs.Count >= 1)
                {
                    if (TryEvaluateStringExpression(sqlDbsArgs[0], stringVars, out var srv))
                        result.Server = srv;
                    continue;
                }

                // 4b. AzureStorage.DataLake("https://onelake.dfs.fabric.microsoft.com/workspace/item", ...)
                if (TryExtractFunctionArgs(expr, "AzureStorage.DataLake", out var dlArgs) && dlArgs.Count >= 1)
                {
                    if (TryEvaluateStringExpression(dlArgs[0], stringVars, out var url) && !string.IsNullOrWhiteSpace(url))
                        result.OneLakeBaseUrl = url.Trim().TrimEnd('/');
                    continue;
                }

                // 5. Value.NativeQuery(target, query [, params, options])
                if (TryExtractFunctionArgs(expr, "Value.NativeQuery", out var nativeArgs) && nativeArgs.Count >= 2)
                {
                    // Also check if target itself is an inline Sql.Database(...) call
                    if (TryExtractFunctionArgs(nativeArgs[0], "Sql.Database", out var nestedDbArgs) && nestedDbArgs.Count >= 2)
                    {
                        if (TryEvaluateStringExpression(nestedDbArgs[0], stringVars, out var srv))
                            result.Server = srv;
                        if (TryEvaluateStringExpression(nestedDbArgs[1], stringVars, out var db))
                            result.Database = db;
                    }

                    if (TryEvaluateStringExpression(nativeArgs[1], stringVars, out var nativeSql))
                    {
                        result.SqlQuery = nativeSql;
                        result.IsNativeQuery = true;
                    }
                    continue;
                }

                // 6. Navigation: prev{[Schema="dbo", Item="FactSales"]}[Data] or prev{[Name="db"]}[Data]
                if (TryParseNavigation(expr, stringVars, out var navSchema, out var navItem, out var navName))
                {
                    if (!string.IsNullOrWhiteSpace(navSchema) && !string.IsNullOrWhiteSpace(navItem))
                    {
                        result.SchemaName = navSchema;
                        result.ObjectName = navItem;
                        lastNavStepName = stepName;
                        lastNavSqlObject = $"{QuoteSqlIdentifier(navSchema)}.{QuoteSqlIdentifier(navItem)}";
                        result.SqlQuery = $"SELECT * FROM {lastNavSqlObject}";
                        result.IsNativeQuery = false;
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(navName))
                    {
                        if (string.IsNullOrWhiteSpace(result.Database) && !navName.Contains("."))
                        {
                            // Likely Sql.Databases("server"){[Name="MyDb"]}[Data]
                            result.Database = navName;
                            continue;
                        }

                        // Table navigation by Name="dbo.FactSales" or Name="FactSales"
                        var dotIdx = navName.IndexOf('.');
                        if (dotIdx > 0 && dotIdx < navName.Length - 1)
                        {
                            result.SchemaName = navName.Substring(0, dotIdx);
                            result.ObjectName = navName.Substring(dotIdx + 1);
                            lastNavSqlObject = $"{QuoteSqlIdentifier(result.SchemaName)}.{QuoteSqlIdentifier(result.ObjectName)}";
                        }
                        else
                        {
                            result.ObjectName = navName;
                            lastNavSqlObject = QuoteSqlIdentifier(navName);
                        }
                        lastNavStepName = stepName;
                        result.SqlQuery = $"SELECT * FROM {lastNavSqlObject}";
                        result.IsNativeQuery = false;
                        continue;
                    }
                }

                // 7. Post-query M table transformations
                if (TryParseTransform(expr, stringVars, out var transform, out var warning))
                {
                    if (transform != null) result.Transforms.Add(transform);
                    if (!string.IsNullOrWhiteSpace(warning)) result.Warnings.Add(warning);
                }
            }

            return result;
        }

        /// <summary>
        /// Applies parsed M column transforms (SelectColumns, RemoveColumns, RenameColumns,
        /// TransformColumnTypes, AddColumn) onto a schema dictionary retrieved from SQL Server.
        /// </summary>
        public static Dictionary<string, TableMetadata.DataTypeMapping> ApplyTransforms(
            Dictionary<string, TableMetadata.DataTypeMapping> sourceSchema,
            IEnumerable<MColumnTransform> transforms)
        {
            if (sourceSchema == null) return null;

            var current = new Dictionary<string, TableMetadata.DataTypeMapping>(sourceSchema, StringComparer.InvariantCultureIgnoreCase);
            if (transforms == null) return current;

            foreach (var t in transforms)
            {
                switch (t.Kind)
                {
                    case MTransformKind.SelectColumns:
                        {
                            var next = new Dictionary<string, TableMetadata.DataTypeMapping>(StringComparer.InvariantCultureIgnoreCase);
                            foreach (var col in t.Columns)
                            {
                                if (current.TryGetValue(col, out var mapping))
                                    next[col] = mapping;
                            }
                            current = next;
                            break;
                        }

                    case MTransformKind.RemoveColumns:
                        {
                            foreach (var col in t.Columns)
                                current.Remove(col);
                            break;
                        }

                    case MTransformKind.RenameColumns:
                        {
                            foreach (var pair in t.Pairs)
                            {
                                if (current.TryGetValue(pair.Key, out var mapping))
                                {
                                    current.Remove(pair.Key);
                                    current[pair.Value] = mapping;
                                }
                            }
                            break;
                        }

                    case MTransformKind.TransformColumnTypes:
                        {
                            foreach (var pair in t.Pairs)
                            {
                                if (current.TryGetValue(pair.Key, out var existing))
                                {
                                    var mapped = TableMetadata.DataTypeMap(NormalizeMTypeName(pair.Value));
                                    current[pair.Key] = new TableMetadata.DataTypeMapping(existing.ProviderType, mapped);
                                }
                            }
                            break;
                        }

                    case MTransformKind.AddColumn:
                        {
                            if (!string.IsNullOrWhiteSpace(t.AddedColumnName) && !current.ContainsKey(t.AddedColumnName))
                            {
                                var mapped = string.IsNullOrWhiteSpace(t.AddedColumnType)
                                    ? DataType.String
                                    : TableMetadata.DataTypeMap(NormalizeMTypeName(t.AddedColumnType));
                                current[t.AddedColumnName] = new TableMetadata.DataTypeMapping(t.AddedColumnType ?? "any", mapped);
                            }
                            break;
                        }
                }
            }

            return current;
        }

        private static string NormalizeMTypeName(string mTypeExpr)
        {
            if (string.IsNullOrWhiteSpace(mTypeExpr)) return "any.type";
            var trimmed = mTypeExpr.Trim();
            if (trimmed.StartsWith("type ", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(5).Trim();
                if (trimmed.StartsWith("nullable ", StringComparison.OrdinalIgnoreCase))
                    trimmed = trimmed.Substring(9).Trim();
            }
            return trimmed;
        }

        private static Dictionary<string, string> BuildModelParameters(Model model)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (model == null) return dict;

            foreach (var expr in model.Expressions)
            {
                if (string.IsNullOrWhiteSpace(expr.Name) || string.IsNullOrWhiteSpace(expr.Expression)) continue;
                var cleaned = StripComments(expr.Expression).Trim();

                // Strip trailing "meta [...]" common on Power Query parameters
                var metaIdx = IndexOfTopLevelKeyword(cleaned, "meta");
                if (metaIdx > 0) cleaned = cleaned.Substring(0, metaIdx).Trim();

                if (TryParseStringLiteral(cleaned, out var val))
                    dict[expr.Name] = val;
            }

            return dict;
        }

        private static Dictionary<string, Tuple<string, string>> BuildStructuredSqlSources(Model model)
        {
            var dict = new Dictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (model == null) return dict;

            foreach (var ds in model.DataSources.OfType<StructuredDataSource>())
            {
                if (string.IsNullOrWhiteSpace(ds.Name)) continue;
                var server = ds.Server;
                var database = ds.Database;
                if (!string.IsNullOrWhiteSpace(server))
                    dict[ds.Name] = Tuple.Create(server, database ?? string.Empty);
            }

            return dict;
        }

        private static string QuoteSqlIdentifier(string identifier)
        {
            return "[" + (identifier ?? string.Empty).Replace("]", "]]") + "]";
        }

        private static string UnquoteIdentifier(string expr)
        {
            if (string.IsNullOrWhiteSpace(expr)) return string.Empty;
            var s = expr.Trim();
            if (s.StartsWith("#\"") && s.EndsWith("\"") && s.Length >= 3)
                return s.Substring(2, s.Length - 3).Replace("\"\"", "\"");
            return s;
        }

        internal static string StripComments(string text)
        {
            var sb = new StringBuilder(text.Length);
            bool inString = false;
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (inString)
                {
                    sb.Append(c);
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                            continue;
                        }
                        inString = false;
                    }
                    i++;
                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                    sb.Append(c);
                    i++;
                    continue;
                }

                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    i += 2;
                    while (i < text.Length && text[i] != '\n' && text[i] != '\r') i++;
                    continue;
                }

                if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i += 2;
                    continue;
                }

                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        private static List<KeyValuePair<string, string>> ParseLetSteps(string cleaned)
        {
            var steps = new List<KeyValuePair<string, string>>();
            var letIdx = IndexOfTopLevelKeyword(cleaned, "let");
            if (letIdx < 0) return steps;

            var afterLet = cleaned.Substring(letIdx + 3);
            var inIdx = IndexOfTopLevelKeyword(afterLet, "in");
            var body = inIdx >= 0 ? afterLet.Substring(0, inIdx) : afterLet;

            var rawBindings = SplitTopLevel(body, ',');
            foreach (var binding in rawBindings)
            {
                var eqIdx = IndexOfTopLevelChar(binding, '=');
                if (eqIdx <= 0) continue;

                var name = UnquoteIdentifier(binding.Substring(0, eqIdx));
                var expr = binding.Substring(eqIdx + 1).Trim();
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(expr))
                    steps.Add(new KeyValuePair<string, string>(name, expr));
            }

            return steps;
        }

        private static bool TryParseNavigation(
            string expr,
            IDictionary<string, string> stringVars,
            out string schema,
            out string item,
            out string name)
        {
            schema = null;
            item = null;
            name = null;

            // Match {...}[Data] or {...}
            var braceStart = IndexOfTopLevelChar(expr, '{');
            if (braceStart < 0) return false;

            var braceEnd = FindMatchingDelimiter(expr, braceStart, '{', '}');
            if (braceEnd <= braceStart) return false;

            var inner = expr.Substring(braceStart + 1, braceEnd - braceStart - 1).Trim();
            if (!inner.StartsWith("[") || !inner.EndsWith("]")) return false;

            var schemaRaw = ExtractRecordField(inner, "Schema");
            var itemRaw = ExtractRecordField(inner, "Item");
            var nameRaw = ExtractRecordField(inner, "Name");

            if (!string.IsNullOrWhiteSpace(schemaRaw)) TryEvaluateStringExpression(schemaRaw, stringVars, out schema);
            if (!string.IsNullOrWhiteSpace(itemRaw)) TryEvaluateStringExpression(itemRaw, stringVars, out item);
            if (!string.IsNullOrWhiteSpace(nameRaw)) TryEvaluateStringExpression(nameRaw, stringVars, out name);

            return !string.IsNullOrWhiteSpace(schema) || !string.IsNullOrWhiteSpace(item) || !string.IsNullOrWhiteSpace(name);
        }

        private static bool TryParseTransform(
            string expr,
            IDictionary<string, string> stringVars,
            out MColumnTransform transform,
            out string warning)
        {
            transform = null;
            warning = null;

            if (TryExtractFunctionArgs(expr, "Table.SelectColumns", out var selectArgs) && selectArgs.Count >= 2)
            {
                var cols = ParseStringList(selectArgs[1], stringVars);
                if (cols.Count > 0)
                {
                    transform = new MColumnTransform { Kind = MTransformKind.SelectColumns };
                    transform.Columns.AddRange(cols);
                    return true;
                }
            }

            if (TryExtractFunctionArgs(expr, "Table.RemoveColumns", out var removeArgs) && removeArgs.Count >= 2)
            {
                var cols = ParseStringList(removeArgs[1], stringVars);
                if (cols.Count > 0)
                {
                    transform = new MColumnTransform { Kind = MTransformKind.RemoveColumns };
                    transform.Columns.AddRange(cols);
                    return true;
                }
            }

            if (TryExtractFunctionArgs(expr, "Table.RenameColumns", out var renameArgs) && renameArgs.Count >= 2)
            {
                var pairs = ParseStringPairList(renameArgs[1], stringVars, evaluateValueAsString: true);
                if (pairs.Count > 0)
                {
                    transform = new MColumnTransform { Kind = MTransformKind.RenameColumns };
                    transform.Pairs.AddRange(pairs);
                    return true;
                }
            }

            if (TryExtractFunctionArgs(expr, "Table.TransformColumnTypes", out var typeArgs) && typeArgs.Count >= 2)
            {
                var pairs = ParseStringPairList(typeArgs[1], stringVars, evaluateValueAsString: false);
                if (pairs.Count > 0)
                {
                    transform = new MColumnTransform { Kind = MTransformKind.TransformColumnTypes };
                    transform.Pairs.AddRange(pairs);
                    return true;
                }
            }

            if (TryExtractFunctionArgs(expr, "Table.AddColumn", out var addArgs) && addArgs.Count >= 3)
            {
                if (TryEvaluateStringExpression(addArgs[1], stringVars, out var colName) && !string.IsNullOrWhiteSpace(colName))
                {
                    transform = new MColumnTransform
                    {
                        Kind = MTransformKind.AddColumn,
                        AddedColumnName = colName,
                        AddedColumnType = addArgs.Count >= 4 ? addArgs[3].Trim() : null
                    };
                    return true;
                }
            }

            // Flag complex structural transforms that may alter columns in ways static parsing cannot predict
            foreach (var complexFn in new[] { "Table.Pivot", "Table.Unpivot", "Table.UnpivotOtherColumns", "Table.ExpandTableColumn", "Table.ExpandRecordColumn", "Table.Group" })
            {
                if (expr.IndexOf(complexFn + "(", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    warning = $"Step uses {complexFn}, which may alter output columns beyond what static M analysis can detect.";
                    return true;
                }
            }

            return false;
        }

        private static List<string> ParseStringList(string listExpr, IDictionary<string, string> stringVars)
        {
            var result = new List<string>();
            var trimmed = listExpr.Trim();
            if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
            {
                var inner = trimmed.Substring(1, trimmed.Length - 2);
                foreach (var item in SplitTopLevel(inner, ','))
                {
                    if (TryEvaluateStringExpression(item, stringVars, out var s))
                        result.Add(s);
                }
            }
            else if (TryEvaluateStringExpression(trimmed, stringVars, out var single))
            {
                result.Add(single);
            }
            return result;
        }

        private static List<KeyValuePair<string, string>> ParseStringPairList(
            string listExpr,
            IDictionary<string, string> stringVars,
            bool evaluateValueAsString)
        {
            var result = new List<KeyValuePair<string, string>>();
            var trimmed = listExpr.Trim();
            if (!trimmed.StartsWith("{") || !trimmed.EndsWith("}")) return result;

            var inner = trimmed.Substring(1, trimmed.Length - 2).Trim();
            var items = SplitTopLevel(inner, ',');

            // Support single pair {"Old", "New"} as well as list of pairs {{"Old", "New"}, ...}
            if (items.Count == 2 && !items[0].Trim().StartsWith("{"))
            {
                if (TryEvaluateStringExpression(items[0], stringVars, out var k))
                {
                    string v = evaluateValueAsString
                        ? (TryEvaluateStringExpression(items[1], stringVars, out var sv) ? sv : null)
                        : items[1].Trim();
                    if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                        result.Add(new KeyValuePair<string, string>(k, v));
                }
                return result;
            }

            foreach (var item in items)
            {
                var t = item.Trim();
                if (!t.StartsWith("{") || !t.EndsWith("}")) continue;
                var pairParts = SplitTopLevel(t.Substring(1, t.Length - 2), ',');
                if (pairParts.Count < 2) continue;
                if (!TryEvaluateStringExpression(pairParts[0], stringVars, out var k)) continue;

                string v = evaluateValueAsString
                    ? (TryEvaluateStringExpression(pairParts[1], stringVars, out var sv) ? sv : null)
                    : pairParts[1].Trim();

                if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                    result.Add(new KeyValuePair<string, string>(k, v));
            }
            return result;
        }

        private static bool TryExtractFunctionArgs(string expr, string functionName, out List<string> args)
        {
            args = null;
            // Support both unquoted identifiers (fn_Clientes(...)) and M quoted identifiers (#"fn Clientes"(...))
            var quotedName = "#\"" + functionName.Replace("\"", "\"\"") + "\"";
            var pattern = @"(?:(?<!\w)" + Regex.Escape(functionName) + @"|" + Regex.Escape(quotedName) + @")\s*\(";
            var match = Regex.Match(expr, pattern, RegexOptions.IgnoreCase);
            if (!match.Success) return false;

            var openParen = match.Index + match.Length - 1;
            var closeParen = FindMatchingDelimiter(expr, openParen, '(', ')');
            if (closeParen <= openParen) return false;

            var inner = expr.Substring(openParen + 1, closeParen - openParen - 1);
            args = SplitTopLevel(inner, ',');
            return true;
        }

        private static string ConvertMArgToSqlLiteral(string mArg, IDictionary<string, string> stringVars)
        {
            if (string.IsNullOrWhiteSpace(mArg)) return "NULL";
            var trimmed = mArg.Trim();

            if (string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
                return "NULL";
            if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase))
                return "1";
            if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
                return "0";

            // Numeric literal
            if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
                return trimmed;

            // #date(yyyy, mm, dd)
            var dateMatch = Regex.Match(trimmed, @"^#date\s*\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)$", RegexOptions.IgnoreCase);
            if (dateMatch.Success &&
                int.TryParse(dateMatch.Groups[1].Value, out var y) &&
                int.TryParse(dateMatch.Groups[2].Value, out var m) &&
                int.TryParse(dateMatch.Groups[3].Value, out var d))
            {
                return $"'{y:D4}-{m:D2}-{d:D2}'";
            }

            // #datetime(yyyy, mm, dd, hh, mm, ss)
            var dtMatch = Regex.Match(trimmed, @"^#datetime\s*\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)$", RegexOptions.IgnoreCase);
            if (dtMatch.Success &&
                int.TryParse(dtMatch.Groups[1].Value, out var dy) &&
                int.TryParse(dtMatch.Groups[2].Value, out var dm) &&
                int.TryParse(dtMatch.Groups[3].Value, out var dd) &&
                int.TryParse(dtMatch.Groups[4].Value, out var hh) &&
                int.TryParse(dtMatch.Groups[5].Value, out var mi) &&
                int.TryParse(dtMatch.Groups[6].Value, out var ss))
            {
                return $"'{dy:D4}-{dm:D2}-{dd:D2}T{hh:D2}:{mi:D2}:{ss:D2}'";
            }

            // String literal or resolved parameter
            if (TryEvaluateStringExpression(trimmed, stringVars, out var strVal))
                return "'" + strVal.Replace("'", "''") + "'";

            // Fallback for dynamic M expressions (e.g. DateTime.LocalNow()): NULL works safely with SchemaOnly
            return "NULL";
        }

        private static string ExtractRecordField(string recordExpr, string fieldName)
        {
            var trimmed = recordExpr.Trim();
            if (!trimmed.StartsWith("[") || !trimmed.EndsWith("]")) return null;

            var inner = trimmed.Substring(1, trimmed.Length - 2);
            foreach (var part in SplitTopLevel(inner, ','))
            {
                var eqIdx = IndexOfTopLevelChar(part, '=');
                if (eqIdx <= 0) continue;
                var key = UnquoteIdentifier(part.Substring(0, eqIdx));
                if (string.Equals(key, fieldName, StringComparison.OrdinalIgnoreCase))
                    return part.Substring(eqIdx + 1).Trim();
            }
            return null;
        }

        private static bool TryEvaluateStringExpression(string expr, IDictionary<string, string> stringVars, out string value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(expr)) return false;

            var parts = SplitTopLevel(expr.Trim(), '&');
            var sb = new StringBuilder();
            foreach (var part in parts)
            {
                var p = part.Trim();
                if (TryParseStringLiteral(p, out var lit))
                {
                    sb.Append(lit);
                    continue;
                }

                var ident = UnquoteIdentifier(p);
                if (stringVars != null && stringVars.TryGetValue(ident, out var resolved))
                {
                    sb.Append(resolved);
                    continue;
                }

                return false;
            }

            value = sb.ToString();
            return true;
        }

        internal static bool TryParseStringLiteral(string expr, out string value)
        {
            value = null;
            if (string.IsNullOrEmpty(expr) || expr.Length < 2 || expr[0] != '"' || expr[expr.Length - 1] != '"')
                return false;

            // Verify there are no unescaped closing quotes before the end
            var sb = new StringBuilder(expr.Length - 2);
            int i = 1;
            int end = expr.Length - 1;
            while (i < end)
            {
                char c = expr[i];
                if (c == '"')
                {
                    if (i + 1 < end && expr[i + 1] == '"')
                    {
                        sb.Append('"');
                        i += 2;
                        continue;
                    }
                    // Premature closing quote -> not a single string literal
                    return false;
                }

                if (c == '#' && i + 1 < end && expr[i + 1] == '(')
                {
                    var close = expr.IndexOf(')', i + 2);
                    if (close > i + 2 && close < end)
                    {
                        var escapeContent = expr.Substring(i + 2, close - i - 2);
                        sb.Append(DecodeMEscapeSequence(escapeContent));
                        i = close + 1;
                        continue;
                    }
                }

                sb.Append(c);
                i++;
            }

            value = sb.ToString();
            return true;
        }

        private static string DecodeMEscapeSequence(string content)
        {
            var sb = new StringBuilder();
            foreach (var token in content.Split(','))
            {
                switch (token.Trim().ToLowerInvariant())
                {
                    case "lf": sb.Append('\n'); break;
                    case "cr": sb.Append('\r'); break;
                    case "tab": sb.Append('\t'); break;
                    case "#": sb.Append('#'); break;
                    default:
                        if (int.TryParse(token.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var codePoint))
                            sb.Append(char.ConvertFromUtf32(codePoint));
                        break;
                }
            }
            return sb.ToString();
        }

        private static List<string> SplitTopLevel(string text, char separator)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text)) return result;

            int paren = 0, bracket = 0, brace = 0;
            bool inString = false;
            int start = 0;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
                        inString = false;
                    }
                    continue;
                }

                if (c == '"') { inString = true; continue; }
                if (c == '(') paren++;
                else if (c == ')') paren--;
                else if (c == '[') bracket++;
                else if (c == ']') bracket--;
                else if (c == '{') brace++;
                else if (c == '}') brace--;
                else if (c == separator && paren == 0 && bracket == 0 && brace == 0)
                {
                    result.Add(text.Substring(start, i - start).Trim());
                    start = i + 1;
                }
            }

            var tail = text.Substring(start).Trim();
            if (tail.Length > 0) result.Add(tail);
            return result;
        }

        private static int IndexOfTopLevelChar(string text, char target)
        {
            int paren = 0, bracket = 0, brace = 0;
            bool inString = false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
                        inString = false;
                    }
                    continue;
                }

                if (c == '"') { inString = true; continue; }
                if (c == target && paren == 0 && bracket == 0 && brace == 0) return i;
                if (c == '(') paren++;
                else if (c == ')') paren--;
                else if (c == '[') bracket++;
                else if (c == ']') bracket--;
                else if (c == '{') brace++;
                else if (c == '}') brace--;
            }

            return -1;
        }

        private static int FindMatchingDelimiter(string text, int openIndex, char openChar, char closeChar)
        {
            int depth = 0;
            bool inString = false;

            for (int i = openIndex; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
                        inString = false;
                    }
                    continue;
                }

                if (c == '"') { inString = true; continue; }
                if (c == openChar) depth++;
                else if (c == closeChar)
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }

            return -1;
        }

        private static int IndexOfTopLevelKeyword(string text, string keyword)
        {
            int paren = 0, bracket = 0, brace = 0;
            bool inString = false;
            int len = keyword.Length;

            for (int i = 0; i <= text.Length - len; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
                        inString = false;
                    }
                    continue;
                }

                if (c == '"') { inString = true; continue; }
                if (c == '(') { paren++; continue; }
                if (c == ')') { paren--; continue; }
                if (c == '[') { bracket++; continue; }
                if (c == ']') { bracket--; continue; }
                if (c == '{') { brace++; continue; }
                if (c == '}') { brace--; continue; }

                if (paren == 0 && bracket == 0 && brace == 0 &&
                    string.Compare(text, i, keyword, 0, len, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    bool leftBoundary = i == 0 || (!char.IsLetterOrDigit(text[i - 1]) && text[i - 1] != '_' && text[i - 1] != '.');
                    bool rightBoundary = i + len == text.Length || (!char.IsLetterOrDigit(text[i + len]) && text[i + len] != '_' && text[i + len] != '.');
                    if (leftBoundary && rightBoundary) return i;
                }
            }

            return -1;
        }
    }
}
