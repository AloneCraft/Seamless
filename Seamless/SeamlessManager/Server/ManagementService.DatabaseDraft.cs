using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed record DeletedDatabase(DefinitionVersion Database,DefinitionVersion[] Queries,Dictionary<string,DatabaseGrant[]> Grants){
    public bool NoBackup{get;init;}
}
internal sealed record DatabaseGenerationRemoval(Guid OperationId,string DatabaseId,string[] GenerationPaths){
    public bool AssemblyRetired{get;init;}
}

public sealed partial class ManagementService{
    // 稼働用カタログには混ぜず、作成者が保管した未公開DBだけを返す。
    public Page<DraftSummary> UnpublishedDatabases(UserAccount user,long cursor=0)=>this.DraftPage(cursor,
        draft=>draft.DatabaseChange is{ExpectedName:null}&&draft.BaseVersion==0&&draft.Definition.Kind==DefinitionKind.Database
            &&ManagementStore.Normalize(draft.Owner)==ManagementStore.Normalize(user.Name)&&Can(user,draft.Definition.Database,ManagementPermission.Edit)
            &&this.store.Read<DefinitionVersion>("active",draft.Definition.Id) is null&&this.store.Read<string>("retiredDatabase",draft.Definition.Id) is null,
        draft=>new(new(draft.Definition.Id,draft.Definition.Database,draft.Definition.Kind,draft.Definition.EntryType,draft.Definition.EntryMember,draft.Definition.WritesData),draft.Revision,0,draft.SavedAt));

    internal bool DiscardUnpublishedDatabase(UserAccount user,DraftKey key){
        lock(this.store.Gate){
            // 版 0 は確認前に保管済みの下書きが無かったことを示す。
            if(key.Revision==0&&this.FindDraft(this.CurrentActor(user),key.Id) is null&&
                this.store.Read<DefinitionVersion>("active",key.Id) is null){return true;}
            var draft=this.GetDraft(this.CurrentActor(user),key.Id,key.Revision);
            // 破棄して同じ ID で作り直すと改訂番号も再利用される。
            if(key.ExpectedDraft is not{} confirmed||!confirmed.Matches(draft)){
                throw new ManagementException("Conflict","破棄の確認後に下書きが変わりました。内容を確認してください。");
            }
            if(draft.Definition.Kind!=DefinitionKind.Database||draft.BaseVersion!=0||this.store.Read<DefinitionVersion>("active",key.Id) is not null||
                this.running.Keys.Any(id=>this.store.Read<OperationInfo>("operation",id.ToString("N"))?.DefinitionId==key.Id)){
                throw new ManagementException("Conflict","公開処理中、または公開済みのDBは下書き破棄できません。");
            }
            this.store.DeleteDraftFile(draft.Owner,key.Id);
            this.ReleaseSourceBuilds(key.Id,0);
            return true;
        }
    }

    private void CheckDatabaseDraft(UserAccount user,Definition definition,DatabaseDraftChange? change,DefinitionVersion? active){
        if(definition.Kind==DefinitionKind.Database&&active is null&&this.store.Read<string>("retiredDatabase",definition.Id) is not null){
            throw new ManagementException("Conflict","削除済みDBはバックアップから復旧してください。");
        }
        if(change is null){return;}
        if(change.Delete){RelationalSampleDatabase.CheckDeletion(definition.Id);}
        if(definition.Kind!=DefinitionKind.Database||change.Delete&&change.NewName is not null||!change.Delete&&change.NameBeforeDeletion is not null){
            throw new ManagementException("InvalidRequest","DBの変更内容が不正です。");
        }
        if(change.ExpectedName is null){
            if(active is not null||change.Delete||change.NewName is not null){throw new ManagementException("Conflict","このDBはすでに公開されています。");}
            ValidateDatabaseName(definition.Database);
            if(this.store.FindDatabase(definition.Database) is not null){throw new ManagementException("Conflict","同じ名前のDBがあります。");}
            if(change.RelationalSource is{} source){this.ReadRelationalSource(user,source);}
            return;
        }
        if(active is null||active.Database!=change.ExpectedName||(!change.Delete&&change.NewName is null)){
            throw new ManagementException("Conflict","稼働中のDB名が変更されました。一覧を更新してください。");
        }
        Require(user,active.Database,ManagementPermission.Manage);
        if(change.NameBeforeDeletion is{} beforeDeletion){ValidateDatabaseName(beforeDeletion);}
        if(change.NewName is{} name){
            ValidateDatabaseName(name);
            if(name!=active.Database){this.CheckDatabaseNameAvailable(active,name);}
        }
    }

    private static void ValidateDatabaseName(string name){
        if(string.IsNullOrWhiteSpace(name)||name.Length>128||name.Trim()!=name||name.Any(char.IsControl)||name=="*"||name.Equals(SystemDatabaseId,StringComparison.OrdinalIgnoreCase)){
            throw new ManagementException("Validation","DB名が不正または予約名です。");
        }
    }

    private ChangePreview PreviewDatabaseDeletion(Draft draft,DefinitionVersion active){
        RelationalSampleDatabase.CheckDeletion(active.Definition.Id);
        var dependencies=this.runtime.Dependencies(draft.Definition);
        var diagnostics=active.Version==draft.BaseVersion?Array.Empty<DiagnosticInfo>():[new("Conflict","共有版が進んでいます。差分を確認し基準版を更新してください。")];
        var link=this.LinkedSolution(draft.Definition.Id);
        var intent=JsonSerializer.Serialize(new{Kind="DeleteDatabaseV1",draft.Revision,active.Version,active.Database,active.ArtifactHash,Dependencies=dependencies.Order(StringComparer.Ordinal),Solution=link is null?null:SolutionInputHash(link)},ManagementJson.Options);
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(intent))),draft.Definition.Id,draft.Revision,active.Version,
            [$"データベース「{active.Database}」の公開済みの定義・行データを削除します。適用時にバックアップするかを選べます。"],
            dependencies,diagnostics.Length==0,diagnostics,RequiresBackup:true);
    }

    private OperationInfo DeleteDatabase(UserAccount user,Draft draft,DefinitionVersion baseline,ChangePreview preview,OperationInfo operation,CancellationToken cancellation){
        var noBackup=operation.BackupPath is null;
        OperationProgressBoard.Plan("他の操作の終了を待つ");
        OperationProgressBoard.Plan("削除対象を調べる");
        if(!noBackup){
            OperationProgressBoard.Plan("バックアップ対象を計測する");
            OperationProgressBoard.Plan("バックアップを作る",heavy:true);
        }
        OperationProgressBoard.Plan("監査ログを送り切る");
        if(noBackup){OperationProgressBoard.Plan("DBを閉じる");}
        OperationProgressBoard.Plan("世代フォルダーを退避する");
        OperationProgressBoard.Plan("管理DBを更新する");
        OperationProgressBoard.Plan("削除項目を数える");
        OperationProgressBoard.Plan("世代フォルダーを削除する",heavy:true);
        var waiting=OperationProgressBoard.Step("他の操作の終了を待つ");
        return this.runtime.WithDatabaseIdentity(draft.Definition.Id,cancellation,()=>{
            waiting.Dispose();
            DefinitionVersion[] queries;
            string[] generationPaths;
            using(OperationProgressBoard.Step("削除対象を調べる")){
                lock(this.store.Gate){
                    CheckCurrent();
                    generationPaths=this.store.CheckDatabaseDeletionPlacements(baseline,reportProgress:true);
                    queries=this.Records<DefinitionVersion>("active").Where(item=>item.Definition.Kind==DefinitionKind.Query&&item.Database==baseline.Database).OrderBy(item=>item.Definition.Id,StringComparer.Ordinal).ToArray();
                }
            }
            OperationProgressBoard.SetPlannedTotal("世代フォルダーを退避する",generationPaths.LongLength,"generations");
            OperationProgressBoard.SetPlannedTotal("削除項目を数える",generationPaths.LongLength,"generations");
            if(!noBackup){
                var backup=Path.Combine(ManagementPlacement.DirectoryPath(Path.Combine(this.store.Root,"backups"),allowShortcut:true),operation.Id.ToString("N"));
                long backupBytes=0;
                using(OperationProgressBoard.Step("バックアップ対象を計測する",total:queries.LongLength+1,unit:"definitions")){
                    foreach(var version in queries.Prepend(baseline)){
                        cancellation.ThrowIfCancellationRequested();
                        backupBytes+=this.runtime.MeasureGeneration(version);
                        OperationProgressBoard.Add(1);
                    }
                }
                using(OperationProgressBoard.Step("バックアップを作る",heavy:true,total:backupBytes,unit:"bytes")){
                    NativeRuntime.WriteBackupDirectory(backup,cancellation,staging=>{
                        Directory.CreateDirectory(staging);
                        this.runtime.BackupGeneration(baseline,Path.Combine(staging,"database"),cancellation);
                        for(var index=0;index<queries.Length;index++){
                            this.runtime.BackupGeneration(queries[index],Path.Combine(staging,"query-"+index),cancellation);
                        }
                    });
                }
            }
            AuditOrigin[] auditOrigins;
            using(OperationProgressBoard.Step("監査ログを送り切る")){
                auditOrigins=this.runtime.DrainDatabaseDeletionAudit(baseline.Definition.Id,generationPaths,cancellation);
            }
            if(noBackup){
                using(OperationProgressBoard.Step("DBを閉じる",total:queries.LongLength+1,unit:"definitions")){
                    this.runtime.CloseForDatabaseDeletion(baseline.Definition.Id);
                    OperationProgressBoard.Add(1);
                    foreach(var query in queries){
                        this.runtime.CloseForDatabaseDeletion(query.Definition.Id);
                        OperationProgressBoard.Add(1);
                    }
                }
            }
            this.PublicationCheckpoint?.Invoke("Prepared",operation.Id);
            lock(this.store.Gate){
                CheckCurrent();
                var grants=this.Records<UserAccount>("user").Where(account=>account.Grants.Any(grant=>grant.Database==baseline.Database))
                    .ToDictionary(account=>ManagementStore.Normalize(account.Name),account=>account.Grants.Where(grant=>grant.Database==baseline.Database).ToArray(),StringComparer.Ordinal);
                var deleted=new DeletedDatabase(baseline,queries,grants){NoBackup=noBackup};
                var finished=operation with{State=OperationState.Succeeded};
                if(!generationPaths.SequenceEqual(this.store.CheckDatabaseDeletionPlacements(baseline))){
                    throw new IOException("削除の準備中にDBの世代フォルダーの配置が変わりました。");
                }
                var solution=this.PrepareSolutionPublication(draft,draft.Definition,operation.Id);
                var removal=new DatabaseGenerationRemoval(operation.Id,baseline.Definition.Id,generationPaths);
                using(OperationProgressBoard.Step("世代フォルダーを退避する",total:generationPaths.LongLength,unit:"generations")){this.store.StageDatabaseGenerationRemoval(removal);}
                using var updating=OperationProgressBoard.Step("管理DBを更新する");
                try{
                    this.PublicationCheckpoint?.Invoke("DeletionStaged",operation.Id);
                    this.store.Write(()=>{
                        this.store.AddHistory(user.Name,baseline.Database,"DatabaseDeleted",baseline.Definition.Id,baseline.Version,baseline.Definition.Id);
                        foreach(var accountName in grants.Keys){
                            var account=this.store.Read<UserAccount>("user",accountName)!;
                            this.store.Put("user",accountName,account with{Grants=account.Grants.Where(grant=>grant.Database!=baseline.Database).ToArray()});
                        }
                        foreach(var definition in queries.Prepend(baseline)){this.store.Put<DefinitionVersion?>("active",definition.Definition.Id,null);}
                        this.store.Put("retiredDatabase",baseline.Definition.Id,operation.Id.ToString("N"));
                        this.store.RetireDatabasePlacement(baseline);
                        this.store.Put("deletedDatabase",operation.Id.ToString("N"),deleted);
                        foreach(var origin in auditOrigins){this.store.Put("auditOrigin",origin.WalId.ToString("N"),origin with{Drained=true});}
                        if(solution is not null){this.store.Put(SolutionPublicationKind,draft.Definition.Id,solution);}
                    });
                }catch{
                    this.store.RecoverDatabaseGenerationRemoval(removal);
                    throw;
                }
                updating.Dispose();
                this.PublicationCheckpoint?.Invoke("DeletionCommitted",operation.Id);
                this.store.RecoverDatabaseGenerationRemoval(removal,reportProgress:true);
                if(solution is not null){return this.FinishSolutionPublication(solution);}
                return finished;
            }

            void CheckCurrent(){
                cancellation.ThrowIfCancellationRequested();
                var actor=this.CurrentActor(user);
                var latest=this.GetDraft(actor,draft.Definition.Id,draft.Revision);
                var active=this.store.Read<DefinitionVersion>("active",draft.Definition.Id);
                Require(actor,baseline.Database,ManagementPermission.Apply|ManagementPermission.Manage);
                if(active is null||active.Version!=baseline.Version||active.ArtifactHash!=baseline.ArtifactHash||active.Database!=baseline.Database
                    ||latest.DatabaseChange!=draft.DatabaseChange||this.PreviewDatabaseDeletion(latest,active).Token!=preview.Token){
                    throw new ManagementException("Conflict","確認後にDBまたは依存定義が変更されました。");
                }
            }
        });
    }
}
