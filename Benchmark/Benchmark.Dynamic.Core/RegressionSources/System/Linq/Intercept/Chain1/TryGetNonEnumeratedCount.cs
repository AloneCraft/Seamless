namespace Test.System.Linq.Intercept.Chain1;

public sealed class TryGetNonEnumeratedCount(ITestOutputHelper output):LinqChain1TestBase(output) {
    [Fact, Trait("Category","Unit")]
    public void count() {
        var expectedResult = Source().TryGetNonEnumeratedCount(out var expected);
        this.MeasureOptimized(nameof(countOptimized),() => {
            var counter=LinqCounterScope.Counter;
            var before=counter.TryGetNonEnumeratedCount;
            countOptimized(expectedResult,expected);
            var calls=counter.TryGetNonEnumeratedCount-before;
            Assert.Equal(1L,calls);
            global::Benchmark.Dynamic.Core.RegressionEvidence.Record($"countOptimized: TryGetNonEnumeratedCount={calls}, result={expectedResult}, count={expected}");
        });
        this.MeasureOptimized(nameof(countNoOptimized),() => countNoOptimized(expectedResult,expected));
    }

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static void countOptimized(bool expectedResult,int expected) {
        GeneratedInterceptorAssert.ContainsMethod<TryGetNonEnumeratedCount>(nameof(countOptimized));
        var actualResult = Source().TryGetNonEnumeratedCount(out var actual);
        Assert.Equal(expectedResult,actualResult);
        Assert.Equal(expected,actual);
    }

    [global::Seamless.FLinq.LinqIntercept(false,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static void countNoOptimized(bool expectedResult,int expected) {
        var actualResult = Source().TryGetNonEnumeratedCount(out var actual);
        Assert.Equal(expectedResult,actualResult);
        Assert.Equal(expected,actual);
    }

}
