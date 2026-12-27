using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Database;

namespace Seamless.Management.Server;

internal sealed record DatabaseBackupRegistration(DefinitionVersion Database,DefinitionVersion[] Queries,
    Draft[] Drafts,DefinitionVersion[] DraftBases,Dictionary<string,DatabaseGrant[]> Grants,DatabaseBackupSchedule? Schedule=null);
internal sealed record RestoredBackupDraftState(string DefinitionId,string Owner,long BaseVersion,string? ReviewReason);

internal sealed partial class NativeRuntime{
    private readonly ConcurrentDictionary<string,Guid> onlineBackups=new(StringComparer.Ordinal);
    internal Action? AfterBackupPointPinned{get;set;}

    internal DatabaseBackupManifest CreateOnlineBackup(string definitionId,Guid id,string backupRoot,ECDsa signingKey,
        CancellationToken cancellation){
        if(id==Guid.Empty){throw new ArgumentException("バックアップ ID が必要です。",nameof(id));}
        if(!ManagementPlacement.IsEntryName(definitionId)){throw new ArgumentException("DB ID が不正です。",nameof(definitionId));}
        var parent=Path.GetFullPath(backupRoot);
        if(!this.onlineBackups.TryAdd(definitionId,id)){
            throw new ManagementException("Conflict","同じ DB のバックアップが実行中です。");
        }
        try{
            using var artifacts=new DatabaseBackupSnapshot(0,default);
            using var pin=OperationProgressBoard.Step("バックアップの保存時点を確定");
            var (registration,point)=this.WithDatabaseIdentity(definitionId,cancellation,()=>{
                lock(this.store.Gate){
                    var version=this.store.Read<DefinitionVersion>("active",definitionId);
                    if(version is not{Definition.Kind:DefinitionKind.Database}){
                        throw new ManagementException("NotFound","バックアップする公開 DB がありません。");
                    }
                    var root=this.Full(version.StoragePath);
                    SourceWorkspace.CheckLinks(root);
                    var dataRoot=ManagementPlacement.DirectoryPath(Path.Combine(root,"data"));
                    if(ManagementPlacement.Overlaps(parent,root)||ManagementPlacement.Overlaps(parent,dataRoot)){
                        throw new IOException("バックアップ先は公開世代とデータの格納先から分けてください。");
                    }
                    var queries=this.store.PlacementRecords<DefinitionVersion>("active")
                        .Where(query=>query.Definition.Kind==DefinitionKind.Query&&query.Database==version.Database).ToArray();
                    var ids=queries.Select(query=>query.Definition.Id).Append(definitionId).ToHashSet(StringComparer.Ordinal);
                    var drafts=this.store.DraftHeaders().Where(draft=>ids.Contains(draft.Definition.Id)
                            ||draft.Definition.Kind==DefinitionKind.Query&&this.store.CurrentDatabase(draft.Definition)==version.Database)
                        .Select(draft=>this.store.ReadDraft(draft.Owner,draft.Definition.Id)!).ToArray();
                    var bases=drafts.Where(draft=>draft.BaseVersion>0)
                        .Select(draft=>(draft.Definition.Id,draft.BaseVersion)).Distinct().Select(item=>
                            this.store.Read<DefinitionVersion>("version",item.Id+":"+item.BaseVersion)
                            ??throw new InvalidDataException("下書きの基準公開版がありません。"+item.Id)).ToArray();
                    var grants=new Dictionary<string,DatabaseGrant[]>(StringComparer.Ordinal);
                    foreach(var account in this.store.PlacementRecords<UserAccount>("user")){
                        var selected=account.Grants.Where(grant=>string.Equals(grant.Database,version.Database,StringComparison.OrdinalIgnoreCase)).ToArray();
                        if(selected.Length!=0){grants.Add(ManagementStore.Normalize(account.Name),selected);}
                    }
                    var schedule=this.store.Read<StoredDatabaseBackupSchedule>("databaseBackupSchedule",definitionId)?.Schedule;
                    var metadata=new DatabaseBackupRegistration(version,queries,drafts,bases,grants,schedule);
                    var snapshot=this.Open(version).Database.PinStorageBackup(cancellation,_=>{
                        artifacts.PinDirectory(root,"database",path=>path==Path.Combine(root,"data"),cancellation);
                        for(var index=0;index<queries.Length;index++){
                            var queryRoot=this.Full(queries[index].StoragePath);
                            SourceWorkspace.CheckLinks(queryRoot);
                            artifacts.PinDirectory(queryRoot,QueryBackupDirectory(index),static _=>false,cancellation);
                        }
                    });
                    return (metadata,snapshot);
                }
            });
            pin.Dispose();
            using(point){
                this.AfterBackupPointPinned?.Invoke();
                var database=registration.Database;
                var directory=Path.Combine(parent,definitionId);
                SourceWorkspace.CheckLinks(directory);
                Directory.CreateDirectory(directory);
                DatabaseBackupManifest? manifest=null;
                WriteBackupDirectory(Path.Combine(directory,id.ToString("N")),cancellation,staging=>{
                    using(OperationProgressBoard.Step("バックアップのファイルをコピー",heavy:true)){
                        artifacts.CopyTo(staging,cancellation);
                        point.CopyTo(Path.Combine(staging,"database","data"),cancellation);
                    }
                    using var seal=OperationProgressBoard.Step("バックアップを署名して確定");
                    artifacts.Dispose();
                    point.Dispose();
                    DatabaseBackupArchive.WriteDurably(Path.Combine(staging,"registration.json"),
                        JsonSerializer.SerializeToUtf8Bytes(registration,ManagementJson.Options));
                    manifest=DatabaseBackupArchive.Seal(staging,id,database,point.Position,point.SavedAt,signingKey,cancellation);
                });
                return manifest!;
            }
        }finally{
            this.onlineBackups.TryRemove(definitionId,out _);
        }
    }

    internal DefinitionVersion RestoreOnlineBackup(string source,ECDsa trustedKey,string actor,CancellationToken cancellation,
        Action<DatabaseBackupManifest>? filesVerified=null,Action<DatabaseBackupReadCheck>? tableRead=null,Action? databaseOpened=null){
        var verification=Path.Combine(this.store.Root,".restore-"+Guid.NewGuid().ToString("N"));
        var cleanup=new List<string>{verification};
        var retainPrepared=false;
        DatabaseBackupManifest? otherEnvironment=null;
        try{
            var manifest=DatabaseBackupArchive.Verify(source,trustedKey,verification,cancellation);
            if(DatabaseBackupArchive.IsOtherEnvironment(manifest)){
                otherEnvironment=manifest;
            }else{
            }
            filesVerified?.Invoke(manifest);
            var metadata=Path.Combine(verification,"registration.json");
            using var registrationFile=File.OpenRead(metadata);
            var registration=JsonSerializer.Deserialize<DatabaseBackupRegistration>(registrationFile,ManagementJson.Options)
                ??throw new InvalidDataException("バックアップに公開登録情報がありません。");
            registrationFile.Dispose();
            var saved=registration.Database;
            if(saved.Definition.Kind!=DefinitionKind.Database||saved.Definition.Id!=manifest.DatabaseId||saved.Database!=manifest.Database
                ||saved.Version!=manifest.PublishedVersion||saved.ArtifactHash!=manifest.ArtifactHash){
                throw new InvalidDataException("公開登録情報がバックアップのマニフェストと一致しません。");
            }
            this.RequireFreeBackupRestoreTarget(registration);
            var artifactPath=Path.Combine(verification,"database","manifest.json");
            var artifact=JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllText(artifactPath),ManagementJson.Options)
                ??throw new InvalidDataException("公開世代のマニフェストがありません。");
            if(artifact.MetadataConsumer=="audit-v1"&&artifact.AuditDestination is not null){
                SourceWorkspace.Atomic(artifactPath,JsonSerializer.Serialize(artifact with{AuditDestination=this.store.InstanceId},ManagementJson.Options));
            }
            if(otherEnvironment is not null){
                this.CheckBackupSamples(manifest,saved,Path.Combine(verification,"database"));
            }else{
            }
            var pending=Path.Combine("generations",saved.Database,".pending-"+Guid.NewGuid().ToString("N"));
            var restored=saved with{StoragePath=this.store.PublicationPath(saved.Database,saved.Definition.Id,saved.Version)};
            var generation=ManagementPlacement.GenerationPath(this.store.Root,pending);
            Directory.CreateDirectory(Path.GetDirectoryName(generation)!);
            cleanup.Add(generation);
            CopyGenerationDirectory(Path.Combine(verification,"database"),generation,cancellation);
            var prepared=new PreparedDefinition(restored.Definition,0,restored.ArtifactHash,restored.StoragePath){PendingPath=pending,Database=restored.Database};
            AuditOrigin? audit;
            using(var instance=new DatabaseInstance(restored.Definition,Path.Combine(generation,"data"),this.ReadArtifact(restored,pending))){
                instance.Open();
                using var read=instance.Database.BeginReadSession(cancellation);
                databaseOpened?.Invoke();
                if(instance.Database.RuntimeBackupPosition!=manifest.Position){
                    throw new InvalidDataException("復元した DB の確定位置が保存時点と一致しません。");
                }
                instance.Database.ValidateRelations();
                foreach(var table in DatabaseTableDeclaration.ReadStoredCollections(instance.Database.GetType())){
                    cancellation.ThrowIfCancellationRequested();
                    if(table.GetTable(instance.Database) is not System.Collections.IEnumerable rows){
                        throw new InvalidDataException("復元した表を読み取れません。"+table.Path);
                    }
                    var iterator=rows.GetEnumerator();
                    try{
                        var count=0;
                        if(iterator.MoveNext()){_=iterator.Current;count=1;}
                        tableRead?.Invoke(new(table.Path,count));
                    }finally{(iterator as IDisposable)?.Dispose();}
                }
                if(instance.Database is global::Seamless.Database.Query.RuntimeSqlDatabaseContainer runtime){
                    var catalog=runtime.RuntimeSql;
                    var revision=catalog.SchemaRevision;
                    foreach(var table in catalog.Tables){
                        cancellation.ThrowIfCancellationRequested();
                        using var rows=catalog.ReadRows(table.Schema,table.Name,revision).GetEnumerator();
                        var count=0;
                        if(rows.MoveNext()){_=rows.Current;count=1;}
                        tableRead?.Invoke(new(table.Schema+"."+table.Name,count));
                    }
                }
                audit=this.CreateAuditOrigin(prepared,instance);
            }
            ManagementPlacement.SealData(generation);
            var queries=new List<DefinitionVersion>();
            for(var index=0;index<registration.Queries.Length;index++){
                var query=registration.Queries[index];
                if(query.Definition.Kind!=DefinitionKind.Query||query.Database!=saved.Database){
                    throw new InvalidDataException("登録クエリの対象 DB が一致しません。");
                }
                var next=query with{StoragePath=Path.Combine("generations",Guid.NewGuid().ToString("N"))};
                var queryRoot=this.Full(next.StoragePath);
                cleanup.Add(queryRoot);
                CopyGenerationDirectory(Path.Combine(verification,QueryBackupDirectory(index)),queryRoot,cancellation);
                using var compiled=this.ReadArtifact(next);
                queries.Add(next);
            }
            cancellation.ThrowIfCancellationRequested();
            lock(this.store.Gate){
                this.RequireFreeBackupRestoreTarget(registration);
                retainPrepared=true;
                try{
                    this.store.WritePublication(prepared,()=>{
                        foreach(var version in queries.Prepend(restored)){
                            this.store.Put("version",version.Definition.Id+":"+version.Version,version);
                            this.store.Put("active",version.Definition.Id,version);
                        }
                        foreach(var (name,grants) in registration.Grants){
                            if(this.store.Read<UserAccount>("user",name) is{} account
                                &&!account.Grants.Any(grant=>string.Equals(grant.Database,restored.Database,StringComparison.OrdinalIgnoreCase))){
                                this.store.Put("user",name,account with{Grants=[..account.Grants,..grants]});
                            }
                        }
                        if(audit is not null){this.store.Put("auditOrigin",audit.WalId.ToString("N"),audit);}
                        this.store.Put("restoredBackupDrafts",manifest.Id.ToString("N"),new{registration.Drafts,registration.DraftBases});
                        if(registration.Schedule is not null){this.store.Put("restoredBackupSchedule",manifest.Id.ToString("N"),registration.Schedule);}
                        this.store.AddHistory(actor,restored.Database,"DatabaseRestoredFromBackup",restored.Definition.Id,restored.Version);
                    });
                }finally{
                    retainPrepared=this.store.Read<DefinitionVersion>("active",restored.Definition.Id)?.StoragePath==restored.StoragePath;
                }
                this.RestoreCompatibleBackupDrafts(manifest.Id,registration.Drafts);
            }
            return restored;
        }catch(Exception error) when(otherEnvironment is not null&&!retainPrepared&&DescribeIncompatibleAssembly(error) is not null){
            throw new NotSupportedException(DatabaseBackupArchive.DescribeOtherEnvironment(otherEnvironment,DescribeIncompatibleAssembly(error)!),error);
        }finally{
            foreach(var directory in cleanup){
                if(retainPrepared&&directory!=verification){continue;}
                try{
                    SourceWorkspace.CheckLinks(directory);
                    if(Directory.Exists(directory)){Directory.Delete(directory,recursive:true);}
                }catch(IOException){
                    System.Diagnostics.Trace.TraceWarning("復元の一時領域を片付けられませんでした。"+directory);
                }catch(UnauthorizedAccessException){
                    System.Diagnostics.Trace.TraceWarning("復元の一時領域を片付けられませんでした。"+directory);
                }
            }
        }
    }

    /// <summary>別の版、OS、CPU のバックアップを、開く前に見本で確かめる。確かめられないものがあれば止める。</summary>
    private void CheckBackupSamples(DatabaseBackupManifest manifest,DefinitionVersion version,string generation){
        using var compiled=this.ReadCopiedArtifact(version,generation);
        var context=new ManagedLoadContext(imported:compiled.ImportedBuild);
        List<string> unknown;
        try{
            using var assembly=new MemoryStream(compiled.AssemblyBytes,false);
            var type=context.LoadFromStream(assembly).GetType(version.Definition.EntryType,true)!;
            unknown=DatabaseContainer.CheckBackupSamples(type,Path.Combine(generation,"data"),ManagementPlacement.PlacementIdentity,DatabaseBackupArchive.IsOtherOperatingSystem(manifest));
        }catch(InvalidDataException error){
            throw new InvalidDataException(DatabaseBackupArchive.DescribeOtherEnvironment(manifest,error.Message),error);
        }finally{
            context.Unload();
        }
        if(unknown.Count>0){
            throw new NotSupportedException(DatabaseBackupArchive.DescribeOtherEnvironment(manifest,"保存の形が今と同じかを見本で確かめられないものがあります: "+string.Join("、",unknown)+"。"));
        }else{
        }
    }
    /// <summary>バックアップの中の DLL が、今の Seamless では使えないことを表す例外なら、その説明。ほかの例外では null。</summary>
    private static string? DescribeIncompatibleAssembly(Exception error){
        if(error is global::System.Reflection.TargetInvocationException or TypeInitializationException&&error.InnerException is {} inner){
            return DescribeIncompatibleAssembly(inner);
        }else if(error is ManagementException{Code:"BuildMismatch"} or TypeLoadException or MissingMemberException or FileLoadException or BadImageFormatException){
            return "バックアップの中の DLL を今の Seamless で使えません: "+error.Message;
        }else{
            return null;
        }
    }

    private void RequireFreeBackupRestoreTarget(DatabaseBackupRegistration registration){
        var saved=registration.Database;
        if(this.store.FindDatabase(saved.Database) is not null||this.store.Read<DefinitionVersion>("active",saved.Definition.Id) is not null
            ||this.store.Read<string>("retiredDatabase",saved.Definition.Id) is not null
            ||registration.Queries.Any(query=>this.store.Read<DefinitionVersion>("active",query.Definition.Id) is not null)){
            throw new ManagementException("Conflict","復元先に同じ DB 名または定義 ID が存在します。");
        }
    }

    private void RestoreCompatibleBackupDrafts(Guid backupId,Draft[] drafts){
        if(drafts.Length==0){return;}
        var states=new List<RestoredBackupDraftState>();
        foreach(var draft in drafts){
            var active=this.store.Read<DefinitionVersion>("active",draft.Definition.Id);
            string? reason=null;
            if((active?.Version??0)!=draft.BaseVersion){
                reason="下書きの基準公開版を復元先で照合できません。";
            }else if(this.store.Read<UserAccount>("user",ManagementStore.Normalize(draft.Owner)) is null){
                reason="復元先に同じ名前の下書き所有者がありません。";
            }else{
                try{
                    if(this.store.ReadDraft(draft.Owner,draft.Definition.Id) is null){
                        this.store.SaveDraftFile(draft);
                    }else{
                        reason="復元先に同じ所有者の下書きがあります。";
                    }
                }catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException or ManagementException){
                    reason=error.Message;
                }
            }
            states.Add(new(draft.Definition.Id,draft.Owner,draft.BaseVersion,reason));
        }
        try{this.store.Write(()=>this.store.Put("restoredBackupDraftStates",backupId.ToString("N"),states.ToArray()));}
        catch(Exception error){
            System.Diagnostics.Trace.TraceWarning("復元した下書きの状態を保存できませんでした。"+error.Message);
        }
    }

    private static string QueryBackupDirectory(int ordinal)=>"query-"+ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
