using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Transactions;

namespace Seamless.Database.Gateway.Tests;

public sealed partial class GatewayVersionedTransactions{
    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompositeIndexesPreserveOrderAndShareStorage(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var path=Path.Combine(data,"composite-index-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=Options() with{ManagedMemoryLimitBytes=64<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var text=new DatabaseType(DatabaseTypeKind.String,false,MaximumLength:20,SqlTypeName:"nvarchar");
        var table=new TableCatalog("Orders",[new(0,"Id",integer,false),new(1,"Warehouse",integer,false),
            new(2,"District",integer,false),new(3,"Code",text,false)],new("PK_Orders",[new("Id",false)])){
            AdditionalIndexes=[Index("IX_Location",false,[new("District",true),new("Warehouse",false)]),
                Index("UX_Code",true,[new("Warehouse",false),new("Code",false)])]
        };
        var catalog=new DatabaseCatalog("a",[new SchemaCatalog("dbo",[table])],"SQL_Latin1_General_CP1_CI_AS");
        var source=CSharpDatabaseGenerator.Generate(catalog).Files.Single(file=>file.RelativePath=="Tables/dbo/Orders.cs").Content;
        Assert.Contains("Index(0,Name=\"IX_Location\",IsDescending=true)",source,StringComparison.Ordinal);
        Assert.Contains("Index(1,Name=\"UX_Code\",UseColumnCollation=true,IsUnique=true)",source,StringComparison.Ordinal);
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options,[catalog])){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(63,"a");
            Execute(engine,session,"INSERT dbo.Orders VALUES (1,3,5,N'AB'),(2,3,5,N'CD'),(3,8,5,N'AB')");
            var adapter=Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve("a").Adapter);
            var output=SqlServerSchemaScript.Create(SeamlessCatalogReader.Read(adapter.Database.GetType()).Catalog);
            Assert.Single(output.Constraints,statement=>statement.StartsWith(
                "CREATE NONCLUSTERED INDEX [IX_Location] ON [dbo].[Orders] ([District] DESC,[Warehouse] ASC)",StringComparison.Ordinal));
            Assert.Single(output.Constraints,statement=>statement.StartsWith(
                "CREATE UNIQUE NONCLUSTERED INDEX [UX_Code] ON [dbo].[Orders] ([Warehouse] ASC,[Code] ASC)",StringComparison.Ordinal));
            var indexes=adapter.FindCompositeEqualityIndexes("[dbo].[Orders]");
            Assert.Equal(2,indexes.Count);
            Assert.Equal("$eq-v1",adapter.EqualityIndexStoreName);
            Assert.Equal([2,1],indexes[0].Ordinals);
            Assert.Equal(new object?[]{1,2},Find(engine,session));
            var duplicate=Assert.Throws<SqlQueryException>(()=>Execute(engine,session,"INSERT dbo.Orders VALUES (4,3,6,N'ab')"));
            Assert.Equal(2601,duplicate.Number);
            Execute(engine,session,"BEGIN TRANSACTION; UPDATE dbo.Orders SET District=9 WHERE Id=1; DELETE dbo.Orders WHERE Id=2");
            Assert.Empty(Find(engine,session));
            Execute(engine,session,"ROLLBACK TRANSACTION");
            Assert.Equal(new object?[]{1,2},Find(engine,session));
            host.Transactions.Checkpoint();
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options)){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(64,"a");
            Assert.Equal(new object?[]{1,2},Find(engine,session));
        }

        static SqlAdditionalIndex Index(string name,bool unique,KeyColumnCatalog[] keys)=>
            new(name,null,new(SqlAdditionalIndexKind.Nonclustered,unique,keys,[],new(0,false,false,true,true)));
        static object?[] Find(SqlExecutionEngine engine,SessionContext session)=>engine.Execute(
            "SELECT Id FROM dbo.Orders WHERE Warehouse=3 AND District=5 ORDER BY Id",session).Rows.Select(static row=>row[0]).ToArray();
    }

    /// <summary>SQL Server に無い照合順序の一意索引は、後ろの空白だけが違う値を、別の値として扱う。Ordinal は大文字と小文字も区別する。</summary>
    [Theory,Trait("Category","Integration")]
    [InlineData("Ordinal","A")]
    [InlineData("Latin1_General_100_CI_AI_NOPAD","b")]
    public async Task UniqueIndexKeepsTrailingSpaces(string collation,string third){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var path=Path.Combine(data,"ordinal-index-"+Guid.NewGuid().ToString("N"));
        var options=Options() with{ManagedMemoryLimitBytes=64<<20};
        var table=new TableCatalog("Items",[new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new(1,"Code",new(DatabaseTypeKind.String,false,MaximumLength:20,SqlTypeName:"nvarchar",Collation:collation),false)],new("PK_Items",[new("Id",false)])){
            AdditionalIndexes=[new("UX_Items",null,new(SqlAdditionalIndexKind.Nonclustered,true,[new("Code",false)],[],new(0,false,false,true,true)))]
        };
        using var host=await GatewayDatabaseHost.OpenAsync(path,GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[new("a",[new SchemaCatalog("dbo",[table])],collation)]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(63,"a");
        Execute(engine,session,$"INSERT dbo.Items VALUES (1,N'a'),(2,N'a '),(3,N'{third}'),(4,N'')");
        Assert.Single(Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve("a").Adapter).FindCompositeEqualityIndexes("[dbo].[Items]"));
        foreach(var (code,id) in new[]{("a",1),("a ",2),(third,3),("",4)}){
            Assert.Equal(id,Assert.Single(engine.Execute($"SELECT Id FROM dbo.Items WHERE Code=N'{code}'",session).Rows)[0]);
            Assert.Equal(2601,Assert.Throws<SqlQueryException>(()=>Execute(engine,session,$"INSERT dbo.Items VALUES ({id+10},N'{code}')")).Number);
        }
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StringEqualityIndexBuildsFromExistingRowsAndSurvivesRollbackAndRestart(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var path=Path.Combine(data,"equality-index-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=Options() with{ManagedMemoryLimitBytes=64<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
        var catalog=new DatabaseCatalog("a",[new SchemaCatalog("dbo",[])],"SQL_Latin1_General_CP1_CI_AS");
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options,[catalog])){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(63,"a");
            Execute(engine,session,"CREATE TABLE dbo.Orders (OrderID int NOT NULL PRIMARY KEY, CustomerID nvarchar(10) NULL)");
            Execute(engine,session,"INSERT dbo.Orders VALUES (1,N'alfki'),(2,N'ALFKI '),(3,NULL),(4,N'ANATR')");
            Execute(engine,session,"CREATE INDEX IX_Customer ON dbo.Orders(CustomerID)");
            var adapter=Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve("a").Adapter);
            Assert.NotNull(adapter.FindEqualityIndex("[dbo].[Orders]",1));
            Assert.Equal(new object?[]{1,2},Find(engine,session,"ALFKI"));
            Assert.Equal(Find(engine,session,"ALFKI"),engine.Execute("SELECT OrderID FROM dbo.Orders WHERE CustomerID=N'ALFKI' OR CustomerID IS NULL AND CustomerID IS NOT NULL ORDER BY OrderID",session).Rows.Select(static row=>row[0]).ToArray());
            Assert.Equal("alfki",Assert.Single(engine.Execute("SELECT CustomerID FROM dbo.Orders WHERE OrderID=1",session).Rows)[0]);
            Assert.Empty(Find(engine,session,null));
            Execute(engine,session,"BEGIN TRANSACTION; UPDATE dbo.Orders SET CustomerID=N'ANATR' WHERE OrderID=1; DELETE dbo.Orders WHERE OrderID=2");
            Assert.Empty(Find(engine,session,"ALFKI"));
            Assert.Equal(new object?[]{1,4},Find(engine,session,"anatr "));
            Execute(engine,session,"ROLLBACK TRANSACTION");
            Assert.Equal(new object?[]{1,2},Find(engine,session,"alfki"));
            Execute(engine,session,"BEGIN TRANSACTION; TRUNCATE TABLE dbo.Orders");
            Assert.Empty(Find(engine,session,"alfki"));
            Assert.Empty(Find(engine,session,"ANATR"));
            Execute(engine,session,"ROLLBACK TRANSACTION");
            Assert.Equal(new object?[]{1,2},Find(engine,session,"alfki"));
            Assert.Equal(new object?[]{4},Find(engine,session,"ANATR"));
            Execute(engine,session,"DELETE dbo.Orders WHERE OrderID=1; UPDATE dbo.Orders SET OrderID=7 WHERE OrderID=2; UPDATE dbo.Orders SET CustomerID=N'alfki' WHERE OrderID=3");
            Assert.Equal(new object?[]{3,7},Find(engine,session,"ALFKI"));
            host.Transactions.Checkpoint();
            Execute(engine,session,"INSERT dbo.Orders VALUES (8,N'ALFKI'); UPDATE dbo.Orders SET CustomerID=NULL WHERE OrderID=7");
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options)){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(64,"a");
            var adapter=Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve("a").Adapter);
            Assert.NotNull(adapter.FindEqualityIndex("[dbo].[Orders]",1));
            Assert.Equal(new object?[]{3,8},Find(engine,session,"alfki"));
            Assert.Equal(new object?[]{4},Find(engine,session,"ANATR"));
            Assert.Empty(Find(engine,session,"MISSING"));
        }

        static object?[] Find(SqlExecutionEngine engine,SessionContext session,string? value)=>engine.Execute(
            "SELECT OrderID FROM dbo.Orders WHERE CustomerID=@id ORDER BY OrderID",session,
            [new SqlParameter("@id",new SqlType("nvarchar",typeof(string),10))],
            new Dictionary<string,object?>{{"@id",value}}).Rows.Select(static row=>row[0]).ToArray();
    }
}
