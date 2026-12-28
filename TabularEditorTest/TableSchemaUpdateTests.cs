using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TabularEditor.TOMWrapper;
using TabularEditor.UIServices;

namespace TabularEditorTest
{
    [TestClass]
    public class TableSchemaUpdateTests
    {
        [TestMethod]
        public void ParseM_SqlDatabaseWithSchemaAndItemNavigation()
        {
            var m = @"
let
    Source = Sql.Database(""sql-prod.contoso.com"", ""SalesDW""),
    dbo_FactSales = Source{[Schema=""dbo"",Item=""FactSales""]}[Data]
in
    dbo_FactSales";

            var result = MQuerySchemaParser.Parse(m);

            Assert.IsTrue(result.CanAutoQuery);
            Assert.AreEqual("sql-prod.contoso.com", result.Server);
            Assert.AreEqual("SalesDW", result.Database);
            Assert.AreEqual("dbo", result.SchemaName);
            Assert.AreEqual("FactSales", result.ObjectName);
            Assert.AreEqual("SELECT * FROM [dbo].[FactSales]", result.SqlQuery);
            Assert.IsFalse(result.IsNativeQuery);
        }

        [TestMethod]
        public void ParseM_SqlDatabaseWithInlineQueryAndEscapes()
        {
            var m = @"
let
    Source = Sql.Database(""localhost,1433"", ""Analytics"", [Query=""SELECT Id, "" & ""Name#(lf)FROM dbo.Customers WHERE Status = """"Active""""""])
in
    Source";

            var result = MQuerySchemaParser.Parse(m);

            Assert.IsTrue(result.CanAutoQuery);
            Assert.AreEqual("localhost,1433", result.Server);
            Assert.AreEqual("Analytics", result.Database);
            Assert.IsTrue(result.IsNativeQuery);
            Assert.AreEqual("SELECT Id, Name\nFROM dbo.Customers WHERE Status = \"Active\"", result.SqlQuery);
        }

        [TestMethod]
        public void ParseM_ValueNativeQuery()
        {
            var m = @"
let
    Source = Sql.Database(""srv01"", ""ERP""),
    Query = Value.NativeQuery(Source, ""SELECT OrderID, Amount FROM sales.Orders"", null, [EnableFolding=true])
in
    Query";

            var result = MQuerySchemaParser.Parse(m);

            Assert.IsTrue(result.CanAutoQuery);
            Assert.AreEqual("srv01", result.Server);
            Assert.AreEqual("ERP", result.Database);
            Assert.IsTrue(result.IsNativeQuery);
            Assert.AreEqual("SELECT OrderID, Amount FROM sales.Orders", result.SqlQuery);
        }

        [TestMethod]
        public void ParseM_SqlDatabasesWithDatabaseAndTableNavigation()
        {
            var m = @"
let
    Source = Sql.Databases(""sql-01""),
    SalesDb = Source{[Name=""SalesDB""]}[Data],
    Orders = SalesDb{[Schema=""sales"", Item=""Orders""]}[Data]
in
    Orders";

            var result = MQuerySchemaParser.Parse(m);

            Assert.IsTrue(result.CanAutoQuery);
            Assert.AreEqual("sql-01", result.Server);
            Assert.AreEqual("SalesDB", result.Database);
            Assert.AreEqual("SELECT * FROM [sales].[Orders]", result.SqlQuery);
        }

        [TestMethod]
        public void ParseM_ResolvesModelParametersAndStructuredDataSource()
        {
            var mWithParams = @"
let
    Source = Sql.Database(ServerParam, DbParam),
    Nav = Source{[Schema=""dbo"", Item=""Products""]}[Data]
in
    Nav";

            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ServerParam"] = "az-sql.database.windows.net",
                ["DbParam"] = "RetailDB"
            };

            var res1 = MQuerySchemaParser.Parse(mWithParams, parameters, null);
            Assert.IsTrue(res1.CanAutoQuery);
            Assert.AreEqual("az-sql.database.windows.net", res1.Server);
            Assert.AreEqual("RetailDB", res1.Database);
            Assert.AreEqual("SELECT * FROM [dbo].[Products]", res1.SqlQuery);

            var mWithStructured = @"
let
    Source = #""SQL/myserver;mydb"",
    Nav = Source{[Schema=""dbo"", Item=""DimDate""]}[Data]
in
    Nav";

            var structured = new Dictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["SQL/myserver;mydb"] = Tuple.Create("myserver", "mydb")
            };

            var res2 = MQuerySchemaParser.Parse(mWithStructured, null, structured);
            Assert.IsTrue(res2.CanAutoQuery);
            Assert.AreEqual("myserver", res2.Server);
            Assert.AreEqual("mydb", res2.Database);
            Assert.AreEqual("SELECT * FROM [dbo].[DimDate]", res2.SqlQuery);
        }

        [TestMethod]
        public void ParseM_AppliesPostQueryColumnTransformsInOrder()
        {
            var m = @"
let
    Source = Sql.Database(""srv"", ""db""),
    Nav = Source{[Schema=""dbo"", Item=""Sales""]}[Data],
    #""Removed Columns"" = Table.RemoveColumns(Nav, {""TempCol""}),
    #""Renamed Columns"" = Table.RenameColumns(#""Removed Columns"", {{""CustId"", ""CustomerId""}}),
    #""Changed Type"" = Table.TransformColumnTypes(#""Renamed Columns"", {{""Amount"", Currency.Type}}),
    #""Added Custom"" = Table.AddColumn(#""Changed Type"", ""YearMonth"", each 202601, Int64.Type)
in
    #""Added Custom""";

            var parsed = MQuerySchemaParser.Parse(m);
            Assert.AreEqual(4, parsed.Transforms.Count);

            var rawSqlSchema = new Dictionary<string, TableMetadata.DataTypeMapping>(StringComparer.InvariantCultureIgnoreCase)
            {
                ["CustId"] = new TableMetadata.DataTypeMapping("int", DataType.Int64),
                ["Amount"] = new TableMetadata.DataTypeMapping("float", DataType.Double),
                ["TempCol"] = new TableMetadata.DataTypeMapping("nvarchar", DataType.String),
                ["OrderDate"] = new TableMetadata.DataTypeMapping("datetime2", DataType.DateTime)
            };

            var effective = MQuerySchemaParser.ApplyTransforms(rawSqlSchema, parsed.Transforms);

            Assert.IsFalse(effective.ContainsKey("TempCol"));
            Assert.IsFalse(effective.ContainsKey("CustId"));
            Assert.IsTrue(effective.ContainsKey("CustomerId"));
            Assert.AreEqual(DataType.Int64, effective["CustomerId"].MappedType);
            Assert.AreEqual(DataType.Decimal, effective["Amount"].MappedType);
            Assert.IsTrue(effective.ContainsKey("YearMonth"));
            Assert.AreEqual(DataType.Int64, effective["YearMonth"].MappedType);
            Assert.IsTrue(effective.ContainsKey("OrderDate"));
        }

        [TestMethod]
        public void ParseM_SqlTableValuedFunctionInvocation()
        {
            var m = @"
let
    Source = Sql.Database(""srv.datawarehouse.fabric.microsoft.com"", ""SC_WareHouse_Gold""),
    dimensoes_fn_Clientes = Source{[Schema=""dimensoes"",Item=""fn_Clientes""]}[Data],
    #""Invoked Function"" = dimensoes_fn_Clientes(1, ""Ativo"", #date(2026, 1, 1), null)
in
    #""Invoked Function""";

            var result = MQuerySchemaParser.Parse(m);

            Assert.IsTrue(result.CanAutoQuery);
            Assert.AreEqual("srv.datawarehouse.fabric.microsoft.com", result.Server);
            Assert.AreEqual("SC_WareHouse_Gold", result.Database);
            Assert.AreEqual("SELECT * FROM [dimensoes].[fn_Clientes](1, 'Ativo', '2026-01-01', NULL)", result.SqlQuery);
        }

        [TestMethod]
        public void ParseM_UnsupportedSourceReturnsCanAutoQueryFalse()
        {
            var m = @"
let
    Source = Csv.Document(File.Contents(""C:\data\sales.csv""))
in
    Source";

            var result = MQuerySchemaParser.Parse(m);
            Assert.IsFalse(result.CanAutoQuery);
            Assert.IsFalse(result.HasConnectionInfo);
        }

        [TestMethod]
        public void CompareSchema_DetectsAddRemoveTypeChangeAndPreservesRenamesAndCalcColumns()
        {
            var handler = new TabularModelHandler(1500);
            var table = handler.Model.AddTable("Sales");
            table.AddDataColumn("Customer ID", "CustId", null, DataType.Int64); // Renamed in model
            table.AddDataColumn("Amount", "Amount", null, DataType.Double);     // Type changed in source
            table.AddDataColumn("LegacyCol", "LegacyCol", null, DataType.String); // Removed in source
            table.AddCalculatedColumn("Total With Tax", "[Amount] * 1.1");      // Calculated column must be ignored

            var sourceSchema = new Dictionary<string, TableMetadata.DataTypeMapping>(StringComparer.InvariantCultureIgnoreCase)
            {
                ["CustId"] = new TableMetadata.DataTypeMapping("int", DataType.Int64),
                ["Amount"] = new TableMetadata.DataTypeMapping("decimal", DataType.Decimal),
                ["NewRegion"] = new TableMetadata.DataTypeMapping("nvarchar", DataType.String)
            };

            var changes = TableMetadata.CompareSchema(table, sourceSchema);

            Assert.AreEqual(3, changes.Count);

            var added = changes.Single(c => c.ChangeType == MetadataChangeType.SourceColumnAdded);
            Assert.AreEqual("NewRegion", added.SourceColumn);
            Assert.AreEqual(DataType.String, added.SourceType);
            Assert.AreEqual("nvarchar", added.SourceProviderType);

            var removed = changes.Single(c => c.ChangeType == MetadataChangeType.SourceColumnNotFound);
            Assert.AreEqual("LegacyCol", removed.ModelColumn.Name);

            var typeChanged = changes.Single(c => c.ChangeType == MetadataChangeType.DataTypeChange);
            Assert.AreEqual("Amount", typeChanged.ModelColumn.Name);
            Assert.AreEqual(DataType.Decimal, typeChanged.SourceType);
        }

        [TestMethod]
        public void CompareSchema_IgnoreTypesFlagDoesNotFlagExistingColumnsAsRemoved()
        {
            var handler = new TabularModelHandler(1500);
            var table = handler.Model.AddTable("Products");
            table.SetAnnotation(TableMetadata.TE_IGNORETYPES, "true");
            table.AddDataColumn("ProductId", "ProductId", null, DataType.String);

            var sourceSchema = new Dictionary<string, TableMetadata.DataTypeMapping>(StringComparer.InvariantCultureIgnoreCase)
            {
                ["ProductId"] = new TableMetadata.DataTypeMapping("int", DataType.Int64)
            };

            var changes = TableMetadata.CompareSchema(table, sourceSchema);

            Assert.AreEqual(0, changes.Count, "When TE_IGNORETYPES is set, matched columns must not be flagged as removed.");
        }

        [TestMethod]
        public void ParseEntityPartition_DirectLakeOnSql()
        {
            var databaseQueryM = @"
let
    database = Sql.Database(""abc123.datawarehouse.fabric.microsoft.com"", ""SC_WareHouse_Gold"")
in
    database";

            var result = MQuerySchemaParser.ParseEntityPartition(databaseQueryM, "dimensoes", "DimCliente");

            Assert.IsFalse(result.IsOneLake);
            Assert.IsTrue(result.CanAutoQuery);
            Assert.AreEqual("abc123.datawarehouse.fabric.microsoft.com", result.Server);
            Assert.AreEqual("SC_WareHouse_Gold", result.Database);
            Assert.AreEqual("SELECT * FROM [dimensoes].[DimCliente]", result.SqlQuery);

            var noSchema = MQuerySchemaParser.ParseEntityPartition(databaseQueryM, null, "FactVendas");
            Assert.AreEqual("SELECT * FROM [FactVendas]", noSchema.SqlQuery);
        }

        [TestMethod]
        public void ParseEntityPartition_DirectLakeOnOneLake()
        {
            var oneLakeM = @"
let
    Source = AzureStorage.DataLake(""https://onelake.dfs.fabric.microsoft.com/11111111-2222-3333-4444-555555555555/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"", [HierarchicalNavigation=true])
in
    Source";

            var result = MQuerySchemaParser.ParseEntityPartition(oneLakeM, "dbo", "FactSales");

            Assert.IsTrue(result.IsOneLake);
            Assert.AreEqual("https://onelake.dfs.fabric.microsoft.com/11111111-2222-3333-4444-555555555555/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", result.OneLakeBaseUrl);
            Assert.AreEqual("dbo", result.SchemaName);
            Assert.AreEqual("FactSales", result.ObjectName);

            Assert.IsTrue(OneLakeDeltaSchemaReader.TryParseOneLakeUrl(result.OneLakeBaseUrl, out var host, out var ws, out var item, out var err), err);
            Assert.AreEqual("https://onelake.dfs.fabric.microsoft.com", host);
            Assert.AreEqual("11111111-2222-3333-4444-555555555555", ws);
            Assert.AreEqual("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", item);

            var candidates = OneLakeDeltaSchemaReader.BuildCandidateDeltaLogDirectories(item, "dbo", "FactSales");
            Assert.AreEqual(2, candidates.Count);
            Assert.AreEqual("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/Tables/dbo/FactSales/_delta_log", candidates[0]);
            Assert.AreEqual("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/Tables/FactSales/_delta_log", candidates[1]);
        }

        [TestMethod]
        public void OneLakeDeltaSchemaReader_ExtractsLatestSchemaFromNdJson()
        {
            var ndjson =
                "{\"commitInfo\":{\"timestamp\":1700000000000,\"operation\":\"WRITE\"}}\n" +
                "{\"metaData\":{\"id\":\"t1\",\"schemaString\":\"{\\\"type\\\":\\\"struct\\\",\\\"fields\\\":[{\\\"name\\\":\\\"CustomerId\\\",\\\"type\\\":\\\"long\\\",\\\"nullable\\\":true,\\\"metadata\\\":{}},{\\\"name\\\":\\\"Name\\\",\\\"type\\\":\\\"string\\\",\\\"nullable\\\":true,\\\"metadata\\\":{}},{\\\"name\\\":\\\"Amount\\\",\\\"type\\\":\\\"decimal(18,2)\\\",\\\"nullable\\\":true,\\\"metadata\\\":{}},{\\\"name\\\":\\\"Rate\\\",\\\"type\\\":\\\"double\\\",\\\"nullable\\\":true,\\\"metadata\\\":{}},{\\\"name\\\":\\\"IsActive\\\",\\\"type\\\":\\\"boolean\\\",\\\"nullable\\\":true,\\\"metadata\\\":{}},{\\\"name\\\":\\\"CreatedAt\\\",\\\"type\\\":\\\"timestamp\\\",\\\"nullable\\\":true,\\\"metadata\\\":{}},{\\\"name\\\":\\\"Payload\\\",\\\"type\\\":\\\"binary\\\",\\\"nullable\\\":true,\\\"metadata\\\":{}}]}\"}}\n";

            Assert.IsTrue(OneLakeDeltaSchemaReader.TryExtractLatestSchemaFromDeltaLogNdJson(ndjson, out var schema));
            Assert.AreEqual(7, schema.Count);
            Assert.AreEqual(DataType.Int64, schema["CustomerId"].MappedType);
            Assert.AreEqual(DataType.String, schema["Name"].MappedType);
            Assert.AreEqual(DataType.Decimal, schema["Amount"].MappedType);
            Assert.AreEqual(DataType.Double, schema["Rate"].MappedType);
            Assert.AreEqual(DataType.Boolean, schema["IsActive"].MappedType);
            Assert.AreEqual(DataType.DateTime, schema["CreatedAt"].MappedType);
            Assert.AreEqual(DataType.Binary, schema["Payload"].MappedType);
        }

        [TestMethod]
        public void SqlSessionCache_StoresAndRetrievesCaseInsensitively()
        {
            SqlSchemaSessionCache.Clear();
            var settings = new SqlConnectionSettings
            {
                Server = "SQL-PROD",
                Database = "SalesDW",
                AuthMode = SqlAuthMode.WindowsIntegrated
            };

            SqlSchemaSessionCache.Set(settings);
            Assert.IsTrue(SqlSchemaSessionCache.TryGet("sql-prod", "salesdw", out var cached));
            Assert.AreEqual("SQL-PROD", cached.Server);

            SqlSchemaSessionCache.Remove("SQL-PROD", "SalesDW");
            Assert.IsFalse(SqlSchemaSessionCache.TryGet("SQL-PROD", "SalesDW", out _));
        }
    }
}
