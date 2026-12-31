using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
public sealed class SchemaLookupTests(Xunit.Abstractions.ITestOutputHelper output){
    [Fact]
    public void ChildLookupAndCascadeKeepUnrelatedRows(){
        const string source="""
            using System.Linq;
            using Seamless.Database;
            namespace Lookup{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
                public static class Queries{
                    public static void Seed(Db db,int rows){
                        db.Owner.Insert(new(new(1)));
                        db.Owner.Insert(new(new(2)));
                        db.Entry.InsertRange(Enumerable.Range(1,rows).Select(i=>new Tables.Entry(new(i),i<=8?1:2)).ToArray());
                    }
                    public static void Remove(Db db)=>db.Owner.Delete(new(1));
                    extension(Db.IReader q){
                        public int Children(int key)=>q.Owner.Where(o=>o.Id==key).Select(o=>o.Entry.Count()).Single();
                        public int Filtered(int key)=>q.Entry.Where(e=>e.OwnerId==key).Count();
                    }
                }
            }
            namespace Lookup.Tables{
                public partial struct Owner{[Key]public partial int Id{get;}}
                public partial struct Entry{
                    [Key]public partial int Id{get;}
                    [ForeignKey<Owner>(OnDelete=ForeignKeyAction.Cascade)]public partial int OwnerId{get;}
                }
            }
            """;
        using var compiled=new RuntimeCompiler().Compile(new SourceSnapshot("1",[new("Lookup.cs",source)],[]));
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(d=>d.Severity=="Error")));
        var context=new AssemblyLoadContext("Lookup_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            var methods=assembly.GetType("Lookup.Queries")!;
            var seed=CompiledFixtureCall.Bind(methods.GetMethod("Seed")!);
            var remove=CompiledFixtureCall.Bind(methods.GetMethod("Remove")!);
            foreach(var count in new[]{100,1000,10000}){
                var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,
                    TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"))};
                using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType("Lookup.Db")!,options)!;
                seed.Invoke(null,[db,count]);
                var queries=new[]{Assert.Single(db.Queries,q=>q.Name=="Children"),Assert.Single(db.Queries,q=>q.Name=="Filtered")};
                for(var round=0;round<=4;round++){
                    for(var i=0;i<2;i++){
                        var query=queries[(i+round)%2];
                        var start=System.Diagnostics.Stopwatch.GetTimestamp();
                        var allocated=GC.GetAllocatedBytesForCurrentThread();
                        object? value;
                        using(var result=query.Execute(db,1)){value=result.Value;}
                        var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                        var time=System.Diagnostics.Stopwatch.GetElapsedTime(start);
                        Assert.Equal(8,value);
                        if(round!=0){output.WriteLine($"Lookup Fixed round {round} {query.Name} {count} rows {time.TotalMilliseconds:F3} ms {bytes} bytes");}
                    }
                }
                remove.Invoke(null,[db]);
                using(var removed=queries[1].Execute(db,1)){Assert.Equal(0,removed.Value);}
                using(var remaining=queries[0].Execute(db,2)){Assert.Equal(count-8,remaining.Value);}
                db.ValidateRelations();
            }
        }finally{context.Unload();}
    }
}
