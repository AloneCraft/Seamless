using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Seamless.Database.Generator;
using Seamless.FLinq.Generator;
namespace Seamless.Database.Transactions.Tests;

// ラムダの中の式を書き写せず、生成コードを「呼ぶと例外を投げる式」に置き換えたときは、必ずコンパイル時の診断を出す。
// ビュー・関数(IReader への拡張メンバー)の中なら FLINQ007(エラー、設計 I9)、それ以外の [LinqIntercept(true)] のメソッドなら FLINQ002(警告)。
public sealed partial class DatabaseTransactionExpansionTests{
    private const string InlineFailureViewSource="""
        using System;using System.Linq;using Seamless.Collections;using Seamless.Database;using Seamless.FLinq;using Seamless.Linq;
        namespace InlineFailureCase{
         internal static partial class DatabaseGenerator;
         public readonly partial record struct Item(int Key,int Value)__RECORD__;
         public readonly partial record struct Other(int Key,int ItemId)__RECORD__;
         public readonly record struct Row(int Key,int Value);
         public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
          __TABLES__
         }
         public static class Queries{
          extension(Database.IReader q){
           public Seamless.Collections.ISet<Row> Probe=>__BODY__;
          }
         }
         public sealed class Entry{
          [LinqIntercept(true)]public Row[] Read(Database.Reader r)=>r.Probe.AsEnumerable().ToArray();
          // 差し替えは呼び出している場所に付くので、呼び出す側を置く。
          public static Row[] Run(Database.Reader r)=>new Entry().Read(r);
         }
        }
        """;

    // 表の宣言は2通り: Table<…>(関数で作る)と、Relation<…>(部分プロパティ。.rel の試しと同じ書き方)。
    private static string InlineFailureSource(bool relation,string body){
        string tables;
        string record;
        if(relation){
            tables="public partial Relation<int,Item> Items{get;set;}public partial Relation<int,Other> Others{get;set;}";
            record=":IRecord<int>";
        }else{
            tables="public Table<int,Item> Items=>this.Table<int,Item>(static row=>row.Key);public Table<int,Other> Others=>this.Table<int,Other>(static row=>row.Key);";
            record="";
        }
        return InlineFailureViewSource.Replace("__TABLES__",tables,StringComparison.Ordinal).Replace("__RECORD__",record,StringComparison.Ordinal)
            .Replace("__BODY__",body,StringComparison.Ordinal);
    }

    // 入れ子の集合の式(q.Others.Where(…).Count)を、ビューのラムダの中の各位置に置く。
    [Theory]
    [InlineData("WhereAfterGroup",false,"q.Items.GroupBy(static i=>i.Key,static (k,g)=>new Row(k,System.Linq.Enumerable.Count(g))).Where(x=>x.Value==q.Others.Where(static o=>o.Key<0).Count)")]
    [InlineData("Where",false,"q.Items.Where(i=>i.Value==q.Others.Where(static o=>o.Key<0).Count).Select(static i=>new Row(i.Key,i.Value))")]
    [InlineData("Select",false,"q.Items.Select(i=>new Row(i.Key,q.Others.Where(static o=>o.Key<0).Count))")]
    [InlineData("JoinKey",false,"q.Items.Join(q.Others,i=>i.Key+q.Others.Where(static o=>o.Key<0).Count,static o=>o.ItemId,static (i,o)=>new Row(i.Key,o.Key))")]
    [InlineData("JoinResult",false,"q.Items.Join(q.Others,static i=>i.Key,static o=>o.ItemId,(i,o)=>new Row(i.Key,q.Others.Where(static x=>x.Key<0).Count))")]
    [InlineData("GroupKey",false,"q.Items.GroupBy(i=>i.Key+q.Others.Where(static o=>o.Key<0).Count,static (k,g)=>new Row(k,System.Linq.Enumerable.Count(g)))")]
    [InlineData("RelationWhereAfterGroup",true,"q.Items.GroupBy(static i=>i.Key,static (k,g)=>new Row(k,System.Linq.Enumerable.Count(g))).Where(x=>x.Value==q.Others.Where(static o=>o.Key<0).Count)")]
    [InlineData("RelationWhere",true,"q.Items.Where(i=>i.Value==q.Others.Where(static o=>o.Key<0).Count).Select(static i=>new Row(i.Key,i.Value))")]
    [InlineData("RelationSelect",true,"q.Items.Select(i=>new Row(i.Key,q.Others.Where(static o=>o.Key<0).Count))")]
    [InlineData("RelationJoinKey",true,"q.Items.Join(q.Others,i=>i.Key+q.Others.Where(static o=>o.Key<0).Count,static o=>o.ItemId,static (i,o)=>new Row(i.Key,o.Key))")]
    [InlineData("RelationJoinResult",true,"q.Items.Join(q.Others,static i=>i.Key,static o=>o.ItemId,(i,o)=>new Row(i.Key,q.Others.Where(static x=>x.Key<0).Count))")]
    [InlineData("RelationGroupKey",true,"q.Items.GroupBy(i=>i.Key+q.Others.Where(static o=>o.Key<0).Count,static (k,g)=>new Row(k,System.Linq.Enumerable.Count(g)))")]
    public void NestedSetExpressionInViewLambdaIsCompileError(string shape,bool relation,string body){
        var name="InlineFailureCase"+shape;
        var(diagnostics,generated)=this.GenerateAllowingErrors(InlineFailureSource(relation,body),name);
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        var thrown=generated.Any(static text=>text.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal));
        var errors=diagnostics.Where(static item=>item.Id=="FLINQ007").ToArray();
        // ビュー・関数では実行時の回避をしない。展開できたなら例外の式は無く、展開できなければ FLINQ007 にして差し替えない。
        Assert.False(thrown,"例外の式を生成しました。"+Environment.NewLine+report);
        if(errors.Length==0){
            Assert.Contains(generated,static text=>text.Contains("InterceptsLocationAttribute(",StringComparison.Ordinal));
        }
        foreach(var error in errors){
            Assert.Equal(DiagnosticSeverity.Error,error.Severity);
            // 主な位置は呼び出し側のメソッド、追加の位置はビューの本体の中の書き写せない式(どちらも元のソース)。
            Assert.True(error.Location.IsInSource,report);
            Assert.Equal(name+".cs",error.Location.SourceTree!.FilePath);
            Assert.Equal("Read",error.Location.SourceTree.GetText().ToString(error.Location.SourceSpan));
            var site=Assert.Single(error.AdditionalLocations);
            Assert.StartsWith("q.Others.Where(",site.SourceTree!.GetText().ToString(site.SourceSpan),StringComparison.Ordinal);
        }
    }

    // ビュー・関数を読むメソッドで、取り込みの後に本体を組み立てられないとき(並列の指示 Parallel を置けない位置に置くなど)も、
    // 実行時の例外の本体にせず FLINQ007 にして差し替えない(設計 I9。2026-12-06 利用者の決定)。
    // 同じ形でもビュー・関数を読まないメソッドは FLINQ002(UnsupportedParallelHintsProduceExpansionWarnings)。
    [Fact]
    public void MethodReadingViewThatCannotBeBuiltIsCompileError(){
        var source=InlineFailureSource(false,"q.Items.Select(static i=>new Row(i.Key,i.Value))")
            .Replace("r.Probe.AsEnumerable().ToArray();","r.Probe.AsEnumerable().Where(static x=>x.Key>0).Parallel(2).ToArray();",StringComparison.Ordinal);
        Assert.Contains(".Parallel(2)",source,StringComparison.Ordinal);
        var(diagnostics,generated)=this.GenerateAllowingErrors(source,"ViewMethodBodyFailure");
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        var errors=diagnostics.Where(static item=>item.Id=="FLINQ007").ToArray();
        Assert.True(errors.Length>0,"FLINQ007 がありません。"+Environment.NewLine+report);
        Assert.All(errors,error=>{
            Assert.Equal(DiagnosticSeverity.Error,error.Severity);
            Assert.Equal("ViewMethodBodyFailure.cs",error.Location.SourceTree!.FilePath);
        });
        Assert.DoesNotContain(diagnostics,static item=>item.Id=="FLINQ002");
        Assert.DoesNotContain(generated,static text=>text.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal));
    }

    // 集合演算の右側(丸ごと1つの集合として評価する式)に、組み立ての部品の無い Set の演算(JoinPairs)を書く形。
    // Set の演算の本体は取り込めないので、ラムダの外なら Set の公開メソッドの呼び出しとして書く(関係代数言語の段階4、2026-12-07)。
    // 直す前は JoinPairs を書き写せずに FLINQ007 になっていた。
    [Theory]
    [InlineData(false,"q.Items.Select(static i=>new Row(i.Key,i.Value)).Except(q.Items.JoinPairs(q.Others,static i=>i.Key,static o=>o.ItemId).Select(static p=>new Row(p.Item1.Key,p.Item1.Value)))")]
    [InlineData(true,"q.Items.Select(static i=>new Row(i.Key,i.Value)).Except(q.Items.JoinPairs(q.Others,static i=>i.Key,static o=>o.ItemId).Select(static p=>new Row(p.Item1.Key,p.Item1.Value)))")]
    [InlineData(true,"q.Items.Select(static i=>new Row(i.Key,i.Value)).Union(q.Items.JoinPairs(q.Others,static i=>i.Key,static o=>o.ItemId).Select(static p=>new Row(p.Item2.Key,p.Item1.Value)))")]
    public void SetOperandWithJoinPairsIsExpanded(bool relation,string body){
        var source=InlineFailureSource(relation,body);
        var(diagnostics,generated)=this.GenerateAllowingErrors(source,"SetOperandJoinPairsCase"+relation+body.Length);
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        Assert.False(diagnostics.Any(static item=>item.Id is "FLINQ007" or "FLINQ002"),report);
        Assert.DoesNotContain(generated,static text=>text.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal));
        Assert.Contains(generated,static text=>text.Contains("InterceptsLocationAttribute(",StringComparison.Ordinal)&&text.Contains("global::Seamless.Linq.Set.JoinPairs(",StringComparison.Ordinal));
    }

    // 比較: 入れ子でない形は展開でき、診断も例外の式も出ない。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlatSetCountInViewLambdaHasNoDiagnostics(bool relation){
        var source=InlineFailureSource(relation,"q.Items.Where(i=>i.Value==q.Others.Count).Select(static i=>new Row(i.Key,i.Value))");
        var(diagnostics,generated)=this.GenerateAllowingErrors(source,"InlineFailureFlatCase"+relation);
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        Assert.False(diagnostics.Any(static item=>item.Id is "FLINQ007" or "FLINQ002"),report);
        Assert.DoesNotContain(generated,static text=>text.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal));
        Assert.Contains(generated,static text=>text.Contains("InterceptsLocationAttribute(",StringComparison.Ordinal));
    }

    // ビュー・関数以外の [LinqIntercept(true)] のメソッドでは FLINQ002(警告)。生成コードは例外の式のまま。
    [Theory]
    [InlineData("BlockExtension","rows.Select(static x=>x.Twice()).ToArray()")]
    [InlineData("GenericBlockExtension","rows.Select(static x=>x.Same()).ToArray()")]
    public void UninlinableCallInOrdinaryLambdaIsWarning(string shape,string body){
        var name="OrdinaryInlineFailureCase"+shape;
        var source="""
            using System;using System.Linq;using Seamless.FLinq;
            namespace OrdinaryInlineFailureCase;
            public static class Helpers{
                public static int Twice(this int value){var doubled=value*2;return doubled;}
                public static T Same<T>(this T value){var same=value;return same;}
            }
            [LinqIntercept(true)]
            public sealed class Reader{
                public int[] Query(int[] rows)=>__BODY__;
            }
            public static class Entry{public static int[] Run(int[] rows)=>new Reader().Query(rows);}
            """.Replace("__BODY__",body,StringComparison.Ordinal);
        var(diagnostics,generated)=this.GenerateAllowingErrors(source,name);
        var report=string.Join(Environment.NewLine,diagnostics.Select(static item=>item.ToString()));
        var thrown=generated.Any(static text=>text.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal));
        Assert.True(thrown,"この形は書き写せない呼び出しの試しのはずです。"+Environment.NewLine+report);
        var warnings=diagnostics.Where(static item=>item.Id=="FLINQ002").ToArray();
        Assert.True(warnings.Length>0,"例外の式を生成したのに FLINQ002 がありません。"+Environment.NewLine+report);
        Assert.All(warnings,warning=>{
            Assert.Equal(DiagnosticSeverity.Warning,warning.Severity);
            Assert.Equal(name+".cs",warning.Location.SourceTree!.FilePath);
        });
        Assert.DoesNotContain(diagnostics,static item=>item.Id=="FLINQ007");
    }

    // 生成器のエラー(FLINQ007)も観測するため、Generate と違って生成器の診断では止めない。
    private (IReadOnlyList<Diagnostic> Diagnostics,string[] Sources) GenerateAllowingErrors(string source,string name){
        var parse=new CSharpParseOptions(LanguageVersion.Preview).WithPreprocessorSymbols("DEBUG").WithFeatures(
            [new KeyValuePair<string,string>("InterceptorsPreviewNamespaces","Intercept"),new KeyValuePair<string,string>("InterceptorsNamespaces","Intercept")]);
        var paths=((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")??string.Empty).Split(Path.PathSeparator).Where(File.Exists)
            .Append(typeof(Account).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
        var references=paths.Select(static path=>(MetadataReference)MetadataReference.CreateFromFile(path));
        var compilation=CSharpCompilation.Create(name,[CSharpSyntaxTree.ParseText(source,parse,path:name+".cs")],references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithNullableContextOptions(NullableContextOptions.Enable));
        GeneratorDriver driver=CSharpGeneratorDriver.Create(
            [new DatabaseSchemaGenerator().AsSourceGenerator(),new DatabaseContainerGenerator().AsSourceGenerator(),new FLinqIncrementalGenerator().AsSourceGenerator()],parseOptions:parse);
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var output,out var diagnostics);
        var generated=driver.GetRunResult().Results.SelectMany(static result=>result.GeneratedSources)
            .Where(static item=>item.HintName is not "InterceptsLocationAttribute.g.cs" and not "LinqRewriteAttributes.g.cs").Select(static item=>item.SourceText.ToString()).ToArray();
        if(Environment.GetEnvironmentVariable("SEAMLESS_INLINE_FAILURE_EVIDENCE") is {Length:>0} evidence){
            Directory.CreateDirectory(evidence);
            File.WriteAllText(Path.Combine(evidence,name+".g.cs"),string.Join(Environment.NewLine,generated));
            File.WriteAllText(Path.Combine(evidence,name+".diagnostics.txt"),string.Join(Environment.NewLine,diagnostics.Concat(output.GetDiagnostics())));
        }
        // 試しの形の書き間違いを生成器の失敗と取り違えないよう、生成後のコンパイル自体は通ることを確かめる。
        Assert.Empty(output.GetDiagnostics().Where(static item=>item.Severity==DiagnosticSeverity.Error));
        return(diagnostics.ToArray(),generated);
    }
}
