using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed record IdeRestoreInfo(Guid Id,string Database,string DefinitionId,long Version,DateTimeOffset SavedAt,Guid BackupId);

internal static class IdeRestore{
    private static string Location(string solution,string state,Guid id){
        var path=Path.Combine(solution,".seamless","restore",state,id.ToString("N"));
        SourceWorkspace.CheckLinks(path);
        return path;
    }

    private static void Explain(string folder,IdeRestoreInfo info,string state,string guidance){
        var text=$"""
            SeamlessDB　{state}
            対象 DB　{info.Database}
            バックアップ日時　{info.SavedAt:O}
            公開版　{info.Version}
            バックアップ ID　{info.BackupId}
            復元操作 ID　{info.Id}

            {guidance}
            元のバックアップは別の場所にあります。この中のファイルを個別に編集・削除しないでください。
            """;
        SourceWorkspace.Atomic(Path.Combine(folder,"README.txt"),text);
    }

    internal static IdeRestoreInfo Prepare(string solution,string backup,string trustedKey,CancellationToken cancellation){
        using var key=DatabaseBackupArchive.ReadRecoveryKey(trustedKey);
        var id=Guid.NewGuid();
        var staging=Location(solution,"preparing",id);
        var ready=Location(solution,"ready",id);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging,"README.txt"),
            "SeamlessDB の復元作業用です。処理中は削除禁止。失敗・中断後は処理が停止し、元のバックアップが残っていることを確認してから、この操作 ID のフォルダー全体を削除できます。",Encoding.UTF8);
        DatabaseBackupManifest? manifest=null;
        var work=Path.GetFullPath(Path.Combine(staging,"store"));
        if(OperatingSystem.IsWindows()&&Path.IsPathFullyQualified(work)&&!work.StartsWith(@"\\",StringComparison.Ordinal)){work=@"\\?\"+work;}
        using(var store=ManagementStore.Initialize(work,"local-owner",Convert.ToHexString(RandomNumberGenerator.GetBytes(32))))
        using(var runtime=new NativeRuntime(store,startAuditWorker:false)){
            runtime.RestoreOnlineBackup(backup,key,"ide-restore",cancellation,value=>manifest=value);
        }
        var saved=manifest??throw new InvalidDataException("復元情報がありません。");
        var info=new IdeRestoreInfo(id,saved.Database,saved.DatabaseId,saved.PublishedVersion,saved.SavedAt,saved.Id);
        SourceWorkspace.Atomic(Path.Combine(staging,"restore.json"),JsonSerializer.Serialize(info,ManagementJson.Options));
        Explain(staging,info,"復元準備済み","署名とデータを検証して復元した切替候補です。現在の DB は変更していません。切替待ちの間は削除しないでください。");
        Directory.CreateDirectory(Path.GetDirectoryName(ready)!);
        Directory.Move(staging,ready);
        return info;
    }

    private static IdeRestoreInfo ReadInfo(string ready,Guid id){
        var metadata=Path.Combine(ready,"restore.json");
        SourceWorkspace.CheckLinks(metadata);
        var info=JsonSerializer.Deserialize<IdeRestoreInfo>(File.ReadAllText(metadata),ManagementJson.Options);
        if(info?.Id!=id){throw new InvalidDataException("復元操作 ID が一致しません。");}
        return info;
    }

    internal static IdeRestoreInfo[] Pending(string solution){
        var parent=Path.GetDirectoryName(Location(solution,"ready",Guid.Empty))!;
        if(!Directory.Exists(parent)){return [];}
        var result=new List<IdeRestoreInfo>();
        foreach(var folder in Directory.EnumerateDirectories(parent)){
            if(Guid.TryParseExact(Path.GetFileName(folder),"N",out var id)){
                result.Add(ReadInfo(Location(solution,"ready",id),id));
            }
        }
        return result.ToArray();
    }

    internal static string Switch(string solution,string root,Guid id){
        var ready=Location(solution,"ready",id);
        var info=ReadInfo(ready,id);
        var copy=Path.Combine(ready,"store");
        SourceWorkspace.CheckLinks(copy);
        DefinitionVersion saved;
        AuditOrigin? audit;
        using(var restored=new ManagementStore(copy)){
            saved=restored.DatabaseDefinition(info.Database);
            audit=restored.PlacementRecords<AuditOrigin>("auditOrigin").SingleOrDefault(origin=>origin.StoragePath==saved.StoragePath);
            if(saved.Version!=info.Version||saved.Definition.Id!=info.DefinitionId||
                restored.PlacementRecords<DefinitionVersion>("active").Any(v=>v.Definition.Kind==DefinitionKind.Query)){
                throw new ManagementException("Conflict","復元版の識別情報または登録クエリを確認してください。");
            }
        }
        SourceWorkspace.CheckLinks(root);
        using var owner=Program.LockOffline(root);
        using var store=new ManagementStore(root,owner,leaveOwnerOpen:true);
        var prior=store.DatabaseDefinition(info.Database);
        if(prior.Definition.Id!=info.DefinitionId||prior.Database!=saved.Database||
            store.PlacementRecords<DefinitionVersion>("active").Any(v=>v.Definition.Kind==DefinitionKind.Query&&store.CurrentDatabase(v.Definition)==prior.Database)||
            store.PlacementRecords<OperationInfo>("operation").Any(o=>(o.DefinitionId==info.DefinitionId||o.Database==prior.Database)&&o.State is OperationState.Running or OperationState.OutcomeUnknown)){
            throw new ManagementException("Conflict","対象 DB の識別情報、登録クエリ、未確定の操作を確認してください。");
        }
        var source=ManagementPlacement.GenerationPath(copy,saved.StoragePath);
        var manifest=ManagementStore.ReadGenerationManifest(source);
        if((manifest.MetadataConsumer=="audit-v1")!=(audit is not null)||manifest.PublishedVersion!=saved.Version||manifest.Sha256!=saved.ArtifactHash){
            throw new ManagementException("Conflict","監査先または世代情報が一致しません。");
        }
        ManagementPlacement.CheckData(source);
        var version=checked(prior.Version+1);
        var final=store.PublicationPath(prior.Database,info.DefinitionId,version);
        var pending=Path.Combine("generations",prior.Database,".pending-"+id.ToString("N"));
        var temp=ManagementPlacement.GenerationPath(root,pending);
        var old=ManagementPlacement.GenerationPath(root,prior.StoragePath);
        var next=saved with{Version=version,StoragePath=final,CreatedAt=DateTimeOffset.UtcNow,Owner="ide-restore"};
        var candidate=new PreparedDefinition(saved.Definition,prior.Version,saved.ArtifactHash,final){Database=prior.Database,PendingPath=pending};
        var receipt=Location(solution,"switched",id);
        if(audit is not null&&store.Read<AuditOrigin>("auditOrigin",audit.WalId.ToString("N")) is{} previous){
            if(previous.DefinitionId!=info.DefinitionId){throw new ManagementException("Conflict","監査ログの識別情報が一致しません。");}
            using var runtime=new NativeRuntime(store,startAuditWorker:false);
            runtime.DrainDatabaseDeletionAudit(info.DefinitionId,[previous.StoragePath],CancellationToken.None);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
        Explain(ready,info,"切替処理中","切替処理の管理記録です。状態の確認が終わるまで削除禁止です。");
        Directory.Move(source,temp);
        try{
            SourceWorkspace.Atomic(Path.Combine(temp,"manifest.json"),JsonSerializer.Serialize(manifest with{PublishedVersion=version,AuditDestination=audit is null?null:store.InstanceId},ManagementJson.Options));
            store.WritePublication(candidate,()=>{
                store.Put("version",info.DefinitionId+":"+version,next);
                store.Put("active",info.DefinitionId,next);
                if(audit is not null){store.Put("auditOrigin",audit.WalId.ToString("N"),audit with{StoragePath=final});}
                store.AddHistory("ide-restore",prior.Database,"DatabaseRestoredFromBackup",info.DefinitionId,version);
            });
        }catch{
            if(store.Read<DefinitionVersion>("active",info.DefinitionId)?.StoragePath!=final&&Directory.Exists(temp)){
                SourceWorkspace.Atomic(Path.Combine(temp,"manifest.json"),JsonSerializer.Serialize(manifest,ManagementJson.Options));
                Directory.Move(temp,source);
            }
            throw;
        }
        Directory.Move(ready,receipt);
        var active=ManagementPlacement.GenerationPath(root,final);
        var note="README-restore-"+id.ToString("N")+".txt";
        void Record(string directory,string reason){
            using var output=new FileStream(Path.Combine(directory,note),FileMode.CreateNew,FileAccess.Write,FileShare.None);
            using var writer=new StreamWriter(output,Encoding.UTF8);
            writer.WriteLine($"SeamlessDB　{prior.Database}　復元操作 {id}");
            writer.WriteLine($"切替日時　{next.CreatedAt:O}　復元元　{info.SavedAt:O}");
            writer.WriteLine(reason);
            writer.WriteLine("管理対象の世代です。履歴や稼働データを失うため、フォルダーや中のファイルを手動で削除しないでください。");
        }
        Record(old,$"復元直前の状態を保管した旧世代 v{prior.Version} です。切替先は v{version} です。");
        Record(active,$"バックアップを復元して切替時に稼働を開始した世代 v{version} です。");
        Explain(receipt,info,"切替記録",$"復元版の移動先　{active}\n切替前の世代　{old}\nこの記録は障害調査用です。世代フォルダーは管理対象のため手動削除禁止です。");
        return active;
    }

    internal static string Review(string solution,Guid id){
        var ready=Location(solution,"ready",id);
        var review=Location(solution,"review",id);
        var info=ReadInfo(ready,id);
        Directory.CreateDirectory(Path.GetDirectoryName(review)!);
        Directory.Move(ready,review);
        Explain(review,info,"確認用の復元コピー","切り替えずに内容を確認するためのコピーです。確認を終え、使用中の接続を閉じ、必要なデータを保存した後、この操作 ID のフォルダー全体を削除できます。稼働中の DB には影響しません。");
        return review;
    }
}
