namespace Test.System.Linq.Intercept.Optimization;

// 型付きの範囲変数(from int x in objs / join int y in objs)は、C# の仕様どおり Cast<int>() を挟む。
// 以前はラムダの引数型にしていたため、要素が object の列ではコンパイルエラーまたは展開不能になった。
// 他の句に続く恒等の select と、要素が範囲変数そのものの group でも、余分な呼び出しを足さない。
public sealed class QuerySyntaxTypedRange:OptimizationTestBase {
    private static int[] Ints() => [1,2,3,4,5,6];
    private static object[] Objs() => [2,4,6,8];

    [Fact, Trait("Category","Unit")]
    public static void TypedFirstFrom() {
        var expected = Objs().Cast<int>().Select(static x => x+1).ToList();
        AssertSequenceEqual(expected,TypedFirstFromOptimized());
        AssertSequenceEqual(expected,TypedFirstFromNoOptimized());
    }

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> TypedFirstFromOptimized() =>
        (from int x in Objs() select x+1).ToList();

    [global::Seamless.FLinq.LinqIntercept(false,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> TypedFirstFromNoOptimized() =>
        (from int x in Objs() select x+1).ToList();

    [Fact, Trait("Category","Unit")]
    public static void TypedSecondFrom() {
        var expected = Ints().SelectMany(static a => Objs().Cast<int>(),static (a,b) => a^b).ToList();
        AssertSequenceEqual(expected,TypedSecondFromOptimized());
        AssertSequenceEqual(expected,TypedSecondFromNoOptimized());
    }

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> TypedSecondFromOptimized() =>
        (from a in Ints() from int b in Objs() select a^b).ToList();

    [global::Seamless.FLinq.LinqIntercept(false,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> TypedSecondFromNoOptimized() =>
        (from a in Ints() from int b in Objs() select a^b).ToList();

    [Fact, Trait("Category","Unit")]
    public static void TypedJoinAndGroupJoin() {
        var joined = Ints().Join(Objs().Cast<int>(),static a => a,static b => b,static (a,b) => a^b).ToList();
        AssertSequenceEqual(joined,TypedJoinOptimized());
        AssertSequenceEqual(joined,TypedJoinNoOptimized());
        var grouped = Ints().GroupJoin(Objs().Cast<int>(),static a => a,static b => b,static (a,g) => a^g.Count()).ToList();
        AssertSequenceEqual(grouped,TypedGroupJoinOptimized());
        AssertSequenceEqual(grouped,TypedGroupJoinNoOptimized());
    }

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> TypedJoinOptimized() =>
        (from a in Ints() join int b in Objs() on a equals b select a^b).ToList();

    [global::Seamless.FLinq.LinqIntercept(false,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> TypedJoinNoOptimized() =>
        (from a in Ints() join int b in Objs() on a equals b select a^b).ToList();

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> TypedGroupJoinOptimized() =>
        (from a in Ints() join int b in Objs() on a equals b into g select a^g.Count()).ToList();

    [global::Seamless.FLinq.LinqIntercept(false,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static List<int> TypedGroupJoinNoOptimized() =>
        (from a in Ints() join int b in Objs() on a equals b into g select a^g.Count()).ToList();
}
