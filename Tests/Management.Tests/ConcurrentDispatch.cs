using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class ConcurrentDispatch{
    [Fact]public async Task StoreMovesCanceledWhileWaitingForTheStoreReturnACanceledTask(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"store-moves-cancellation-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        using var cancellation=new CancellationTokenSource();
        using var entered=new ManualResetEventSlim();
        var user=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        Thread? worker=null;
        Task<Task<PhysicalStoreMoveStatus[]>> read;
        lock(store.Gate){
            read=Task.Factory.StartNew(()=>{
                worker=Thread.CurrentThread;
                entered.Set();
                return service.ReadStoreMovesAsync(user,cancellation.Token);
            },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(()=>(worker!.ThreadState&ThreadState.WaitSleepJoin)!=0,TimeSpan.FromSeconds(5)));
            cancellation.Cancel();
        }
        var result=await read.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await result);
        Assert.Empty(await service.ReadStoreMovesAsync(user,CancellationToken.None));
    }

    [Fact]public async Task AsyncOperationsLeaveTheCallersSynchronizationContextBeforeDatabaseWork(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"dispatch-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        await using var operations=new ConcurrentManagementOperations(service);
        var user=new UserAccount("admin","",[new("*",ManagementPermission.All)]);
        var previous=SynchronizationContext.Current;Task<SynchronizationContext?> result;
        try{
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            result=operations.InvokeAuthenticatedTaskAsync(()=>user,(_,_)=>Task.FromResult(SynchronizationContext.Current),CancellationToken.None);
        }finally{SynchronizationContext.SetSynchronizationContext(previous);}
        Assert.Null(await result.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
