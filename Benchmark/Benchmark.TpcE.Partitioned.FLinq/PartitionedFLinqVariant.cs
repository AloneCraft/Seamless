namespace Benchmark.TpcE.Partitioned.FLinq;
/// <summary>Partitioned × FLinq の組み合わせの入口。</summary>
public sealed class PartitionedFLinqVariant:global::Benchmark.TpcE.Core.ITpcEVariant{
    public string Name=>"partitioned-flinq";
    public string ShortName=>"TF";
    public global::Benchmark.TpcE.Core.ITpcEEngine Open(global::Seamless.Execution.Store store,global::Benchmark.TpcE.Core.TpcEScale scale){
        return new global::Shared.TpcE.Transactions.TpcEEngine(new TpcEDatabase(store,scale));
    }
}
