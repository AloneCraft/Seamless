using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Tests;

public sealed class PublishedViewSqlTests{
    [Fact,Trait("Category","Integration")]
    public async Task PublicSqlMatchesTheNativeResult(){
        var testRoot=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var root=Path.Combine(testRoot,"published-view-acceptance-"+Guid.NewGuid().ToString("N"));
        const string databaseName="datagrip_acceptance";
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var items=new TableCatalog("Items",[new(0,"Id",integer,false)],new("PK_Items",[new("Id",false)]));
        var ranks=new TableCatalog("Ranks",[new(0,"Id",integer,false),new(1,"Score",integer,false)],new("PK_Ranks",[new("Id",false)]));
        const string sourceDatabase="original acceptance";
        var imported=new ViewCatalog("Imported",[new(0,"Id",integer,false)],null,
            "CREATE VIEW dbo.Imported AS SELECT Id FROM ["+sourceDatabase+"].dbo.Items WHERE Id>10");
        var catalog=new DatabaseCatalog(databaseName,[new("dbo",[items,ranks],[imported])],"Japanese_CI_AS"){
            SqlOrigin=new(sourceDatabase,global::Seamless.Database.Query.SqlDialect.SqlServer)
        };
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=192L<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"db"),GatewayProcessTermination.Compiler(),options,[catalog]);
        var publication=host.Transactions.PublishedCatalog().Single(item=>item.Name==databaseName);
        var database=publication.DatabaseType;
        var source=$$"""
            using Seamless.Linq;
            namespace {{database.Namespace}}.Views.dbo{
                public readonly record struct Projected(int Id);
                public readonly record struct Filtered(int Id);
                public readonly record struct Matched(int Id,int Score);
                public readonly record struct NativeOnly(int Id);
            }
            namespace {{database.Namespace}}.Queries{
                public static class AcceptanceViews{
                    extension(global::{{database.FullName}}.Readers.dbo.IReader q){
                        public Seamless.Collections.ISet<Views.dbo.Projected> Projected=>q.Items.Select(row=>new Views.dbo.Projected(row.Id));
                        public Seamless.Collections.ISet<Views.dbo.Filtered> Filtered=>q.Items.Where(row=>row.Id>10).Select(row=>new Views.dbo.Filtered(row.Id));
                        public Seamless.Collections.ISet<Views.dbo.Matched> Matched=>q.Items
                            .Join(q.Ranks,left=>left.Id,right=>right.Id,(left,right)=>(left,right))
                            .Select(pair=>new Views.dbo.Matched(pair.Item1.Id,pair.Item2.Score));
                        public Seamless.Collections.ISet<Views.dbo.NativeOnly> NativeOnly=>q.Items.Select(row=>new Views.dbo.NativeOnly(global::System.Math.Abs(row.Id-10)));
                    }
                }
            }
            """;
        host.Transactions.ApplyAuthorSource(databaseName,publication.Epoch,source,default);
        host.Transactions.WaitForVersionedCollection();

        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(612,databaseName);
        engine.Execute("INSERT dbo.Items VALUES (12),(21),(4)",session);
        engine.Execute("INSERT dbo.Ranks VALUES (12,90),(21,15)",session);
        var definitions=engine.Execute("SELECT TABLE_NAME,VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_SCHEMA='dbo'",session).Rows
            .ToDictionary(row=>(string)row[0]!,row=>(string?)row[1]);
        foreach(var name in new[]{"Projected","Filtered","Matched","Imported"}){
            var sql=Assert.IsType<string>(definitions[name]);
            var direct=engine.Execute(sql,session);
            var named=engine.Execute("SELECT * FROM dbo."+name,session);
            Assert.Equal(named.Columns.Select(column=>column.Name),direct.Columns.Select(column=>column.Name));
            var namedRows=named.Rows.Select(row=>string.Join(",",row)).Order(StringComparer.Ordinal).ToArray();
            Assert.NotEmpty(namedRows);
            Assert.Equal(namedRows,direct.Rows.Select(row=>string.Join(",",row)).Order(StringComparer.Ordinal));
        }
        Assert.Null(definitions["NativeOnly"]);
        var dependencies=engine.Execute("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEW_TABLE_USAGE WHERE VIEW_NAME='NativeOnly'",session);
        Assert.Equal("Items",Assert.Single(dependencies.Rows)[0]);
        Assert.NotEmpty(engine.Execute("SELECT * FROM dbo.NativeOnly",session).Rows);
        var blocked=Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>engine.Execute("DROP TABLE dbo.Items",session));
        Assert.Equal(3729,blocked.Number);
        Assert.Contains("dbo.NativeOnly",blocked.Message);
        Assert.Contains("dbo.Imported",blocked.Message);
        _=engine.Execute("DROP VIEW dbo.NativeOnly",session);
        host.Transactions.WaitForVersionedCollection();
        Assert.Empty(engine.Execute("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_NAME='NativeOnly'",session).Rows);
        Assert.Equal(208,Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>engine.Execute("SELECT * FROM dbo.NativeOnly",session)).Number);
        publication=host.Transactions.PublishedCatalog().Single(item=>item.Name==databaseName);
        var restored=Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>host.Transactions.ApplyAuthorSource(databaseName,publication.Epoch,source,default));
        Assert.Equal(2714,restored.Number);
        Assert.Contains("dbo.NativeOnly",restored.Message);
    }
}
