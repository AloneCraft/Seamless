using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Transactions;

namespace Seamless.Database.Gateway.Tests;

public sealed partial class GatewayVersionedTransactions{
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
