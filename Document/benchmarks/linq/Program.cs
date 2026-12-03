using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Running;
using Seamless.FLinq;
using ZLinq;

var summary = BenchmarkRunner.Run<LinqComparison>(
    DefaultConfig.Instance.AddExporter(JsonExporter.Full));
return summary.Reports.Count() == 3 && summary.Reports.All(report => report.Success) ? 0 : 1;

[MemoryDiagnoser]
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 12)]
public class LinqComparison
{
    private int[] values = [];

    [GlobalSetup]
    public void Setup()
    {
        values = Enumerable.Range(-50_000, 100_000).ToArray();
        const long expected = 2_499_950_000;
        if (StandardLinq() != expected || ZLinq() != expected || FLinq() != expected)
            throw new InvalidOperationException("3つの実装は同じ合計を返す必要があります。");
    }

    [Benchmark(Baseline = true)]
    [LinqIntercept(false)]
    public long StandardLinq() => values.Where(static n => n > 0).Select(static n => (long)n * 2).Sum();

    [Benchmark]
    [LinqIntercept(false)]
    public long ZLinq() => values.AsValueEnumerable().Where(static n => n > 0).Select(static n => (long)n * 2).Sum();

    [Benchmark]
    [LinqIntercept(true)]
    public long FLinq() => Fused();

    [LinqIntercept(true)]
    private long Fused() => values.Where(static n => n > 0).Select(static n => (long)n * 2).Sum();
}
