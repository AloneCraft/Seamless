using System.Diagnostics;
using System.Reflection;
using Seamless.Database;
using Seamless.Management.Server;
using Seamless.Transactions;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class ManagementWalRecovery{
    [Fact]
    public void ExistingStoreWithMissingWalRequiresRecovery(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"management-missing-wal-"+Guid.NewGuid().ToString("N"));
        using(var initial=ManagementStore.Initialize(root,"admin","TestPassword-123")){}
        var wal=Path.Combine(root,"system","wal-prepared-v1");
        Directory.Move(wal,wal+"-offline");
        Assert.False(ManagementStore.CanInitialize(root));
        Assert.Equal("RecoveryRequired",Assert.Throws<global::Seamless.Management.ManagementException>(()=>new ManagementStore(root)).Code);
        Assert.False(Directory.Exists(wal));
    }

    [Fact]
    public void ExistingLockWithoutSystemDoesNotTriggerInitialization(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"management-missing-system-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using(File.Create(Path.Combine(root,"management.lock"))){}
        Assert.False(ManagementStore.CanInitialize(root));
        Assert.Throws<global::Seamless.Management.ManagementException>(()=>ManagementStore.Initialize(root,"admin","TestPassword-123"));
        Assert.False(Directory.Exists(Path.Combine(root,"system")));
    }

    [Theory]
    [InlineData(PreparedTransactionPhase.PreparationDurable,false)]
    [InlineData(PreparedTransactionPhase.CommitDurable,true)]
    public async Task RestartRestoresOnlyCommittedHistoryAndData(PreparedTransactionPhase phase,bool committed){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"management-wal-"+Guid.NewGuid().ToString("N"));
        using(var initial=ManagementStore.Initialize(root,"admin","TestPassword-123")){}
        var signal=Path.Combine(root,"crash-ready");
        var start=new ProcessStartInfo("dotnet"){UseShellExecute=false,CreateNoWindow=true};
        foreach(var argument in new[]{typeof(CrashProbe).Assembly.Location,"--management-wal-probe",root,phase.ToString()}){start.ArgumentList.Add(argument);}
        using var child=Process.Start(start)!;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try{
            while(!File.Exists(signal)){
                Assert.False(child.HasExited,"管理DBの準備境界に到達する前に停止しました。");
                await Task.Delay(25,timeout.Token);
            }
        }finally{
            if(!child.HasExited){child.Kill();}
            await child.WaitForExitAsync(timeout.Token);
        }
        using var owner=await WaitForReleasedLockAsync(Path.Combine(root,"management.lock"),timeout.Token);
        using(await WaitForReleasedLockAsync(Path.Combine(root,"system","store-v2","store.lock"),timeout.Token)){}
        using(await WaitForReleasedLockAsync(Path.Combine(root,"system","wal-prepared-v1","wal.lock"),timeout.Token)){}
        using var reopened=new ManagementStore(root,owner,leaveOwnerOpen:true);
        Assert.Equal("completed",reopened.Read<string>("probe","first"));
        Assert.Equal(committed?"interrupted":null,reopened.Read<string>("probe","second"));
        var expected=committed?new[]{"First","Second"}:new[]{"First"};
        Assert.Equal(expected,reopened.History(0,100,_=>true).Items.Select(item=>item.Action));
        Assert.Equal(expected,reopened.AuditEvents(new()).Items.Select(item=>item.ResultCode).Order(StringComparer.Ordinal));
        Assert.False(File.Exists(Path.Combine(root,"management.format")));
    }

    private static async Task<FileStream> WaitForReleasedLockAsync(string path,CancellationToken cancellationToken){
        // Windows can signal process exit before all of its file handles have finished closing.
        while(true){
            cancellationToken.ThrowIfCancellationRequested();
            try{return new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);}
            catch(IOException error)when(OperatingSystem.IsWindows()&&(error.HResult&0xFFFF) is 32 or 33){
                await Task.Delay(25,cancellationToken);
            }
        }
    }

    internal static int Run(string root,PreparedTransactionPhase phase){
        using var store=new ManagementStore(root);
        store.Write(()=>{store.Put("probe","first","completed");store.AddHistory("admin","system","First","probe",1);});
        var database=typeof(ManagementStore).GetField("database",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(store);
        var journal=typeof(DatabaseContainer).GetField("preparedSharedJournal",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(database);
        typeof(PreparedTransactionJournal).GetField("failureInjection",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(journal,(Action<PreparedTransactionPhase>)(current=>{
            if(current!=phase){return;}
            using(File.Create(Path.Combine(root,"crash-ready"))){}
            Thread.Sleep(Timeout.Infinite);
        }));
        store.Write(()=>{store.Put("probe","second","interrupted");store.AddHistory("admin","system","Second","probe",2);});
        return 4;
    }
}
