using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Execution;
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
    public void TableActionsFollowKeyUpdatesAndRollback(){
        const string source="""
            using Seamless.Database;
            using System.Linq;
            namespace Actions{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
                public static class Checks{
                    public static int Exercise(Db db){
                        db.Owner.Insert(new(new(7)));
                        db.Detail.Insert(new(new(1),7,57));
                        db.Note.Insert(new(new(2),7));
                        db.Note.Insert(new(new(3),null));
                        db.Line.Insert(new(new(7,9),61));
                        db.Part.Insert(new(new(5),9,7));
                        db.Pair.Insert(new(new(1),7,7));
                        db.Owner.Update(new(7),row=>new(new(8)));
                        if(db.Pair.Single().LeftId!=8||db.Pair.Single().RightId!=8)return 10;
                        if(db.Line.Single().OwnerId!=8||db.Line.Single().Amount!=61||db.Part.Single().OwnerId!=8||db.Part.Single().Number!=9)return 6;
                        db.Node.Insert(new(new(1),null));
                        db.Node.Insert(new(new(2),1));
                        db.Node.Update(new(1),row=>new(new(1),2));
                        db.Node.Delete(new(1));
                        if(db.Node.Any())return 7;
                        if(db.Detail.Single().OwnerId!=8||db.Detail.Single().Amount!=57)return 1;
                        if(db.Note.Any(row=>row.OwnerId!=null))return 2;
                        db.Note.Insert(new(new(4),8));
                        return 0;
                    }
                    public static bool Removed(Db db)=>!db.Owner.Any()&&!db.Node.Any()&&!db.Detail.Any()&&!db.Line.Any()&&!db.Part.Any()
                        &&db.Note.Count()==3&&db.Note.All(n=>n.OwnerId==null)&&db.Pair.Single().LeftId==null&&db.Pair.Single().RightId==null;
                    public static int Remove(Db db){
                        if(db.Detail.Single().OwnerId!=8||db.Note.Single(row=>row.Id==4).OwnerId!=8)return 4;
                        if(db.Line.Single().OwnerId!=8||db.Part.Single().OwnerId!=8)return 8;
                        db.Owner.Delete(new(8));
                        if(db.Line.Any()||db.Part.Any())return 9;
                        if(db.Detail.Any()||db.Note.Count()!=3||db.Note.Any(row=>row.OwnerId!=null))return 5;
                        return 0;
                    }
                }
            }
            namespace Actions.Tables{
                public partial struct Owner{[Key]public partial int Id{get;}}
                public partial struct Detail{
                    [Key]public partial int Id{get;}
                    [ForeignKey<Owner>(OnDelete=ForeignKeyAction.Cascade,OnUpdate=ForeignKeyAction.Cascade)]public partial int OwnerId{get;}
                    public partial int Amount{get;}
                }
                public partial struct Node{
                    [Key]public partial int Id{get;}
                    [ForeignKey<Node>(Parent="Superior",Children="Subordinates",OnDelete=ForeignKeyAction.Cascade)]public partial int? ParentId{get;}
                }
                public partial struct Pair{
                    [Key]public partial int Id{get;}
                    [ForeignKey<Owner>(Name="Left",OnDelete=ForeignKeyAction.SetNull,OnUpdate=ForeignKeyAction.Cascade)]public partial int? LeftId{get;}
                    [ForeignKey<Owner>(Name="Right",OnDelete=ForeignKeyAction.SetNull,OnUpdate=ForeignKeyAction.Cascade)]public partial int? RightId{get;}
                }
                public partial struct Line{
                    [Key][ForeignKey<Owner>(OnDelete=ForeignKeyAction.Cascade,OnUpdate=ForeignKeyAction.Cascade)]public partial int OwnerId{get;}
                    [Key]public partial int Number{get;}
                    public partial int Amount{get;}
                }
                public partial struct Part{
                    [Key]public partial int Id{get;}
                    [ForeignKey<Line>(nameof(Line.Number),OnDelete=ForeignKeyAction.Cascade)]public partial int Number{get;}
                    [ForeignKey<Line>(nameof(Line.OwnerId),OnUpdate=ForeignKeyAction.Cascade)]public partial int OwnerId{get;}
                }
                public partial struct Note{
                    [Key]public partial int Id{get;}
                    [ForeignKey<Owner>(OnDelete=ForeignKeyAction.SetNull,OnUpdate=ForeignKeyAction.SetNull)]public partial int? OwnerId{get;}
                }
            }
            """;
        var compiler=new RuntimeCompiler();
        using var compiled=compiler.Compile(new("1",[new("Actions.cs",source)],[]));
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(item=>item.Severity=="Error")));
        var context=new AssemblyLoadContext("Actions_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
            var options=DatabaseContainerOptions.OnStorage(Path.Combine(root,"data")) with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,
                TemporaryDirectory=Path.Combine(root,"temp")};
            DatabaseContainer Open()=> (DatabaseContainer)Activator.CreateInstance(assembly.GetType("Actions.Db")!,options)!;
            var checks=assembly.GetType("Actions.Checks")!;
            var remove=CompiledFixtureCall.Bind(checks.GetMethod("Remove")!);
            using(var db=Open()){
                // 終了時の保存を省き、次のオープンではチェックポイント以降の WAL を再生させる。
                db.DiscardOnDispose=true;
                Assert.Equal(0,CompiledFixtureCall.Invoke(checks.GetMethod("Exercise")!,null,[db]));
                using(var transaction=db.BeginTransaction()){
                    Assert.Equal(0,remove.Invoke(null,[db]));
                }
            }
            using(var reopened=Open()){
                reopened.DiscardOnDispose=true;
                reopened.ValidateRelations();
                Assert.Equal(0,remove.Invoke(null,[reopened]));
            }
            using(var restored=Open()){
                Assert.True(Assert.IsType<bool>(CompiledFixtureCall.Invoke(checks.GetMethod("Removed")!,null,[restored])));
                restored.ValidateRelations();
            }
            using(var saved=Open()){
                Assert.True(Assert.IsType<bool>(CompiledFixtureCall.Invoke(checks.GetMethod("Removed")!,null,[saved])));
            }
        }finally{context.Unload();}
        var declarations=source[..source.IndexOf("public static class Checks",StringComparison.Ordinal)]+"}"+source[source.IndexOf("namespace Actions.Tables",StringComparison.Ordinal)..];
        foreach(var invalid in new[]{declarations.Replace("int? OwnerId","int OwnerId",StringComparison.Ordinal),
            declarations.Replace("Actions.Tables","Actions.Relations",StringComparison.Ordinal).Replace("int? OwnerId","int OwnerId",StringComparison.Ordinal).Replace("SetNull","Cascade",StringComparison.Ordinal)}){
            using var rejected=compiler.Compile(new("2",[new("Actions.cs",invalid)],[]));
            Assert.Contains(rejected.Result.Diagnostics,item=>item.Code=="SDB015"&&item.Severity=="Error");
        }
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
    [Fact]
    public void TableViewsKeepRepeatedRowsAcrossOperators(){
        const string source="""
            using System.Collections.Generic;
            using System.Linq;
            using Seamless.Database;
            namespace Repeated{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
                public static class Fixture{
                    public static void Seed(Db db){
                        db.Child.Insert(new(new(1),7));
                        db.Child.Insert(new(new(2),7));
                        db.Parent.Insert(new(new(7),20));
                    }
                    private static int Offset=>1;
                    public readonly record struct Reading(int Value);
                    extension(Db.IReader q){
                        public IEnumerable<Reading> PrivateView=>q.Child.Select(c=>new Reading(c.Owner+Offset));
                        public IEnumerable<Reading> Filtered=>q.Child.Where(c=>c.Owner==7).Select(c=>new Reading(c.Owner));
                        public IEnumerable<Reading> Joined=>q.Child.Join(q.Parent,c=>c.Owner,p=>p.Id,(c,p)=>new Reading(p.Value));
                        public IEnumerable<Reading> Left=>q.Child.LeftJoin(q.Parent,c=>c.Owner,p=>p.Id,(c,p)=>new Reading(p.Value));
                        public IEnumerable<Reading> Right=>q.Parent.RightJoin(q.Child,p=>p.Id,c=>c.Owner,(p,c)=>new Reading(p.Value));
                        public IEnumerable<Reading> Many=>q.Child.SelectMany(c=>q.Parent,(c,p)=>new Reading(p.Value));
                        public IEnumerable<Reading> Grouped=>q.Child.GroupBy(c=>c.Owner).Select(g=>new Reading(g.Count()));
                        public IEnumerable<Reading> Unique=>q.Child.Select(c=>new Reading(c.Owner)).Distinct();
                    }
                }
            }
            namespace Repeated.Tables{
                public partial struct Parent{[Key]public partial int Id{get;}public partial int Value{get;}}
                public partial struct Child{[Key]public partial int Id{get;}public partial int Owner{get;}}
            }
            """;
        using var compiled=new RuntimeCompiler().Compile(new("1",[new("Repeated.cs",source)],[]));
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(d=>d.Severity=="Error")));
        Assert.Contains(compiled.Result.Diagnostics,d=>d.Code=="FLINQ011"&&d.Severity=="Info"&&d.Message.Contains("PrivateView")&&d.Message.Contains("Offset"));
        var context=new AssemblyLoadContext("Repeated_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType("Repeated.Db")!,BenchmarkOptions())!;
            CompiledFixtureCall.Invoke(assembly.GetType("Repeated.Fixture")!.GetMethod("Seed")!,null,[db]);
            void Check(string name,params int[] expected){
                using var result=Assert.Single(db.Queries,q=>q.Name==name).Execute(db);
                var route=result.Value!.GetType();
                if(name!="PrivateView"){Assert.True(route.IsGenericType&&route.GetGenericTypeDefinition().FullName=="Seamless.Linq.ValueEnumerable`2",$"{name}: {route}");}
                var rows=((System.Collections.IEnumerable)result.Value).Cast<object>();
                Assert.Equal(expected,rows.Select(row=>(int)CompiledFixtureCall.GetValue(row.GetType().GetProperty("Value")!,row)!));
            }
            Check("PrivateView",8,8);
            Check("Filtered",7,7);
            Check("Joined",20,20);
            Check("Left",20,20);
            Check("Right",20,20);
            Check("Many",20,20);
            Check("Grouped",2);
            Check("Unique",7);
        }finally{context.Unload();}
    }
    [Fact]
    public void OnlyCompleteDirectCompositeKeysCanUseTheParentIndex(){
        const string source="""
            using System.Linq;
            using System.Collections.Generic;
            using Seamless.Database;
            namespace Composite{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
                public static class Fixture{
                    public static void Seed(Db db){
                        foreach(var text in new[]{"短",new string('長',200)}){
                            db.Named.Insert(new(new(text),99));
                            if(!db.Named.TryGetValue(new(text),out var value)||value.Amount!=99||db.Named.TryGetValue(new(text+"外"),out _)){
                                throw new System.InvalidOperationException("文字列キーの検索結果が一致しません。");
                            }
                        }
                        db.Parent.Insert(new(new(7,1),10));
                        db.Parent.Insert(new(new(7,2),20));
                        db.Child.Insert(new(new(1),7,2));
                        db.Child.Insert(new(new(2),7,2));
                        db.Child.Insert(new(new(3),7,3));
                    }
                    public readonly record struct Result(int Amount);
                    extension(Db.IReader q){
                        public IEnumerable<Result> Reversed=>q.Child.Join(q.Parent,c=>new{B=c.Y,A=c.X},p=>new{p.B,p.A},(c,p)=>new Result(p.Amount));
                        public IEnumerable<Result> Tuple=>q.Child.Join(q.Parent,c=>(c.Y,c.X),p=>(p.B,p.A),(c,p)=>new Result(p.Amount));
                        public IEnumerable<Result> Partial=>q.Child.Join(q.Parent,c=>c.X,p=>p.A,(c,p)=>new Result(p.Amount));
                        public IEnumerable<Result> Repeated=>q.Child.Join(q.Parent,c=>(c.X,c.X),p=>(p.A,p.A),(c,p)=>new Result(p.Amount));
                        public IEnumerable<Result> Computed=>q.Child.Join(q.Parent,c=>(c.X,c.Y-1),p=>(p.A,p.B),(c,p)=>new Result(p.Amount));
                        public IEnumerable<Result> Converted=>q.Child.Join(q.Parent,c=>((long)c.X,c.Y),p=>((long)p.A,p.B),(c,p)=>new Result(p.Amount));
                    }
                }
            }
            namespace Composite.Tables{
                public partial struct Named{[Key]public partial string Text{get;}public partial int Amount{get;}}
                public partial struct Parent{[Key]public partial int A{get;}[Key]public partial int B{get;}public partial int Amount{get;}}
                public partial struct Child{[Key]public partial int Id{get;}public partial int X{get;}public partial int Y{get;}}
            }
            """;
        using var compiled=new RuntimeCompiler().Compile(new("1",[new("Composite.cs",source)],[]));
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(d=>d.Severity=="Error")));
        var context=new AssemblyLoadContext("Keys_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType("Composite.Db")!,BenchmarkOptions())!;
            CompiledFixtureCall.Invoke(assembly.GetType("Composite.Fixture")!.GetMethod("Seed")!,null,[db]);
            void Check(string name,bool eligible,params int[] expected){
                var query=Assert.Single(db.Queries,q=>q.Name==name);
                var sites=query.GetCalibrationSites!();
                Assert.True(sites.Length==(eligible?1:0),$"{name}: {sites.Length}");
                using var probe=eligible?ImportedJoinComparison.Begin(sites[0].Site,ImportedJoinComparisonMode.PrimaryKey):null;
                using var result=query.Execute(db);
                var rows=((System.Collections.IEnumerable)result.Value!).Cast<object>();
                Assert.Equal(expected,rows.Select(row=>(int)CompiledFixtureCall.GetValue(row.GetType().GetProperty("Amount")!,row)!).Order());
                if(eligible){Assert.Equal(ImportedJoinLookupRoute.PrimaryKey,probe!.ActualRoute);}
            }
            Check("Reversed",true,20,20);
            Check("Tuple",true,20,20);
            Check("Partial",false,10,10,10,20,20,20);
            Check("Repeated",false,10,10,10,20,20,20);
            Check("Computed",false,10,10,20);
            Check("Converted",false,20,20);
        }finally{context.Unload();}
    }
    [Fact]
    public void OnlyKeyPreservingNaturalJoinCanSkipDeduplication(){
        const string source="""
            using Seamless.Database;
            namespace Pairs{
                internal static partial class DatabaseGenerator;
                public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);
                public static class Fixture{
                    public static void Seed(Db db){
                        db.Child=new(new Relations.Child[]{new(new(1,1),7),new(new(1,2),7),new(new(2,1),7)});
                        db.Parent=new(new Relations.Parent[]{new(new(7),20)});
                    }
                }
            }
            namespace Pairs.Relations{
                public partial struct Parent{[Key]public partial int Owner{get;}public partial int Price{get;}}
                public partial struct Child{[Key]public partial int A{get;}[Key]public partial int B{get;}public partial int Owner{get;}}
            }
            """;
        const string rel="""
            Full
                Child
                join Parent
                project A, B, Owner, Price
            Partial
                Child
                join Parent
                project A, Owner, Price
            """;
        var input=new SourceSnapshot("1",[new("Tables.cs",source),new("Joins.rel",rel)],[]);
        var compiler=new RuntimeCompiler();
        using var compiled=compiler.Compile(input);
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(d=>d.Severity=="Error")));
        var context=new AssemblyLoadContext("JoinProof_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType("Pairs.Db")!,BenchmarkOptions())!;
            CompiledFixtureCall.Invoke(assembly.GetType("Pairs.Fixture")!.GetMethod("Seed")!,null,[db]);
            int Count(string name){
                using var result=Assert.Single(db.Queries,q=>q.Name==name).Execute(db);
                return ((System.Collections.IEnumerable)result.Value!).Cast<object>().Count();
            }
            Assert.Equal(3,Count("Full"));
            Assert.Equal(2,Count("Partial"));
        }finally{context.Unload();}
        var code=string.Join("\n",compiler.GenerateSources(input).Where(file=>file.Kind=="FLinq").Select(file=>file.Text));
        Assert.Contains("HashSetSlim<global::Pairs.Views.Partial>",code,StringComparison.Ordinal);
        Assert.DoesNotContain("HashSetSlim<global::Pairs.Views.Full>",code,StringComparison.Ordinal);
    }
    private static DatabaseContainerOptions BenchmarkOptions(){
        var large=Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_MEMORY") switch{
            null or "Standard"=>false,
            "Large"=>true,
            _=>throw new ArgumentException("SEAMLESS_SCHEMA_MEMORY は Standard または Large を指定してください。")
        };
        return DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,
            ManagedMemoryLimitBytes=large?8L<<30:1L<<30,TransactionMemoryLimit=large?512L<<20:64L<<20,
            RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
            TemporaryDirectory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"))};
    }
    private static (string Size,int Rows) Scale(){
        var size=Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_SIZE")??"Demo";
        var rows=size switch{
            "Empty"=>0,"Minimal"=>1,"Demo"=>6,"Small"=>100,"Medium"=>1000,"Large"=>10000,"XLarge"=>100000,"Stress"=>1000000,
            "Custom" when int.TryParse(Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_ROWS"),out var custom)&&custom>=0=>custom,
            _=>throw new ArgumentException("規模または Custom の行数が不正です。")
        };
        return (size,rows);
    }
    [Theory]
    [InlineData("EdgeCase","Id0,Id1,Id2,Value")]
    [InlineData("Enterprise","受注番号,行番号,商品番号,数量,売価,取引先番号,拠点番号,受注日")]
    public void ThreeQueriesReturnTheSameRows(string name,string fields){
        var (size,count)=Scale();
        var columns=fields.Split(',');
        var files=new[]{"",".Seed",".Compare"}.Select(suffix=>new SourceFile(name+suffix+".cs",File.ReadAllText(PathOf(name+suffix)))).ToList();
        files.Add(new(name+".rel",File.ReadAllText(Path.ChangeExtension(PathOf(name),".rel"))));
        if(name=="Enterprise"&&Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_ONE_PARENT")=="1"){
            // 受注1件の子を複数にし、出荷先も同じ明細へ対応させる。主キーと結果の件数は保つ。
            files[1]=files[1] with{Text=files[1].Text
                .Replace("rows受注明細[index]=new(new(i,1),","rows受注明細[index]=new(new(1,i),",StringComparison.Ordinal)
                .Replace("rows出荷明細[index]=new(new(i,1),i,1,","rows出荷明細[index]=new(new(i,1),1,i,",StringComparison.Ordinal)};
            if(Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_JOIN_LIMIT") is not null){throw new ArgumentException("同じ親の比較と件数の絞り込みは別々に指定してください。");}
        }
        var expectedRows=count;
        if(Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_JOIN_LIMIT") is{} text){
            if(!int.TryParse(text,out var limit)||limit<1||limit>count){throw new ArgumentOutOfRangeException("SEAMLESS_SCHEMA_JOIN_LIMIT");}
            // 両側の表を全件保存したまま、結合前の子だけを絞る。各サンプルの番号は1から連続する。
            var column=name=="EdgeCase"?"Id0":"受注番号";
            var child=name=="EdgeCase"?"Child0":"受注明細";
            var filter=$".Where(x=>x.{column}<={limit})";
            files[2]=files[2] with{Text=files[2].Text
                .Replace("=>q.Denormalized.Select","=>q.Denormalized"+filter+".Select",StringComparison.Ordinal)
                .Replace($"=>q.Row.{child}.Join",$"=>q.Row.{child}"+filter+".Join",StringComparison.Ordinal)};
            files[^1]=files[^1] with{Text=files[^1].Text.Replace($"Relational.{child}",$"Relational.{child}\n    where {column} <= {limit}",StringComparison.Ordinal)};
            expectedRows=limit;
        }
        var diagnose=Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_JOIN_DIAGNOSTICS")=="1";
        if(diagnose){
            // 同じ値を返しながらキーを式にし、直接射影の一意性証明を使わない比較対象を同じ DB に置く。
            var original=files.Last().Text;
            var projected=name=="EdgeCase"?"Id0":"受注番号";
            var control=original.Replace("RelationRows","ControlRows",StringComparison.Ordinal)
                .Replace("project "+projected+",","project "+projected+" = "+projected+" + 0,",StringComparison.Ordinal);
            files[^1]=files.Last() with{Text=original.TrimEnd()+"\n"+control};
        }
        using var compiled=new RuntimeCompiler().Compile(new SourceSnapshot("1",[..files],[]));
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(item=>item.Severity=="Error")));
        var context=new AssemblyLoadContext("Compare_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            var options=BenchmarkOptions();
            using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType(name+".ApplicationDatabase")!,options)!;
            var prepare=CompiledFixtureCall.Bind(assembly.GetType(name+".SampleData")!.GetMethod("Prepare")!);
            foreach(var relational in new[]{false,true}){((Func<int>)prepare.Invoke(null,[db,relational,count,42])!)();}
            CompiledFixtureCall.Invoke(assembly.GetType(name+".Comparison")!.GetMethod("Materialize")!,null,[db]);
            var queries=new[]{Assert.Single(db.Queries,item=>item.Name=="FlatRows"),
                Assert.Single(db.Queries,item=>item.Name=="JoinedRows"),Assert.Single(db.Queries,item=>item.Name=="RelationRows")};
            if(diagnose){queries=[..queries,Assert.Single(db.Queries,item=>item.Name=="ControlRows")];}
            string[]? expected=null;
            void Check(object[] rows){
                Assert.Equal(expectedRows,rows.Length);
                if(rows.Length!=0){
                    var getters=columns.Select(field=>CompiledFixtureCall.Bind(rows[0].GetType().GetProperty(field)!.GetMethod!)).ToArray();
                    var actual=rows.Select(row=>System.Text.Json.JsonSerializer.Serialize(getters.Select(get=>get.Invoke(row,[])).ToArray())).Order(StringComparer.Ordinal).ToArray();
                    expected??=actual;
                    Assert.Equal(expected,actual);
                }
            }
            var calibrate=Environment.GetEnvironmentVariable("SEAMLESS_SCHEMA_JOIN_CALIBRATION")=="1";
            if(calibrate&&count==0){throw new InvalidOperationException("空の表では結合方式を比較できません。");}
            if(calibrate||size=="Demo"){
                using(var flat=queries[0].Execute(db)){Check(((System.Collections.IEnumerable)flat.Value!).Cast<object>().ToArray());}
                foreach(var query in queries.Skip(1).Take(2)){
                    var site=Assert.Single(query.GetCalibrationSites!());
                    foreach(var mode in new[]{ImportedJoinComparisonMode.Hash,ImportedJoinComparisonMode.PrimaryKey}){
                        using var observation=ImportedJoinComparison.Begin(site.Site,mode);
                        using var result=query.Execute(db);
                        Check(((System.Collections.IEnumerable)result.Value!).Cast<object>().ToArray());
                        Assert.Equal(mode==ImportedJoinComparisonMode.Hash?ImportedJoinLookupRoute.HashComparison:ImportedJoinLookupRoute.PrimaryKey,observation.ActualRoute);
                    }
                    if(!calibrate){continue;}
                    var op=Assert.Single(db.公開ビューを校正する(query,default).Operators);
                    Assert.True(op.CalibrationId is not null,$"{name}.{query.Name} {op.UnavailableReason}");
                    var comparison=op.Comparison!;
                    Assert.Equal(expectedRows,comparison.Rows);
                    foreach(var trial in comparison.Trials){
                        output.WriteLine($"Trial {name} {query.Name} {trial.Iteration} {trial.Mode} {trial.Route} {trial.Milliseconds:F4} {trial.ThreadAllocatedBytes}");
                    }
                    using var automatic=ImportedJoinComparison.Begin(site.Site,ImportedJoinComparisonMode.Automatic);
                    using var profiler=global::Seamless.Execution.QueryProfiler.Begin();
                    object[] rows;
                    using(var selected=query.Execute(db)){rows=((System.Collections.IEnumerable)selected.Value!).Cast<object>().ToArray();}
                    var decision=Assert.Single(profiler.Complete().OptimizationDecisions!.Decisions,d=>d.Kind=="JoinLookup"&&d.Site==site.Site);
                    output.WriteLine($"Calibrated {name} {query.Name} {site.OperatorId} {op.CalibrationId} {automatic.ActualRoute} {decision.ActualRoute} {decision.Reason}");
                    Check(rows);
                    Assert.Equal(op.CalibrationId,decision.CalibrationId);
                    Assert.Equal(comparison.照合の結果!.ActualRoute,automatic.ActualRoute);
                }
            }
            for(var round=0;round<=(diagnose?12:3);round++){
                for(var step=0;step<queries.Length;step++){
                    var query=queries[(step+round)%queries.Length];
                    var start=System.Diagnostics.Stopwatch.GetTimestamp();
                    var allocated=GC.GetAllocatedBytesForCurrentThread();
                    object[] rows;
                    long opened=0;
                    using(var result=query.Execute(db)){
                        if(diagnose){opened=System.Diagnostics.Stopwatch.GetTimestamp();}
                        if(round==0){
                            var route=result.Value!.GetType();
                            output.WriteLine($"Route {name} {query.Name} {route.FullName}");
                            Assert.True(route.IsGenericType&&route.GetGenericTypeDefinition().FullName=="Seamless.Linq.ValueEnumerable`2",$"{name}.{query.Name}: {route}");
                        }
                        rows=((System.Collections.IEnumerable)result.Value!).Cast<object>().ToArray();
                    }
                    var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                    var time=System.Diagnostics.Stopwatch.GetElapsedTime(start);
                    if(diagnose&&round!=0){output.WriteLine($"Open {name} {round} {query.Name} {System.Diagnostics.Stopwatch.GetElapsedTime(start,opened).TotalMilliseconds:F4} ms");}
                    Check(rows);
                    if(round!=0){output.WriteLine($"{name} {size} round {round} {query.Name} {rows.Length} rows {time.TotalMilliseconds:F3} ms {bytes} bytes");}
                }
            }
        }finally{context.Unload();}
    }
    [Theory]
    [InlineData("EdgeCase","Id0,Id1,Id2,Value","Value")]
    [InlineData("Enterprise","受注番号,行番号,商品番号,数量,売価,取引先番号,拠点番号,受注日","数量")]
    public void WriteCostsPreserveAllRows(string name,string fields,string increment){
        var (size,count)=Scale();
        var columns=fields.Split(',');
        var index=Array.IndexOf(columns,increment);
        var files=new[]{"",".Seed",".Compare"}.Select(suffix=>new SourceFile(name+suffix+".cs",File.ReadAllText(PathOf(name+suffix)))).ToList();
        files.Add(new(name+".rel",File.ReadAllText(Path.ChangeExtension(PathOf(name),".rel"))));
        using var compiled=new RuntimeCompiler().Compile(new SourceSnapshot("1",[..files],[]));
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(item=>item.Severity=="Error")));
        var context=new AssemblyLoadContext("Write_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            var compare=assembly.GetType(name+".Comparison")!;
            var prepare=CompiledFixtureCall.Bind(assembly.GetType(name+".SampleData")!.GetMethod("Prepare")!);
            var materialize=CompiledFixtureCall.Bind(compare.GetMethod("Materialize")!);
            var changes=CompiledFixtureCall.Bind(compare.GetMethod("Changes",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!);
            string[] operations=["FlatUpdate","JoinedUpdate","RelationUpdate"];
            for(var round=0;round<=3;round++){
                var options=BenchmarkOptions();
                using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType(name+".ApplicationDatabase")!,options)!;
                foreach(var relational in new[]{false,true}){((Func<int>)prepare.Invoke(null,[db,relational,count,42])!)();}
                var actions=(Action[])changes.Invoke(null,[db])!;
                void Measure(string operation,Action work){
                    var start=System.Diagnostics.Stopwatch.GetTimestamp();
                    var allocated=GC.GetAllocatedBytesForCurrentThread();
                    work();
                    var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                    var time=System.Diagnostics.Stopwatch.GetElapsedTime(start);
                    if(round!=0){output.WriteLine($"{name} {size} round {round} {operation} {count} rows {time.TotalMilliseconds:F3} ms {bytes} bytes");}
                }
                string[] Read(string query,bool add=false){
                    using var result=Assert.Single(db.Queries,q=>q.Name==query).Execute(db);
                    CompiledFixtureCall.BoundCall[]? getters=null;
                    var values=((System.Collections.IEnumerable)result.Value!).Cast<object>().Select(row=>{
                        getters??=columns.Select(field=>CompiledFixtureCall.Bind(row.GetType().GetProperty(field)!.GetMethod!)).ToArray();
                        var rowValues=getters.Select(get=>get.Invoke(row,[])).ToArray();
                        if(add){rowValues[index]=(int)rowValues[index]!+1;}
                        return System.Text.Json.JsonSerializer.Serialize(rowValues);
                    }).Order(StringComparer.Ordinal).ToArray();
                    Assert.Equal(count,values.Length);
                    return values;
                }
                object?[] input=[db];
                Measure("Materialize",()=>materialize.Invoke(null,input));
                Assert.Equal(Read("JoinedRows"),Read("FlatRows"));
                var expected=Read("JoinedRows",true);
                for(var step=0;step<actions.Length;step++){
                    var slot=(step+round)%actions.Length;
                    Measure(operations[slot],actions[slot]);
                }
                db.ValidateRelations();
                foreach(var query in new[]{"FlatRows","JoinedRows","RelationRows"}){Assert.Equal(expected,Read(query));}
            }
        }finally{context.Unload();}
    }
    [Theory]
    [InlineData("EdgeCase",9)]
    [InlineData("Enterprise",14)]
    public void BothWorldsCompileAndStoreEquivalentRows(string name,int count){
        var (size,rows)=Scale();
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
                var options=BenchmarkOptions();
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
    /// <summary>TpcE は Table だけの1組なので、2組の比較には入れず、表の数・外部キー・データだけを確かめる。</summary>
    [Fact]
    public void TpcETablesCompileAndKeepForeignKeys(){
        var definition=new Definition("bench","TpcE",DefinitionKind.Database,"TpcE.ApplicationDatabase","",new("1",[new("TpcE.cs",File.ReadAllText(PathOf("TpcE")))],[]));
        using var compiled=new RuntimeCompiler().Compile(definition.Source with{Files=[..definition.Source.Files,new("Seed.cs",File.ReadAllText(PathOf("TpcE.Seed")))]});
        Assert.True(compiled.AssemblyBytes.Length>0,string.Join(Environment.NewLine,compiled.Result.Diagnostics.Where(item=>item.Severity=="Error")));
        var tables=Seamless.Management.DatabaseDesigner.ReadRelationshipModel(definition).Tables;
        Assert.Equal(33,tables.Count);
        Assert.All(tables,table=>Assert.Equal("dbo",table.Schema));
        // 外部キーは列で数えて49。2列で1本の HOLDING から HOLDING_SUMMARY への参照があるので、48本になる。
        Assert.Equal(48,tables.Sum(table=>table.ForeignKeys.Length));
        Assert.Equal(49,tables.Sum(table=>table.ForeignKeys.Sum(key=>key.Columns.Length)));
        var context=new AssemblyLoadContext("TpcE_"+Guid.NewGuid(),true);
        try{
            var assembly=context.LoadFromStream(new MemoryStream(compiled.AssemblyBytes));
            var prepare=CompiledFixtureCall.Bind(assembly.GetType("TpcE.SampleData")!.GetMethod("Prepare")!);
            Dictionary<string,Dictionary<string,object?>[]> Load(){
                using var db=(DatabaseContainer)Activator.CreateInstance(assembly.GetType("TpcE.ApplicationDatabase")!,BenchmarkOptions())!;
                var loaded=((Func<int>)prepare.Invoke(null,[db,42])!)();
                db.ValidateRelations();
                var schema=CompiledFixtureCall.GetValue(db.GetType().GetProperty("dbo")!,db)!;
                var result=new Dictionary<string,Dictionary<string,object?>[]>();
                foreach(var table in tables){
                    var collection=(System.Collections.IEnumerable)CompiledFixtureCall.GetValue(schema.GetType().GetProperty(table.Name)!,schema)!;
                    var rowType=collection.GetType().GetGenericArguments()[^1];
                    var getters=table.Columns.Select(column=>(column.Name,Get:CompiledFixtureCall.Bind(rowType.GetProperty(column.Name)!.GetMethod!))).ToArray();
                    result.Add(table.Name,collection.Cast<object>().Select(row=>getters.ToDictionary(getter=>getter.Name,getter=>getter.Get.Invoke(row,[]))).ToArray());
                }
                Assert.Equal(loaded,result.Values.Sum(rows=>rows.Length));
                return result;
            }
            var data=Load();
            output.WriteLine(string.Join(", ",data.Select(table=>table.Key+" "+table.Value.Length)));
            Assert.All(data,table=>Assert.NotEmpty(table.Value));
            // 桁つき小数と Bit は公開の値を JSON に書けないので、文字にしてから比べる。
            static object? Comparable(object? value)=>value is null or byte[]?value:Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture);
            static string Values(Dictionary<string,object?> row,IEnumerable<string> columns)=>System.Text.Json.JsonSerializer.Serialize(columns.Select(column=>Comparable(row[column])).ToArray());
            foreach(var table in tables){
                foreach(var key in table.ForeignKeys){
                    var parent=Assert.Single(tables,item=>item.Path==key.ReferencedTable);
                    var parents=data[parent.Name].Select(row=>Values(row,key.ReferencedColumns)).ToHashSet();
                    Assert.All(data[table.Name],row=>Assert.Contains(Values(row,key.Columns),parents));
                }
            }
            string[] Rows(Dictionary<string,Dictionary<string,object?>[]> source)=>source.SelectMany(table=>table.Value.Select(row=>table.Key+Values(row,row.Keys))).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(Rows(data),Rows(Load()));
        }finally{context.Unload();}
    }
}
