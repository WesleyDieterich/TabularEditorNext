using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using TabularEditor.TOMWrapper;
using TabularEditor.UI;
using TabularEditor.UI.Dialogs;

namespace TabularEditor.UIServices
{
    public static class TableSchemaUpdater
    {
        public static bool CanUpdateTableSchema(Table table)
        {
            if (table == null) return false;
            if (table is CalculatedTable || table is CalculationGroupTable) return false;
            if (table.Partitions.Count == 0) return false;
            return CanUpdatePartitionSchema(table.Partitions[0]);
        }

        public static bool CanUpdatePartitionSchema(Partition partition)
        {
            if (partition == null) return false;
            if (partition.DataSource is ProviderDataSource) return true;
            if (partition is MPartition || partition is PolicyRangePartition) return true;
            if (partition is EntityPartition ep && (ep.ExpressionSource != null || (ep.Table != null && ep.Table.IsDirectLakeTable())))
                return true;
            return false;
        }

        public static async void UpdateTables(IEnumerable<Table> tables)
        {
            var targetTables = (tables ?? Enumerable.Empty<Table>())
                .Where(CanUpdateTableSchema)
                .Distinct()
                .ToList();

            if (targetTables.Count == 0) return;

            await ExecuteUpdateAsync(targetTables.Select(t => t.Partitions[0]).ToList(), checkMultiPartitionConsistency: true);
        }

        public static async void UpdatePartition(Partition partition)
        {
            if (!CanUpdatePartitionSchema(partition)) return;
            await ExecuteUpdateAsync(new List<Partition> { partition }, checkMultiPartitionConsistency: false);
        }

        private static async Task ExecuteUpdateAsync(List<Partition> partitions, bool checkMultiPartitionConsistency)
        {
            var owner = FormMain.Singleton;
            var allChanges = new List<MetadataChange>();
            var warnings = new List<string>();
            bool userCancelled = false;

            try
            {
                if (owner != null) owner.Cursor = Cursors.WaitCursor;

                foreach (var partition in partitions)
                {
                    var table = partition.Table;
                    if (table == null) continue;

                    if (partition.DataSource is ProviderDataSource pds)
                    {
                        var tds = TypedDataSource.GetFromTabularDs(pds);
                        if (tds.NeedsPassword)
                        {
                            if (owner != null) owner.Cursor = Cursors.Default;
                            var pwdRes = PasswordPromptForm.Show(pds.Name, tds.Username, out var pwd);
                            if (pwdRes != DialogResult.OK)
                            {
                                userCancelled = true;
                                break;
                            }
                            tds.SetPassword(pwd);
                            if (owner != null) owner.Cursor = Cursors.WaitCursor;
                        }

                        var changes = await Task.Run(() =>
                            checkMultiPartitionConsistency
                                ? TableMetadata.GetChanges(table)
                                : TableMetadata.GetChanges(partition));

                        allChanges.AddRange(changes);
                    }
                    else if (partition is MPartition || partition is PolicyRangePartition)
                    {
                        var parsed = MQuerySchemaParser.Parse(partition.Expression, table.Model);
                        if (parsed.Warnings.Count > 0)
                        {
                            foreach (var w in parsed.Warnings)
                                warnings.Add($"[{table.Name}] {w}");
                        }

                        var cancelled = await ProcessSqlParsedPartitionAsync(owner, table, partition, parsed, allChanges);
                        if (cancelled)
                        {
                            userCancelled = true;
                            break;
                        }
                    }
                    else if (partition is EntityPartition entityPartition)
                    {
                        var parsed = MQuerySchemaParser.ParseEntityPartition(entityPartition);
                        if (parsed.IsOneLake)
                        {
                            var oneLakeResult = await OneLakeDeltaSchemaReader.GetSchemaAsync(
                                parsed.OneLakeBaseUrl,
                                parsed.SchemaName,
                                parsed.ObjectName);

                            if (!oneLakeResult.Succeeded)
                            {
                                allChanges.Add(new MetadataChange
                                {
                                    ModelTable = table,
                                    Partition = partition,
                                    ChangeType = MetadataChangeType.SourceQueryError,
                                    SourceQuery = parsed.OneLakeBaseUrl,
                                    ErrorMessage = oneLakeResult.ErrorMessage
                                });
                            }
                            else
                            {
                                allChanges.AddRange(TableMetadata.CompareSchema(table, oneLakeResult.Schema));
                            }
                        }
                        else
                        {
                            var cancelled = await ProcessSqlParsedPartitionAsync(owner, table, partition, parsed, allChanges);
                            if (cancelled)
                            {
                                userCancelled = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (owner != null) owner.Cursor = Cursors.Default;
                AppMessageBox.Show(
                    "An error occurred while checking table schema:\r\n\r\n" + ex.Message,
                    "Update Table Schema",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }
            finally
            {
                if (owner != null) owner.Cursor = Cursors.Default;
            }

            if (userCancelled) return;

            if (allChanges.Count == 0)
            {
                var msg = "No schema changes detected.";
                if (warnings.Count > 0)
                {
                    msg += "\r\n\r\nNote:\r\n" + string.Join("\r\n", warnings);
                }
                AppMessageBox.Show(msg, "Update Table Schema", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                SchemaDiffDialog.Show(allChanges);
            }
        }

        private static async Task<bool> ProcessSqlParsedPartitionAsync(
            Form owner,
            Table table,
            Partition partition,
            MQueryParseResult parsed,
            List<MetadataChange> allChanges)
        {
            Dictionary<string, TableMetadata.DataTypeMapping> rawSchema = null;
            string errorMessage = null;
            string sqlUsed = parsed.SqlQuery;
            SqlConnectionSettings settings = null;

            if (parsed.CanAutoQuery && SqlSchemaSessionCache.TryGet(parsed.Server, parsed.Database, out settings))
            {
                rawSchema = await Task.Run(() =>
                {
                    var s = TableMetadata.GetSchemaFromSql(settings, sqlUsed, out var err, out _);
                    errorMessage = err;
                    return s;
                });
            }

            if (rawSchema == null)
            {
                if (owner != null) owner.Cursor = Cursors.Default;

                string hint = null;
                if (!string.IsNullOrWhiteSpace(errorMessage))
                {
                    hint = $"Could not retrieve schema for '{table.Name}': {errorMessage}";
                }
                else if (!parsed.CanAutoQuery)
                {
                    hint = $"Could not automatically extract a SQL Server query from '{table.Name}'. Enter the SQL Server connection and query below.";
                }

                using (var dlg = new UpdateTableSchemaConnectionDialog(
                    table.Name,
                    parsed.Server,
                    parsed.Database,
                    sqlUsed,
                    settings,
                    hint))
                {
                    if (dlg.ShowDialog(owner) != DialogResult.OK)
                    {
                        return true;
                    }

                    settings = dlg.ConnectionSettings;
                    sqlUsed = dlg.SqlQuery;
                    if (dlg.RememberForSession)
                    {
                        SqlSchemaSessionCache.Set(settings);
                    }
                }

                if (owner != null) owner.Cursor = Cursors.WaitCursor;

                rawSchema = await Task.Run(() =>
                {
                    var s = TableMetadata.GetSchemaFromSql(settings, sqlUsed, out var err, out _);
                    errorMessage = err;
                    return s;
                });
            }

            if (rawSchema == null)
            {
                allChanges.Add(new MetadataChange
                {
                    ModelTable = table,
                    Partition = partition,
                    ChangeType = MetadataChangeType.SourceQueryError,
                    SourceQuery = sqlUsed,
                    ErrorMessage = errorMessage
                });
            }
            else
            {
                var effectiveSchema = MQuerySchemaParser.ApplyTransforms(rawSchema, parsed.Transforms);
                allChanges.AddRange(TableMetadata.CompareSchema(table, effectiveSchema));
            }

            return false;
        }
    }
}
