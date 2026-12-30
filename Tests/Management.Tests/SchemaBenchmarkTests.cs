using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
public sealed class SchemaBenchmarkTests(Xunit.Abstractions.ITestOutputHelper output){
    private static string PathOf(string name,[System.Runtime.CompilerServices.CallerFilePath]string source="")=>
        Path.Combine(Path.GetDirectoryName(source)!,"..","..","Samples","SchemaBenchmarks",name+".cs");
    [Fact]
    public void ForeignKeyPropertyBindsToTheReaderOfTheView(){
        const string source="""
            using Seamless.Database;
            using System.Linq;
            namespace Access{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
                public static class Queries{
                    public static void Seed(Db db){
                        db.Parent.Insert(new(new(7),81));
                        db.Parent.Insert(new(new(8),0));
                        db.Child.Insert(new(new(1),7));
                        db.Optional.Insert(new(new(1),null));
                        db.Optional.Insert(new(new(2),7));
                    }
                    public readonly record struct Reading(int Number);
                    extension(Db.IReader q){
                        public System.Collections.Generic.IEnumerable<Reading> Readings=>q.Child.Select(c=>new Reading(c.Parent.Value));
                        public int OptionalValue(int id)=>q.Optional.Where(c=>c.Id==id).Select(c=>c.OwnerRecord.HasValue?c.OwnerRecord.Value.Value:-1).Single();
                        public int ChildCount(int id)=>q.Parent.Where(p=>p.Id==id).Select(p=>p.Child.Count()).Single();
                        public int ParentValue(int id)=>q.Child.Where(c=>c.Id==id).Select(c=>c.Parent.Value).Single();
                    }
                }
            }
            namespace Access.Tables{
                public partial struct Parent{[Key]public partial int Id{get;}public partial int Value{get;}}
                public partial struct Optional{[Key]public partial int Id{get;}[ForeignKey<Parent>(Parent="OwnerRecord",Children="OptionalRows")]public partial int? Owner{get;}}
                public partial struct Child{[Key]public partial int Id{get;}[ForeignKey<Parent>]public partial int Owner{get;}}
            }
            """;
        var compiler=new RuntimeCompiler();
        var snapshot=new SourceSnapshot("1",[new("Access.cs",source)],[]);
        using var compiled=compiler.Compile(snapshot);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(item=>item.Severity=="Error")));
        var context=new AssemblyLoadContext("Navigation_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            var options=DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,
                TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"))};
            using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType("Access.Db")!,options)!;
            CompiledFixtureCall.Invoke(assembly.GetType("Access.Queries")!.GetMethod("Seed")!,null,[db]);
            using(var parent=Assert.Single(db.Queries,query=>query.Name=="ParentValue").Execute(db,1)){
                Assert.Equal(81,parent.Value);
            }
            using(var view=Assert.Single(db.Queries,query=>query.Name=="Readings").Execute(db)){
                var reading=Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(view.Value).Cast<object>());
                Assert.Equal(81,CompiledFixtureCall.GetValue(reading.GetType().GetProperty("Number")!,reading));
            }
            var optional=Assert.Single(db.Queries,query=>query.Name=="OptionalValue");
            using(var missing=optional.Execute(db,1)){Assert.Equal(-1,missing.Value);}
            using(var present=optional.Execute(db,2)){Assert.Equal(81,present.Value);}
            using(var children=Assert.Single(db.Queries,query=>query.Name=="ChildCount").Execute(db,7)){
                Assert.Equal(1,children.Value);
            }
            using(var empty=Assert.Single(db.Queries,query=>query.Name=="ChildCount").Execute(db,8)){
                Assert.Equal(0,empty.Value);
            }
        }finally{context.Unload();}
        var invalid=source.Replace("public static void Seed(Db db){","public static int Outside(Tables.Child child)=>child.Parent.Value;public static void Seed(Db db){",StringComparison.Ordinal);
        using var rejected=compiler.Compile(new("2",[new("Access.cs",invalid)],[]));
        Assert.Contains(rejected.Result.Diagnostics,item=>item.Code=="FLINQ010"&&item.Severity=="Error");
        var files=compiler.GenerateSources(snapshot);
        var intercepted=files.Where(file=>file.Kind=="FLinq").ToArray();
        Assert.True(intercepted.Any(file=>file.Text.Contains("FK_Child_Parent_Owner",StringComparison.Ordinal)),string.Join(", ",intercepted.Select(file=>file.Path)));
    }
    [Fact]
    public void SelfReferenceNeedsBothDirections(){
        const string source="""
            using Seamless.Database;
            namespace Tree{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
            }
            namespace Tree.Tables{
                public partial struct Node{[Key]public partial int Id{get;}[ForeignKey<Node>]public partial int? ParentId{get;}}
            }
            """;
        var compiler=new RuntimeCompiler();
        using var rejected=compiler.Compile(new("1",[new("Node.cs",source)],[]));
        Assert.Contains(rejected.Result.Diagnostics,item=>item.Code=="SDB015"&&item.Severity=="Error");
        var named=source.Replace("[ForeignKey<Node>]","[ForeignKey<Node>(Parent=\"Parent\",Children=\"Children\")]",StringComparison.Ordinal);
        using var valid=compiler.Compile(new("2",[new("Node.cs",named)],[]));
        Assert.True(valid.AssemblyBytes.Length>0,string.Join(Environment.NewLine,valid.Result.Diagnostics.Where(item=>item.Severity=="Error")));
    }
    [Fact]
    public void RejectsForeignKeyAcrossTableAndRelation(){
        const string source="""
            using Seamless.Database;
            namespace Mixed{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
            }
            namespace Mixed.Tables{
                public partial struct Parent{[Key]public partial int Id{get;}}
            }
            namespace Mixed.Relations{
                public partial struct Child{[Key][ForeignKey<Mixed.Tables.Parent>]public partial int Id{get;}}
            }
            """;
        using var result=new RuntimeCompiler().Compile(new("1",[new("Mixed.cs",source)],[]));
        Assert.Contains(result.Result.Diagnostics,item=>item.Code=="SDB015"&&item.Severity=="Error");
    }
    [Theory]
    [InlineData("EdgeCase",9)]
    [InlineData("Enterprise",14)]
    public void BothWorldsCompileAndStoreEquivalentRows(string name,int count){
        var size=Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_SIZE")??"Demo";
        var rows=size switch{
            "Empty"=>0,"Minimal"=>1,"Demo"=>6,"Small"=>100,"Medium"=>1000,"Large"=>10000,"XLarge"=>100000,"Stress"=>1000000,
            "Custom" when int.TryParse(Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_ROWS"),out var custom)&&custom>=0=>custom,
            _=>throw new ArgumentException("規模または Custom の行数が不正です。")
        };
        var text=File.ReadAllText(PathOf(name));
        var definition=new Definition("bench",name,DefinitionKind.Database,name+".ApplicationDatabase","",new("1",[new(name+".cs",text)],[]));
        using var compiled=new RuntimeCompiler().Compile(definition.Source with{Files=[..definition.Source.Files,new("Seed.cs",File.ReadAllText(PathOf(name+".Seed")))]});
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(item=>item.Severity=="Error")));
        var tables=Seamless.Management.DatabaseDesigner.ReadRelationshipModel(definition).Tables;
        Assert.Equal(2*count,tables.Count);
        foreach(var row in tables.Where(table=>table.Schema=="Row")){
            var relation=Assert.Single(tables,table=>table.Path=="Relational."+row.Name);
            Assert.True(relation.UsesRelation);
            Assert.False(row.UsesRelation);
            Assert.Equal(row.Columns.Select(column=>(column.Name,column.Type,column.PrimaryKey)),relation.Columns.Select(column=>(column.Name,column.Type,column.PrimaryKey)));
            Assert.Equal(row.ForeignKeys.Length,relation.ForeignKeys.Length);
        }
        var context=new AssemblyLoadContext("Benchmark_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            var prepare=CompiledFixtureCall.Bind(assembly.GetType(name+".SampleData")!.GetMethod("Prepare")!);
            var expected=new Dictionary<string,string[]>();
            foreach(var relational in new[]{false,true}){
                var options=DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,
                    ManagedMemoryLimitBytes=1L<<30,RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
                    TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"))};
                using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType(name+".ApplicationDatabase")!,options)!;
                var timer=new System.Diagnostics.Stopwatch();
                var allocated=GC.GetAllocatedBytesForCurrentThread();
                timer.Start();
                var load=(Func<int>)prepare.Invoke(null,[db,relational,rows,42])!;
                timer.Stop();
                var generatedBytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                var generatedTime=timer.Elapsed;
                allocated=GC.GetAllocatedBytesForCurrentThread();
                timer.Restart();
                var loaded=load();
                timer.Stop();
                var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                Assert.Equal(checked(count*rows),loaded);
                output.WriteLine($"{name} {(relational?"Relation":"Table")} {size} {loaded} rows, generation {generatedTime.TotalMilliseconds:F3} ms / {generatedBytes} bytes, load {timer.Elapsed.TotalMilliseconds:F3} ms / {bytes} bytes");
                var schema=CompiledFixtureCall.GetValue(db.GetType().GetProperty(relational?"Relational":"Row")!,db)!;
                foreach(var table in tables.Where(table=>table.UsesRelation==relational)){
                    var collection=(System.Collections.IEnumerable)CompiledFixtureCall.GetValue(schema.GetType().GetProperty(table.Name)!,schema)!;
                    var rowType=collection.GetType().GetGenericArguments()[^1];
                    var getters=table.Columns.Select(column=>CompiledFixtureCall.Bind(rowType.GetProperty(column.Name)!.GetMethod!)).ToArray();
                    var actual=collection.Cast<object>().Select(item=>System.Text.Json.JsonSerializer.Serialize(getters.Select(get=>get.Invoke(item,[])).ToArray())).Order(StringComparer.Ordinal).ToArray();
                    Assert.Equal(rows,actual.Length);
                    if(relational){Assert.Equal(expected[table.Name],actual);}
                    else{expected.Add(table.Name,actual);}
                }
            }
        }finally{context.Unload();}
        if(name=="EdgeCase"){
            var child=Assert.Single(tables,table=>table.Path=="Row.Child0");
            Assert.Equal(2,child.ForeignKeys.Length);
            Assert.Equal(["Id1","Id0"],Assert.Single(Assert.Single(tables,table=>table.Path=="Row.Reverse").ForeignKeys).Columns);
        }
    }
}
