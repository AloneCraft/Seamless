using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Test.SourceGenerator;

// クエリ式が、C# コンパイラと同じメソッドの並びへ書き換えられ、最適化後の生成コードに
// 匿名型・参照型のタプル・展開できなかった印が残らないことを確かめる(値型の ValueTuple の一時変数は許す)。
// 結果が System.Linq と同じかどうかは、共通回帰(QuerySyntaxTypedRange など)と連鎖の試験が見る。
public class QuerySyntaxLoweringShapeTests(ITestOutputHelper output) {
    private const string Prelude = """
        using System.Collections.Generic;
        using System.Linq;
        namespace Sample;
        public class Container {
            private static int[] Ints() => [1,2,3,4,5,6];
            private static int[] Ints2() => [2,4,6,8];
            private static object[] Objs() => [2,4,6,8];
        """;

    public static IEnumerable<object[]> Queries() => [
        ["where-select","(from x in Ints() where x>1 select x+1).ToArray()"],
        ["where-identity","(from x in Ints() where x>1 select x).ToArray()"],
        ["orderby-two-keys","(from x in Ints() orderby x%3, x descending select x).ToArray()"],
        ["let","(from x in Ints() let y=x*2 where y>3 select y+x).ToArray()"],
        ["anonymous-into","(from x in Ints() select new{V=x,W=x*2} into t where t.W>2 select t.V+t.W).ToArray()"],
        ["two-from","(from a in Ints() from b in Ints2() select a^b).ToArray()"],
        ["join","(from a in Ints() join b in Ints2() on a equals b select a^b).ToArray()"],
        ["group-join","(from a in Ints() join b in Ints2() on a equals b into g select a^g.Count()).ToArray()"],
        ["group-by","(from x in Ints() group x by x%3 into g select g.Key*10+g.Count()).ToArray()"],
        ["typed-from","(from int x in Objs() select x+1).ToArray()"],
        ["typed-second-from","(from a in Ints() from int b in Objs() select a^b).ToArray()"],
        ["typed-join","(from a in Ints() join int b in Objs() on a equals b select a^b).ToArray()"],
        ["let-sum","(from x in Ints() let t=-x select t).Sum(static v=>(long)v)"],
        ["let-first","(from x in Ints() let t=-x select t).FirstOrDefault()"],
    ];

    [Theory]
    [MemberData(nameof(Queries))]
    public void QueryExpression_LowersToExtensionCalls_WithoutLeftovers(string name,string query) {
        var returnType = query.EndsWith(".ToArray()",StringComparison.Ordinal) ? "int[]"
            : query.Contains(".Sum(",StringComparison.Ordinal) ? "long" : "int";
        var source = $$"""
            {{Prelude}}
                private static {{returnType}} Probe() => {{query}};
                public {{returnType}} Run() => Probe();
            }
            """;
        var comp = GeneratorTestHelpers.CreateCompilation([("Container.cs",source)]);
        GeneratorDriver driver = GeneratorTestHelpers.CreateDriver();
        driver=driver.RunGeneratorsAndUpdateCompilation(comp,out var outputCompilation,out var generatorDiagnostics);
        var generated = string.Concat(driver.GetRunResult().Results.SelectMany(r => r.GeneratedSources).Select(s => s.SourceText.ToString()));
        var errors = generatorDiagnostics.Concat(outputCompilation.GetDiagnostics())
            .Where(static d => d.Severity==DiagnosticSeverity.Error&&d.Id!="CS9137").ToArray();
        GeneratedSourceAssert.NoErrors(errors,generated,output);

        var executable = GeneratedSourceAssert.ExecutableText(generated);
        GeneratedSourceAssert.True(
            !executable.Contains("UnsupportedLinqExpansion(",StringComparison.Ordinal),
            $"{name}: 展開できずに例外へ落ちている。",
            generated,
            output);
        var leftover = global::System.Text.RegularExpressions.Regex.Match(executable,@"[^
]*(new\s*\{|AnonymousType|System\.Tuple|new\s+Tuple)[^
]*");
        GeneratedSourceAssert.True(
            !leftover.Success,
            $"{name}: 最適化後に匿名型または参照型のタプルが残っている: {leftover.Value.Trim()}",
            generated,
            output);
    }

    [Theory]
    [InlineData("from a in Ints() from b in Ints2() select a^b","Ints().SelectMany(a=>Ints2(),(a,b)=>(a:a,b:b)).Select(__q0=>__q0.a^__q0.b)")]
    [InlineData("from x in Ints() where x>1 select x","Ints().Where(x=>x>1)")]
    [InlineData("from x in Ints() orderby x%3, x descending select x","Ints().OrderBy(x=>x%3).ThenByDescending(x=>x)")]
    [InlineData("from int x in Objs() select x+1","Objs().Cast<int>().Select(x=>x+1)")]
    [InlineData("from x in Ints() group x by x%3 into g select g.Key","Ints().GroupBy(x=>x%3).Select(g=>g.Key)")]
    [InlineData("from a in Ints() join b in Ints2() on a equals b into g select a^g.Count()","Ints().GroupJoin(Ints2(),a=>a,b=>b,(a,g)=>(a:a,g:g)).Select(__q0=>__q0.a^__q0.g.Count())")]
    public void QueryExpression_LoweredCallChain_MatchesCompilerTranslation(string query,string expected) {
        var lowered = global::Seamless.FLinq.Generator.OptimizeVisitor.RewriteQueriesToExtensionMethods(
            SyntaxFactory.ParseExpression($"({query})"));
        Assert.Equal(Normalize(expected),Normalize(lowered.ToString()));
    }

    private static string Normalize(string text) => new(text.Where(static c => !char.IsWhiteSpace(c)&&c is not '(' and not ')').ToArray());
}
