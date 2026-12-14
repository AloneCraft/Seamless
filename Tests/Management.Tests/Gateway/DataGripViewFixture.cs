using System.Text.Json;
using Microsoft.Data.SqlClient;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Tests;

internal static class DataGripViewFixture{
    internal static async Task<int> Run(string[] arguments){
        var testRoot=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        if(arguments.Length!=2||!Path.IsPathFullyQualified(arguments[1])){
            throw new ArgumentException("Specify an absolute fixture directory under SEAMLESS_TEST_DATA_ROOT.");
        }
        var root=Path.GetFullPath(arguments[1]);
        var relative=Path.GetRelativePath(testRoot,root);
        if(relative is "." or ".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)||Path.IsPathRooted(relative)||Directory.Exists(root)){
            throw new ArgumentException("Specify a new fixture directory under SEAMLESS_TEST_DATA_ROOT.");
        }
        Directory.CreateDirectory(root);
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
        var adapter=host.Databases.Resolve(databaseName).Adapter;
        using var server=new TdsServer(0,adapter,new SqlExecutionEngine(host.Databases));
        server.Start();
        var connectionString=new SqlConnectionStringBuilder{
            DataSource="127.0.0.1,"+server.Port,InitialCatalog=databaseName,UserID="sa",Password="local-test",Encrypt=false,Pooling=false
        };
        await using(var client=new SqlConnection(connectionString.ConnectionString)){
            await client.OpenAsync();
            using var seed=new SqlCommand("INSERT dbo.Items(Id) VALUES (4),(12),(21); INSERT dbo.Ranks(Id,Score) VALUES (12,90),(21,15),(40,10);",client);
            await seed.ExecuteNonQueryAsync();
        }
        var ready=new{
            Host="127.0.0.1",server.Port,Database=databaseName,User="sa",Password="local-test",Encrypt=false,
            Metadata="SELECT TABLE_NAME, VIEW_DEFINITION FROM INFORMATION_SCHEMA.VIEWS WHERE TABLE_SCHEMA='dbo' ORDER BY TABLE_NAME",
            Views=new[]{
                new{Query="SELECT * FROM dbo.Projected",Columns=new[]{"Id"},Rows=new[]{new[]{4},new[]{12},new[]{21}}},
                new{Query="SELECT * FROM dbo.Filtered",Columns=new[]{"Id"},Rows=new[]{new[]{12},new[]{21}}},
                new{Query="SELECT * FROM dbo.Matched",Columns=new[]{"Id","Score"},Rows=new[]{new[]{12,90},new[]{21,15}}},
                new{Query="SELECT * FROM dbo.NativeOnly",Columns=new[]{"Id"},Rows=new[]{new[]{2},new[]{6},new[]{11}}},
                new{Query="SELECT * FROM dbo.Imported",Columns=new[]{"Id"},Rows=new[]{new[]{12},new[]{21}}}
            }
        };
        var readyPath=Path.Combine(root,"ready.json");
        await File.WriteAllTextAsync(readyPath+".tmp",JsonSerializer.Serialize(ready,new JsonSerializerOptions{WriteIndented=true}));
        File.Move(readyPath+".tmp",readyPath);
        var stopPath=Path.Combine(root,"stop.txt");
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try{
            while(!File.Exists(stopPath)){await Task.Delay(500,timeout.Token);}
        }catch(OperationCanceledException) when(timeout.IsCancellationRequested){return 2;}
        return 0;
    }
}
