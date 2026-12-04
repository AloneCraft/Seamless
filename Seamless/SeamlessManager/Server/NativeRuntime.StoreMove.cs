using Seamless.Database;

namespace Seamless.Management.Server;

internal sealed partial class NativeRuntime{
    private readonly object storeMoveGate=new();
    private readonly Dictionary<string,Task> storeMoves=new(StringComparer.Ordinal);
    private readonly HashSet<string> storeMoveReservations=new(StringComparer.Ordinal);
    private readonly CancellationTokenSource storeMovesStopping=new();
    private bool storeMovesClosed;

    internal Task<string> RunStoreMoveAsync(DefinitionVersion version,string tableName,string sourcePath,string root,Guid allocation,
        bool recover,Action authorizeTarget,Func<string,CancellationToken,Task> validate,Action<string,StoreTransferPhase> report,CancellationToken cancellationToken,
        Action<Task>? onRetirement=null,Action<StoreTransferMeasurement>? onMeasurement=null){
        var id=version.Definition.Id;
        lock(this.storeMoveGate){
            if(this.storeMovesClosed){throw new ObjectDisposedException(nameof(NativeRuntime));}
            if(this.storeMoves.ContainsKey(id)){throw StoreMoveBusy();}
            var task=Task.Run(RunAsync);
            this.storeMoves.Add(id,task);
            return task;
        }

        async Task<string> RunAsync(){
            try{
                using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(this.storeMovesStopping.Token,cancellationToken);
                var token=lifetime.Token;
                var gate=this.Gate("db:"+id);
                IOnlineStoreTable table;
                TableStorageLayout layout;
                string generation;
                await gate.WaitAsync(token).ConfigureAwait(false);
                try{
                    var active=this.store.Read<DefinitionVersion>("active",id);
                    if(active is null||active.StoragePath!=version.StoragePath||active.ArtifactHash!=version.ArtifactHash||active.Version!=version.Version){
                        throw new ManagementException("Conflict","DB の公開世代が変更されました。配置を更新してください。");
                    }
                    generation=this.Full(active.StoragePath);
                    layout=TableStorage.Read(generation)??throw new ManagementException("TableStorage","専用ストアがありません。");
                    if(!layout.Locations.Any(location=>location.Table==tableName)){
                        throw new ManagementException("TableStorage","専用ストアがないテーブルです。"+tableName);
                    }
                    if(TableStorage.IsMovePublished(generation,layout,tableName,root,allocation)){
                        if(onRetirement is not null){
                            var readers=this.databases.TryGetValue(id,out var existing)?ResolveOnlineTable(existing.Database,tableName).WaitForRetiredStores():Task.CompletedTask;
                            onRetirement(readers);
                        }
                        return TableStorage.EffectiveLocations(generation,layout).Single(item=>item.Location.Table==tableName).Path;
                    }
                    var source=TableStorage.EffectiveLocations(generation,layout).Single(item=>item.Location.Table==tableName).Path;
                    var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
                    if(!string.Equals(source,sourcePath,comparison)){throw new ManagementException("Conflict","移動元が変更されました。配置を更新してください。");}
                    var database=this.Open(active).Database;
                    table=ResolveOnlineTable(database,tableName);
                    lock(this.storeMoveGate){this.storeMoveReservations.Add(id);}
                }finally{gate.Release();}

                token.ThrowIfCancellationRequested();
                authorizeTarget();
                if(recover){TableStorage.DiscardUnpublishedMove(generation,layout,tableName,root,allocation);}
                await validate(sourcePath,token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                authorizeTarget();
                var destination=TableStorage.AllocateMove(layout,tableName,root,allocation);
                var work=Path.Combine(Path.GetDirectoryName(destination)!,"transfer-work");
                try{
                    report(destination,StoreTransferPhase.Allocated);
                    SourceWorkspace.CheckLinks(work);
                    var measurement=await table.MoveStoreAsync(work,destination,phase=>report(destination,phase),token).ConfigureAwait(false);
                    onMeasurement?.Invoke(measurement);
                }
                catch(Exception error) when(error is not OperationCanceledException||!token.IsCancellationRequested){
                    if(TableStorage.IsMovePublished(generation,layout,tableName,root,allocation)){throw;}
                    try{TableStorage.DiscardUnpublishedMove(generation,layout,tableName,root,allocation);}
                    catch(Exception cleanup){throw new AggregateException("ストアの移動と途中の宛先の回収に失敗しました。",error,cleanup);}
                    throw;
                }
                onRetirement?.Invoke(table.WaitForRetiredStores());
                return destination;
            }finally{
                lock(this.storeMoveGate){this.storeMoveReservations.Remove(id);this.storeMoves.Remove(id);}
            }
        }
    }

    private static IOnlineStoreTable ResolveOnlineTable(DatabaseContainer database,string tableName){
        var declaration=DatabaseTableDeclaration.Read(database.GetType()).SingleOrDefault(item=>item.Path==tableName);
        return declaration?.GetTable(database) as IOnlineStoreTable??
            throw new ManagementException("Unsupported","この表形式はオンライン移動に対応していません。"+tableName);
    }

    internal DatabaseStorePlacementResult CompareStorePlacement(DefinitionVersion active,string table,
        string baselineWorkRoot,string candidateWorkRoot,CancellationToken cancellation,bool captureReadDiagnostics)=>
        ResolveOnlineTable(this.Open(active).Database,table).CompareStorePlacement(baselineWorkRoot,candidateWorkRoot,cancellation,captureReadDiagnostics);

    internal async Task ReclaimRetiredStoreAsync(string databaseId,long version,string storagePath,string artifactHash,string table,
        string source,Guid request,CancellationToken cancellation,Action? detached=null){
        var gate=this.Gate("db:"+databaseId);
        string? retired;
        Guid layoutId;
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try{
            cancellation.ThrowIfCancellationRequested();
            var active=this.store.Read<DefinitionVersion>("active",databaseId);
            if(active is null||active.Definition.Id!=databaseId||active.Definition.Kind!=DefinitionKind.Database||active.Version<version){
                throw new ManagementException("Conflict","旧割り当てを回収する DB の現行世代を確認できません。");
            }
            DefinitionVersion? moved=active;
            if(active.Version>version){
                moved=this.store.Read<DefinitionVersion>("version",databaseId+":"+version);
            }
            if(moved is null||moved.Definition.Id!=databaseId||moved.Definition.Kind!=DefinitionKind.Database||
                moved.Version!=version||moved.StoragePath!=storagePath||moved.ArtifactHash!=artifactHash){
                throw new ManagementException("Conflict","旧割り当てを回収する公開世代を確認できません。");
            }
            var (generation,manifest)=this.ReadPublishedPlacement(moved);
            var layout=TableStorage.Read(generation)??throw new ManagementException("TableStorage","専用ストアの配置を確認できません。");
            if(layout.Id!=manifest.TableStorageId){throw new ManagementException("TableStorage","旧割り当てを回収する公開世代の配置 ID が一致しません。");}
            string? activeGeneration=null;
            IReadOnlyCollection<string>? activeStores=null;
            if(active.Version>version){
                var (current,currentManifest)=this.ReadPublishedPlacement(active);
                activeGeneration=current;
                activeStores=TableStorage.OpenDirectories(current,currentManifest.TableStorageId)?.Values;
            }
            layoutId=layout.Id;
            retired=TableStorage.DetachRetiredAllocation(generation,layout,table,source,request,activeGeneration,activeStores);
        }finally{gate.Release();}
        if(retired is not null){
            detached?.Invoke();
            TableStorage.DeleteRetiredAllocation(retired,layoutId,table,source,request,cancellation);
        }
    }

    private static ManagementException StoreMoveBusy()=>new("Busy","DB のストアを移動しています。完了後にやり直してください。");

    private void RequireNoStoreMove(string databaseId){
        lock(this.storeMoveGate){
            if(this.storeMoveReservations.Contains(databaseId)){throw StoreMoveBusy();}
        }
    }

    private void StopStoreMoves(){
        Task[] running;
        lock(this.storeMoveGate){
            if(this.storeMovesClosed){return;}
            this.storeMovesClosed=true;
            running=this.storeMoves.Values.ToArray();
        }
        this.storeMovesStopping.Cancel();
        try{Task.WhenAll(running).GetAwaiter().GetResult();}
        catch(Exception){
            // 失敗は開始元が受け取る。終了時はコピー処理の停止を待ってから DB を閉じる。
        }finally{this.storeMovesStopping.Dispose();}
    }
}
