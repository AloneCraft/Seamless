using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Database;
using Seamless.Database.Query;
namespace Seamless.Management.Server;
internal sealed record DevelopmentSourceSnapshot(Guid InstanceId,DefinitionVersion Version,DateTimeOffset SavedAt,long? Position){
    internal const string FileName="source-point.json";
    internal static string DirectoryFor(DevelopmentDataTransfer request)=>Path.Combine(request.Root,".source-"+request.OperationId.ToString("N"));
}
internal sealed partial class NativeRuntime{
    private sealed record DevelopmentCandidate(DevelopmentDataPoint Target,DevelopmentDataResult Preview,PreparedPublication Publication,string Hash);
    private readonly object developmentGate=new();
    private DevelopmentCandidate? developmentCandidate;
    private DefinitionVersion CurrentDevelopmentDatabase(string id){
        var version=this.store.Read<DefinitionVersion>("active",id);
        if(version is not{Definition.Kind:DefinitionKind.Database}){throw new ManagementException("NotFound","対象 DB の公開版が見つかりません。");}
        this.store.RequirePlacement(version);
        return version;
    }
    internal void ExportDevelopmentData(DevelopmentDataTransfer request,string destination,CancellationToken cancellation){
        using var artifacts=new DatabaseBackupSnapshot(0,default);
        DatabaseBackupSnapshot? point=null;
        try{
            WriteBackupDirectory(destination,cancellation,staging=>{
                var source=this.WithDatabaseIdentity(request.DefinitionId,cancellation,()=>{
                    var version=this.CurrentDevelopmentDatabase(request.DefinitionId);
                    var generation=this.Full(version.StoragePath);
                    var database=this.Open(version).Database;
                    SourceWorkspace.CheckLinks(generation);
                    // 直接管理する集合や別配置の表には取引ログだけに頼れないので、DB の排他中に世代を束ねる。
                    if(DatabaseTableDeclaration.ReadDirectSets(database.GetType()).Length!=0||TableStorage.Read(generation) is not null){
                        var at=DateTimeOffset.UtcNow;
                        this.BackupGeneration(version,staging,cancellation);
                        return new DevelopmentSourceSnapshot(this.store.InstanceId,version,at,null);
                    }
                    point=database.PinStorageBackup(cancellation,_=>artifacts.PinDirectory(generation,"",
                        path=>path==Path.Combine(generation,"data"),cancellation));
                    return new DevelopmentSourceSnapshot(this.store.InstanceId,version,point.SavedAt,point.Position);
                });
                if(point is not null){
                    this.AfterBackupPointPinned?.Invoke();
                    artifacts.CopyTo(staging,cancellation);
                    point.CopyTo(Path.Combine(staging,"data"),cancellation);
                }
                DatabaseBackupArchive.WriteDurably(Path.Combine(staging,DevelopmentSourceSnapshot.FileName),
                    JsonSerializer.SerializeToUtf8Bytes(source,ManagementJson.Options));
            });
        }finally{point?.Dispose();}
    }
    private void RequireNewImport(Guid operation){
        if(this.store.Read<DevelopmentDataResult>("developmentImport",operation.ToString("N")) is not null){
            throw new ManagementException("Conflict","この取り込みは確定済みです。取得し直すには新しい操作 ID を使用してください。");
        }
    }
    internal DevelopmentDataProbe ProbeDevelopmentData(DevelopmentDataTransfer request,CancellationToken cancellation){
        lock(this.developmentGate){
            this.RequireNewImport(request.OperationId);
            if(this.developmentCandidate is{} candidate){
                if(candidate.Preview.SourceInstance!=request.SourceInstance){throw new ManagementException("Conflict","別の公開元から取得した候補の確認が必要です。");}
                return new(null,candidate.Preview);
            }
            return new(this.InspectDevelopmentData(request.DefinitionId,cancellation),null);
        }
    }
    private DevelopmentDataPoint InspectDevelopmentData(string id,CancellationToken cancellation)=>
        this.WithDatabaseIdentity(id,cancellation,()=>this.TestDataPoint(this.CurrentDevelopmentDatabase(id),cancellation));
    private DevelopmentDataPoint TestDataPoint(DefinitionVersion version,CancellationToken cancellation){
        var database=this.Open(version).Database;
        using var scope=database.BeginReadSession(cancellation);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // 取引を経由しない集合への書き込みは WAL の進捗に現れない。
        foreach(var table in DatabaseTableDeclaration.ReadDirectSets(database.GetType())){
            hash.AppendData(Encoding.UTF8.GetBytes(table.Path));
            foreach(var item in (IEnumerable)table.GetTable(database)){
                cancellation.ThrowIfCancellationRequested();
                var bytes=JsonSerializer.SerializeToUtf8Bytes(RuntimeValueJson.Serialize(item),ManagementJson.Options);
                hash.AppendData(BitConverter.GetBytes(bytes.Length));
                hash.AppendData(bytes);
            }
        }
        return new(this.store.InstanceId,version.Version,version.ArtifactHash,database.RuntimeBackupPosition,Convert.ToHexString(hash.GetHashAndReset()));
    }
    private static long CountDevelopmentRows(DatabaseInstance instance,CancellationToken cancellation){
        using var scope=instance.Database.BeginReadSession(cancellation);
        long count=0;
        foreach(var table in DatabaseTableDeclaration.ReadStoredCollections(instance.Database.GetType())){
            foreach(var row in (IEnumerable)table.GetTable(instance.Database)){
                cancellation.ThrowIfCancellationRequested();
                count=checked(count+1);
            }
        }
        if(instance.Database is RuntimeSqlDatabaseContainer runtime){
            var sql=runtime.RuntimeSql;
            var revision=sql.SchemaRevision;
            foreach(var table in sql.Tables){
                foreach(var row in sql.ReadRows(table.Schema,table.Name,revision)){
                    cancellation.ThrowIfCancellationRequested();
                    count=checked(count+1);
                }
            }
        }
        return count;
    }
    internal DevelopmentDataResult PrepareDevelopmentData(DevelopmentDataTransfer request,CancellationToken cancellation){
        lock(this.developmentGate){
            if(this.developmentCandidate is not null){throw new ManagementException("Conflict","先に前回の取り込み候補を確定または取り消してください。");}
            this.RequireNewImport(request.OperationId);
            var id=request.DefinitionId;
            var stamp=request.Target??throw new ManagementException("InvalidRequest","テスト開始時点の記録がありません。");
            if(this.InspectDevelopmentData(id,cancellation)!=stamp){throw ChangedTestData();}
            var active=this.CurrentDevelopmentDatabase(id);
            using var selected=this.ReadArtifact(active);
            if(selected.ImportedBuild is null){throw new ManagementException("Conflict","IDE でビルドしたテスト用 DB で実行してください。");}
            var directory=DevelopmentSourceSnapshot.DirectoryFor(request);
            SourceWorkspace.CheckLinks(directory);
            using var file=File.OpenRead(Path.Combine(directory,DevelopmentSourceSnapshot.FileName));
            var snapshot=JsonSerializer.Deserialize<DevelopmentSourceSnapshot>(file,ManagementJson.Options)
                ??throw new InvalidDataException("公開元の取得時点がありません。");
            if(snapshot.InstanceId!=request.SourceInstance||snapshot.Version.Definition.Kind!=DefinitionKind.Database||snapshot.Version.Definition.Id!=id){
                throw new ManagementException("Conflict","取り込み元が選択した公開 DB と一致しません。");
            }
            // 復元検証と同じく、コピー側だけで監査の割り当てを変更する。
            var path=Path.Combine(directory,"manifest.json");
            var manifest=JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllText(path),ManagementJson.Options)
                ??throw new InvalidDataException("公開元のマニフェストがありません。");
            if(manifest.MetadataConsumer=="audit-v1"&&manifest.AuditDestination==snapshot.InstanceId){
                SourceWorkspace.Atomic(path,JsonSerializer.Serialize(manifest with{AuditDestination=this.store.InstanceId},ManagementJson.Options));
            }
            using var source=new DatabaseInstance(snapshot.Version.Definition,Path.Combine(directory,"data"),
                this.ReadArtifact(snapshot.Version,Path.GetRelativePath(this.store.Root,directory)));
            source.Open();
            if(snapshot.Position is{} position){
                using var read=source.Database.BeginReadSession(cancellation);
                if(source.Database.RuntimeBackupPosition!=position){throw new InvalidDataException("公開 DB の取得位置と一致しません。");}
            }
            long count=0;
            PreparedPublication? pending=null;
            try{
                // 公開台帳の更新は確認後まで保留。既存の公開経路で移行、制約、イベント、依存クエリ、再読込を検証する。
                this.Publish(active.Definition,cancellation,publication=>pending=publication,selected:selected,fill:(target,token)=>{
                    if(this.TestDataPoint(this.CurrentDevelopmentDatabase(id),token)!=stamp){throw ChangedTestData();}
                    this.Copy(source,target,token);
                    CopyDirectSets(source.Database,target.Database,token);
                    CopyRuntimeSql(source.Database,target.Database,token);
                },verifyReopened:(instance,token)=>count=CountDevelopmentRows(instance,token),publishedEvent:true);
                if(pending?.Primary.PendingPath is null||pending.Primary.ExpectedVersion!=stamp.Version){throw ChangedTestData();}
                var result=new DevelopmentDataResult(request.OperationId,id,snapshot.InstanceId,snapshot.Version.Version,snapshot.SavedAt,stamp.Version,count);
                this.developmentCandidate=new(stamp,result,pending,this.DevelopmentDigest(pending,cancellation));
                return result;
            }catch{
                if(pending is not null){this.DiscardDevelopmentCandidate(pending);}
                throw;
            }
        }
    }
    private static ManagementException ChangedTestData()=>new("Conflict","テスト DB の版または行が更新されました。データを再取得して確認してください。");
    private string DevelopmentDigest(PreparedPublication publication,CancellationToken cancellation){
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[65536];
        foreach(var item in publication.Dependents.Prepend(publication.Primary)){
            var root=this.Full(item.PendingPath??item.StoragePath);
            SourceWorkspace.CheckLinks(root);
            Visit(root);
            void Visit(string directory){
                foreach(var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal)){
                    cancellation.ThrowIfCancellationRequested();
                    var attributes=File.GetAttributes(path);
                    if((attributes&FileAttributes.ReparsePoint)!=0){throw new ManagementException("Unsupported","テスト候補にリンクを使用できません。");}
                    if((attributes&FileAttributes.Directory)!=0){Visit(path);continue;}
                    hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root,path)));
                    using var stream=File.OpenRead(path);
                    hash.AppendData(BitConverter.GetBytes(stream.Length));
                    int length;
                    while((length=stream.Read(buffer))>0){
                        cancellation.ThrowIfCancellationRequested();
                        hash.AppendData(buffer.AsSpan(0,length));
                    }
                }
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private void DiscardDevelopmentCandidate(PreparedPublication publication){
        if(publication.Primary.PendingPath is null){throw new InvalidDataException("未確定のテスト世代がありません。");}
        foreach(var item in publication.Dependents.Prepend(publication.Primary)){
            var path=this.Full(item.PendingPath??item.StoragePath);
            SourceWorkspace.CheckLinks(path);
            if(Directory.Exists(path)){Directory.Delete(path,true);}
        }
    }
    internal DevelopmentDataResult FinishDevelopmentData(DevelopmentDataTransfer request,string actor,bool confirm,CancellationToken cancellation,Action<string,Guid>? checkpoint=null){
        lock(this.developmentGate){
            var key=request.OperationId.ToString("N");
            var id=request.DefinitionId;
            if(this.store.Read<DevelopmentDataResult>("developmentImport",key) is{} done){
                if(done.DefinitionId!=id||done.SourceInstance!=request.SourceInstance){throw new ManagementException("Conflict","この操作 ID は別の DB に使用済みです。");}
                this.store.RequirePlacement(this.CurrentDevelopmentDatabase(id));
                return done;
            }
            var candidate=this.developmentCandidate;
            if(candidate is null||candidate.Preview.OperationId!=request.OperationId||candidate.Preview.DefinitionId!=id||candidate.Preview.SourceInstance!=request.SourceInstance){
                throw new ManagementException("CandidateNotFound","確認する候補がありません。公開データを再取得してください。");
            }
            if(!confirm){
                this.DiscardDevelopmentCandidate(candidate.Publication);
                this.developmentCandidate=null;
                return candidate.Preview;
            }
            return this.WithDatabaseIdentity(id,cancellation,()=>{
                var old=this.CurrentDevelopmentDatabase(id);
                if(this.TestDataPoint(old,cancellation)!=candidate.Target){throw ChangedTestData();}
                var publication=candidate.Publication;
                if(this.DevelopmentDigest(publication,cancellation)!=candidate.Hash){throw new ManagementException("Conflict","確認待ちのテスト候補が変更されました。");}
                // 台帳の保存だけが失敗した場合も、再試行で前回の退避を上書きしない。
                var backup=Path.Combine(Path.GetDirectoryName(this.store.Root)!,"backup",Guid.NewGuid().ToString("N"));
                this.BackupGeneration(old,backup,cancellation);
                var now=DateTimeOffset.UtcNow;
                var result=candidate.Preview with{TestVersion=checked(old.Version+1),Backup=backup};
                lock(this.store.Gate){
                    cancellation.ThrowIfCancellationRequested();
                    if(this.CurrentDevelopmentDatabase(id).Version!=old.Version){throw ChangedTestData();}
                    var queries=this.store.PlacementRecords<DefinitionVersion>("active")
                        .Where(query=>query.Definition.Kind==DefinitionKind.Query&&query.Database==old.Database).ToArray();
                    if(queries.Length!=publication.Dependents.Length||queries.Any(query=>!publication.Dependents.Any(
                        item=>item.Definition.Id==query.Definition.Id&&item.ExpectedVersion==query.Version))){throw ChangedTestData();}
                    var drafts=new List<Draft>();
                    foreach(var item in publication.Dependents.Prepend(publication.Primary)){
                        var draft=this.store.ReadDraft(actor,item.Definition.Id);
                        if(draft is not null&&!this.store.HasDraftChanges(draft)&&!this.store.IsEditingDraft(actor,item.Definition.Id)){
                            drafts.Add(draft);
                        }
                    }
                    this.store.WritePublication(publication.Primary,()=>{
                        cancellation.ThrowIfCancellationRequested();
                        if(publication.Primary.AuditOrigin is{} origin){this.store.Put("auditOrigin",origin.WalId.ToString("N"),origin);}
                        foreach(var saved in publication.Dependents.Prepend(publication.Primary)){
                            var version=new DefinitionVersion(saved.Definition,checked(saved.ExpectedVersion+1),actor,now,saved.ArtifactHash,saved.StoragePath){Database=saved.Database};
                            this.store.Put("version",saved.Definition.Id+":"+version.Version,version);
                            this.store.Put("active",saved.Definition.Id,version);
                            this.store.AddHistory(actor,saved.Database,saved.Definition.Id==id?"DevelopmentDataImported":"Rebuilt",saved.Definition.Id,version.Version);
                        }
                        // 取得時点、退避先、結果を同じ WAL に記録し、応答が失われても二重適用しない。
                        this.store.Put("developmentImport",key,result);
                        this.store.Put("developmentImportLatest",result.DefinitionId,result);
                        checkpoint?.Invoke("Prepared",request.OperationId);
                    },()=>checkpoint?.Invoke("PromotionPending",request.OperationId));
                    this.developmentCandidate=null;
                    foreach(var draft in drafts){
                        this.store.FinishPublishedDraft(draft with{BaseVersion=checked(draft.BaseVersion+1),SavedAt=now},local:true);
                    }
                }
                return result;
            });
        }
    }
}
