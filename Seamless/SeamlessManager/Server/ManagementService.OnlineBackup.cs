using System.Security.Cryptography;

namespace Seamless.Management.Server;

internal sealed record DatabaseBackupOperation(Guid Id,string DefinitionId,string Database,string Destination,
    OperationState State,DateTimeOffset StartedAt,DatabaseBackupManifest? Manifest=null,string? Error=null){
    public DateTimeOffset? ScheduledAt{get;init;}
    public bool Skipped{get;init;}
    internal DatabaseBackupStatus Status()=>new(this.Id,this.Database,this.State,this.StartedAt,this.Manifest?.SavedAt,
        this.Manifest?.CompletedAt,this.Manifest?.PublishedVersion,this.Destination,this.Error){ScheduledAt=this.ScheduledAt,Skipped=this.Skipped};
}

public sealed partial class ManagementService{
    private readonly Dictionary<string,DatabaseBackupOperation> liveBackups=new(StringComparer.Ordinal);
    private readonly CancellationTokenSource backupStopping=new();
    private Task backupRecovery=Task.CompletedTask;
    internal Action? AfterBackupPointPinned{get=>this.runtime.AfterBackupPointPinned;set=>this.runtime.AfterBackupPointPinned=value;}

    internal DatabaseBackupOperation CreateDatabaseBackup(UserAccount actor,CreateDatabaseBackupRequest request,CancellationToken cancellation){
        if(request.OperationId==Guid.Empty){throw new ManagementException("InvalidRequest","バックアップの操作 ID が必要です。");}
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancellation,this.backupStopping.Token);
        cancellation=lifetime.Token;
        DatabaseBackupOperation operation;
        string destination;
        lock(this.store.Gate){
            actor=this.CurrentActor(actor);
            var version=this.store.Read<DefinitionVersion>("active",request.DefinitionId);
            if(version is not{Definition.Kind:DefinitionKind.Database}){throw new ManagementException("NotFound","公開 DB がありません。");}
            Require(actor,version.Database,ManagementPermission.Manage);
            if(this.store.Read<DatabaseBackupOperation>("databaseBackupOperation",request.OperationId.ToString("N")) is{} prior){
                if(prior.DefinitionId!=request.DefinitionId){throw new ManagementException("Conflict","操作 ID は別の DB に使われています。");}
                return prior;
            }
            if(this.liveBackups.TryGetValue(request.DefinitionId,out var live)){return live;}
            destination=ManagementPlacement.DirectoryPath(Path.Combine(this.store.Root,"backups"),allowShortcut:true);
            if(!ManagementPlacement.IsEntryName(request.DefinitionId)){throw new ManagementException("Validation","DB ID を保存先の名前に使えません。");}
            operation=new(request.OperationId,request.DefinitionId,version.Database,
                Path.Combine(destination,request.DefinitionId,request.OperationId.ToString("N")),OperationState.Running,DateTimeOffset.UtcNow);
            this.store.Write(()=>this.store.Put("databaseBackupOperation",operation.Id.ToString("N"),operation));
            this.liveBackups.Add(request.DefinitionId,operation);
        }
        using var progressScope=this.progress.Begin(operation.Id,actor.Name);
        return this.RunDatabaseBackup(actor.Name,operation,destination,cancellation);
    }

    private DatabaseBackupOperation RunDatabaseBackup(string actor,DatabaseBackupOperation operation,string destination,CancellationToken cancellation){
        try{
            try{
                using(OperationProgressBoard.Step("バックアップの保存先を確認")){
                    TestBackupDestination(destination,cancellation);
                }
                using var signingKey=this.OpenBackupSigningKey();
                var manifest=this.runtime.CreateOnlineBackup(operation.DefinitionId,operation.Id,destination,signingKey,cancellation);
                operation=operation with{State=OperationState.Succeeded,Manifest=manifest,Database=manifest.Database};
            }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){
                operation=operation with{State=OperationState.Cancelled,Error="バックアップは取り消されました。"};
            }catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException
                    or ManagementException or NotSupportedException or InvalidOperationException or CryptographicException){
                operation=operation with{State=OperationState.Failed,Error=error.Message};
            }
            this.WriteBackupOperation(actor,operation);
            return operation;
        }finally{
            lock(this.store.Gate){this.liveBackups.Remove(operation.DefinitionId);}
        }
    }

    internal DatabaseBackupOperation ReadDatabaseBackup(UserAccount actor,Guid id){
        lock(this.store.Gate){
            actor=this.CurrentActor(actor);
            var operation=this.store.Read<DatabaseBackupOperation>("databaseBackupOperation",id.ToString("N"))
                ??throw new ManagementException("NotFound","バックアップの操作履歴がありません。");
            Require(actor,operation.Database,ManagementPermission.Manage);
            return operation;
        }
    }

    internal DatabaseBackupOverview DatabaseBackups(UserAccount actor,string definitionId){
        lock(this.store.Gate){
            actor=this.CurrentActor(actor);
            var version=this.store.Read<DefinitionVersion>("active",definitionId);
            if(version is not{Definition.Kind:DefinitionKind.Database}){throw new ManagementException("NotFound","公開 DB がありません。");}
            Require(actor,version.Database,ManagementPermission.Manage);
            DatabaseBackupOperation? latest=null,completed=null;
            foreach(var item in this.store.PlacementRecords<DatabaseBackupOperation>("databaseBackupOperation")){
                if(item.DefinitionId!=definitionId){continue;}
                if(latest is null||latest.StartedAt<item.StartedAt){latest=item;}
                if(item.Manifest is{} manifest&&(completed is null||completed.Manifest!.SavedAt<manifest.SavedAt)){completed=item;}
            }
            var now=DateTimeOffset.UtcNow;
            return new(latest?.Status(),completed?.Status()){
                Scheduling=DescribeBackupScheduling(this.ReadBackupScheduling(definitionId),now),
                RehearsalScheduling=DescribeRehearsalSchedule(this.store.Read<StoredRehearsalSchedule>(RehearsalScheduleKey,definitionId),now),
                RehearsalAvailable=this.RehearsalAvailable||this.RunRehearsalForTest is not null,
                Rehearsals=this.store.PlacementRecords<StoredRehearsal>(RehearsalHistoryKey).Where(item=>item.DefinitionId==definitionId)
                    .Select(static item=>item.Status).OrderByDescending(static status=>status.ScheduledAt).ToArray()
            };
        }
    }

    private void WriteBackupOperation(string actor,DatabaseBackupOperation operation){
        this.store.Write(()=>{
            this.store.Put("databaseBackupOperation",operation.Id.ToString("N"),operation);
            this.store.AddHistory(actor,operation.Database,"DatabaseBackup"+operation.State,operation.DefinitionId,operation.Manifest?.PublishedVersion??0);
        });
    }

    private void StartBackupRecovery(){
        var interrupted=this.store.PlacementRecords<DatabaseBackupOperation>("databaseBackupOperation")
            .Where(operation=>operation.State is OperationState.Running or OperationState.OutcomeUnknown).ToArray();
        var cancellation=this.backupStopping.Token;
        var startedAt=DateTimeOffset.UtcNow;
        this.backupRecovery=Task.Run(async()=>{
            try{
                foreach(var operation in interrupted){
                    cancellation.ThrowIfCancellationRequested();
                    var recovered=this.ReconcileBackupOperation(operation,cancellation);
                    if(recovered.State!=operation.State||recovered.Error!=operation.Error){
                        this.WriteBackupOperation("backup-recovery",recovered);
                    }
                }
                await this.RunBackupSchedulesAsync(startedAt,cancellation).ConfigureAwait(false);
            }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){
            }catch(Exception error){
                System.Diagnostics.Trace.TraceWarning("未確定のバックアップ履歴を照合できませんでした。"+error.Message);
            }
        },cancellation);
    }

    private DatabaseBackupOperation ReconcileBackupOperation(DatabaseBackupOperation operation,CancellationToken cancellation){
        try{
            var root=Path.GetDirectoryName(Path.GetDirectoryName(operation.Destination))!;
            SourceWorkspace.CheckLinks(root);
            _=File.GetAttributes(root);
            try{
                _=File.GetAttributes(operation.Destination);
            }catch(Exception absent) when(absent is DirectoryNotFoundException or FileNotFoundException){
                return operation with{State=OperationState.Cancelled,Error="サーバー停止でバックアップが中断されました。"};
            }
            using var key=this.OpenBackupSigningKey(create:false);
            var manifest=DatabaseBackupArchive.Verify(operation.Destination,key,null,cancellation);
            if(manifest.Id!=operation.Id||manifest.DatabaseId!=operation.DefinitionId){
                throw new InvalidDataException("確定済みバックアップと開始記録の ID が一致しません。");
            }
            return operation with{State=OperationState.Succeeded,Database=manifest.Database,Manifest=manifest,Error=null};
        }catch(Exception error) when(error is InvalidDataException or CryptographicException or NotSupportedException){
            return operation with{State=OperationState.Failed,Error=error.Message};
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){
            return operation with{State=OperationState.OutcomeUnknown,Error="保存先の確認待ちです。"+error.Message};
        }
    }

    private void StopBackupRecovery(){
        this.backupStopping.Cancel();
        try{this.backupRecovery.GetAwaiter().GetResult();}
        catch(OperationCanceledException) when(this.backupStopping.IsCancellationRequested){}
        finally{this.backupStopping.Dispose();}
    }

    internal byte[] ExportDatabaseBackupRecoveryKey(UserAccount actor){
        actor=this.CurrentActor(actor);
        Require(actor,"*",ManagementPermission.Manage);
        using var key=this.OpenBackupSigningKey();
        return key.ExportSubjectPublicKeyInfo();
    }

    private ECDsa OpenBackupSigningKey(bool create=true){
        lock(this.store.Gate){
            var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[]? material=null;
            try{
                material=this.store.Read<byte[]>("databaseBackupKey","active");
                if(material is null){
                    if(!create){throw new InvalidDataException("作成元のバックアップ署名鍵がありません。");}
                    material=key.ExportPkcs8PrivateKey();
                    this.store.Write(()=>this.store.Put("databaseBackupKey","active",material));
                }else{
                    key.ImportPkcs8PrivateKey(material,out var read);
                    if(read!=material.Length){throw new InvalidDataException("バックアップ署名鍵の形式が不正です。");}
                }
                return key;
            }catch{
                key.Dispose();
                throw;
            }finally{
                if(material is not null){CryptographicOperations.ZeroMemory(material);}
            }
        }
    }

    private static void TestBackupDestination(string root,CancellationToken cancellation){
        cancellation.ThrowIfCancellationRequested();
        SourceWorkspace.CheckLinks(root);
        Directory.CreateDirectory(root);
        var pending=Path.Combine(root,".backup-probe-"+Guid.NewGuid().ToString("N"));
        var moved=pending+"-moved";
        try{
            Directory.CreateDirectory(pending);
            var value=RandomNumberGenerator.GetBytes(32);
            var probe=Path.Combine(pending,"probe");
            DatabaseBackupArchive.WriteDurably(probe,value);
            if(!File.ReadAllBytes(probe).AsSpan().SequenceEqual(value)){throw new IOException("保存先の書き込みと読み戻しが一致しません。");}
            Directory.Move(pending,moved);
            File.Delete(Path.Combine(moved,"probe"));
            Directory.Delete(moved);
        }finally{
            foreach(var path in new[]{pending,moved}){
                if(!Directory.Exists(path)){continue;}
                SourceWorkspace.CheckLinks(path);
                File.Delete(Path.Combine(path,"probe"));
                Directory.Delete(path);
            }
        }
    }
}
