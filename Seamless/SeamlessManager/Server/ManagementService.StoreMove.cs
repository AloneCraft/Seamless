using Seamless.Database;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal enum StoreReclaimPhase{Starting,Detached,Deleted}

public sealed partial class ManagementService{
    private const string StoreMoveRecordKind="storeMoveRequest";
    private const string CurrentStoreMoveKind="currentStoreMove";
    private const string LatestTableStoreMoveKind="latestTableStoreMove";
    private const string StoreReclaimKind="retiredStoreReclaim";
    private sealed record LatestTableStoreMove(Guid Id);
    private sealed record StoreMoveRecord(PhysicalStoreMoveRequest Request,long Version,string StoragePath,string ArtifactHash,
        string Owner,string ManagementRoot,string Host,string TargetRoot,PhysicalStoreMoveStatus Status);
    private sealed record StoreReclaimRecord(StoreMoveRecord Move,bool Completed=false);
    private readonly CancellationTokenSource storeMoveStopping=new();
    private readonly Dictionary<string,Task> storeMoveWorkers=new(StringComparer.Ordinal);
    private readonly Dictionary<Guid,PhysicalStoreMoveStatus> storeMoveProgress=new();
    private readonly Dictionary<Guid,Task> storeReclaimWorkers=new();
    private bool stoppingStoreMoves;
    internal Action<PhysicalStoreMoveStatus>? StoreMoveCheckpoint{get;set;}
    internal Action<Guid,StoreReclaimPhase>? StoreReclaimCheckpoint{get;set;}

    public PhysicalStoreMoveStatus StartStoreMove(UserAccount user,PhysicalStoreMoveRequest request,CancellationToken cancellation=default){
        this.AuthorizeQueryTrace(user);
        if(request is null||request.Id==Guid.Empty||string.IsNullOrWhiteSpace(request.DatabaseId)||string.IsNullOrWhiteSpace(request.Table)||
            string.IsNullOrWhiteSpace(request.SourcePath)||string.IsNullOrWhiteSpace(request.DestinationVolume)||string.IsNullOrWhiteSpace(request.DestinationIdentity)){
            throw new ManagementException("InvalidRequest","移動する DB、表、移動元、宛先が必要です。");
        }
        lock(this.store.Gate){
            cancellation.ThrowIfCancellationRequested();
            this.AuthorizeQueryTrace(user);
            var owner=ManagementStore.Normalize(user.Name);
            var key=request.Id.ToString("N");
            if(this.store.Read<StoreMoveRecord>(StoreMoveRecordKind,key) is{} previous){
                if(previous.Request!=request||previous.Owner!=owner){throw new ManagementException("Conflict","操作 ID は別のストア移動に使用されています。");}
                return this.StoreMoveStatus(previous);
            }
            var active=this.PlacedDatabases(this.CurrentActor(user)).SingleOrDefault(item=>item.Definition.Id==request.DatabaseId)
                ??throw new ManagementException("NotFound","公開済みの DB が見つかりません。");
            if(this.storeMoveWorkers.ContainsKey(request.DatabaseId)||
                this.store.Read<StoreMoveRecord>(CurrentStoreMoveKind,request.DatabaseId) is{} pending&&this.CanResumeStoreMove(pending)){
                throw new ManagementException("Busy","この DB のストア移動が進行中です。");
            }
            var generation=ManagementPlacement.GenerationPath(this.store.Root,active.StoragePath);
            var layout=TableStorage.Read(generation)??throw new ManagementException("TableStorage","この DB に専用ストアはありません。");
            var source=TableStorage.EffectiveLocations(generation,layout).SingleOrDefault(item=>item.Location.Table==request.Table).Path;
            if(!SamePath(source,request.SourcePath)){throw new ManagementException("Conflict","専用ストアの配置を更新してください。");}
            var drive=AuthorizedMoveVolume(request.DestinationVolume);
            var identity=ProfileEnvironment.Storage(drive.Name);
            if(identity!=request.DestinationIdentity){throw new ManagementException("Conflict","宛先ボリュームの配置を更新してください。");}
            if(identity=="Unknown"||identity==ProfileEnvironment.Storage(source)){
                throw new ManagementException("TableStorage","宛先に、識別できる別のボリュームを指定してください。");
            }
            var root=Path.Combine(drive.Name,"Seamless","Stores");
            this.ValidateStoreMoveTarget(drive.Name,root,identity);
            var sourceVolume=DriveInfo.GetDrives().Where(candidate=>QueryPlacementSnapshot.ContainsPath(Path.TrimEndingDirectorySeparator(candidate.Name),source!))
                .MaxBy(candidate=>candidate.Name.Length)?.Name;
            var status=new PhysicalStoreMoveStatus(request.Id,request.DatabaseId,request.Table,source!,drive.Name,"Pending"){
                PublishedVersion=active.Version,SourceVolume=sourceVolume
            };
            var record=new StoreMoveRecord(request,active.Version,active.StoragePath,active.ArtifactHash,owner,this.store.Root,Environment.MachineName,root,status);
            this.SaveStoreMove(record);
            this.QueueStoreMove(record,recover:false);
            return status;
        }
    }

    public PhysicalStoreMoveStatus[] ReadStoreMoves(UserAccount user,CancellationToken cancellation=default){
        return this.ReadStoreMovesCore(user,cancellation)??throw new OperationCanceledException(cancellation);
    }

    internal Task<PhysicalStoreMoveStatus[]> ReadStoreMovesAsync(UserAccount user,CancellationToken cancellation){
        var result=this.ReadStoreMovesCore(user,cancellation);
        return result is null?Task.FromCanceled<PhysicalStoreMoveStatus[]>(cancellation):Task.FromResult(result);
    }

    private PhysicalStoreMoveStatus[]? ReadStoreMovesCore(UserAccount user,CancellationToken cancellation){
        if(cancellation.IsCancellationRequested){return null;}
        lock(this.store.Gate){
            if(cancellation.IsCancellationRequested){return null;}
            this.AuthorizeQueryTrace(user);
            var actor=this.CurrentActor(user);
            return this.Records<StoreMoveRecord>(CurrentStoreMoveKind).Concat(this.Records<LatestTableStoreMove>(LatestTableStoreMoveKind)
                .Select(reference=>this.store.Read<StoreMoveRecord>(StoreMoveRecordKind,reference.Id.ToString("N"))).OfType<StoreMoveRecord>())
                .DistinctBy(record=>(record.Request.DatabaseId,record.Request.Table)).Where(record=>
                this.IsLocalStoreMove(record)&&this.store.Read<DefinitionVersion>("active",record.Request.DatabaseId) is{} active&&
                active.StoragePath==record.StoragePath&&active.Version==record.Version&&Can(actor,active.Database,ManagementPermission.View))
                .Select(this.StoreMoveStatus).ToArray();
        }
    }

    private PhysicalStoreMoveStatus StoreMoveStatus(StoreMoveRecord record)=>
        (this.storeMoveProgress.GetValueOrDefault(record.Request.Id)??record.Status) with{PublishedVersion=record.Version};
    private bool IsLocalStoreMove(StoreMoveRecord record)=>record.Host==Environment.MachineName&&SamePath(record.ManagementRoot,this.store.Root);
    private bool CanResumeStoreMove(StoreMoveRecord record)=>record.Status.State=="Pending"&&this.IsLocalStoreMove(record);

    private void SaveStoreMove(StoreMoveRecord record,StoreReclaimRecord? reclaim=null)=>this.store.Write(()=>{
        this.store.Put(StoreMoveRecordKind,record.Request.Id.ToString("N"),record);
        this.store.Put(CurrentStoreMoveKind,record.Request.DatabaseId,record);
        this.store.Put(LatestTableStoreMoveKind,record.Request.DatabaseId+"\0"+record.Request.Table,new LatestTableStoreMove(record.Request.Id));
        if(reclaim is not null){this.store.Put(StoreReclaimKind,record.Request.Id.ToString("N"),reclaim);}
    });

    private void RecoverStoreMoves(){
        lock(this.store.Gate){
            foreach(var record in this.Records<StoreMoveRecord>(CurrentStoreMoveKind).Where(this.CanResumeStoreMove)){
                this.QueueStoreMove(record,recover:true);
            }
            foreach(var reclaim in this.Records<StoreReclaimRecord>(StoreReclaimKind).Where(item=>!item.Completed&&this.IsLocalStoreMove(item.Move))){
                this.QueueStoreReclaim(reclaim,Task.CompletedTask);
            }
        }
    }

    private void QueueStoreMove(StoreMoveRecord record,bool recover){
        var task=Task.Run(()=>this.RunStoreMoveAsync(record,recover));
        this.storeMoveWorkers.Add(record.Request.DatabaseId,task);
    }

    private async Task RunStoreMoveAsync(StoreMoveRecord record,bool recover){
        var token=this.storeMoveStopping.Token;
        var request=record.Request;
        var status=record.Status;
        Task? retirement=null;
        long? sourceFileBytes=null;
        var recalibrate=false;
        using var timeline=this.progress.Begin(request.Id,record.Owner);
        var stage=OperationProgressBoard.Step("移動を開始");
        try{
            PhysicalStoreMoveStatus result;
            try{
                while(true){
                    try{
                        token.ThrowIfCancellationRequested();
                        var active=this.store.Read<DefinitionVersion>("active",request.DatabaseId);
                        if(active is null||active.Version!=record.Version||active.StoragePath!=record.StoragePath||active.ArtifactHash!=record.ArtifactHash){
                            throw new ManagementException("Conflict","DB の公開世代が変更されました。配置を更新してください。");
                        }
                        StoreTransferMeasurement? measured=null;
                        using var load=new StoreMoveLoadCapture();
                        var destination=await this.runtime.RunStoreMoveAsync(active,request.Table,status.SourcePath,record.TargetRoot,request.Id,recover,
                            ()=>this.ValidateStoreMoveTarget(status.DestinationVolume,record.TargetRoot,request.DestinationIdentity),ValidateCapacityAndLoadAsync,
                            (path,phase)=>{
                                stage.Dispose();
                                stage=OperationProgressBoard.Step(phase.ToString());
                                if(phase==StoreTransferPhase.Allocated){load.Start(status.SourcePath,path,token);}
                                var progress=status with{State=phase.ToString(),DestinationPath=path};
                                lock(this.store.Gate){this.storeMoveProgress[request.Id]=progress;}
                                this.StoreMoveCheckpoint?.Invoke(progress);
                            },token,readers=>retirement=readers,measurement=>measured=measurement).ConfigureAwait(false);
                        result=status with{State="Succeeded",DestinationPath=destination};
                        if(measured is not null){
                            var observedLoad=load.Finish(token);
                            result=result with{Measurement=new(DateTimeOffset.UtcNow,sourceFileBytes,measured.TransferMilliseconds,
                                measured.InitialCopyMilliseconds,measured.InitialRows,measured.InitialPayloadBytes,measured.WalChanges,
                                measured.WalPayloadBytes,measured.CutoverAttempts,measured.WritePauseMilliseconds,measured.LongestWritePauseMilliseconds){Load=observedLoad}};
                        }
                        break;
                    }catch(ManagementException error) when(error.Code=="StoreMoveDeferred"||recover&&error.Code=="Permission"){
                        stage.Dispose();
                        stage=OperationProgressBoard.Step("移動条件の確定を待つ");
                        lock(this.store.Gate){this.storeMoveProgress[request.Id]=status with{State="Waiting",Error=error.Message};}
                        await Task.Delay(TimeSpan.FromSeconds(10),token).ConfigureAwait(false);
                        recover=true;
                    }
                }
            }catch(OperationCanceledException) when(token.IsCancellationRequested){
                // 受付済みの記録を残し、次の起動時に実配置と照合する。
                return;
            }catch(Exception error){
                result=status with{State="Failed",Error=error.Message};
            }
            stage.Dispose();
            stage=OperationProgressBoard.Step("移動結果を確定");
            try{
                this.StoreMoveCheckpoint?.Invoke(result);
                var finished=record with{Status=result};
                StoreReclaimRecord? reclaim=null;
                if(result.State=="Succeeded"&&retirement is not null&&TableStorage.IsOwnedExternalAllocation(status.SourcePath)){
                    reclaim=new(finished);
                }
                lock(this.store.Gate){
                    this.SaveStoreMove(finished,reclaim);
                    recalibrate=result.State=="Succeeded";
                    if(reclaim is not null){this.QueueStoreReclaim(reclaim,retirement!);}
                }
            }catch(Exception error){
                // 受付記録が残っていれば、次の起動時に配置の確定結果を照合できる。
                System.Diagnostics.Trace.TraceError("Store move {0}: unable to record terminal state: {1}",request.Id,error);
            }
        }finally{
            stage.Dispose();
            lock(this.store.Gate){this.storeMoveProgress.Remove(request.Id);this.storeMoveWorkers.Remove(request.DatabaseId);}
            if(recalibrate){this.store.公開校正の開始を通知する(request.DatabaseId);}
        }

        async Task ValidateCapacityAndLoadAsync(string source,CancellationToken cancellation){
            var bytes=StoreSize(source,cancellation);
            var drive=AuthorizedMoveVolume(status.DestinationVolume);
            if(bytes>=drive.AvailableFreeSpace){throw new ManagementException("StoreMoveDeferred","宛先の空き容量を待っています。");}
            sourceFileBytes=bytes;
            if(!recover){return;}
            using var load=new OsResourceHeatProvider(hostSummary:true);
            load.Read(cancellation);
            await Task.Delay(TimeSpan.FromSeconds(1),cancellation).ConfigureAwait(false);
            var cpu=load.Read(cancellation).Samples.FirstOrDefault(item=>item.LaneId=="host:cpu"&&item.State=="Available")?.Percent;
            if(cpu is null||cpu>=85){throw new ManagementException("StoreMoveDeferred","再試行できるホスト負荷を待っています。");}
        }
    }

    private void QueueStoreReclaim(StoreReclaimRecord record,Task retirement){
        if(this.stoppingStoreMoves){return;}
        var id=record.Move.Request.Id;
        this.storeReclaimWorkers.Add(id,Task.Run(RecoverAsync));

        async Task RecoverAsync(){
            var token=this.storeMoveStopping.Token;
            var move=record.Move;
            try{
                await retirement.WaitAsync(token).ConfigureAwait(false);
                while(true){
                    try{
                        var checkpoint=this.StoreReclaimCheckpoint;
                        checkpoint?.Invoke(id,StoreReclaimPhase.Starting);
                        await this.runtime.ReclaimRetiredStoreAsync(move.Request.DatabaseId,move.Version,move.StoragePath,move.ArtifactHash,
                            move.Request.Table,move.Status.SourcePath,id,token,
                            checkpoint is null?null:()=>checkpoint(id,StoreReclaimPhase.Detached)).ConfigureAwait(false);
                        checkpoint?.Invoke(id,StoreReclaimPhase.Deleted);
                        lock(this.store.Gate){this.store.Write(()=>this.store.Put(StoreReclaimKind,id.ToString("N"),record with{Completed=true}));}
                        return;
                    }catch(Exception error) when(error is IOException or UnauthorizedAccessException){
                        await Task.Delay(TimeSpan.FromSeconds(10),token).ConfigureAwait(false);
                    }
                }
            }catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Exception error){System.Diagnostics.Trace.TraceError("Store move {0}: unable to reclaim retired allocation: {1}",id,error);}
            finally{lock(this.store.Gate){this.storeReclaimWorkers.Remove(id);}}
        }
    }

    private void StopStoreMoveWorkers(){
        Task[] tasks;
        lock(this.store.Gate){this.stoppingStoreMoves=true;tasks=this.storeMoveWorkers.Values.Concat(this.storeReclaimWorkers.Values).ToArray();}
        this.storeMoveStopping.Cancel();
        try{Task.WhenAll(tasks).GetAwaiter().GetResult();}finally{this.storeMoveStopping.Dispose();}
    }

    private static bool SamePath(string? left,string? right)=>left is not null&&right is not null&&string.Equals(left,right,
        OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);

    private static DriveInfo AuthorizedMoveVolume(string volume){
        if(!ManagementStore.PlacementVolumeAllowed(volume)){
            throw new ManagementException("Permission","宛先のボリュームはストア配置を許可されていません。");
        }
        return DriveInfo.GetDrives().SingleOrDefault(drive=>SamePath(drive.Name,volume)&&drive.DriveType==DriveType.Fixed&&drive.IsReady)
            ??throw new ManagementException("StoreMoveDeferred","宛先の固定ボリュームが使えるようになるまで待っています。");
    }

    private void ValidateStoreMoveTarget(string volume,string root,string identity){
        var drive=AuthorizedMoveVolume(volume);
        if(!SamePath(root,Path.Combine(drive.Name,"Seamless","Stores"))||ManagementPlacement.Overlaps(root,this.store.Root)||
            ManagementPlacement.Overlaps(root,this.store.BuildWorkRoot)||ProfileEnvironment.Storage(drive.Name)!=identity){
            throw new ManagementException("TableStorage","許可済みボリュームの保存先が一致しません。");
        }
        SourceWorkspace.CheckLinks(root);
        var parent=Directory.Exists(root)?root:Path.GetDirectoryName(root)!;
        if(!Directory.Exists(parent)){parent=drive.Name;}
        var disks=PhysicalDiskIdentity.Resolve(drive.Name,stable:true);
        var target=PhysicalDiskIdentity.Resolve(parent,stable:true);
        if(disks is not{Count:>0}||target is null||!disks.SetEquals(target)){
            throw new ManagementException("TableStorage","宛先の物理ディスクを照合できません。");
        }
    }

    private static long StoreSize(string path,CancellationToken cancellation){
        long bytes=0;
        var pending=new Stack<string>();
        pending.Push(path);
        while(pending.TryPop(out var current)){
            foreach(var entry in Directory.EnumerateFileSystemEntries(current)){
                cancellation.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try{attributes=File.GetAttributes(entry);}catch(FileNotFoundException){continue;}
                if((attributes&FileAttributes.ReparsePoint)!=0){throw new ManagementException("TableStorage","移動元にリンクがあります。");}
                if((attributes&FileAttributes.Directory)!=0){pending.Push(entry);}
                else{
                    try{bytes=checked(bytes+new FileInfo(entry).Length);}catch(FileNotFoundException){}
                }
            }
        }
        return bytes;
    }
}
