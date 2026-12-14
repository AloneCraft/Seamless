namespace Seamless.Management.Server;
internal enum DevelopmentDataAction{Prepare,Confirm,Cancel}
internal sealed record DevelopmentDataRequest(string ProjectPath,string DefinitionId,Guid OperationId,DevelopmentDataAction Action);
internal sealed record DevelopmentDataPoint(Guid InstanceId,long Version,string ArtifactHash,long Position,string DirectHash);
internal sealed record DevelopmentDataTransfer(string Root,string DefinitionId,Guid OperationId,Guid InstanceId,Guid SourceInstance,DevelopmentDataPoint? Target=null);
internal sealed record DevelopmentDataProbe(DevelopmentDataPoint? Target,DevelopmentDataResult? Pending);
internal sealed record DevelopmentDataResult(Guid OperationId,string DefinitionId,Guid SourceInstance,long PublishedVersion,DateTimeOffset SavedAt,
    long TestVersion,long Rows,string? Backup=null);
internal interface IDevelopmentDataOperations{
    Task<DevelopmentDataResult> TransferAsync(DevelopmentDataRequest request,CancellationToken cancellation);
}
public sealed partial class ConcurrentManagementOperations:IDevelopmentDataOperations{
    Task<DevelopmentDataResult> IDevelopmentDataOperations.TransferAsync(DevelopmentDataRequest request,CancellationToken cancellation)=>
        this.InvokeTaskAsync(()=>this.service.TransferDevelopmentDataAsync(this.owner,request,cancellation),cancellation);
}
public sealed partial class InProcessManagementHost:IDevelopmentDataOperations{
    Task<DevelopmentDataResult> IDevelopmentDataOperations.TransferAsync(DevelopmentDataRequest request,CancellationToken cancellation)=>
        this.InvokeAsync((service,user)=>service.TransferDevelopmentDataAsync(user,request,cancellation).GetAwaiter().GetResult(),cancellation).AsTask();
}
public sealed partial class BrowserManagementOperations:IDevelopmentDataOperations{
    Task<DevelopmentDataResult> IDevelopmentDataOperations.TransferAsync(DevelopmentDataRequest request,CancellationToken cancellation)=>
        this.InvokeAsync(()=>this.operations switch{
            IDevelopmentDataOperations local=>local.TransferAsync(request,cancellation),
            ManagementClient client=>client.CallAsync<DevelopmentDataResult>("developmentData","",request,cancellation),
            _=>throw new ManagementException("Unsupported","この接続では公開データを取り込めません。")
        });
}
public sealed partial class ManagementService{
    // 公開側は DB だけを固定する。取り込み先の DLL と移行指定はテスト側だけで実行する。
    internal async Task<DevelopmentDataResult> TransferDevelopmentDataAsync(UserAccount actor,DevelopmentDataRequest request,CancellationToken cancellation){
        if(!IsManagedSourceOwner(actor)||this.TestDatabaseId is not null){
            throw new ManagementException("Permission","公開側のローカル所有者から実行してください。");
        }
        var root=DevelopmentSolution.RootFor(request.ProjectPath)??throw new ManagementException("InvalidRequest","開発用 Server を選択してください。");
        var project=SourceWorkspace.Open(root);
        if(request.OperationId==Guid.Empty||project.Current.Definition.Id!=request.DefinitionId||project.Current.Definition.Kind!=DefinitionKind.Database){
            throw new ManagementException("Conflict","開発プロジェクトの対象 DB が異なります。");
        }
        var target=Path.Combine(root,".seamless","test");
        SourceWorkspace.CheckLinks(target);
        var endpoint=LocalServerConnection.Read(target);
        if(endpoint?.GetPipeEndpoint() is not{} pipe){throw new ManagementException("NotFound","このプロジェクトのテスト用 Server を起動してください。");}
        if(endpoint.InstanceId==this.store.InstanceId||ManagementPlacement.Overlaps(this.store.Root,target)){
            throw new ManagementException("Conflict","公開元とテスト用 DB の管理領域を分けてください。");
        }
        using var client=ManagementClient.ForLocalPipe(pipe);
        var transfer=new DevelopmentDataTransfer(target,request.DefinitionId,request.OperationId,endpoint.InstanceId,this.store.InstanceId);
        if(request.Action is DevelopmentDataAction.Confirm or DevelopmentDataAction.Cancel){
            var action=request.Action==DevelopmentDataAction.Confirm?"confirmDevelopmentData":"cancelDevelopmentData";
            return await client.CallAsync<DevelopmentDataResult>(action,"",transfer,cancellation).ConfigureAwait(false);
        }
        if(request.Action!=DevelopmentDataAction.Prepare){throw new ManagementException("InvalidRequest","取り込みの操作が不正です。");}
        var probe=await client.CallAsync<DevelopmentDataProbe>("inspectDevelopmentData","",transfer,cancellation).ConfigureAwait(false);
        // 取得直後に回線が切れた場合も、同じ候補の内容を確認してから選び直せる。
        if(probe.Pending is{} pending){return pending;}
        var staging=DevelopmentSourceSnapshot.DirectoryFor(transfer);
        this.runtime.ExportDevelopmentData(transfer,staging,cancellation);
        try{
            return await client.CallAsync<DevelopmentDataResult>("prepareDevelopmentData","",transfer with{Target=probe.Target},cancellation).ConfigureAwait(false);
        }finally{
            SourceWorkspace.CheckLinks(staging);
            if(Directory.Exists(staging)){Directory.Delete(staging,true);}
        }
    }
    internal object ReceiveDevelopmentData(UserAccount actor,string operation,DevelopmentDataTransfer request,CancellationToken cancellation){
        var root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.store.Root));
        if(!IsManagedSourceOwner(actor)||string.IsNullOrEmpty(this.TestDatabaseId)||this.TestDatabaseId!=request.DefinitionId||
            request.OperationId==Guid.Empty||request.InstanceId!=this.store.InstanceId||request.SourceInstance==Guid.Empty||
            request.SourceInstance==request.InstanceId||Path.GetRelativePath(root,request.Root)!="."||
            Path.GetFileName(root)!="test"||Path.GetFileName(Path.GetDirectoryName(root))!=".seamless"){
            throw new ManagementException("Permission","対象のテスト用 Server と接続先が一致しません。");
        }
        SourceWorkspace.CheckLinks(root);
        return operation switch{
            "inspectDevelopmentData"=>this.runtime.ProbeDevelopmentData(request,cancellation),
            "prepareDevelopmentData"=>this.runtime.PrepareDevelopmentData(request,cancellation),
            "confirmDevelopmentData"=>this.runtime.FinishDevelopmentData(request,actor.Name,true,cancellation,this.PublicationCheckpoint),
            "cancelDevelopmentData"=>this.runtime.FinishDevelopmentData(request,actor.Name,false,cancellation),
            _=>throw new ManagementException("InvalidRequest","取り込みの操作が不正です。")
        };
    }
}
