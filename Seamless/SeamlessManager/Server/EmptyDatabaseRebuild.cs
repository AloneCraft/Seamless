using System.Globalization;
using Seamless.Database.Transfer;
namespace Seamless.Management.Server;

internal static class EmptyDatabaseRebuild{
    internal static string Verify(string root,string id,long version,string artifact,string? transfer=null)=>
        Read(root,id,version,artifact,empty:transfer is null,(instance,receipt)=>{
            if(transfer is null){
                RequireEmpty(instance);
            }else{
                HostRebuildRows.Export(instance,transfer,receipt);
            }
        });
    /// <summary>公開版を開いたまま、頼まれた表の行を返す。</summary>
    internal static void Serve(string root,string id,long version,string artifact,Stream requests,Stream output)=>
        _=Read(root,id,version,artifact,empty:false,(instance,receipt)=>HostRebuildRows.Serve(instance,receipt,requests,output));
    private static string Read(string root,string id,long version,string artifact,bool empty,Action<DatabaseInstance,string> read){
        using var owner=Program.LockOffline(root);
        using var store=new ManagementStore(root,owner,true);
        var active=Target(store,id,version,artifact,empty:empty);
        using var runtime=new NativeRuntime(store,startAuditWorker:false);
        var generation=Path.GetFullPath(Path.Combine(store.Root,active.StoragePath));
        var relative=Path.GetRelativePath(store.Root,generation);
        if(!relative.StartsWith("generations"+Path.DirectorySeparatorChar,StringComparison.Ordinal)){
            throw new InvalidDataException("公開世代が管理領域の世代フォルダーにありません。");
        }
        SourceWorkspace.CheckLinks(Path.Combine(generation,"data"));
        using(var instance=new DatabaseInstance(active.Definition,Path.Combine(generation,"data"),runtime.ReadArtifact(active))){
            instance.Open();
            read(instance,Receipt(store.InstanceId,id,version,artifact));
        }
        return Receipt(store.InstanceId,id,version,artifact);
    }
    internal static OperationInfo Run(string root,string id,long version,string artifact,string backup,string verificationCopy,string verifier,CancellationToken cancellation,bool preserveRows=false,TimeSpan? idleLimit=null){
        root=Path.GetFullPath(root);backup=Path.GetFullPath(backup);verificationCopy=Path.GetFullPath(verificationCopy);verifier=Path.GetFullPath(verifier);
        foreach(var path in new[]{root,backup,verificationCopy,verifier}){SourceWorkspace.CheckLinks(path);}
        if(Path.GetRelativePath(backup,verificationCopy).Split(Path.DirectorySeparatorChar)[0]!=".."||
            Path.GetRelativePath(verificationCopy,backup).Split(Path.DirectorySeparatorChar)[0]!=".."){
            throw new ArgumentException("バックアップと検証用コピーは同じ階層の独立した領域を指定してください。");
        }
        if(!File.Exists(verifier)){throw new FileNotFoundException("旧ホストの検証用実行ファイルがありません。",verifier);}
        using var owner=Program.LockOffline(root);
        // 管理領域を開く前に退避する。旧ホストで開くのは独立した検証用コピーだけ。
        Program.CopyLocked(root,backup,cancellation);
        Program.CopyLocked(root,verificationCopy,cancellation);
        using var store=new ManagementStore(root,owner,true);
        var active=Target(store,id,version,artifact,empty:!preserveRows);
        var receipt=Receipt(store.InstanceId,id,version,artifact);
        var limit=idleLimit??SourceHost.DefaultIdleLimit;
        RowTransfer? rows=null;
        if(preserveRows){
            MigrationInspection.RequireSettled(Path.Combine(verificationCopy,active.StoragePath,"data"));
            rows=HostRebuildRows.Open(verifier,verificationCopy,receipt,id,version,artifact,limit,cancellation);
        }else{
            SourceHost.RequireOutput(verifier,HostRebuildRows.Arguments("verify-empty-database",verificationCopy,id,version,artifact),receipt,limit,cancellation);
        }
        using var opened=rows;
        var nextVersion=checked(version+1);
        var drafts=store.DraftHeaders().Where(draft=>draft.Definition.Id==id&&draft.BaseVersion==version)
            .Select(draft=>store.ReadDraft(draft.Owner,id)!)
            .Select(draft=>draft with{BaseVersion=nextVersion,Revision=checked(draft.Revision+1)}).ToArray();
        var operation=new OperationInfo(Guid.NewGuid(),"offline-maintenance",active.Database,id,OperationState.Running,null,null,DateTimeOffset.UtcNow,BackupPath:backup);
        var builder=new DraftSdkBuilder(store.SdkBuildWorkRoot,store.SourceBuilds,store.UsesDefaultBuildWorkRoot);
        using var compiled=builder.Build(active.Definition,cancellation);
        using var runtime=new NativeRuntime(store,startAuditWorker:false){SdkBuilder=builder};
        runtime.Publish(active.Definition,cancellation,publication=>{
            cancellation.ThrowIfCancellationRequested();
            _=Target(store,id,version,artifact,empty:!preserveRows);
            foreach(var dependent in publication.Dependents){
                if(store.Read<DefinitionVersion>("active",dependent.Definition.Id)?.Version!=dependent.ExpectedVersion){
                    throw new ManagementException("Conflict","依存する登録クエリの版が変わりました。"+dependent.Definition.Id);
                }else{
                }
            }
            var candidate=publication.Primary;
            var next=new DefinitionVersion(active.Definition,nextVersion,operation.Owner,DateTimeOffset.UtcNow,candidate.ArtifactHash,candidate.StoragePath){Database=active.Database};
            var complete=operation with{State=OperationState.Succeeded,PublishedVersion=nextVersion};
            store.WritePublication(candidate,()=>{
                if(candidate.AuditOrigin is{} origin){store.Put("auditOrigin",origin.WalId.ToString("N"),origin);}
                foreach(var dependent in publication.Dependents){
                    // 登録クエリは DB の成果物を参照するので、新しい世代に合わせて作り直した版に切り替える
                    var query=new DefinitionVersion(dependent.Definition,checked(dependent.ExpectedVersion+1),operation.Owner,next.CreatedAt,dependent.ArtifactHash,dependent.StoragePath){Database=active.Database};
                    store.Put("version",query.Definition.Id+":"+query.Version,query);
                    store.Put("active",query.Definition.Id,query);
                    store.AddHistory(operation.Owner,active.Database,"Rebuilt",query.Definition.Id,query.Version);
                }
                store.Put("version",id+":"+nextVersion,next);store.Put("active",id,next);
                store.Put("operation",operation.Id.ToString("N"),complete);
                store.AddHistory(operation.Owner,active.Database,preserveRows?"DatabaseHostRebuilt":"EmptyDatabaseRebuilt",id,nextVersion);
            });
            foreach(var draft in drafts){store.SaveDraftFile(draft);}
            operation=complete;
        },selected:compiled,fill:(instance,token)=>{
            if(rows is null){RequireEmpty(instance);}
            else{rows.Import(instance.Database,token);}
        },verifyReopened:(instance,token)=>rows?.Verify(instance.Database,token));
        return operation;
    }

    /// <summary>指定した公開版。今の公開版と違えば例外。</summary>
    internal static DefinitionVersion Active(ManagementStore store,string id,long version,string artifact){
        var active=store.Read<DefinitionVersion>("active",id);
        if(active is null||active.Version!=version||active.ArtifactHash!=artifact){
            throw new ManagementException("Conflict","公開版または成果物が指定と一致しません。");
        }
        if(active.Definition.Kind!=DefinitionKind.Database){throw new ManagementException("Validation","公開済みのDBを指定してください。");}
        return active;
    }
    /// <summary>この DB の、公開済みの登録クエリの名前。</summary>
    internal static string[] Queries(ManagementStore store,DefinitionVersion active)=>[..
        Records<DefinitionVersion>(store,"active").Where(item=>item.Definition.Kind==DefinitionKind.Query&&
            string.Equals(store.CurrentDatabase(item.Definition),active.Database,StringComparison.OrdinalIgnoreCase)).Select(static item=>item.Definition.Id)
    ];
    private static DefinitionVersion Target(ManagementStore store,string id,long version,string artifact,bool empty){
        var active=Active(store,id,version,artifact);
        if(empty&&active.Definition.Hash()!=DatabaseDesigner.Empty(id,active.Definition.Database).Hash()){
            throw new ManagementException("Validation","製品の空DBテンプレートに一致する公開版だけを復旧できます。");
        }
        if(empty&&Queries(store,active).Length!=0){
            throw new ManagementException("Validation","公開済みの登録クエリがあるため復旧できません。");
        }
        if(HasUnsettledOperation(store,active)){
            throw new ManagementException("Conflict","結果未確定の操作があるため復旧できません。");
        }
        return active;
    }

    /// <summary>この DB に、結果が決まっていない操作があるか。</summary>
    internal static bool HasUnsettledOperation(ManagementStore store,DefinitionVersion active)=>
        Records<OperationInfo>(store,"operation").Any(operation=>(operation.DefinitionId==active.Definition.Id||operation.Database==active.Database)&&
            operation.State is OperationState.Running or OperationState.OutcomeUnknown);

    private static void RequireEmpty(DatabaseInstance instance){
        if(DatabaseInstance.StorageCount(instance.Database.GetType())!=0){
            throw new ManagementException("Validation","保存領域を持つ利用者の宣言があるため復旧できません。");
        }
    }

    private static IEnumerable<T> Records<T>(ManagementStore store,string kind){
        long cursor=0;
        do{
            var page=store.List<T>(kind,cursor);
            foreach(var item in page.Items){yield return item;}
            if(!page.HasMore){yield break;}
            cursor=page.NextCursor;
        }while(true);
    }

    internal static string Receipt(Guid instance,string id,long version,string artifact)=>
        $"{instance:N} {id} {version.ToString(CultureInfo.InvariantCulture)} {artifact}";
}
