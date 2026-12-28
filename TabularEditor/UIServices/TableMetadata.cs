using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using TabularEditor.TOMWrapper;
using TabularEditor.UI.Dialogs;

namespace TabularEditor.UIServices
{
    public enum SqlAuthMode
    {
        WindowsIntegrated = 0,
        SqlServerLogin = 1,
        EntraIdInteractive = 2
    }

    public sealed class SqlConnectionSettings
    {
        public string Server { get; set; }
        public string Database { get; set; }
        public SqlAuthMode AuthMode { get; set; } = SqlAuthMode.WindowsIntegrated;
        public string Username { get; set; }
        public string Password { get; set; }
        public string AccessToken { get; set; }
        public bool Encrypt { get; set; } = true;
        public bool TrustServerCertificate { get; set; } = true;

        public string BuildConnectionString()
        {
            var csb = new SqlConnectionStringBuilder
            {
                DataSource = Server ?? string.Empty,
                InitialCatalog = Database ?? string.Empty,
                Encrypt = Encrypt,
                TrustServerCertificate = TrustServerCertificate,
                ConnectTimeout = 15
            };

            if (AuthMode == SqlAuthMode.WindowsIntegrated)
            {
                csb.IntegratedSecurity = true;
            }
            else if (AuthMode == SqlAuthMode.SqlServerLogin)
            {
                csb.IntegratedSecurity = false;
                csb.UserID = Username ?? string.Empty;
                csb.Password = Password ?? string.Empty;
            }
            else if (AuthMode == SqlAuthMode.EntraIdInteractive)
            {
                csb.IntegratedSecurity = false;
            }

            return csb.ConnectionString;
        }
    }

    public static class SqlSchemaSessionCache
    {
        private static readonly ConcurrentDictionary<string, SqlConnectionSettings> Cache =
            new ConcurrentDictionary<string, SqlConnectionSettings>(StringComparer.OrdinalIgnoreCase);

        private static string MakeKey(string server, string database)
        {
            return (server ?? string.Empty).Trim() + "|" + (database ?? string.Empty).Trim();
        }

        public static bool TryGet(string server, string database, out SqlConnectionSettings settings)
        {
            return Cache.TryGetValue(MakeKey(server, database), out settings);
        }

        public static void Set(SqlConnectionSettings settings)
        {
            if (settings == null || string.IsNullOrWhiteSpace(settings.Server)) return;
            Cache[MakeKey(settings.Server, settings.Database)] = settings;
        }

        public static void Remove(string server, string database)
        {
            Cache.TryRemove(MakeKey(server, database), out _);
        }

        public static void Clear() => Cache.Clear();
    }
    public enum MetadataChangeType
    {
        SourceColumnAdded = 1,
        SourceColumnNotFound = 2,
        DataTypeChange = 3,
        SourceQueryError = 4,
        PartitionInconsistency = 5
    }

    public class MetadataChange
    {
        public Partition Partition;
        public Table ModelTable;
        public string SourceColumn;
        public DataType SourceType;
        public string SourceProviderType;
        public TOMWrapper.DataColumn ModelColumn;
        public MetadataChangeType ChangeType;
        public string SourceQuery;
        public string ErrorMessage;

        public override string ToString()
        {
            switch(ChangeType)
            {
                case MetadataChangeType.DataTypeChange:
                    return $"Column {ModelColumn.DaxObjectFullName} is imported as {ModelColumn.DataType} but the source type should normally map to {SourceType}.";
                case MetadataChangeType.SourceColumnAdded:
                    return $"Column named '{SourceColumn}' exists in the source query for table '{ModelTable.Name}', but is not mapped to any Tabular Model column.";
                case MetadataChangeType.SourceColumnNotFound:
                    return $"Column {ModelColumn.DaxObjectFullName} refers to source column {ModelColumn.SourceColumn} which does not seem to exist in the source query.";
                case MetadataChangeType.SourceQueryError:
                    return string.IsNullOrWhiteSpace(ErrorMessage)
                        ? $"Unable to retrieve column metadata for table '{ModelTable.Name}'. Check partition query."
                        : $"Unable to retrieve column metadata for table '{ModelTable.Name}': {ErrorMessage}";
                case MetadataChangeType.PartitionInconsistency:
                    return $"Source query on Partition \"{Partition.Name}\" returns metadata which differs from other partitions on table '{ModelTable.Name}'. This may cause errors during processing.";
                default:
                    throw new NotSupportedException();
            }
        }
    }

    public static class TableMetadata
    {
        public class DataTypeMapping
        {
            public readonly DataType MappedType;
            public readonly string ProviderType;

            public DataTypeMapping(string providerType, DataType mappedType)
            {
                this.MappedType = mappedType;
                this.ProviderType = providerType;
            }
        }

        public static List<MetadataChange> CheckPartitionsIdentical(Table table)
        {
            var primary = GetSourceSchema(table.Partitions[0]);
            var result = new List<MetadataChange>();
            for(int i = 1; i < table.Partitions.Count; i++)
            {
                var p = table.Partitions[i];
                var other = GetSourceSchema(p);

                if(other.Count != primary.Count)
                {
                    result.Add(new MetadataChange { ChangeType = MetadataChangeType.PartitionInconsistency, Partition = p, ModelTable = table, SourceQuery = p.Query });
                }
                else
                {
                    foreach(var c in other)
                    {
                        if(primary.TryGetValue(c.Key, out DataTypeMapping mapping))
                        {
                            if(mapping.MappedType != c.Value.MappedType)
                            {
                                result.Add(new MetadataChange { ChangeType = MetadataChangeType.PartitionInconsistency, Partition = p, ModelTable = table, SourceQuery = p.Query });
                                break;
                            }
                        }
                        else
                        {
                            result.Add(new MetadataChange { ChangeType = MetadataChangeType.PartitionInconsistency, Partition = p, ModelTable = table, SourceQuery = p.Query });
                            break;
                        }

                    }
                }
            }
            return result;
        }

        private static Dictionary<string, DataTypeMapping> GetSourceSchema(Partition partition, out string errorMessage)
        {
            errorMessage = null;

            if (!(partition.DataSource is ProviderDataSource))
            {
                errorMessage = "Partition does not use a legacy ProviderDataSource.";
                return null;
            }

            var tds = TypedDataSource.GetFromTabularDs(partition.DataSource as ProviderDataSource);
            var query = partition.Query;
            if (partition.CheckFlag(TE_ADDFALSECRITERIA) || partition.Table.CheckFlag(TE_ADDFALSECRITERIA) || 
                (partition.DataSource != null && partition.DataSource.CheckFlag(TE_ADDFALSECRITERIA)))
            {
                query = query + " WHERE 1 = 0";
            }
            var schemaTable = tds.GetSchemaTable(query, out errorMessage);
            if (schemaTable == null)
            {
                return null;
            }

            return BuildSchemaFromDataTable(schemaTable, partition, out _);
        }

        private static Dictionary<string, DataTypeMapping> GetSourceSchema(Partition partition)
        {
            return GetSourceSchema(partition, out _);
        }

        public static Dictionary<string, DataTypeMapping> GetSchemaFromSql(
            SqlConnectionSettings settings,
            string sql,
            out string errorMessage,
            out List<string> repeatedColumns,
            int commandTimeout = 30)
        {
            errorMessage = null;
            repeatedColumns = new List<string>();
            if (settings == null)
            {
                errorMessage = "SQL connection settings are missing.";
                return null;
            }
            if (string.IsNullOrWhiteSpace(sql))
            {
                errorMessage = "SQL query is empty.";
                return null;
            }

            try
            {
                using (var conn = new SqlConnection(settings.BuildConnectionString()))
                {
                    if (settings.AuthMode == SqlAuthMode.EntraIdInteractive && !string.IsNullOrWhiteSpace(settings.AccessToken))
                    {
                        conn.AccessToken = settings.AccessToken;
                    }
                    conn.Open();
                    using (var cmd = new SqlCommand(sql, conn))
                    {
                        if (commandTimeout > 0) cmd.CommandTimeout = commandTimeout;
                        using (var rdr = cmd.ExecuteReader(CommandBehavior.SchemaOnly))
                        {
                            var schemaTable = rdr.GetSchemaTable();
                            if (schemaTable == null)
                            {
                                errorMessage = "SQL Server returned no schema metadata for the query.";
                                return null;
                            }
                            return BuildSchemaFromDataTable(schemaTable, null, out repeatedColumns);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return null;
            }
        }

        private static Dictionary<string, DataTypeMapping> BuildSchemaFromDataTable(
            DataTable schemaTable,
            Partition partition,
            out List<string> repeatedColumns)
        {
            var ignoredColumns = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);
            var sourceSchema = new Dictionary<string, DataTypeMapping>(StringComparer.InvariantCultureIgnoreCase);
            foreach (DataRow row in schemaTable.Rows)
            {
                var colName = row["ColumnName"]?.ToString();
                if (string.IsNullOrEmpty(colName)) continue;

                var dataType =
                    schemaTable.Columns.Contains("DataTypeName") && row["DataTypeName"] != DBNull.Value
                        ? row["DataTypeName"].ToString()
                        : (row["DataType"] as Type)?.Name ?? "string";
                var mappedType = DataTypeMap(dataType);
                if (sourceSchema.ContainsKey(colName))
                {
                    ignoredColumns.Add(colName);
                }
                else
                {
                    sourceSchema.Add(colName, new DataTypeMapping(dataType, mappedType));
                }
            }

            repeatedColumns = ignoredColumns.ToList();
            if (ignoredColumns.Count > 0 && partition != null)
            {
                var plural = ignoredColumns.Count > 1 ? "s" : "";
                var columns = string.Join("", ignoredColumns.Select(c => "\r\n\t" + c).ToArray());
                var partitionInfo = partition.Table.Partitions.Count > 1 ? $", partition \"{partition.Name}\"" : "";
                MessageBox.Show($"The query on table '{partition.Table.Name}'{partitionInfo} specified the following column{plural} more than once:\r\n{columns}", "Repeated columns", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            return sourceSchema;
        }

        public const string TE_NOWARN = "TabularEditor_SchemaCheckNoWarnings";
        public const string TE_SKIPCHECK_TYPO = "TabularEditor_SkipSkemaCheck"; // For backwards compatibility because of a typo...
        public const string TE_SKIPCHECK = "TabularEditor_SkipSchemaCheck";
        public const string TE_IGNOREADDED = "TabularEditor_IgnoreSourceColumnAdded";
        public const string TE_IGNORETYPES = "TabularEditor_IgnoreDataTypeChange";
        public const string TE_IGNOREREMOVED = "TabularEditor_IgnoreMissingSourceColumn";
        public const string TE_ADDFALSECRITERIA = "TabularEditor_AddFalseWhereClause";

        public static List<MetadataChange> GetChanges(Partition partition)
        {
            var table = partition.Table;
            if (table.CheckFlag(TE_SKIPCHECK) || table.CheckFlag(TE_SKIPCHECK_TYPO)) return new List<MetadataChange>();

            var sourceSchema = GetSourceSchema(partition, out var errorMessage);
            if (sourceSchema == null)
            {
                return new List<MetadataChange>
                {
                    new MetadataChange
                    {
                        ModelTable = table,
                        Partition = partition,
                        ChangeType = MetadataChangeType.SourceQueryError,
                        SourceQuery = partition.Query,
                        ErrorMessage = errorMessage
                    }
                };
            }

            return CompareSchema(table, sourceSchema);
        }

        public static List<MetadataChange> CompareSchema(Table table, Dictionary<string, DataTypeMapping> sourceSchema)
        {
            var result = new List<MetadataChange>();
            if (table == null || sourceSchema == null) return result;
            if (table.CheckFlag(TE_SKIPCHECK) || table.CheckFlag(TE_SKIPCHECK_TYPO)) return result;

            var matchedColumns = new HashSet<Column>();
            foreach (var kvp in sourceSchema)
            {
                var colName = kvp.Key;
                var typeMapping = kvp.Value;

                var tCols = table.DataColumns.Where(col =>
                    !string.IsNullOrEmpty(col.SourceColumn) &&
                    (col.SourceColumn.EqualsI(colName) || col.SourceColumn.EqualsI("[" + colName + "]"))).ToList();

                if (tCols.Count == 0)
                {
                    if (!table.CheckFlag(TE_IGNOREADDED))
                        result.Add(new MetadataChange
                        {
                            ModelTable = table,
                            ChangeType = MetadataChangeType.SourceColumnAdded,
                            SourceColumn = colName,
                            SourceType = typeMapping.MappedType,
                            SourceProviderType = typeMapping.ProviderType
                        });
                }

                foreach (var tCol in tCols)
                {
                    matchedColumns.Add(tCol);
                    if (!table.CheckFlag(TE_IGNORETYPES) &&
                        tCol.DataType != typeMapping.MappedType &&
                        !tCol.CheckFlag(TE_IGNORETYPES))
                    {
                        result.Add(new MetadataChange
                        {
                            ModelTable = table,
                            ChangeType = MetadataChangeType.DataTypeChange,
                            ModelColumn = tCol,
                            SourceColumn = colName,
                            SourceType = typeMapping.MappedType,
                            SourceProviderType = typeMapping.ProviderType
                        });
                    }
                }
            }

            if (!table.CheckFlag(TE_IGNOREREMOVED))
            {
                foreach (var col in table.DataColumns.Where(c => !matchedColumns.Contains(c)))
                {
                    if (!col.CheckFlag(TE_IGNOREREMOVED))
                        result.Add(new MetadataChange
                        {
                            ModelTable = table,
                            ChangeType = MetadataChangeType.SourceColumnNotFound,
                            ModelColumn = col
                        });
                }
            }

            return result;
        }

        public static List<MetadataChange> GetChanges(Table table)
        {
            var changes = GetChanges(table.Partitions[0]);

            if (changes.Count == 0 && table.Partitions.Count > 1)
                changes.AddRange(CheckPartitionsIdentical(table));

            return changes;
        }

        public static List<MetadataChange> GetChanges(ProviderDataSource dataSource)
        {
            var result = new List<MetadataChange>();
            var tds = TypedDataSource.GetFromTabularDs(dataSource);
            foreach (var table in dataSource.Model.Tables.Where(t => t.Partitions[0].DataSource == dataSource))
            {
                result.AddRange(GetChanges(table));
            }

            return result;
        }

        public static DataType DataTypeMap(string dataTypeName)
        {
            DataType result;
            var srcType = dataTypeName.ToLower();
            switch (srcType)
            {
                case "binary.type":
                case "binary":
                case "varbinary":
                case "variant":
                case "sqlvariant":
                    result = DataType.Binary; break;

                case "any.type":
                case "any":
                case "text.type":
                case "text":
                case "string":
                case "char":
                case "nchar":
                case "varchar":
                case "nvarchar":
                case "uniqueidentifier":
                case "xml":
                    result = DataType.String; break;

                case "number.type":
                case "double.type":
                case "single.type":
                case "percentage.type":
                case "duration.type":
                case "number":
                case "real":
                case "float":
                case "single":
                case "double":
                    result = DataType.Double; break;

                case "currency.type":
                case "decimal.type":
                case "currency":
                case "decimal":
                case "numeric":
                case "money":
                case "smallmoney":
                    result = DataType.Decimal; break;

                case "int64.type":
                case "int32.type":
                case "int16.type":
                case "byte.type":
                case "int":
                case "integer":
                case "whole":
                case "byte":
                case "bigint":
                case "smallint":
                case "tinyint":
                case "int64":
                case "int32":
                case "int16":
                case "long":
                    result = DataType.Int64; break;

                case "datetimezone.type":
                case "datetimezone":
                case "datetime.type":
                case "date.type":
                case "time.type":
                case "datetime":
                case "datetime2":
                case "datetimeoffset":
                case "smalldatetime":
                case "date":
                case "time":
                    result = DataType.DateTime; break;

                case "logical.type":
                case "logical":
                case "boolean":
                case "bool":
                case "bit":
                    result = DataType.Boolean; break;

                default:
                    if (srcType.Contains("int"))
                        result = DataType.Int64;
                    else if (srcType.Contains("date"))
                        result = DataType.DateTime;
                    else
                        result = DataType.String;
                    break;
            }
            return result;
        }
    }
}
