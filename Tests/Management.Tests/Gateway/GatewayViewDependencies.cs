using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Tests;

public sealed class GatewayViewDependencies{
    [Fact]
    public void DropChecksUnboundViewChainsBeforeChangingTheCatalog(){
        var integer=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var table=new TableCatalog("T",[integer],new("PK_T",[new("Id",false)]));
        var inner=new ViewCatalog("InnerView",[integer],null,"CREATE VIEW dbo.InnerView AS SELECT Id FROM dbo.T");
        var outer=new ViewCatalog("OuterView",[integer],null,"CREATE VIEW dbo.OuterView AS SELECT Id FROM dbo.InnerView");
        var unrelated=new ViewCatalog("Unrelated",[integer],null,"CREATE VIEW dbo.Unrelated AS WITH T AS (SELECT 1 AS Id) SELECT Id FROM T");
        var original=GatewaySchemaCatalog.Create(new("a",[new SchemaCatalog("dbo",[table],[inner,outer,unrelated])]));

        GatewaySchemaCatalog Apply(GatewaySchemaCatalog schema,string sql)=>
            GatewayDdlCompiler.Apply(schema,SqlExecutionEngine.ParseAuthorizedStatement(sql),sql,"a").Schema;

        var tableError=Assert.Throws<SqlQueryException>(()=>Apply(original,"DROP TABLE dbo.T"));
        Assert.Equal(3729,tableError.Number);
        Assert.Contains("dbo.InnerView",tableError.Message);
        Assert.DoesNotContain("dbo.Unrelated",tableError.Message);
        var viewError=Assert.Throws<SqlQueryException>(()=>Apply(original,"DROP VIEW dbo.InnerView"));
        Assert.Equal(3729,viewError.Number);
        Assert.Contains("dbo.OuterView",viewError.Message);
        var removed=Apply(original,"DROP VIEW dbo.InnerView,dbo.OuterView");
        Assert.Equal("Unrelated",Assert.Single(removed.Definition.Schemas.Single().Views).Name);
        Assert.Empty(Apply(removed,"DROP TABLE dbo.T").Tables);
        Assert.Single(original.Tables);
        Assert.Equal(3,original.Definition.Schemas.Single().Views.Count);

        var procedure=new RoutineCatalog("dbo","UsesTable",RoutineKind.StoredProcedure,null,[],[],
            "CREATE PROCEDURE dbo.UsesTable AS BEGIN WITH T AS (SELECT 1 AS Id) SELECT Id FROM T; SELECT Id FROM T; END",false,2,0);
        var withProcedure=GatewaySchemaCatalog.Create(new("a",[new SchemaCatalog("dbo",[table],routines:[procedure])]));
        var routineError=Assert.Throws<SqlQueryException>(()=>Apply(withProcedure,"DROP TABLE dbo.T"));
        Assert.Equal(3729,routineError.Number);
        Assert.Contains("dbo.UsesTable",routineError.Message);
        var cteOnly=procedure with{Definition="CREATE PROCEDURE dbo.UsesTable AS WITH T AS (SELECT 1 AS Id) SELECT Id FROM T"};
        var withCte=GatewaySchemaCatalog.Create(new("a",[new SchemaCatalog("dbo",[table],routines:[cteOnly])]));
        Assert.Empty(Apply(withCte,"DROP TABLE dbo.T").Tables);
    }

    [Fact,Trait("Category","Integration")]
    public async Task ImportedSchemaBoundViewsProtectTheirTablesAndColumnsAcrossGenerations(){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);var root=Path.Combine(data,"view-dependencies-"+Guid.NewGuid().ToString("N"));var options=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);var number=new ColumnCatalog(1,"N",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);var table=new TableCatalog("T",[id,number],new("PK_T",[new("Id",false)]));var view=new ViewCatalog("Bound",[number with{Ordinal=0}],null,"CREATE VIEW dbo.Bound WITH SCHEMABINDING AS SELECT N FROM dbo.T");
        const string importedSql="CREATE VIEW dbo.Aliased AS SELECT N FROM [old catalog].dbo.T";
        var imported=new ViewCatalog("Aliased",[number with{Ordinal=0}],null,importedSql);
        const string unsupportedSql="CREATE VIEW dbo.WithTies AS SELECT TOP (1) WITH TIES N FROM dbo.T ORDER BY N";
        var unsupported=new ViewCatalog("WithTies",[number with{Ordinal=0}],null,unsupportedSql);
        const string viewId="SELECT object_id FROM sys.views WHERE name='Bound'";
        int originalViewId;
        using(var host=await GatewayDatabaseHost.OpenAsync(root,compiler,options,[
            new("a",[new SchemaCatalog("dbo",[table],[view,imported,unsupported])],"Japanese_CI_AS"){SqlOrigin=new("old catalog",SqlDialect.SqlServer)}])){
            var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(995,"a");void Execute(string sql){foreach(var result in engine.ExecuteBatch(sql,session)){foreach(var row in result.Rows){}}}
            originalViewId=Assert.IsType<int>(Assert.Single(engine.Execute(viewId,session).Rows)[0]);
            var importedAssembly=Path.Combine(root,"generate","@1","Database.dll");
            Assert.Equal(host.Transactions.PublishedCatalog().Single().Hash,
                Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(importedAssembly))));
            Assert.False(Directory.Exists(Path.Combine(root,"generate","a")));
            Execute("INSERT dbo.T(Id,N) VALUES(1,7)");Assert.Equal(3729,Assert.Throws<SqlQueryException>(()=>Execute("DROP TABLE dbo.T")).Number);Assert.Equal(5074,Assert.Throws<SqlQueryException>(()=>Execute("ALTER TABLE dbo.T ALTER COLUMN N bigint NOT NULL")).Number);Assert.Equal(5074,Assert.Throws<SqlQueryException>(()=>Execute("ALTER TABLE dbo.T DROP COLUMN N")).Number);
            Execute("ALTER TABLE dbo.T ADD Extra int NULL");Assert.Equal(7,Assert.Single(engine.Execute("SELECT N FROM dbo.Bound",session).Rows)[0]);
            Assert.Equal(originalViewId,Assert.Single(engine.Execute(viewId,session).Rows)[0]);
            host.Transactions.Checkpoint();
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(root,compiler,options)){
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(996,"a");
            Assert.Equal(originalViewId,Assert.Single(engine.Execute(viewId,session).Rows)[0]);
            Assert.Equal(7,Assert.Single(engine.Execute("SELECT N FROM dbo.Bound",session).Rows)[0]);
            var body=Assert.IsType<string>(Assert.Single(engine.Execute(
                "SELECT VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='Aliased'",session).Rows)[0]);
            Assert.Contains("[a].dbo.T",body,StringComparison.Ordinal);
            Assert.Equal(7,Assert.Single(engine.Execute(body,session).Rows)[0]);
            Assert.Equal(7,Assert.Single(engine.Execute("SELECT N FROM dbo.Aliased",session).Rows)[0]);
            Assert.Equal(importedSql,host.Transactions.PublishedCatalog().Single().Schema.Definition.Schemas.Single().Views.Single(item=>item.Name=="Aliased").Definition);
            Assert.Null(Assert.Single(engine.Execute(
                "SELECT VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='WithTies'",session).Rows)[0]);
            Assert.Equal("N",Assert.Single(engine.Execute(
                "SELECT COLUMN_NAME FROM DEFINITION_SCHEMA.COLUMNS WHERE TABLE_NAME='WithTies'",session).Rows)[0]);
            Assert.Equal(unsupportedSql,host.Transactions.PublishedCatalog().Single().Schema.Definition.Schemas.Single().Views.Single(item=>item.Name=="WithTies").Definition);
            _=engine.Execute("DROP VIEW dbo.WithTies",session);
            const string usage="SELECT TABLE_NAME FROM DEFINITION_SCHEMA.VIEW_TABLE_USAGE WHERE VIEW_NAME='Bound'";
            Assert.Equal("T",Assert.Single(engine.Execute(usage,session).Rows)[0]);
            var oldId=host.Transactions.PublishedCatalog().Single().Schema.Tables.Single().Id;
            _=engine.Execute("BEGIN TRANSACTION",session);
            _=engine.Execute("DROP VIEW dbo.Bound,dbo.Aliased",session);
            Assert.Empty(engine.Execute("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='Bound'",session).Rows);
            Assert.Empty(engine.Execute(usage,session).Rows);
            _=engine.Execute("ROLLBACK TRANSACTION",session);
            Assert.Equal(7,Assert.Single(engine.Execute("SELECT N FROM dbo.Bound",session).Rows)[0]);
            Assert.Equal("T",Assert.Single(engine.Execute(usage,session).Rows)[0]);
            Assert.Equal(originalViewId,Assert.Single(engine.Execute(viewId,session).Rows)[0]);
            _=engine.Execute("DROP VIEW dbo.Bound,dbo.Aliased",session);
            Assert.Empty(engine.Execute("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='Bound'",session).Rows);
            _=engine.Execute("DROP TABLE dbo.T",session);
            _=engine.Execute("CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY)",session);
            Assert.True(host.Transactions.PublishedCatalog().Single().Schema.Tables.Single().Id>oldId);
            Assert.Empty(engine.Execute("SELECT Id FROM dbo.T",session).Rows);
            _=engine.Execute("CREATE VIEW dbo.Bound AS SELECT Id FROM dbo.T",session);
            var replacement=Assert.IsType<int>(Assert.Single(engine.Execute(viewId,session).Rows)[0]);
            Assert.True(replacement>originalViewId);
            Assert.Equal(replacement,Assert.Single(engine.Execute($"SELECT object_id FROM sys.columns WHERE object_id={replacement}",session).Rows)[0]);
        }
    }
}
