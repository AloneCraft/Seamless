using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Database.SqlTranslation;
using Seamless.Management;
using Seamless.Management.Server;
using Xunit.Abstractions;
using Designer=Seamless.Management.DatabaseDesigner;
namespace Management.Tests;
[Collection("AuditStorage")]
public sealed class TypedSqlPerformance(ITestOutputHelper output){
    [Fact]
    [Trait("Category","Performance")]
    public void ComparesThreeUncachedPathsOnTheSamePublishedRowType(){
        const string name="SqlBenchmark";
        const string sql="SELECT Id, Amount * 2 AS Total FROM dbo.Items WHERE Amount >= 50";
        var definition=Designer.Apply(Designer.AddSchema(Designer.Empty("sql-benchmark",name),"dbo"),
            new("Items","dbo",[new("Id","int",true),new("Amount","int",false)],[]));
        var compiler=new RuntimeCompiler();
        using var artifact=compiler.Compile(definition.Source);
        Assert.NotEmpty(artifact.AssemblyBytes);
        var context=new ManagedLoadContext();
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sql-perf-"+Guid.NewGuid().ToString("N"));
        try{
            using var image=new MemoryStream(artifact.AssemblyBytes,false);
            var assembly=context.LoadFromStream(image);
            var type=assembly.GetType(definition.EntryType,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,DatabaseContainerOptions.OnStorage(root) with{MaximumQueryWorkers=1})!;
            using var session=new SessionContext(1,name);
            var adapter=new InProcessDatabaseAdapter(database);
            var registry=new DatabaseRegistry();
            registry.Register(name,adapter);
            var engine=new SqlQueryEngine(registry,cacheCapacity:0);
            var table=adapter.FindTable("dbo.Items")!;
            var relation=new CatalogRelation("dbo","Items","Database.dbo.Items","global::SqlBenchmark.Tables.dbo.Items",[
                new("Id","Id",SqlTypeDescriptor.Of("int"),false),new("Amount","Amount",SqlTypeDescriptor.Of("int"),false)
            ]);
            var translator=new SqlViewTranslator(new TranslationCatalog(name,"global::SqlBenchmark.DatabaseContainer","Latin1_General_100_CI_AS",[relation]){UseNamespaceReaders=true});
            var previous=0;
            foreach(var rowCount in new[]{0,1,100,1000}){
                adapter.BeginTransaction(session);
                for(var id=previous;id<rowCount;id++){
                    adapter.ExecuteInsert(table.IdentifierKey,new Dictionary<string,object?>{{"Id",id},{"Amount",id%100}},session);
                }
                adapter.CommitTransaction(session);
                previous=rowCount;
                var (a,ar)=Measure("Dynamic",rowCount,()=>engine.Prepare(sql,name).Execute().Rows);
                var (b,br)=Measure("Projection",rowCount,()=>engine.PrepareExecCSharp(sql,name).Execute().Rows);
                var (c,cr)=Measure("TypedDll",rowCount,Typed);
                Assert.Equal(ar,br);
                Assert.Equal(ar,cr);
                output.WriteLine(JsonSerializer.Serialize(new{a,b,c}));
            }
            IEnumerable<object?[]> Typed(){
                var translation=translator.Translate("dbo","SeamlessBenchmarkQuery",sql,true);
                Assert.True(translation.Succeeded,string.Join(Environment.NewLine,translation.Diagnostics));
                var generated=translator.SourceFile([translation]);
                const string runner="""
                    using global::System.Linq;
                    using global::SqlBenchmark.Extensions;
                    public static class BenchmarkEntry{
                        public static global::System.Collections.Generic.IEnumerable<object?[]> Run(global::SqlBenchmark.DatabaseContainer.IReader reader){
                            var rows=reader.dbo.SeamlessBenchmarkQuery;
                            foreach(var row in rows){yield return new object?[]{row.Id,row.Total};}
                        }
                    }
                    """;
                var source=new SourceSnapshot("sql-benchmark",[new("Query.cs",runner),new("Translated.cs",generated)],[]);
                using var compiled=compiler.CompileAdHoc(source,[artifact.AssemblyBytes],Guid.Empty,_=>[]);
                Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Select(value=>value.Message)));
                var queryContext=new ManagedLoadContext(assembly);
                try{
                    using var queryImage=new MemoryStream(compiled.AssemblyBytes,false);
                    var query=queryContext.LoadFromStream(queryImage);
                    var run=query.GetType("BenchmarkEntry",true)!.GetMethod("Run")!;
                    var beginRead=type.GetMethod("BeginRead",[typeof(CancellationToken)])!;
                    // 読み取りスコープは試験側で所有し、生成したクエリには読取口だけを渡す。
#pragma warning disable SDB010
                    using var reader=(IDisposable)beginRead.Invoke(database,[CancellationToken.None])!;
                    foreach(var row in (IEnumerable<object?[]>)run.Invoke(null,[reader])!){yield return row;}
#pragma warning restore SDB010
                }finally{queryContext.Unload();}
            }
        }finally{context.Unload();}
    }
    private static (Sample Sample,(int Id,int Total)[] Rows) Measure(string method,int input,Func<IEnumerable<object?[]>> run){
        using var process=Process.GetCurrentProcess();
        var beforeCpu=process.TotalProcessorTime;
        var beforeAllocation=GC.GetTotalAllocatedBytes(false);
        var stopwatch=Stopwatch.StartNew();
        var rows=new List<(int Id,int Total)>();
        using var iterator=run().GetEnumerator();
        var next=iterator.MoveNext();
        double? first=next?stopwatch.Elapsed.TotalMilliseconds:null;
        while(next){
            var row=iterator.Current;
            rows.Add((Convert.ToInt32(row[0],CultureInfo.InvariantCulture),Convert.ToInt32(row[1],CultureInfo.InvariantCulture)));
            next=iterator.MoveNext();
        }
        var elapsed=stopwatch.Elapsed.TotalMilliseconds;
        var sample=new Sample(method,input,rows.Count,first,elapsed,(process.TotalProcessorTime-beforeCpu).TotalMilliseconds,
            GC.GetTotalAllocatedBytes(false)-beforeAllocation);
        return (sample,rows.OrderBy(row=>row.Id).ToArray());
    }
    private sealed record Sample(string Method,int InputRows,int OutputRows,double? FirstRowMs,double TotalMs,double CpuMs,long AllocatedBytes);
}
