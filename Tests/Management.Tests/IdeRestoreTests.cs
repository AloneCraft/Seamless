using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;

/// <summary>復元したデータへの切り替えを、対象が運用用か開発用かと、バックアップの版で受け付けるか断るかを確かめる。</summary>
public sealed class IdeRestoreTests{
    [Fact]
    public async Task ProductionRejectsABackupOfAnotherVersionAndKeepsItsRows(){
        var (root,solution,key,old,current)=await CreateAsync();
        var candidate=IdeRestore.Prepare(solution,old,key,CancellationToken.None);
        var ready=Path.Combine(solution,".seamless","restore","ready",candidate.Id.ToString("N"));
        var before=Files(Path.Combine(ready,"store","generations"));
        Assert.NotEmpty(before);
        var error=Assert.Throws<ManagementException>(()=>IdeRestore.Switch(solution,root,candidate.Id,production:true));
        Assert.Equal("Conflict",error.Code);
        Assert.Contains("違う版",error.Message,StringComparison.Ordinal);
        // 切替候補も、今の運用用も、断る前のまま残る。
        Assert.Equal(before,Files(Path.Combine(ready,"store","generations")));
        Assert.Equal(candidate,Assert.Single(IdeRestore.Pending(solution,root)));
        await AssertRowsAsync(root,2,1,2);
        // 同じ候補を開発用へ戻すことはできる。
        IdeRestore.Switch(solution,root,candidate.Id);
        await AssertRowsAsync(root,3,1);
        Assert.Empty(IdeRestore.Pending(solution,root));
        // 今の版で作ったバックアップでも、この管理領域が別の版へ戻った後は、運用用としては受け付けない。
        var newer=IdeRestore.Prepare(solution,current,key,CancellationToken.None);
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>IdeRestore.Switch(solution,root,newer.Id,production:true)).Code);
    }

    [Fact]
    public async Task ProductionAcceptsABackupOfTheSameVersion(){
        var (root,solution,key,_,current)=await CreateAsync();
        await InsertAsync(root,3);
        await AssertRowsAsync(root,2,1,2,3);
        var candidate=IdeRestore.Prepare(solution,current,key,CancellationToken.None);
        IdeRestore.Switch(solution,root,candidate.Id,production:true);
        await AssertRowsAsync(root,3,1,2);
        Assert.Empty(IdeRestore.Pending(solution,root));
    }

    // 版1でバックアップし、版2へ公開して行を足してから、もう一度バックアップする。
    private static async Task<(string Root,string Solution,string Key,string Old,string Current)> CreateAsync(){
        var root=NewRoot();
        var key=Path.Combine(NewRoot(),"recovery.der");
        var definition=NativeWorkflow.Database();
        string old,current;
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
            var user=Login(service);
            NativeWorkflow.Publish(service,user,definition);
            await service.CommitRowsAsync(user,new("Native",1,Guid.NewGuid(),[Row(1)]));
            old=Backup(service,user);
            NativeWorkflow.Publish(service,user,definition with{Source=definition.Source with{Revision="2",
                Files=[definition.Source.Files.Single() with{Text=definition.Source.Files.Single().Text+"\n// 版2\n"}]}},1,1);
            await service.CommitRowsAsync(user,new("Native",2,Guid.NewGuid(),[Row(2)]));
            current=Backup(service,user);
            await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);
            server.Start();
            using var client=ManagementClient.ForLocalPipe(server.PipeName!);
            Directory.CreateDirectory(Path.GetDirectoryName(key)!);
            File.WriteAllBytes(key,await client.ExportDatabaseBackupRecoveryKeyAsync());
        }
        await AssertRowsAsync(root,2,1,2);
        return (root,NewRoot(),key,old,current);
    }

    private static string Backup(Seamless.Management.Server.ManagementService service,UserAccount user){
        var operation=service.CreateDatabaseBackup(user,new("db",Guid.NewGuid()),CancellationToken.None);
        Assert.Equal(OperationState.Succeeded,operation.State);
        return operation.Destination;
    }

    private static async Task InsertAsync(string root,int id){
        using var store=new ManagementStore(root);
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        await service.CommitRowsAsync(Login(service),new("Native",store.DatabaseDefinition("Native").Version,Guid.NewGuid(),[Row(id)]));
    }

    private static async Task AssertRowsAsync(string root,long version,params int[] ids){
        using var store=new ManagementStore(root);
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var page=await service.ReadRowsAsync(Login(service),new("Native","Rows"));
        Assert.Equal(version,store.DatabaseDefinition("Native").Version);
        Assert.Equal(ids,page.Rows.Select(static row=>row.Values.GetProperty("id").GetInt32()).Order());
    }

    private static TableRowChange Row(int id)=>new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=id,Value=id*10}));
    private static string[] Files(string folder)=>Directory.GetFiles(folder,"*",SearchOption.AllDirectories).Select(path=>Path.GetRelativePath(folder,path)).Order(StringComparer.Ordinal).ToArray();
    private static UserAccount Login(Seamless.Management.Server.ManagementService service)=>service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
    private static string NewRoot()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"ide-restore-"+Guid.NewGuid().ToString("N"));
}
