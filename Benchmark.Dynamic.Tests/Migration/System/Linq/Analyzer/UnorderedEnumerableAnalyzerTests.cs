using InlineDataAttribute=Benchmark.Dynamic.Worker.RegressionDataAttribute;
using Seamless.Collections;
using Seamless.Collections.Partitioned;
using FactAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using TheoryAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

using Seamless.Linq.Analyzers;

namespace Test.System.Linq.Analyzer;

[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class UnorderedEnumerableAnalyzerTests {
    [Fact]
    public async Task NamedSourceFollowsParameterAcrossCallsAndLocalAssignments(){
        var diagnostics=await Analyze("""
            class C {
                int Direct(Seamless.Collections.ISet<int> rows)=>global::System.Linq.Enumerable.First(predicate:x=>x>0,source:rows);
                int ViaLocal(Seamless.Collections.ISet<int> rows){
                    IEnumerable<int> values=[];
                    values=global::System.Linq.Enumerable.Where(predicate:x=>x>0,source:rows);
                    return values.Last();
                }
                int Ordered(Seamless.Collections.ISet<int> rows){
                    IEnumerable<int> values=[];
                    int result=values.First();
                    values=rows;
                    return result;
                }
            }
            """);
        Assert.Equal(2,diagnostics.Length);
        Assert.All(diagnostics,diagnostic=>Assert.Equal("SEAMLINQ001",diagnostic.Id));
    }

    [Fact]
    public async Task DirectChainAndLocalAreRejected(){
        var diagnostics=await Analyze("""
            class C {
                int Direct(Seamless.Collections.Partitioned.HashSet<int> source)=>source.Where(x=>x>0).First();
                int Local(Seamless.Collections.Partitioned.HashSet<int> source){var values=source.Where(x=>x>0);return values.Last();}
            }
            """);
        Assert.Equal(2,diagnostics.Count(diagnostic=>diagnostic.Id=="SEAMLINQ001"));
    }

    [Fact]
    public async Task FullRowTablePreservesUnorderedOriginAcrossSchemaProperty(){
        var diagnostics=await Analyze("""
            abstract class Schema {
                protected abstract Seamless.Database.Table<int> Read();
                public Seamless.Database.Table<int> Rows=>Read();
                int FirstRow()=>Rows.First();
                IEnumerable<int> Lost()=>Rows;
                IEnumerable<int> Explicit()=>Rows.AsEnumerable();
                void Change(){
                    Rows.UpdateRange(global::System.Linq.Enumerable.Where(Rows,x=>x>0),x=>x+1);
                    Rows.DeleteRange(global::System.Linq.Enumerable.Where(Rows,x=>x<0));
                }
            }
            """);
        Assert.Equal(2,diagnostics.Length);
        Assert.Contains(diagnostics,item=>item.Id=="SEAMLINQ001"&&item.GetMessage().Contains("First"));
        Assert.Contains(diagnostics,item=>item.Id=="SEAMLINQ002"&&item.GetMessage().Contains("Lost"));
    }

    [Fact]
    public async Task PersistedAppendIsAllowedAndLinqAppendRequiresOrder(){
        var diagnostics=await Analyze("""
            namespace Seamless.Collections.Persisted {
                public sealed class Set<T>:IEnumerable<T> {
                    public void Append(T item){}
                    public IEnumerator<T> GetEnumerator()=>throw null!;
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>GetEnumerator();
                }
            }
            class C {
                void Write(Seamless.Collections.Persisted.Set<int> source)=>source.Append(41);
                void Sequence(Seamless.Collections.Persisted.Set<int> source)=>global::System.Linq.Enumerable.Append(source,41);
            }
            """);
        var diagnostic=Assert.Single(diagnostics);
        Assert.Equal("SEAMLINQ001",diagnostic.Id);
        Assert.Equal("global::System.Linq.Enumerable.Append(source,41)",diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));
    }

    [Fact]
    public async Task ExplicitAsEnumerableOptsIntoOrder(){
        var diagnostics=await Analyze("""
            class C {
                int M(Seamless.Collections.Partitioned.HashSet<int> source)=>source.AsEnumerable().First();
            }
            """);
        Assert.DoesNotContain(diagnostics,diagnostic=>diagnostic.Id is "SEAMLINQ001" or "SEAMLINQ002");
    }

    [Fact]
    public async Task AttributePropagatesAcrossBoundary(){
        var diagnostics=await Analyze("""
            class C {
                [return:UnorderedEnumerable]
                IEnumerable<int> Pass([UnorderedEnumerable] IEnumerable<int> source)=>source;
                int M(Seamless.Collections.Partitioned.HashSet<int> source)=>Pass(source).First();
            }
            """);
        Assert.Contains(diagnostics,diagnostic=>diagnostic.Id=="SEAMLINQ001");
        Assert.DoesNotContain(diagnostics,diagnostic=>diagnostic.Id=="SEAMLINQ002");
    }

    [Fact]
    public async Task UnannotatedBoundaryIsRejected(){
        var diagnostics=await Analyze("""
            class C {
                IEnumerable<int> Pass(IEnumerable<int> source)=>source;
                IEnumerable<int> M(Seamless.Collections.Partitioned.HashSet<int> source)=>Pass(source);
            }
            """);
        Assert.Contains(diagnostics,diagnostic=>diagnostic.Id=="SEAMLINQ002");
    }

    [Fact]
    public async Task RelationTypesPreserveOriginAcrossReturnsArgumentsAndMembers(){
        var diagnostics=await Analyze("""
            class C{
                private Seamless.Collections.ISet<int> field=null!;
                public Seamless.Collections.ISet<int> Property{get;set;}=null!;
                Seamless.Collections.ISet<int> Pass(Seamless.Collections.ISet<int> source){this.field=source;this.Property=source;return source;}
                int Ordered(Seamless.Collections.ISet<int> source)=>Pass(source).First();
                IEnumerable<int> Escapes(Seamless.Collections.ISet<int> source)=>source;
            }
            """);
        Assert.Equal(1,diagnostics.Count(diagnostic=>diagnostic.Id=="SEAMLINQ001"));
        Assert.Equal(1,diagnostics.Count(diagnostic=>diagnostic.Id=="SEAMLINQ002"));
        Assert.Contains(diagnostics,diagnostic=>diagnostic.Id=="SEAMLINQ002"&&diagnostic.GetMessage().Contains("Escapes"));
    }

    // 決まりは Document/refactoring-designs/20261224-素直なCSharpへの変換.md の「行の重複と戻り値の型」。
    // DB のビュー・表を返す関数が返す IEnumerable<行> は、重なりうる行の集まりで、並び順を約束しない。
    [Fact]
    public async Task DatabaseRowsMemberMayReturnUnorderedRowsAndTheirConcat(){
        var diagnostics=await AnalyzeQueries("""
            public IEnumerable<Row> UnionAllRows=>
                global::System.Linq.Enumerable.Concat(
                    global::System.Linq.Enumerable.Select(q.Database.Customers,x1=>new Row(x1.Id)),
                    global::System.Linq.Enumerable.Select(q.Database.Orders,x2=>new Row(x2.Id)));
            public IEnumerable<Row> Three=>
                global::System.Linq.Enumerable.Concat(
                    global::System.Linq.Enumerable.Concat(
                        global::System.Linq.Enumerable.Select(q.Customers,x=>new Row(x.Id)),
                        global::System.Linq.Enumerable.Select(q.Orders,x=>new Row(x.Id))),
                    global::System.Linq.Enumerable.Select(q.Customers,x=>new Row(x.Id)));
            public IEnumerable<Row> Nested=>
                global::System.Linq.Enumerable.Concat(
                    global::System.Linq.Enumerable.Select(q.Customers,x=>new Row(x.Id)),
                    global::System.Linq.Enumerable.Concat(
                        global::System.Linq.Enumerable.Select(q.Orders,x=>new Row(x.Id)),
                        global::System.Linq.Enumerable.Select(q.Customers,x=>new Row(x.Id))));
            public IEnumerable<Row> Projected=>
                global::System.Linq.Enumerable.Select(
                    global::System.Linq.Enumerable.Where(global::System.Linq.Enumerable.Concat(q.Customers,q.Orders),x=>x.Id>1),
                    x=>new Row(x.Id));
            public IEnumerable<Row> Selected=>global::System.Linq.Enumerable.Select(q.Customers,x=>new Row(x.Id));
            public IEnumerable<Row> Getter{get{return global::System.Linq.Enumerable.Concat(q.Customers,q.Orders);}}
            public IEnumerable<Row> From(int minimum){
                if(minimum<0){return global::System.Linq.Enumerable.Select(q.Customers,x=>new Row(x.Id));}
                return minimum==0?q.Orders:global::System.Linq.Enumerable.Concat(q.Customers,q.Orders);
            }
            """);
        Assert.True(diagnostics.IsEmpty,string.Join(Environment.NewLine,diagnostics));
    }

    [Fact]
    public async Task DatabaseRowsMemberStillRejectsOrderDependentOperations(){
        Assert.Equal(["SEAMLINQ001:First"],Shape(await AnalyzeQueries("""
            public IEnumerable<Row> Rows=>global::System.Linq.Enumerable.Where(q.Customers,x=>x.Id==q.Orders.First().Id);
            """)));
        Assert.Equal(["SEAMLINQ001:Take"],Shape(await AnalyzeQueries("""
            public IEnumerable<Row> Rows=>global::System.Linq.Enumerable.Take(q.Customers,2);
            """)));
        Assert.Equal(["SEAMLINQ001:OrderBy"],Shape(await AnalyzeQueries("""
            public IEnumerable<Row> Rows=>global::System.Linq.Enumerable.OrderBy(q.Customers,x=>x.Id);
            """)));
        // Concat をそのまま返さず、順序依存演算へ渡すときは、Concat も今までどおり止める。
        Assert.Equal(["SEAMLINQ001:Concat","SEAMLINQ001:Take"],Shape(await AnalyzeQueries("""
            public IEnumerable<Row> Rows=>global::System.Linq.Enumerable.Take(global::System.Linq.Enumerable.Concat(q.Customers,q.Orders),2);
            """)));
        Assert.Equal(["SEAMLINQ001:Concat","SEAMLINQ001:First"],Shape(await AnalyzeQueries("""
            public IEnumerable<Row> Rows{get{
                var all=global::System.Linq.Enumerable.Concat(q.Customers,q.Orders);
                var first=all.First();
                return global::System.Linq.Enumerable.Where(q.Customers,x=>x.Id==first.Id);
            }}
            """)));
        Assert.Equal(["SEAMLINQ001:Concat"],Shape(await AnalyzeQueries("""
            public IEnumerable<Row> Rows=>global::System.Linq.Enumerable.Where(q.Customers,x=>global::System.Linq.Enumerable.Concat(q.Customers,q.Orders).Count()>x.Id);
            """)));
    }

    [Fact]
    public async Task LambdasAndLocalFunctionsInsideADatabaseRowsMemberAreNotTheMember(){
        // 本体の中のラムダとローカル関数は、行の型を返しても、ビューがそのまま返す並びではない。
        Assert.Equal(["SEAMLINQ001:Concat","SEAMLINQ002:"],Shape(await AnalyzeQueries("""
            public IEnumerable<Row> Rows=>global::System.Linq.Enumerable.SelectMany(q.Customers,x=>global::System.Linq.Enumerable.Concat(q.Customers,q.Orders));
            """)));
        Assert.Equal(["SEAMLINQ001:Concat","SEAMLINQ002:Local"],Shape(await AnalyzeQueries("""
            public IEnumerable<Row> Rows{get{
                return Local();
                IEnumerable<Row> Local()=>global::System.Linq.Enumerable.Concat(q.Customers,q.Orders);
            }}
            """)));
    }

    [Fact]
    public async Task OnlyDatabaseRowsMembersReturnUnorderedRowsWithoutAnAnnotation(){
        // 行ではない値の並びは、DB の読み取り口の拡張メンバーでもプロパティ・スカラー関数なので、許す形に入らない。
        Assert.Equal(["SEAMLINQ002:get_Numbers"],Shape(await AnalyzeQueries("""
            public IEnumerable<int> Numbers=>global::System.Linq.Enumerable.Select(q.Customers,x=>x.Id);
            """)));
        Assert.Equal(["SEAMLINQ001:Concat","SEAMLINQ002:get_Rows"],Shape(await AnalyzeQueries("","""
            public sealed class Plain(Catalog.IReader q){
                public IEnumerable<Row> Rows=>global::System.Linq.Enumerable.Concat(q.Customers,q.Orders);
            }
            """)));
        Assert.Equal(["SEAMLINQ001:Concat","SEAMLINQ002:get_Joined"],Shape(await AnalyzeQueries("","""
            public interface IOther{Seamless.Collections.ISet<Row> Rows{get;}}
            public static class OtherQueries{extension(IOther other){
                public IEnumerable<Row> Joined=>global::System.Linq.Enumerable.Concat(other.Rows,other.Rows);
            }}
            """)));
    }

    [Fact]
    public async Task DatabaseRowsStayUnorderedWhereTheyAreUsed(){
        const string members="""
            public IEnumerable<Row> Rows=>global::System.Linq.Enumerable.Concat(q.Customers,q.Orders);
            public IEnumerable<Row> From(int minimum)=>global::System.Linq.Enumerable.Where(q.Customers,x=>x.Id>=minimum);
            """;
        Assert.Equal(["SEAMLINQ001:First","SEAMLINQ001:First","SEAMLINQ001:Last","SEAMLINQ002:Escapes","SEAMLINQ002:rows"],Shape(await AnalyzeQueries(members,"""
            public static class Uses{
                static Row Property(Catalog.IReader q)=>q.Rows.First();
                static Row Function(Catalog.IReader q)=>q.From(1).Where(x=>x.Id>2).First();
                static Row Local(Catalog.IReader q){var rows=q.Rows;return rows.Last();}
                static IEnumerable<Row> Escapes(Catalog.IReader q)=>q.Rows;
                static int Read(IEnumerable<Row> rows)=>0;
                static int Argument(Catalog.IReader q)=>Read(q.Rows);
                static Row Explicit(Catalog.IReader q)=>q.Rows.AsEnumerable().First();
                static int Count(Catalog.IReader q)=>q.Rows.Count();
            }
            """)));
        // ビューの中から別のビューを読んで、そのまま返せる。
        Assert.Empty(await AnalyzeQueries(members+"public IEnumerable<Row> Again=>global::System.Linq.Enumerable.Concat(q.Rows,q.From(3));"));
    }

    [Fact]
    public async Task ConcatIsUnorderedWhenOnlyTheSecondInputIsUnordered(){
        Assert.Equal(["SEAMLINQ001:First","SEAMLINQ002:Escapes"],Shape(await Analyze("""
            class C{
                int Last(List<int> list,Seamless.Collections.ISet<int> set)=>global::System.Linq.Enumerable.Concat(list,set).First();
                IEnumerable<int> Escapes(List<int> list,Seamless.Collections.ISet<int> set)=>global::System.Linq.Enumerable.Concat(list,set);
                int Ordered(List<int> list)=>global::System.Linq.Enumerable.Concat(list,list).First();
            }
            """)));
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeQueries(string members,string others="")=>Analyze("""
        namespace Sample{
            public readonly record struct Row(int Id);
            public abstract class Catalog(Seamless.Database.DatabaseContainerOptions options):Seamless.Database.DatabaseContainer(options){
                public interface IReader{
                    IReader Database{get;}
                    Seamless.Collections.ISet<Row> Customers{get;}
                    Seamless.Collections.ISet<Row> Orders{get;}
                }
            }
            public static class CatalogQueries{extension(Catalog.IReader q){
        """+Environment.NewLine+members+Environment.NewLine+"}}"+Environment.NewLine+others+Environment.NewLine+"}");

    private static string[] Shape(ImmutableArray<Diagnostic> diagnostics)=>diagnostics
        .Select(static diagnostic=>diagnostic.Id+":"+diagnostic.GetMessage().Split('\'')[1]).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task ProjectAndSourceOptionsPreserveAnalyzerSelection(){
        const string body="class C{int M(Seamless.Collections.Partitioned.HashSet<int> source)=>source.First();}";
        Assert.Contains(await Analyze(body),diagnostic=>diagnostic.Id=="SEAMLINQ001"&&diagnostic.Severity==DiagnosticSeverity.Error);
        Assert.Empty(await Analyze(body,"false"));
        Assert.Empty(await Analyze(body,"false",""));
        Assert.Contains(await Analyze(body,"false","true"),diagnostic=>diagnostic.Id=="SEAMLINQ001"&&diagnostic.Severity==DiagnosticSeverity.Error);
        Assert.Empty(await Analyze(body,"true","false"));
    }

    private sealed class Options(string key,string? value):AnalyzerConfigOptions{
        public override bool TryGetValue(string name,out string result){
            if(name==key&&value is not null){result=value;return true;}
            result="";return false;
        }
    }
    internal sealed class OptionProvider(string? project,string? source):AnalyzerConfigOptionsProvider{
        public override AnalyzerConfigOptions GlobalOptions{get;}=new Options("build_property.SeamlessLinqAnalysis",project);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)=>new Options("build_metadata.Compile.SeamlessLinqAnalysis",source);
        public override AnalyzerConfigOptions GetOptions(AdditionalText text)=>new Options("",null);
    }
    private static async Task<ImmutableArray<Diagnostic>> Analyze(string body,string? project=null,string? sourceOption=null){
        var source="""
            global using System.Linq;
            global using System.Collections.Generic;
            global using Seamless.Linq;
            namespace Seamless.Linq {
                [System.AttributeUsage(System.AttributeTargets.Parameter|System.AttributeTargets.ReturnValue|System.AttributeTargets.Field|System.AttributeTargets.Property)]
                public sealed class UnorderedEnumerableAttribute:System.Attribute {}
            }
            namespace Seamless.Collections.Partitioned {
                public sealed class HashSet<T>:System.Collections.Generic.IEnumerable<T> {
                    public System.Collections.Generic.IEnumerator<T> GetEnumerator()=>throw null!;
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>GetEnumerator();
                }
            }
            """+Environment.NewLine+body;
        var references=((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path=>MetadataReference.CreateFromFile(path));
        var compilation=CSharpCompilation.Create(
            "AnalyzerTests",
            [CSharpSyntaxTree.ParseText(source,new CSharpParseOptions(LanguageVersion.Preview))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors=compilation.GetDiagnostics().Where(diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length==0,string.Join(Environment.NewLine,errors.Select(static error=>error.ToString())));
        return await compilation.WithAnalyzers([new UnorderedEnumerableAnalyzer()],new AnalyzerOptions([],new OptionProvider(project,sourceOption))).GetAnalyzerDiagnosticsAsync();
    }
}
