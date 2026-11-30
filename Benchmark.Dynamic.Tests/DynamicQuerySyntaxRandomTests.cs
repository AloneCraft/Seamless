using Benchmark.Dynamic.Core;
using Benchmark.Dynamic.Worker;

namespace Benchmark.Dynamic.Tests;

/// <summary>
/// 乱数で作った拡張メソッドの連鎖を、クエリ式で書き直して全経路の結果を比べる。
/// 同じ IR をメソッド形でも回し、メソッド形では通るのにクエリ式で落ちたものだけを、この試験の失敗にする
/// (メソッド形でも落ちるものは既存の不具合で、出力に並べるだけにする)。
/// 1段・2段の固定チェインのクエリ版(DynamicChainCorpusTests)のあとに回す。
/// </summary>
[Collection(DynamicWorkerTestCollection.Name)]
public sealed class DynamicQuerySyntaxRandomTests(ITestOutputHelper output){
    private const int InputElementCount=16;
    private const string CountVariable="BENCHMARK_QUERY_RANDOM_COUNT";

    [Fact,Trait("Category","ChainCorpus")]
    public Task 乱数で作った連鎖のクエリ式が全経路一致する_普段の件数()=>RunAsync(ReadCount(64));

    [Fact,Trait("Category","ChainCorpusFull")]
    public Task 乱数で作った連鎖のクエリ式が全経路一致する_夜間の件数()=>RunAsync(ReadCount(1000));

    [Theory,Trait("Category","ChainCorpus")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TsavoriteFixedSeedMethodChainsMatchAcrossLogResidency(bool evict){
        var seed=Seed256.Parse("0x51E7");
        const SourceTarget target=SourceTarget.SystemTsavorite;
        var runner=new DynamicWorkerExecutionRunner();
        var generator=new RandomQueryGenerator();
        var settings=new WorkerStorageSettings(Kind:"Temporary",IndexBytes:4096,PageBytes:4096,SegmentBytes:65536,MemoryBytes:65536,
            EvictTsavoriteLog:evict);
        var failures=new List<string>();
        for(var index=0;index<6;index++){
            var query=generator.Generate(new RandomQueryGenerationOptions{
                MasterSeed=seed,QueryIndex=index,SourceTarget=target,OperatorCount=3+index%3,MaximumDepth=5,
                InputElementCount=InputElementCount,EnableBinaryOperators=false,EnableNestedOperators=true,
            }) with{Style=QueryEmissionStyle.Method};
            var failure=await ExecuteAsync(runner,seed,target,query,index,settings);
            if(failure is not null){failures.Add($"index={index}: {failure}");}
        }
        Assert.Empty(failures);
    }

    private static int ReadCount(int fallback){
        var text=Environment.GetEnvironmentVariable(CountVariable);
        return int.TryParse(text,out var count)&&count>0?count:fallback;
    }

    private async Task RunAsync(int count){
        var seed=Seed256.Parse("0x51E7");
        var target=SourceTarget.SystemArray;
        var runner=new DynamicWorkerExecutionRunner();
        var generator=new RandomQueryGenerator();
        var queryOnly=new List<string>();
        var alsoMethod=new List<string>();
        for(var index=0;index<count;index++){
            var generated=generator.Generate(new RandomQueryGenerationOptions{
                MasterSeed=seed,
                QueryIndex=index,
                SourceTarget=target,
                OperatorCount=3+index%5,
                MaximumDepth=4,
                InputElementCount=InputElementCount,
                EnableBinaryOperators=true,
                EnableNestedOperators=true,
            });
            var query=await ExecuteAsync(runner,seed,target,generated with{Style=QueryEmissionStyle.QuerySyntax},index);
            if(query is null){
                continue;
            }
            var method=await ExecuteAsync(runner,seed,target,generated with{Style=QueryEmissionStyle.Method},index);
            var text=$"index={index}: {query}{Environment.NewLine}{(global::Benchmark.Dynamic.Core.QueryExpressionFormatter.Format(generated))}";
            (method is null?queryOnly:alsoMethod).Add(text);
        }
        foreach(var item in alsoMethod){
            output.WriteLine("メソッド形でも落ちる(既存の不具合): "+item);
        }
        Assert.True(
            queryOnly.Count==0,
            $"クエリ式だけで落ちた {queryOnly.Count}/{count} 件(メソッド形でも落ちたのは {alsoMethod.Count} 件):{Environment.NewLine}{string.Join(Environment.NewLine+Environment.NewLine,queryOnly)}");
    }

    // 通れば null、落ちれば理由。
    private static async Task<string?> ExecuteAsync(DynamicWorkerExecutionRunner runner,Seed256 seed,SourceTarget target,QueryIrDocument query,int index,WorkerStorageSettings? storage=null){
        var request=new WorkerRunRequest(
            $"query-random-{index}",
            seed,
            1,
            query.RequestedOperatorCount,
            query.MaximumDepth,
            InputElementCount,
            OperatorSetMode.Maximum,
            [target],
            new WorkerMeasurementProfile("Corpus-v1",0,1,0,1),
            RandomQueryGenerator.GeneratorVersion,
            QueryCapabilityProfile.CurrentProfileVersion.ToString(),
            BuiltInOperatorCatalog.OperatorSetVersion.ToString(),StorageSettings:storage);
        var result=await DynamicWorkerRetry.RunAsync(()=>runner.ExecuteAsync(request,query,index,target,0,CancellationToken.None));
        Assert.False(result.Status==WorkerExecutionStatus.Canceled,$"index={index}: 取り消されて判定できなかった(物理メモリの見張りなど): {result.DiagnosticsJson}");
        if(storage is not null&&Environment.GetEnvironmentVariable("SEAMLESS_TEST_RESULT_ROOT") is {Length:>0} root){
            Directory.CreateDirectory(root);
            var evidence=System.Text.Json.JsonSerializer.Serialize(new{Seed=seed.ToString(),Index=index,Target=target.ToString(),
                Storage=storage,InputElementCount,Query=query,Expression=global::Benchmark.Dynamic.Core.QueryExpressionFormatter.Format(query),Result=result});
            File.WriteAllText(Path.Combine(root,$"tsavorite-random-{storage.EvictTsavoriteLog}-{index}.json"),evidence);
        }
        return result.Status==WorkerExecutionStatus.Succeeded&&result.AssemblyUnloaded
            ?null
            :$"Status={result.Status}, ALC={result.AssemblyUnloaded}{Environment.NewLine}{result.DiagnosticsJson}{Environment.NewLine}{result.ResultJson}";
    }
}
