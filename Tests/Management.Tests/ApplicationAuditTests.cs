using System.Runtime.Loader;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;

/// <summary>Server が自分の型で DB を開き直すときと、古い版を消すときに、監査記録の書き写しと重なっても記録と行を失わないことを確かめる。</summary>
[Collection("AuditStorage")]
public sealed class ApplicationAuditTests{
    // 開いている DB のログを読んでいる途中と、閉じている DB のログを書き写し側が開いている途中の両方で確かめる。
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningTheApplicationWaitsForTheTransferInProgress(bool opened){
        var root=Root();
        CreatePendingAudit(root,replace:false);
        using var store=new ManagementStore(root);
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        var active=store.DatabaseDefinition("Native");
        // Server が参照している DLL の型の代わり。公開時に作った DLL とは別に読み込む。
        var context=new AssemblyLoadContext("ApplicationAudit",true);
        using var unload=new Unloading(context);
        var type=context.LoadFromStream(new MemoryStream(new RuntimeCompiler().Compile(active.Definition.Source).AssemblyBytes)).GetType("Model.Db")!;
        if(opened){Assert.Equal(1,Assert.Single(runtime.CountRows(active)).Value);}
        using var resume=new ManualResetEventSlim();
        var paused=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AuditTransferCheckpoint=phase=>{
            if(phase=="BeforeTargetCommit"){
                paused.TrySetResult();
                if(!resume.Wait(TimeSpan.FromMinutes(1))){throw new TimeoutException("書き写しの再開を待てませんでした。");}
            }
        };
        var transfer=Task.Run(()=>runtime.DrainAuditOnceAsync());
        Task<Seamless.Database.DatabaseContainer> opening;
        try{
            await paused.Task.WaitAsync(TimeSpan.FromMinutes(1));
            opening=Task.Run(()=>runtime.OpenApplication(active,type));
            Assert.NotSame(opening,await Task.WhenAny(opening,Task.Delay(500)));
        }finally{resume.Set();}
        await transfer.WaitAsync(TimeSpan.FromMinutes(1));
        var database=await opening.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.Same(type,database.GetType());
        Assert.Equal(1,Assert.Single(runtime.CountRows(active)).Value);
        Assert.Single(store.AuditEvents(new(Action:AuditAction.DataChange)).Items);
        var origin=Assert.Single(store.PlacementRecords<AuditOrigin>("auditOrigin"));
        Assert.Null(origin.ErrorCode);
        Assert.Equal(origin.DurableLsn,origin.AcknowledgedLsn);
    }

    [Fact]
    public void SupersededGenerationIsRemovedAfterItsAuditIsTransferred(){
        var root=Root();
        CreatePendingAudit(root,replace:true);
        using var store=new ManagementStore(root);
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        var active=store.DatabaseDefinition("Native");
        var origin=Assert.Single(store.PlacementRecords<AuditOrigin>("auditOrigin"),origin=>origin.StoragePath!=active.StoragePath);
        var old=Path.Combine(root,origin.StoragePath);
        // 書き写せないときは、記録の入っている古い版を消さない。
        runtime.AuditTransferCheckpoint=static phase=>{if(phase=="BeforeTargetCommit"){throw new IOException("書き写しの失敗");}};
        Assert.Equal("RecoveryRequired",Assert.Throws<ManagementException>(()=>runtime.RemoveSupersededGenerations(active,CancellationToken.None)).Code);
        Assert.True(Directory.Exists(old));
        Assert.Empty(store.AuditEvents(new(Action:AuditAction.DataChange)).Items);
        runtime.AuditTransferCheckpoint=null;
        runtime.RemoveSupersededGenerations(active,CancellationToken.None);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(Path.Combine(root,active.StoragePath)));
        Assert.Single(store.AuditEvents(new(Action:AuditAction.DataChange)).Items);
        Assert.True(store.Read<AuditOrigin>("auditOrigin",origin.WalId.ToString("N"))!.Drained);
        Assert.Equal(1,Assert.Single(runtime.CountRows(active)).Value);
        runtime.RemoveSupersededGenerations(active,CancellationToken.None);
        Assert.Single(store.AuditEvents(new(Action:AuditAction.DataChange)).Items);
    }

    // 監査記録を書き写す前の行を1件残す。replace なら、その後で新しい版へ切り替える。
    private static void CreatePendingAudit(string root,bool replace){
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var user=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
        var definition=NativeWorkflow.Database();
        NativeWorkflow.Publish(service,user,definition);
        NativeWorkflow.Publish(service,user,new Definition("insert","Native",DefinitionKind.Query,"Model.Updates","Run",new("1",[new("Update.cs","""
            using Seamless.Management.Server;
            namespace Model;
            public static class Updates{public static int Run(ManagementExecutionContext context){context.GetDatabase<Db>().Rows.Insert(new Tables.Row(new(1),9));return 9;}}
            """)],[]),true));
        Assert.Single(service.Execute(user,new("insert",null,ManagementJson.Element(new{})),CancellationToken.None));
        if(replace){NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="2"}},1,1);}
        Assert.Empty(store.AuditEvents(new(Action:AuditAction.DataChange)).Items);
    }

    private sealed class Unloading(AssemblyLoadContext context):IDisposable{public void Dispose()=>context.Unload();}
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"application-audit-"+Guid.NewGuid().ToString("N"));
}
