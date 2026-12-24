using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Tests;

public sealed class PublishedViewSqlTests{
    [Fact,Trait("Category","Unit")]
    public void EnumerableViewOfARegisteredDatabaseKeepsDuplicateRowsInSql(){
        const string source="""
            using System.Collections.Generic;
            using Seamless.Database;
            namespace Sample{
                internal static partial class DatabaseGenerator;
                public sealed partial class Catalog(DatabaseContainerOptions options):DatabaseContainer(options){
                    public Table<Keys.Rank,Tables.Rank> Ranks=>this.Table<Keys.Rank,Tables.Rank>(row=>new(row.Id));
                    public void Seed(){
                        foreach(var (id,score) in new[]{(1,90),(2,90),(3,15),(4,90)}){this.Ranks.Insert(new Tables.Rank(new(id),score));}
                    }
                    public int[] Counts()=>[System.Linq.Enumerable.Count(this.Scores),System.Linq.Enumerable.Count(this.UniqueScores)];
                }
                namespace Tables{public partial struct Rank{[Key]public partial int Id{get;}public partial int Score{get;}}}
                namespace Views{public readonly record struct ScoreRow(int Score);}
                public static class CatalogQueries{
                    extension(Catalog.IReader q){
                        public IEnumerable<Views.ScoreRow> Scores=>System.Linq.Enumerable.Select(q.Ranks,row=>new Views.ScoreRow(row.Score));
                        public Seamless.Collections.ISet<Views.ScoreRow> UniqueScores=>Seamless.Linq.Set.Select(q.Ranks,row=>new Views.ScoreRow(row.Score));
                        public IEnumerable<int> Numbers=>System.Linq.Enumerable.Select(q.Ranks,row=>row.Score);
                    }
                }
            }
            """;
        using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(new("ranks",[new("schema.cs",source)],[]));
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var context=new global::Seamless.Management.Server.ManagedLoadContext();
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(image).GetType("Sample.Catalog",throwOnError:true)!;
            using var database=Assert.IsAssignableFrom<global::Seamless.Database.DatabaseContainer>(
                Activator.CreateInstance(type,[global::Seamless.Database.DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,MemorySize=1<<20,SegmentSize=1<<20}]));
            using(var write=database.BeginTransaction()){CompiledFixtureCall.Invoke(type.GetMethod("Seed")!,database,[]);write.Commit();}
            Assert.Equal([4,2],Assert.IsType<int[]>(CompiledFixtureCall.Invoke(type.GetMethod("Counts")!,database,[])));
            var registry=new DatabaseRegistry();
            registry.Register("Ranks",new InProcessDatabaseAdapter(database));
            var engine=new SqlExecutionEngine(registry);
            using var session=new SessionContext(614,"Ranks");
            Check("Scores",[15,90,90,90]);
            Check("UniqueScores",[15,90]);
            Assert.Equal(208,Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>engine.Execute("SELECT * FROM Numbers",session)).Number);

            void Check(string view,int[] scores){
                Assert.Equal(scores,engine.Execute("SELECT Score FROM "+view,session).Rows.Select(row=>(int)row[0]!).Order());
                Assert.Equal(scores.Length,Assert.Single(engine.Execute("SELECT COUNT(*) FROM "+view,session).Rows)[0]);
                Assert.Equal(2,engine.Execute("SELECT DISTINCT Score FROM "+view,session).Rows.Count());
            }
        }finally{context.Unload();}
    }

    [Fact,Trait("Category","Integration")]
    public async Task EnumerableViewReturnsTheSameRowCountInCSharpAndSql(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"enumerable-view-"+Guid.NewGuid().ToString("N"));
        const string databaseName="enumerable_view";
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var ranks=new TableCatalog("Ranks",[new(0,"Id",integer,false),new(1,"Score",integer,false)],new("PK_Ranks",[new("Id",false)]));
        var catalog=new DatabaseCatalog(databaseName,[new("dbo",[ranks])],"Japanese_CI_AS");
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=192L<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"db"),GatewayProcessTermination.Compiler(),options,[catalog]);
        var publication=host.Transactions.PublishedCatalog().Single(item=>item.Name==databaseName);
        var database=publication.DatabaseType;
        var source=$$"""
            namespace {{database.Namespace}}.Views.dbo{
                public readonly record struct Scores(int Score);
                public readonly record struct AllScores(int Score);
                public readonly record struct UnionAllRows(int Score);
                public readonly record struct UniqueScores(int Score);
            }
            namespace {{database.Namespace}}.Queries{
                public static class ScoreViews{
                    extension(global::{{database.FullName}}.Readers.dbo.IReader q){
                        public System.Collections.Generic.IEnumerable<Views.dbo.Scores> Scores{
                            [return:Seamless.Linq.UnorderedEnumerable]
                            get=>System.Linq.Enumerable.Select(q.Ranks,row=>new Views.dbo.Scores(row.Score));
                        }
                        public System.Collections.Generic.IEnumerable<Views.dbo.AllScores> AllScores=>System.Linq.Enumerable.Concat(
                            System.Linq.Enumerable.AsEnumerable(System.Linq.Enumerable.Select(q.Ranks,row=>new Views.dbo.AllScores(row.Score))),
                            System.Linq.Enumerable.AsEnumerable(System.Linq.Enumerable.Select(q.Ranks,row=>new Views.dbo.AllScores(row.Score))));
                        public System.Collections.Generic.IEnumerable<Views.dbo.UnionAllRows> UnionAllRows=>
                            System.Linq.Enumerable.Concat(
                                System.Linq.Enumerable.Select(q.Database.dbo.Ranks,x1=>new Views.dbo.UnionAllRows(x1.Score)),
                                System.Linq.Enumerable.Select(q.Database.dbo.Ranks,x2=>new Views.dbo.UnionAllRows(x2.Score)));
                        public Seamless.Collections.ISet<Views.dbo.UniqueScores> UniqueScores=>
                            Seamless.Linq.Set.Select(q.Ranks,row=>new Views.dbo.UniqueScores(row.Score));
                        public System.Collections.Generic.IEnumerable<int> Numbers=>
                            System.Linq.Enumerable.AsEnumerable(System.Linq.Enumerable.Select(q.Ranks,row=>row.Score));
                    }
                }
            }
            """;
        host.Transactions.ApplyAuthorSource(databaseName,publication.Epoch,source,default);
        host.Transactions.WaitForVersionedCollection();
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(613,databaseName);
        engine.Execute("INSERT dbo.Ranks VALUES (1,90),(2,90),(3,15),(4,90)",session);
        var adapter=Assert.IsType<InProcessDatabaseAdapter>(host.Databases.Resolve(databaseName).Adapter);
        var declaringType=adapter.Database.GetType().Assembly.GetType(database.Namespace+".Queries.ScoreViews",throwOnError:true)!;
        foreach(var (name,scores) in new[]{("Scores",new[]{15,90,90,90}),("AllScores",new[]{15,15,90,90,90,90,90,90}),("UnionAllRows",new[]{15,15,90,90,90,90,90,90}),("UniqueScores",new[]{15,90})}){
            var query=adapter.Database.Queries.Single(item=>item.Name=="dbo."+name);
            Assert.Equal(global::Seamless.Database.System.DatabaseObjectKind.View,query.Kind);
            var getter=declaringType.GetMethod("get_"+name)!;
            var column=query.ResultType.GetProperty("Score")!;
            using(var read=host.Transactions.AcquireRead(session,adapter)){
                var listed=host.Transactions.ExecuteNativeOperation(session,()=>{
                    using var receiver=new RoutineReceiverLease(adapter,getter.GetParameters()[0].ParameterType,session.SnapshotTransaction?.Scope,(_,write)=>Assert.False(write));
                    var rows=Assert.IsAssignableFrom<global::System.Collections.IEnumerable>(getter.Invoke(null,[receiver.Value]));
                    return rows.Cast<object>().Select(row=>(int)column.GetValue(row)!).Order().ToArray();
                });
                Assert.Equal(scores,listed);
            }
            Assert.Equal(scores,engine.Execute("SELECT Score FROM dbo."+name,session).Rows.Select(row=>(int)row[0]!).Order());
            Assert.Equal(scores.Length,Assert.Single(engine.Execute("SELECT COUNT(*) FROM dbo."+name,session).Rows)[0]);
            Assert.Equal(2,engine.Execute("SELECT DISTINCT Score FROM dbo."+name,session).Rows.Count());
        }
        Assert.Equal(global::Seamless.Database.System.DatabaseObjectKind.Property,adapter.Database.Queries.Single(item=>item.Name=="dbo.Numbers").Kind);
        Assert.Equal(208,Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>engine.Execute("SELECT * FROM dbo.Numbers",session)).Number);
    }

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
