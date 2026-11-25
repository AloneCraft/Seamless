using Benchmark.Dynamic.Core;
using Benchmark.Dynamic.Worker;

namespace Benchmark.Dynamic.Tests;

internal static class DynamicWorkerRetry{
    // 物理メモリの見張りによる取り消し(Canceled)は、PC 全体の負荷のせいで、クエリの結果ではない。
    // 待ってやり直し、それでも取り消されたら判定できなかったものとして失敗にする(通ったことにはしない)。
    public static async Task<WorkerSourceExecutionCompletedEvent> RunAsync(Func<Task<WorkerSourceExecutionCompletedEvent>> run){
        for(var attempt=0;;attempt++){
            var result=await run();
            if(result.Status!=WorkerExecutionStatus.Canceled||attempt>=8){
                return result;
            }
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }
}
