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
        var plans=await embedded.PlansAsync(dbDef.Id);
        Assert.NotNull(plans);
        var rows=await embedded.ReadRowsAsync(new(dbDef.Database,"Rows",10));
        Assert.NotNull(rows);
        Assert.Empty(rows.Rows);
    }
}
