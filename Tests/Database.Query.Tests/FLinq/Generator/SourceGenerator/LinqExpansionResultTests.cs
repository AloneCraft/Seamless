using System.Collections;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Test.SourceGenerator;

/// <summary>
/// LINQ を含むメソッドを生成器に通し、生成コードがコンパイルでき、結果が生成器を通さない System.Linq と同じになることを確かめる。
/// 生成器は「LINQ を含むメソッドの呼び出し」を置き換えるので、静的でないクラスのメソッドと、それを呼ぶクラスを組にする。
/// </summary>
// 確かめる側の LINQ は置き換えない。置き換えると、調べる生成器の結果で生成器を調べることになる。
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class LinqExpansionResultTests{
    private const string Declarations="""
        using System;
        using System.Collections.Generic;
        using System.Linq;
        public sealed class Row{public string Name="";public string? Other;public int N;}
        public sealed class Node{
            public int V;public Node[] Children=[];
            public static readonly Node Root=new(){V=1,Children=[new(){V=2,Children=[new(){V=3}]},new(){V=4}]};
        }

        """;
    // 生成器の置き換えは、名前空間を許可した組み立てでだけ有効になる。
    private static readonly CSharpParseOptions Options=GeneratorTestHelpers.ParseOptions.WithFeatures([new("InterceptorsNamespaces","Intercept")]);
    private const string Parameters="string text,string[] names,IEnumerable<string> seq,Row[] rows";

    // CharEnumerator はクラスなので、struct に限った列挙子の型引数へ渡せない。
    [Theory]
    [InlineData("text.Where(c=>c=='l').ToArray()")]
    [InlineData("text.Where(c=>c>'l').Select(c=>c+1).Sum()")]
    [InlineData("text.All(char.IsAscii)")]
    [InlineData("(names[0]+text).Where(c=>c!='l').Count()")]
    [InlineData("names.Where(v=>v.Any(c=>c=='a')).ToArray()")]
    [InlineData("names.SelectMany(v=>v).Where(c=>c!='b').ToArray()")]
    public void StringSourcesKeepTheirResult(string query)=>AssertSameResult(query);

    // ラムダの引数と同じ名前が文字列・文字・メンバー名に出てきても、そこは置き換えない。
    [Theory]
    [InlineData("names.Where(a=>a!=\"a\").ToArray()")]
    [InlineData("names.Select(a=>a+\"a a\").ToArray()")]
    [InlineData("text.Where(l=>l=='l').ToArray()")]
    [InlineData("names.Select(a=>$\"a {a} a\"+text).ToArray()")]
    [InlineData("names.Aggregate(\"a\",(a,b)=>a+\"a b\"+b,a=>\"a\"+a)")]
    [InlineData("names.Join(names,a=>a+\"a\",b=>b+\"a\",(a,b)=>\"a b\"+a+b).ToArray()")]
    [InlineData("names.GroupBy(g=>g.Length).Select(g=>\"g.Key\"+g.Key+\"g.Count()\"+g.Count()).ToArray()")]
    [InlineData("names.Any(a=>names.Any(b=>b==a&&b==\"a\"))")]
    [InlineData("names.Select(a=>a+\"this.a Struct1\").Where(a=>a!=\"Struct2\").ToArray()")]
    [InlineData("names.Select(Name=>new Row{Name=Name+\"Name\",N=names.Count(c=>c==Name)}).Select(Name=>Name.Name+Name.N).ToArray()")]
    [InlineData("names.Select(a=>a+a[0..Math.Min(a.Length,1)]).ToArray()")]
    public void ParameterNamesInsideLiteralsAreNotReplaced(string query)=>AssertSameResult(query);

    // ラムダの引数に依らない値は1回だけ計算して変数に入れる。その変数を宣言しない終端があった。
    [Theory]
    [InlineData("names.Where(v=>v.Length<9).OrderBy(v=>v.Length+text.Substring(1).Length).First()")]
    [InlineData("names.Where(v=>v.Length<9).MinBy(v=>v+text.Substring(1))")]
    [InlineData("names.Where(v=>v.Length<9).ToDictionary(v=>v+text.Substring(1),v=>v+text.Substring(2)).Count")]
    [InlineData("names.Where(v=>v.Length<9).Aggregate(\"\",(a,v)=>a+v+text.Substring(1),a=>a+text.Substring(2))")]
    [InlineData("names.Aggregate((a,v)=>a+v+text.Substring(1))")]
    [InlineData("names.SelectMany(v=>new[]{v+\"1\",v+\"k\"}).Aggregate(\"\",(a,v)=>a+v+text.Substring(1))")]
    [InlineData("names.SelectMany(v=>new[]{v+\"1\",v+\"k\"}).All(v=>v+text.Substring(1)!=\"a\")")]
    public void ValuesComputedOnceAreDeclaredForEveryTerminal(string query)=>AssertSameResult(query);

    [Theory]
    [InlineData("names.ToDictionary(v=>v,v=>names.Where(c=>c!=v).Count()).Count")]
    [InlineData("names.ToLookup(v=>v,v=>names.Any(c=>c==v)).Count")]
    [InlineData("seq.ToDictionary(v=>v,v=>names.Where(c=>c!=v).First()).Count")]
    [InlineData("seq.MinBy(v=>names.Where(c=>c!=v).First())")]
    [InlineData("names.CountBy(v=>v+text).ToArray().Length")]
    public void NestedQueriesInSelectorsKeepTheirResult(string query)=>AssertSameResult(query);

    // 本体の式の中で宣言した変数は、入れ子の LINQ に渡し、別のラムダの同じ名前とも重ならない。
    [Theory]
    [InlineData("rows.Where(v=>(object)v.Name is not string s||s.All(char.IsAscii)).Count()")]
    [InlineData("rows.Where(v=>v.Name is string x&&x.Any(c=>c=='a')).Select(v=>v.Name).ToArray()")]
    [InlineData("names.Where(v=>v.Length is var n&&names.Count(w=>w.Length==n)>1).ToArray()")]
    [InlineData("rows.Where(v=>v.Name is string x&&x.Length>1).Where(v=>v.Name is string x&&x.Length>0).Count()")]
    [InlineData("rows.Select(v=>v.Name is string x?x+\"a\":\"\").Select(v=>v is string x?x.Length:0).ToArray()")]
    [InlineData("names.GroupBy(v=>int.TryParse(v,out var n)?n:v.Length,v=>int.TryParse(v,out var n)?n:v.Length).Select(g=>g.Count()).ToArray()")]
    [InlineData("names.SelectMany(v=>v==\"a\"?names.Where(c=>c!=v):names).ToArray()")]
    public void VariablesDeclaredInTheBodyReachNestedQueries(string query)=>AssertSameResult(query);

    // ?. の続きの LINQ は、text?.Any() と同じく元の呼び出しのまま残す。
    [Theory]
    [InlineData("text?.Where(c=>c=='l').ToArray()",false)]
    [InlineData("names?.Concat(names.Where(c=>c!=\"a\")).ToArray()",false)]
    [InlineData("(names?.Where(c=>c!=\"a\").Count()??0)+names.Where(c=>c!=\"b\").Count()",true)]
    [InlineData("rows.Select(r=>r.Other?.Where(c=>c!='o').ToArray().Length).ToArray()",true)]
    [InlineData("(rows.FirstOrDefault(r=>r.N==1)?.Name.Where(c=>c!='z').Count()??-1)",true)]
    public void QueriesAfterConditionalAccessKeepTheirResult(string query,bool expanded)=>AssertSameResult(query,"",expanded);

    // 自分自身や互いを呼ぶ関数は、呼び出しの中へ取り込まない(取り込み続けると、コンパイラーがスタックを使い切るか、終わらない)。
    [Theory]
    [InlineData("Nodes(Node.Root).Select(n=>n.V).ToArray()","static IEnumerable<Node> Nodes(Node n)=>n.Children.SelectMany(Nodes).Prepend(n);")]
    [InlineData("Nodes(Node.Root).Select(n=>n.V).ToArray()","static IEnumerable<Node> Nodes(Node n)=>n.Children.SelectMany(c=>Nodes(c)).Prepend(n);")]
    [InlineData("Deep(Node.Root)&&names.Any()","static bool Deep(Node n)=>n.V==3||n.Children.Any(Deep);")]
    [InlineData("A(Node.Root).Select(n=>n.V).ToArray()","static IEnumerable<Node> A(Node n)=>n.Children.SelectMany(B).Prepend(n);static IEnumerable<Node> B(Node n)=>n.Children.SelectMany(A).Append(n);")]
    [InlineData("A(Node.Root).Select(n=>n.V).ToArray()","static IEnumerable<Node> A(Node n)=>n.Children.SelectMany(c=>B(c)).Prepend(n);static IEnumerable<Node> B(Node n)=>n.Children.SelectMany(c=>A(c)).Append(n);")]
    [InlineData("All(Node.Root).Select(n=>n.V).ToArray()","static readonly Func<Node,IEnumerable<Node>> All=n=>n.Children.SelectMany(All!).Prepend(n);")]
    public void RecursiveFunctionsAreNotExpandedForever(string query,string members)=>AssertSameResult(query,members);

    // メソッドの中で宣言した関数の LINQ は、関数の中で、呼ばれたときの値を使って計算する。
    [Theory]
    [InlineData("static int F(string[] names){return Count(1);int Count(int length){return names.Where(v=>v.Length>=length).Count();}}")]
    [InlineData("static int F(string[] names){var list=new List<string>(names);int Count(){return list.Where(v=>v!=\"a\").Count();}list.Add(\"x\");return Count();}")]
    [InlineData("static string F(string[] names){var none=new string[0];string First()=>none.Where(v=>v!=\"a\").First();return none.Length>0?First():\"none\";}")]
    [InlineData("static string F(string[] names){return Join(2);string Join(int level){if(level>0){return string.Join(\"&\",Enumerable.Range(0,2).Select(_=>Join(level-1)));}return names[0];}}")]
    [InlineData("static int F(string[] names){static bool Try(string[] from,out int n,params int[] more){n=from.Where(v=>v!=\"a\").Count()+more.Where(m=>m>1).Sum();return n>0;}return Try(names,out var k,1,2,3)?k:0;}")]
    [InlineData("static int F(string[] names){static int Count<T>(T[] from){return from.Where(v=>v!=null).Count();}return Count(names)+names.Where(v=>v!=\"a\").Count();}")]
    public void LocalFunctionsRunTheirQueriesWhenCalled(string members)=>AssertSameResult("F(names)",members);

    // 引数を省略した呼び出しも、既定値を書いた呼び出しと同じように展開する。
    [Theory]
    [InlineData("static int F(string[] names)=>Lines(\"a,b\").Length;static string[] Lines(string columns,string order=\"x\")=>columns.Split(',').Select(name=>name+order).ToArray();")]
    [InlineData("static string F(string[] names)=>string.Join(\"|\",Lines(\"a,b\"));static string[] Lines(string columns,string? order=null,int length=1,bool upper=false)=>columns.Split(',').Select(name=>name+order+length+upper).ToArray();")]
    public void OmittedArgumentsUseTheirDefaultValues(string members)=>AssertSameResult("F(names)",members);

    // 呼び出し側から見えない定数は、値をコードへ書き写す。NaN と無限大は数字のリテラルでは書けない。
    [Theory]
    [InlineData("double","double.NaN")]
    [InlineData("double","double.PositiveInfinity")]
    [InlineData("double","double.NegativeInfinity")]
    [InlineData("double","-0.0")]
    [InlineData("float","float.NaN")]
    [InlineData("float","float.PositiveInfinity")]
    [InlineData("float","float.NegativeInfinity")]
    [InlineData("float","-0f")]
    public void ConstantsKeepTheirValue(string type,string value){
        var bits=type=="double"?"BitConverter.DoubleToInt64Bits":"BitConverter.SingleToInt32Bits";
        AssertSameResult($"names.Select(v=>{bits}(Limit)).Concat(names.Select(v=>{bits}(v.Length+Limit))).ToArray()",$"private const {type} Limit={value};");
    }
    // 省いた引数の既定値も書き写す。
    [Theory]
    [InlineData("double","double.NaN")]
    [InlineData("double","double.PositiveInfinity")]
    [InlineData("double","double.NegativeInfinity")]
    [InlineData("float","float.NaN")]
    [InlineData("float","float.NegativeInfinity")]
    public void DefaultValuesThatAreNotNumbersAreWritten(string type,string value){
        var bits=type=="double"?"BitConverter.DoubleToInt64Bits":"BitConverter.SingleToInt32Bits";
        AssertSameResult("F(names)",$"static string F(string[] names)=>string.Join(\"|\",Lines(names));static string[] Lines(string[] names,{type} limit={value})=>names.Select(name=>name+{bits}(limit)).ToArray();");
    }
    // 結果として返す定数は、桁も -0.0 もそのまま。
    [Theory]
    [InlineData("names.Select(v=>1.00m).ToArray()")]
    [InlineData("names.Select(v=>Price).ToArray()")]
    [InlineData("names.Select(v=>BitConverter.DoubleToInt64Bits(-0.0)).ToArray()")]
    [InlineData("names.GroupBy(v=>1.00m).Select(g=>g.Key).ToArray()")]
    [InlineData("names.Select(v=>1.0m).Append(1.00m).Distinct().ToArray()")]
    public void ReturnedConstantsKeepTheirForm(string query)=>AssertSameResult(query,"private const decimal Price=2.50m;");

    private const string PersistedSet="global::Seamless.Collections.Persisted.Set";
    private const string TsavoriteSet="global::Seamless.Collections.Tsavorite.HashSet";
    // 保存先の集合を引く定数は、保存した値と同じ形で書く。もうそろっている定数、定数でない値、利用者の変換を通る値は変えない。
    [Theory]
    [InlineData(PersistedSet,"decimal","1.00m","1m")]
    [InlineData(TsavoriteSet,"decimal","1.00m","1m")]
    [InlineData(TsavoriteSet,"decimal","-1.50m","-1.5m")]
    [InlineData(TsavoriteSet,"decimal","0.00m","0m")]
    [InlineData(TsavoriteSet,"decimal","-0.0m","0m")]
    [InlineData(TsavoriteSet,"decimal","100m","100m")]
    [InlineData(TsavoriteSet,"decimal","1.5m","1.5m")]
    [InlineData(TsavoriteSet,"decimal","79228162514264337593543950335m","79228162514264337593543950335m")]
    [InlineData(TsavoriteSet,"decimal","0.0000000000000000000000000010m","0.000000000000000000000000001m")]
    [InlineData(TsavoriteSet,"decimal","1","1")]
    [InlineData(TsavoriteSet,"decimal","Price","2.5m")]
    [InlineData(TsavoriteSet,"decimal?","1.00m","1m")]
    [InlineData(TsavoriteSet,"double","-0.0","0d")]
    [InlineData(TsavoriteSet,"double","-0f","0f")]
    [InlineData(TsavoriteSet,"double","1.50","1.50")]
    [InlineData(TsavoriteSet,"double","double.PositiveInfinity","double.PositiveInfinity")]
    [InlineData(PersistedSet,"double","double.NaN","global::System.BitConverter.Int64BitsToDouble(0x7ff8000000000000L)")]
    [InlineData(TsavoriteSet,"double","float.NaN","global::System.BitConverter.Int32BitsToSingle(0x7fc00000)")]
    [InlineData(TsavoriteSet,"float","-0f","0f")]
    [InlineData(TsavoriteSet,"float","float.NaN","global::System.BitConverter.Int32BitsToSingle(0x7fc00000)")]
    [InlineData(TsavoriteSet,"int","5","5")]
    [InlineData(TsavoriteSet,"Money","1.00m","1.00m")]
    public void ConstantKeysOfStoredSetsAreNormalized(string set,string type,string key,string written){
        const string members="""
            private const decimal Price=2.50m;
            public readonly record struct Money(decimal Amount){public static implicit operator Money(decimal amount)=>new(amount);}
            """;
        foreach(var added in new[]{key,"default"}){
            foreach(var call in new[]{$"set.AsEnumerable().Contains({key})",$"Enumerable.Contains(set,{key})"}){
                var create=set==PersistedSet
                    ?$"using var set=global::Seamless.Collections.Persisted.Store.CreateTempSet<{type}>();set.Append({added});"
                    :$"using var store=global::Seamless.Execution.Store.CreateTemporary();using var data=global::Seamless.Collections.Tsavorite.StoreExtensions.CreateTsavoriteHashSet<{type}>(store);using var set=data.Create();set.Add({added});";
                var generated=AssertSameResult("F()",members+$$"""
                    static bool F(){{{create}}return Has(set);}
                    static bool Has({{set}}<{{type}}> set)=>{{call}};
                    """);
                Assert.Contains($"(set).Contains({written})",generated,StringComparison.Ordinal);
            }
        }
    }
    // 中身の分からない列は、桁まで比べる集合かもしれない。配列は C# の等しさで比べる。どれも定数を書き換えない。
    [Theory]
    [InlineData("IEnumerable<decimal>","new HashSet<decimal>(new ByScale()){1m}")]
    [InlineData("IEnumerable<decimal>","new HashSet<decimal>(new ByScale()){1.00m}")]
    [InlineData("IEnumerable<decimal>","new List<decimal>{1m}")]
    [InlineData("decimal[]","new[]{1m}")]
    public void ConstantsSearchedInOtherSourcesKeepTheirForm(string type,string values){
        var generated=AssertSameResult("F()",$$"""
            private sealed class ByScale:IEqualityComparer<decimal>{
                public bool Equals(decimal left,decimal right)=>left==right&&left.Scale==right.Scale;
                public int GetHashCode(decimal value)=>value.GetHashCode();
            }
            static bool F()=>Has({{values}});
            static bool Has({{type}} source)=>source.Contains(1.00m);
            """);
        Assert.Contains("1.00m",generated,StringComparison.Ordinal);
    }

    internal static string AssertSameResult(string query,string members="",bool expanded=true){
        var source=Declarations+$$"""
            [global::Seamless.FLinq.LinqIntercept(true)]
            public sealed class Target{
                public static object? Query({{Parameters}})=>{{query}};
                {{members}}
            }
            public static class Caller{public static object? Run({{Parameters}})=>Target.Query(text,names,seq,rows);}
            """;
        const string attribute="namespace Seamless.FLinq{[System.AttributeUsage(System.AttributeTargets.All)]internal sealed class LinqInterceptAttribute:System.Attribute{public LinqInterceptAttribute(bool enabled){}}}";
        var expected=Run(Compile(source,attribute));
        var driver=GeneratorTestHelpers.CreateDriver().WithUpdatedParseOptions(Options).RunGeneratorsAndUpdateCompilation(Compile(source),out var output,out var diagnostics);
        var result=driver.GetRunResult();
        Assert.All(result.Results,static generator=>Assert.Null(generator.Exception));
        Assert.DoesNotContain(diagnostics,static diagnostic=>diagnostic.Severity>=DiagnosticSeverity.Warning);
        // 置き換えが無ければ、元の LINQ どうしを比べただけになる。
        Assert.Equal(expanded,result.GeneratedTrees.Any(static tree=>tree.ToString().Contains("InterceptsLocationAttribute(1,",StringComparison.Ordinal)));
        Assert.Equal(expected,Run(output));
        return string.Concat(result.GeneratedTrees.Select(static tree=>tree.ToString()));
    }

    private static Compilation Compile(params string[] sources)=>
        GeneratorTestHelpers.CreateCompilation([]).AddSyntaxTrees(sources.Select(static (source,index)=>CSharpSyntaxTree.ParseText(source,Options,"Query"+index+".cs")));

    private static string? Run(Compilation compilation){
        using var image=new MemoryStream();
        var emitted=compilation.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics.Where(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error)));
        var assembly=Assembly.Load(image.ToArray());
        var rowType=assembly.GetType("Row")!;
        string[] names=["b","abc","a",""];
        var rows=Array.CreateInstance(rowType,3);
        for(var index=0;index<rows.Length;index++){
            var row=Activator.CreateInstance(rowType)!;
            rowType.GetField("Name")!.SetValue(row,names[index]);
            rowType.GetField("N")!.SetValue(row,index);
            if(index!=1){
                rowType.GetField("Other")!.SetValue(row,"o"+index);
            }
            rows.SetValue(row,index);
        }
        var value=assembly.GetType("Caller")!.GetMethod("Run")!.Invoke(null,["Hello World",names,names.Select(static name=>name),rows]);
        if(value is string or not IEnumerable){
            return value?.ToString();
        }
        return string.Join("|",((IEnumerable)value).Cast<object?>());
    }
}
