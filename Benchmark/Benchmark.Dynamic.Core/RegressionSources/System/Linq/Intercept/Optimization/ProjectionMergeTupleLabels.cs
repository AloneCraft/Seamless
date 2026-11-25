namespace Test.System.Linq.Intercept.Optimization;

// 射影融合は、後ろの Select のラムダの引数を carrier の元式へ置き換える。
// 後ろのラムダがタプル式 (x:x,t:-x) を作り、その要素名が引数と同じ名前(x)のとき、要素名まで引数とみなして
// 置き換えようとして、生成器が例外で展開をあきらめていた。要素名は参照ではないので置き換えない。
// let を使うクエリ式は、この形(Select(x=>(x:x,t:...)))へ書き換わるので、クエリ式でも同じ不具合になった。
public sealed class ProjectionMergeTupleLabels:OptimizationTestBase {
    private static int[] Ints() => [1,2,3,4,5,6];

    [Fact, Trait("Category","Unit")]
    public static void LabelSameAsParameter() {
        var expected = Ints().Select(static x => x+1).Select(static x => (x: x,t: -x)).Select(static a => a.t).Sum(static v => (long)v);
        Assert.Equal(expected,LabelSameAsParameterOptimized());
        Assert.Equal(expected,LabelSameAsParameterNoOptimized());
        var list = Ints().Select(static x => x+1).Select(static x => (x: x,t: -x)).Select(static a => a.x+a.t).ToList();
        AssertSequenceEqual(list,LabelUsedAfterMergeOptimized());
        AssertSequenceEqual(list,LabelUsedAfterMergeNoOptimized());
    }

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static long LabelSameAsParameterOptimized() =>
        Ints().Select(static x => x+1).Select(static x => (x: x,t: -x)).Select(static a => a.t).Sum(static v => (long)v);

    [global::Seamless.FLinq.LinqIntercept(false,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static long LabelSameAsParameterNoOptimized() =>
        Ints().Select(static x => x+1).Select(static x => (x: x,t: -x)).Select(static a => a.t).Sum(static v => (long)v);

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> LabelUsedAfterMergeOptimized() =>
        Ints().Select(static x => x+1).Select(static x => (x: x,t: -x)).Select(static a => a.x+a.t).ToList();

    [global::Seamless.FLinq.LinqIntercept(false,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> LabelUsedAfterMergeNoOptimized() =>
        Ints().Select(static x => x+1).Select(static x => (x: x,t: -x)).Select(static a => a.x+a.t).ToList();

    [Fact, Trait("Category","Unit")]
    public static void LetQueryAfterSelect() {
        var expected = Ints().Select(static x => x+1).Select(static x => -x).ToList();
        AssertSequenceEqual(expected,LetQueryAfterSelectOptimized());
        AssertSequenceEqual(expected,LetQueryAfterSelectNoOptimized());
    }

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> LetQueryAfterSelectOptimized() =>
        (from x in Ints().Select(static v => v+1) let t = -x select t).ToList();

    [global::Seamless.FLinq.LinqIntercept(false,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> LetQueryAfterSelectNoOptimized() =>
        (from x in Ints().Select(static v => v+1) let t = -x select t).ToList();
}
