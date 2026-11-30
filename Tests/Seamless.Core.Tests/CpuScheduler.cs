using Seamless.Execution;
using Scheduler=Seamless.Execution.CpuScheduler;
namespace Execution.Tests;

[Collection("HostCpuScheduler")]
public sealed class CpuScheduler{
    [Fact]
    public void NumaWorkerPlanSpreadsAcrossNonemptyNodesAndRespectsCapacity(){
        var placement=new NumaScanPlacement([0b0001,0b1110]);
        Assert.Equal(new nuint[]{0b1110,0b0001},placement.Assign(2));
        Assert.Equal(new nuint[]{0b1110,0b0001,0b1110,0b1110},placement.Assign(4));
        Assert.Throws<ArgumentOutOfRangeException>(()=>placement.Assign(5));
        Assert.Throws<ArgumentException>(()=>new NumaScanPlacement([0b1100,0b1010]));
    }

    [Fact]
    public void NumaWorkerPlanUsesMeasuredNodeIdsAndNeverExceedsTheLocalCpuCapacity(){
        var placement=new NumaScanPlacement([
            new NumaScanPlacement.Node(7,0b000111),
            new NumaScanPlacement.Node(3,0b111000),
        ]);
        Span<int> samples=stackalloc int[64];
        samples.Clear();
        samples[7]=48;
        samples[3]=8;
        samples[12]=8;
        Assert.Equal(new nuint[]{0b000111,0b000111},placement.Assign(2,samples,64));
        Assert.Equal(new nuint[]{0b000111,0b000111,0b000111,0b111000},placement.Assign(4,samples,64));
        Assert.Equal(new nuint[]{0b000111,0b000111,0b000111},placement.Assign(4,samples,64,preferReduced:true));
        samples[7]=47;
        Assert.Equal(4,placement.Assign(4,samples,64,preferReduced:true).Length);
        samples[7]=0;
        samples[12]=56;
        Assert.Equal(new nuint[]{0b000111,0b111000},placement.Assign(2,samples,64));
    }

    [Fact]
    public void WindowsNumaChunkRestoresAffinityAfterAFailure(){
        var allowed=NumaScanPlacement.AllowedWindowsProcessors();
        if(System.Numerics.BitOperations.PopCount((ulong)allowed)<2){return;}
        var first=allowed&unchecked((nuint)0-allowed);
        var remaining=allowed&~first;
        var second=remaining&unchecked((nuint)0-remaining);
        Assert.Equal("scan failure",Assert.Throws<InvalidOperationException>(()=>NumaScanPlacement.RunOnNode<int>(first,()=>{
            Assert.Equal(first,(nuint)1<<Thread.GetCurrentProcessorId());
            throw new InvalidOperationException("scan failure");
        })).Message);
        Assert.Equal(second,NumaScanPlacement.RunOnNode(second,()=>(nuint)1<<Thread.GetCurrentProcessorId()));
        Assert.Equal(first,NumaScanPlacement.RunOnNode(first,()=>(nuint)1<<Thread.GetCurrentProcessorId()));
    }
    [Fact]
    public async Task HostSlotsBoundConcurrentChunksAndAreReturnedAfterCancellationAndExceptions(){
        var scheduler=Scheduler.Shared;var capacity=scheduler.Usage.Capacity;
        using var entered=new CountdownEvent(capacity);using var finish=new ManualResetEventSlim();using var cancelled=new CancellationTokenSource();
        var workers=Enumerable.Range(0,capacity).Select(_=>Task.Run(async()=>await scheduler.RunAsync(()=>{entered.Signal();if(!finish.Wait(TimeSpan.FromSeconds(10))){throw new TimeoutException();}return 1;}))).ToArray();
        Task<int>? waiting=null;
        try{
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));Assert.Equal(capacity,scheduler.Usage.Active);
            waiting=Task.Run(async()=>await scheduler.RunAsync<int>(()=>throw new InvalidOperationException("A cancelled waiter ran."),cancelled.Token));
            cancelled.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await waiting);Assert.Equal(capacity,scheduler.Usage.Active);
        }finally{finish.Set();await Task.WhenAll(workers);}
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await scheduler.RunAsync<int>(()=>throw new InvalidOperationException()));
        Assert.Equal(0,scheduler.Usage.Active);Assert.Equal(0,scheduler.Usage.Outstanding);Assert.True(scheduler.Usage.PeakActive<=capacity);
    }
    [Fact]
    public async Task IoWaitReturnsSlotsAndCallbacksReacquireThemWithoutCreatingNestedWorkers(){
        var scheduler=Scheduler.Shared;var capacity=scheduler.Usage.Capacity;
        using var waiting=new CountdownEvent(capacity);using var finish=new ManualResetEventSlim();
        var workers=Enumerable.Range(0,capacity).Select(_=>Task.Run(async()=>await scheduler.RunAsync(()=>{
            using(var io=Scheduler.SuspendForIo()){
                waiting.Signal();if(!finish.Wait(TimeSpan.FromSeconds(10))){throw new TimeoutException();}
                using var callback=Scheduler.EnterCallback();Assert.True(scheduler.IsExecuting);
            }
            return scheduler.RunAsync(()=>1).GetAwaiter().GetResult();
        }))).ToArray();
        try{Assert.True(waiting.Wait(TimeSpan.FromSeconds(10)));Assert.Equal(0,scheduler.Usage.Active);Assert.Equal(7,await scheduler.RunAsync(()=>7));}
        finally{finish.Set();await Task.WhenAll(workers);}
        Assert.Equal(0,scheduler.Usage.Active);Assert.Equal(0,scheduler.Usage.Outstanding);Assert.True(scheduler.Usage.PeakActive<=capacity);
    }
}
