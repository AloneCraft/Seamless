using System.IO.Pipes;
using System.Net;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class LocalOwnerServerTests{
    [Fact]public Task CoLocatedServerSharesTheStoreWithCSharpClientsAndOwnerLaunch()=>ManagementTransport.WithServerCertificate(async certificate=>{
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"server-web-"+Guid.NewGuid().ToString("N"));
        using var store=ManagementStore.Initialize(root,"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        await using var operations=new ConcurrentManagementOperations(service);
        await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service,certificate,new(IPAddress.Loopback,0));
        server.Start();
        var managerConnection=LocalManagerConnection.Publish(root,store.InstanceId,server.PipeName!);
        try{
            Assert.False(File.Exists(Path.Combine(root,Seamless.Management.LocalServerConnection.FileName)));
            Assert.Equal(store.InstanceId,(await operations.InfoAsync()).InstanceId);
            await Task.WhenAll(Enumerable.Range(0,4).Select(async _=>{
                using var client=new ManagementClient("localhost",server.Port,certificate);
                await client.LoginAsync("admin","TestPassword-123");
                Assert.Equal(store.InstanceId,(await client.InfoAsync()).InstanceId);
                Assert.True(Assert.Single((await client.DatabasesAsync()).Items).IsSystem);
            }));
            using var local=ManagementClient.ForLocalPipe(server.PipeName!);
            Assert.Equal(ManagementPermission.All,Assert.Single((await local.LocalIdentityAsync()).Grants).Permissions);
            var externalTarget=new{database="test",definitionId="id",version=1,artifactHash="hash",includeRows=true,destination="other"};
            using var remote=new ManagementClient("localhost",server.Port,certificate);
            await remote.LoginAsync("admin","TestPassword-123");
            Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(
                ()=>remote.CallAsync<object>("previewExport","",externalTarget))).Code);
            // 所有者の接続は書き出しの処理まで届き、指定した DB が無いことを返す。
            Assert.Equal("NotFound",(await Assert.ThrowsAsync<ManagementException>(
                ()=>local.CallAsync<object>("previewExport","",externalTarget))).Code);
        }finally{managerConnection.Remove(root);}
    });
    [Fact]public async Task EmbeddedHostExecutesReadRowsCommitRowsAndPlans(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"web-ops-"+Guid.NewGuid().ToString("N"));
        using var embedded=InProcessManagementHost.Create(root);
        var dbDef=NativeWorkflow.Database();
        var draft=await embedded.SaveDraftAsync(new(dbDef,0,0));
        var preview=await embedded.PreviewAsync(new(dbDef.Id,draft.Revision));
        Assert.True(preview.CanApply);
        var apply=await embedded.ApplyAsync(new(dbDef.Id,draft.Revision,preview.Token,Guid.NewGuid()));
        Assert.Equal(OperationState.Succeeded,apply.State);
        var rows=await embedded.ReadRowsAsync(new(dbDef.Database,"Rows",10));
        Assert.NotNull(rows);
        Assert.Empty(rows.Rows);
    }
    /// <summary>停止の合図と同時に接続口を閉じ始めても、停止を頼んだ側は必ず返事を受け取る。</summary>
    [Fact]public async Task StopApplicationRepliesBeforeTheServerCloses(){
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var store=CreateStopStore();
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        var closing=new Lazy<Task>(()=>server.DisposeAsync().AsTask());
        var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // DisposeAsync は、呼んだ時点で送信の取り消しまで進む。停止の直後に閉じる処理が割り込む最も早い形になる。
        service.Application=new(false,()=>{_=closing.Value;stopped.TrySetResult();});
        try{
            server.Start();
            using var client=ManagementClient.ForLocalPipe(server.PipeName!);
            var state=await client.CallAsync<ApplicationState>("stopApplication","",new{},deadline.Token);
            Assert.Equal(Environment.CurrentDirectory,state.WorkingDirectory);
            Assert.False(state.Development);
            await stopped.Task.WaitAsync(deadline.Token);
        }finally{await closing.Value.WaitAsync(deadline.Token);}
    }
    /// <summary>返事を送っている間に、Ctrl+C などの別の理由で閉じ始めても、受け付けた停止の返事は届く。</summary>
    [Fact]public async Task StopApplicationReplySurvivesAnotherShutdown(){
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var store=CreateStopStore();
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
        var closing=new Lazy<Task>(()=>server.DisposeAsync().AsTask());
        var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Application=new(false,()=>stopped.TrySetResult());
        try{
            server.Start();
            await using var pipe=await ConnectAsync(server,deadline.Token);
            var request=StopRequest();
            await ManagementWire.WriteAsync(pipe,request,deadline.Token);
            await WaitForReplyAsync(server,stopped.Task,deadline.Token);
            _=closing.Value;
            var response=await ManagementWire.ReadAsync<RpcResponse>(pipe,deadline.Token);
            Assert.Equal(request.Id,response.Id);
            Assert.Null(response.ErrorCode);
            await stopped.Task.WaitAsync(deadline.Token);
        }finally{await closing.Value.WaitAsync(deadline.Token);}
    }
    /// <summary>返事を送れなくても、受け付けた停止は行う。</summary>
    [Fact]public Task StopApplicationStopsWhenTheReplyCannotBeSent()=>ManagementTransport.WithServerCertificate(async certificate=>{
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var store=CreateStopStore();
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        {
            // 送信の予算が足りず、返事を必ず送れないとき
            var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Application=new(false,()=>stopped.TrySetResult());
            await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service,certificate,new(IPAddress.Loopback,0),null,1,null);
            server.Start();
            using var client=ManagementClient.ForLocalPipe(server.PipeName!);
            await Assert.ThrowsAnyAsync<IOException>(()=>client.CallAsync<ApplicationState>("stopApplication","",new{},deadline.Token));
            await stopped.Task.WaitAsync(deadline.Token);
        }
        {
            // 返事を受け取らずに、相手が接続を切ったとき
            var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Application=new(false,()=>stopped.TrySetResult());
            await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
            server.Start();
            await using(var pipe=await ConnectAsync(server,deadline.Token)){
                await ManagementWire.WriteAsync(pipe,StopRequest(),deadline.Token);
                await WaitForReplyAsync(server,stopped.Task,deadline.Token);
            }
            await stopped.Task.WaitAsync(deadline.Token);
        }
    });
    private static ManagementStore CreateStopStore()=>
        ManagementStore.Initialize(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"stop-"+Guid.NewGuid().ToString("N")),"admin","TestPassword-123");
    private static RpcRequest StopRequest()=>new(Guid.NewGuid(),"stopApplication",null,"",ManagementJson.Element(new{}));
    private static async Task<NamedPipeClientStream> ConnectAsync(Seamless.Management.Server.ManagementServer server,CancellationToken cancellation){
        var pipe=new NamedPipeClientStream(".",server.PipeName!,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        try{await pipe.ConnectAsync(5000,cancellation);return pipe;}
        catch{await pipe.DisposeAsync();throw;}
    }
    // Windows のパイプは、相手が読むまで送信が終わらない。Linux では送信がすぐ終わるので、停止まで進んだことでも先へ進む。
    private static async Task WaitForReplyAsync(Seamless.Management.Server.ManagementServer server,Task stopped,CancellationToken cancellation){
        while(server.PendingWriteBytes==0&&!stopped.IsCompleted){await Task.Delay(1,cancellation);}
    }
}
