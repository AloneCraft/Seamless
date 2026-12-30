using PrefetchMode=global::Seamless.Collections.Partitioned.PrefetchMode;
using RangeLock=global::Seamless.Collections.Partitioned.RangeLock;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Data;
using System.Security.Cryptography;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using ExecutionStore=Seamless.Execution.Store;
namespace Seamless.Database;

internal enum StoreTransferPhase{Allocated,Copying,CatchingUp,ReadyForCutover,WaitingForCutover}
internal sealed record StoreTransferMeasurement(double TransferMilliseconds,double InitialCopyMilliseconds,long InitialRows,long InitialPayloadBytes,
    long WalChanges,long WalPayloadBytes,int CutoverAttempts,double WritePauseMilliseconds,double LongestWritePauseMilliseconds);

internal interface IOnlineStoreTable{
    Task<StoreTransferMeasurement> MoveStoreAsync(string workDirectory,string destinationDirectory,Action<StoreTransferPhase> report,CancellationToken cancellationToken);
    DatabaseStorePlacementResult CompareStorePlacement(string baselineWorkRoot,string candidateWorkRoot,CancellationToken cancellationToken,bool captureReadDiagnostics);
    Task WaitForRetiredStores();
}

internal interface IGatewayTruncatableTable{
    void TruncateGatewayRows(Action prepare);
}

internal interface ILegacyRowTriggerTable{
    bool HasDmlTriggers{get;}
}

public abstract partial class DatabaseContainer{
    private static readonly ActivitySource StoreMoveActivities=new("Seamless.StoreMove");
    private ExecutionStore? sharedStore;
    private TransactionJournal? sharedJournal;
    private PreparedTransactionJournal? preparedSharedJournal;
    // 転記元の登録・参照では、利用者のスキーマgetterや業務行の復旧を実行しない。
    internal TransactionJournal? MetadataJournal{get{lock(this.gate){ObjectDisposedException.ThrowIf(this.disposed,this);if(this.Options.TransactionMetadataConsumer is null){return null;}this.EnsureSharedStorage();return this.sharedJournal;}}}
    private TransactionCoordinator? sharedCoordinator;
    private readonly SharedCheckpoint sharedCheckpoint=new();
    private readonly object importedIdentityGate=new();
    private const string ImportedIdentityResetsTable="$imported-identity-resets-v1";
    private StoredTable<ImportedIdentityKey,ImportedIdentityReset>? importedIdentityResets;
    private readonly Dictionary<(string Schema,string Table,string Column,Guid Epoch),decimal> importedIdentities=[];

    private readonly record struct ImportedIdentityKey(Guid First,Guid Second);
    private readonly record struct ImportedIdentityReset(ImportedIdentityKey Key,Guid Epoch,decimal? Last);

    private static ImportedIdentityKey IdentityKey(string schema,string table,string column){
        var names=global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]{schema,table,column});
        var hash=SHA256.HashData(names);
        return new(new(hash.AsSpan(0,16)),new(hash.AsSpan(16,16)));
    }

    private static IEnumerable<string> ImportedIdentityColumns(string? features){
        if(features is null){yield break;}
        using var document=global::System.Text.Json.JsonDocument.Parse(features);
        foreach(var feature in document.RootElement.EnumerateArray()){
            if(feature.GetProperty("Kind").ValueEquals("Identity")){yield return feature.GetProperty("Name").GetString()!;}
        }
    }

    private void EnsureImportedIdentityResets(){
        if(this.Options.GatewayProfile is not null||this.importedIdentityResets is not null){return;}
        if(!this.HasImportedIdentities){return;}
        this.importedIdentityResets=this.GetTable<ImportedIdentityKey,ImportedIdentityReset>(static row=>row.Key,ImportedIdentityResetsTable);
    }

    /// <summary>番号の列（IDENTITY）を持つ表が1つでもあるか。</summary>
    internal bool HasImportedIdentities=>DatabaseTableDeclaration.Read(this.GetType()).Any(static table=>
        ImportedIdentityColumns(SqlTableDeclarations.Read(table.Property.PropertyType.GenericTypeArguments[^1])).Any());

    /// <summary>
    /// 行を持つ表のうち、宣言から見つけた表でも、Seamless が自分で使う表でもない物の名前。
    /// 全文索引の中身は行から作り直せる。
    /// </summary>
    internal string[] FindUndeclaredTables(IReadOnlySet<object> declared){
        lock(this.gate){
            this.EnsureTransactionSchema();
            return [..this.tables.Where(table=>!declared.Contains(table.Value)&&!this.fullTextStores.Contains(table.Key)&&table.Key!=ImportedIdentityResetsTable)
                .Select(static table=>table.Key).Order(StringComparer.Ordinal)];
        }
    }

    private TransactionCollection<ImportedIdentityKey,ImportedIdentityReset> IdentityResets(TransactionScope scope)=>
        ((ITransactionalTable<ImportedIdentityKey,ImportedIdentityReset>)this.ResolveParticipant(ImportedIdentityResetsTable)).For(scope);

    internal object ReserveImportedTriggerIdentity(TransactionScope? scope,Query.SqlObjectName table,Rdbms.ColumnCatalog column,Func<decimal?> readExistingBoundary){
        if(this.Options.GatewayProfile is not null||!column.IsIdentity||column.IdentityIncrement==0){
            throw new Query.SqlQueryException("IDENTITY allocation for a trigger insert is unavailable: "+table.Name+"."+column.Name,40515);
        }
        scope??=this.ambientTransaction.Value?.SharedScope;
        var resets=scope is null||this.importedIdentityResets is null?null:this.IdentityResets(scope);
        var resetKey=IdentityKey(table.Schema,table.Name,column.Name);
        ImportedIdentityReset? reset=null;
        if(resets is not null&&resets.TryGetValue(resetKey,out var existingReset)){reset=existingReset;}
        if(reset is{} pendingReset&&pendingReset.Epoch==scope!.Id){
            var (next,converted)=Next(pendingReset.Last);
            resets!.SetStorageRow(resetKey,pendingReset with{Last=next});
            return converted;
        }
        lock(this.importedIdentityGate){
            var path=this.ImportedIdentityPath(table.Schema,table.Name,column.Name,reset);
            var (last,reserved)=this.LastImportedIdentity(table.Schema,table.Name,column,reset,path);
            if(!reserved&&reset is null&&readExistingBoundary() is{} existing&&(last is null||(column.IdentityIncrement>0?existing>last:existing<last))){last=existing;}
            var (next,converted)=Next(last);
            if(path is null){this.importedIdentities[(table.Schema,table.Name,column.Name,reset?.Epoch??Guid.Empty)]=next;}
            else{this.WriteImportedIdentityValue(path,next);}
            return converted;
        }

        (decimal Next,object Converted) Next(decimal? last){
            decimal next;
            try{next=last is{} previous?checked(previous+column.IdentityIncrement):column.IdentitySeed;}
            catch(OverflowException){throw new Query.SqlQueryException("Arithmetic overflow generating an IDENTITY value.",8115);}
            return(next,Query.SqlScalarConversion.Assign(next,Query.DatabaseSqlType.ToSqlType(column.Type))!);
        }
    }

    // 採番の記録のファイル。メモリーだけの DB では null。
    private string? ImportedIdentityPath(string schema,string table,string column,ImportedIdentityReset? reset){
        if(this.Options.StorageMode!=DatabaseStorageMode.Storage){return null;}
        string[] names=reset is{} generation?[schema,table,column,generation.Epoch.ToString("N")]:[schema,table,column];
        var identity=global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(names);
        return Path.Combine(this.ResolveStorageRoot(),"imported-identities-v1",Convert.ToHexString(SHA256.HashData(identity))+".json");
    }

    // いちばん後の番号と、それがこの DB で採番した物か。
    private (decimal? Last,bool Reserved) LastImportedIdentity(string schema,string table,Rdbms.ColumnCatalog column,ImportedIdentityReset? reset,string? path){
        if(path is null){
            if(this.importedIdentities.TryGetValue((schema,table,column.Name,reset?.Epoch??Guid.Empty),out var value)){return(value,true);}
        }else if(this.ReadImportedIdentityValue(path) is{} stored){return(stored,true);}
        if(reset is{} committed){return(committed.Last,false);}
        return((path is null?null:this.ReadImportedIdentityValue(path+".initial"))??column.InitialIdentityValue,false);
    }

    /// <summary>
    /// 番号の列で、いちばん後に採番した番号。取り消した取引で使った番号も数える。
    /// 1度も採番していないか、表を空にして番号を始めに戻した後なら null。行に直接入れた番号は数えない。
    /// </summary>
    internal decimal? ReadIdentityPosition(string schema,string table,Rdbms.ColumnCatalog column){
        if(this.Options.GatewayProfile is not null){throw new NotSupportedException("Gateway の番号は、Gateway の記録から読みます。");}
        this.EnsureSharedReady();
        ImportedIdentityReset? reset=this.importedIdentityResets is{} resets&&resets.TryGetValue(IdentityKey(schema,table,column.Name),out var found)?found:null;
        lock(this.importedIdentityGate){return this.LastImportedIdentity(schema,table,column,reset,this.ImportedIdentityPath(schema,table,column.Name,reset)).Last;}
    }

    internal void SetImportedIdentityInitialValue(string schema,string table,string column,decimal last){
        if(this.Options.StorageMode!=DatabaseStorageMode.Storage){throw new InvalidOperationException("取り込んだ採番状態にはストレージが必要です。");}
        lock(this.importedIdentityGate){
            this.WriteImportedIdentityValue(this.ImportedIdentityPath(schema,table,column,null)+".initial",last);
        }
    }

    private decimal? ReadImportedIdentityValue(string path){
        try{
            using var input=File.OpenRead(path);
            if(input.Length>256){throw new InvalidDataException("The imported IDENTITY reservation is invalid.");}
            var stored=global::System.Text.Json.JsonSerializer.Deserialize<ImportedIdentityReservation>(input);
            if(stored is null||stored.WalId!=this.sharedCheckpoint.WalId){
                throw new InvalidDataException("The imported IDENTITY reservation does not belong to this database.");
            }
            return stored.Last;
        }catch(Exception error)when(error is FileNotFoundException or DirectoryNotFoundException){return null;}
    }

    private void WriteImportedIdentityValue(string path,decimal last){
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 採番を行の取引から独立させ、取消でも割り当て済みの値を戻さない。
        var pending=path+"."+Guid.NewGuid().ToString("N")+".pending";
        try{
            using(var stream=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)){
                global::System.Text.Json.JsonSerializer.Serialize(stream,new ImportedIdentityReservation(this.sharedCheckpoint.WalId,last));
                stream.Flush(flushToDisk:true);
            }
            File.Move(pending,path,overwrite:true);
        }finally{File.Delete(pending);}
    }

    private sealed record ImportedIdentityReservation(Guid WalId,decimal Last);
    private readonly Dictionary<string,ITransactionParticipant> sharedParticipants=new(StringComparer.Ordinal);
    private readonly List<(Action Release,Action Acquire)> sharedHandles=[];
    private bool sharedReady;
    private long storeRevision;
    // 試験用：閉じるときに保存しない(落ちたことにする)。WAL から当て直す経路を確かめる。
    internal bool DiscardOnDispose{get;set;}
    // 使う表だけを開く：保存の仕組みをまだ開いていないかもしれない表(名前→開いているか)。
    private readonly Dictionary<string,Func<bool>> lazyTables=new(StringComparer.Ordinal);
    // 素の WAL・版付きの保存なし・Gateway なし・書き込みを1つずつ通す方式の永続の DB で、最初の取引の前に作る表だけを遅らせる。
    private bool CanOpenTablesLazily=>!this.sharedReady&&this.sharedStore?.Kind==StoreKind.Persistent&&this.sharedJournal is not null&&this.preparedSharedJournal is null
        &&this.Options.TransactionHistory is null&&this.Options.GatewayProfile is null&&this.Options.GatewayVersionedBinding is null
        &&this.sharedCoordinator is{SupportsDeferredReplay:true,Concurrency:TransactionConcurrencyMode.Exclusive};
    // 表が当て直し済みの WAL の位置。前の保存のときに開いていなかった表は、その表の位置(保存点に記録)。ほかは保存点の位置。
    private long TableCheckpointLsn(string name)=>this.sharedCheckpoint.TableLsn is{} lsns&&lsns.TryGetValue(name,out var own)?own:this.sharedCheckpoint.Lsn;
    protected virtual string TransactionCatalogIdentity=>this.GetType().FullName??this.DatabaseName;
    private void CheckRecordGraphContract(string name,string identity){
        if(this.Options.RecordSerialization!=DatabaseRecordSerialization.RecordGraphV1){return;}
        if(this.sharedCheckpoint.Loaded){
            if(!this.sharedCheckpoint.RecordContracts.TryGetValue(name,out var saved)&&(this.fullTextStores.Contains(name)||name==ImportedIdentityResetsTable)&&!this.sharedStore!.TryGetSavedState(name,out _)){
                this.sharedCheckpoint.RecordContracts.Add(name,identity);return;
            }
            if(saved!=identity){throw new InvalidDataException("The saved record graph contract differs. Explicit migration is required.");}
        }else{this.sharedCheckpoint.RecordContracts[name]=identity;}
    }
    protected string TransactionCodecIdentity<TKey,TRecord>(string name){
        var identity=name+"|"+this.executionResources.Codecs.Get<TKey>().FormatId+"|"+this.executionResources.Codecs.Get<TRecord>().FormatId;
        // 値をそろえずに書いた取引の記録は、等しいキーを別の行として戻すので読まない
        identity+="|NormalizedV1";
        if(this.Options.TransactionHistory is not null){identity+="|DeferredMvccV1";}
        if(this.Options.RecordSerialization==DatabaseRecordSerialization.CanonicalV1){identity+="|CanonicalStoreV1";}
        if(this.Options.RecordSerialization==DatabaseRecordSerialization.RecordGraphV1){identity+="|RecordGraphStoreV1";}
        if(this.Options.TransactionHistory is not null&&this.Options.GatewayProfile is{} profile){identity+="|Generation="+profile.GenerationId.ToString("N");}
        return identity;
    }
    protected virtual void EnsureTransactionSchema(){throw new NotSupportedException("SharedV2 requires a generated typed transaction schema.");}
    /// <summary>生成ビューの中間結果を、呼び出し元の取引とDBの実行予算で管理する。</summary>
    protected internal global::Seamless.Execution.ExecutionScope CreateGeneratedQueryScope(TransactionScope? transaction){
        this.EnsureAvailable();
        if(transaction is null){return this.executionResources.CreateChild(this.ValidateQueryAccess);}
        var coordinator=this.sharedCoordinator??throw new InvalidOperationException("The database has no active transaction coordinator.");
        transaction.ValidateOwner(coordinator);
        return this.executionResources.CreateChild(transaction.ValidateQueryScope);
    }
    protected internal ValueTask<TransactionScope> BeginTransactionScopeAsync(CancellationToken cancellationToken=default)=>this.BeginTransactionScopeCore(false,cancellationToken);
    protected ValueTask<TransactionScope> BeginReadOnlyTransactionScopeAsync(CancellationToken cancellationToken=default)=>this.BeginTransactionScopeCore(true,cancellationToken);
    /// <summary>生成された取引の表アクセスを受付前に確定する。</summary>
    protected ValueTask<TransactionScope> BeginPlannedTransactionScopeAsync(string[] reads,string[] writes,CancellationToken cancellationToken=default)=>this.BeginTransactionScopeCore(writes.Length==0,cancellationToken,reads,writes);
    private ValueTask<TransactionScope> BeginTransactionScopeCore(bool readOnly,CancellationToken cancellationToken,string[]? reads=null,string[]? writes=null){
        this.EnsureAvailable();
        if(!readOnly&&this.Options.WriteRefusal is {} refusal){
            throw new InvalidOperationException(refusal);
        }else{
        }
        if(this.Options.GatewayProfile is not null){throw new InvalidOperationException("Use the owning Gateway transaction rather than a standalone transaction scope.");}
        if(this.ambientReadSession.Value is not null||this.ambientTransaction.Value is not null){throw new InvalidOperationException("A legacy/read scope is already active.");}
        var foreground=this.前景処理を開始する();
        try{
            var pending=this.OpenTransactionScope(readOnly,cancellationToken,reads,writes);
            if(foreground is null){return pending;}
            return TrackForegroundAsync(pending,foreground);
        }catch{foreground?.Dispose();throw;}

        static async ValueTask<TransactionScope> TrackForegroundAsync(ValueTask<TransactionScope> pending,IDisposable foreground){
            try{
                var scope=await pending.ConfigureAwait(false);
                try{scope.OnReleased(foreground.Dispose);}
                catch{await scope.DisposeAsync().ConfigureAwait(false);throw;}
                return scope;
            }catch{foreground.Dispose();throw;}
        }
    }
    private ValueTask<TransactionScope> OpenTransactionScope(bool readOnly,CancellationToken cancellationToken,string[]? reads,string[]? writes){
        this.EnsureSharedReady();
        if(writes is not null&&this.sharedCoordinator!.SupportsTableAdmission){
            var access=new Dictionary<ITransactionParticipant,bool>();
            var writing=writes.ToHashSet(StringComparer.Ordinal);
            foreach(var path in reads!.Concat(this.RelationDependencies(writing))){access[this.ResolveParticipant(path)]=false;}
            if(writing.Count!=0){
                foreach(var path in this.DatabaseConstraintDependencies()){access[this.ResolveParticipant(path)]=false;}
            }
            foreach(var path in writing){access[this.ResolveParticipant(path)]=true;}
            if(writing.Count!=0&&this.importedIdentityResets is not null){access[this.ResolveParticipant(ImportedIdentityResetsTable)]=true;}
            foreach(var index in this.fullTextIndexes.Values){
                var store=this.ResolveParticipant(index.StoreName);
                if(writing.Contains(index.TableName)){access[store]=true;}
                else if(reads!.Contains(index.TableName,StringComparer.Ordinal)){access.TryAdd(store,false);}
            }
            return this.sharedCoordinator.BeginPlannedAsync(readOnly,access,cancellationToken);
        }
        if(readOnly){return this.sharedCoordinator!.BeginReadOnlyAsync(cancellationToken);}
        return this.sharedCoordinator!.BeginAsync(cancellationToken);
    }
    private ITransactionParticipant ResolveParticipant(string path)=>this.sharedParticipants.TryGetValue(path,out var participant)
        ?participant:throw new ArgumentException("Unknown transaction table: "+path,nameof(path));
    internal TransactionCoordinator.StoreCopySource<TableSnapshot<TKey,TRecord>> BeginStoreCopy<TKey,TRecord>(
        StoredTable<TKey,TRecord> table,CancellationToken cancellationToken) where TKey:struct where TRecord:struct{
        this.EnsureAvailable();
        if(!ReferenceEquals(table.Database,this)||this.Options.SharedStoreOptions?.ComponentDirectories?.ContainsKey(table.Name)!=true||
            this.Options.GatewayProfile is not null||this.Options.TransactionHistory is not null||this.Options.PreparedTransactionWal){
            throw new NotSupportedException("Online copy requires a dedicated current-value table store.");
        }
        if(this.ambientTransaction.Value is not null||this.ambientReadSession.Value is not null){
            throw new InvalidOperationException("Finish the current transaction or read session before opening a store copy.");
        }
        this.EnsureSharedReady();
        return this.sharedCoordinator!.BeginStoreCopy(this.ResolveParticipant(table.Name),table.OpenIndexedSnapshot,cancellationToken);
    }
    internal StoreTransfer<TKey,TRecord> PrepareStoreTransfer<TKey,TRecord>(
        StoredTable<TKey,TRecord> table,ExecutionStore destination,CancellationToken cancellationToken) where TKey:struct where TRecord:struct{
        ArgumentNullException.ThrowIfNull(destination);
        var source=this.BeginStoreCopy(table,cancellationToken);
        try{
            var newPath=Path.GetFullPath(destination.GetComponentDirectory(table.Name));
            var currentPath=Path.GetFullPath(this.sharedStore!.GetComponentDirectory(table.Name));
            var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
            if(destination.Kind!=StoreKind.Persistent||destination.CurrentCheckpoint is not null||
                string.Equals(Path.TrimEndingDirectorySeparator(currentPath),Path.TrimEndingDirectorySeparator(newPath),comparison)||
                Directory.EnumerateFileSystemEntries(newPath).Any()){
                throw new InvalidOperationException("A store copy requires an empty unpublished destination directory.");
            }
            var rows=this.CreateTableStorage<TKey,TRecord>(destination,table.Name);
            return new(this,table,currentPath,this.sharedCoordinator!,source,destination,rows,
                (TransactionalTable<TKey,TRecord>)this.ResolveParticipant(table.Name));
        }catch{source.Dispose();throw;}
    }

    private ExecutionStore ValidateStorePlacement(string tableName,StoreTransferCheckpoint checkpoint,long caughtUpThrough){
        if(this.sharedJournal is not{} journal||this.sharedStore is not{} store||
            !this.sharedParticipants.ContainsKey(tableName)||checkpoint.TableName!=tableName||checkpoint.WalId!=journal.Device.WalId||
            checkpoint.AppliedThrough<journal.Device.FirstAvailableLsn-1||
            checkpoint.AppliedThrough>caughtUpThrough||caughtUpThrough>journal.Writer.DurableLsn){
            throw new InvalidDataException("The destination checkpoint does not match this table or retained WAL.");
        }
        return store;
    }

    private ExecutionStore.PreparedPlacement? PrepareStorePlacement(string tableName,StoreTransferCheckpoint checkpoint,
        out Guid baseline,out Dictionary<string,long> tablePositions){
        var store=this.ValidateStorePlacement(tableName,checkpoint,this.sharedJournal!.Writer.DurableLsn);
        var metadataName=this.sharedCheckpoint.Name;
        if(!store.TryGetSavedState(metadataName,out var state,out baseline)){
            throw new InvalidOperationException("Publishing a placement requires a durable transaction checkpoint.");
        }
        var metadata=SharedCheckpoint.AddTablePosition(state,tableName,checkpoint.AppliedThrough,out tablePositions);
        return store.PrepareComponentPlacement(baseline,tableName,checkpoint.Directory,checkpoint.ComponentState,metadataName,metadata);
    }

    internal void PublishStorePlacement(string tableName,StoreTransferCheckpoint checkpoint,long caughtUpThrough){
        this.ValidateStorePlacement(tableName,checkpoint,caughtUpThrough);
        using var placement=this.PrepareStorePlacement(tableName,checkpoint,out _,out var tablePositions);
        if(placement is null||!placement.TryPublish(null,out _)){
            throw new InvalidOperationException("The checkpoint changed while preparing the placement.");
        }
        this.sharedCheckpoint.TableLsn=tablePositions;
    }

    internal sealed record StoreTransferCheckpoint(string TableName,string Directory,Guid WalId,long AppliedThrough,string ComponentState);

    internal async Task<StoreTransferMeasurement> MoveStoreAsync<TKey,TRecord>(StoredTable<TKey,TRecord> table,string workDirectory,string destinationDirectory,
        Action<StoreTransferPhase> report,CancellationToken cancellationToken) where TKey:struct where TRecord:struct{
        var started=Stopwatch.GetTimestamp();
        var destination=ExecutionStore.Open(workDirectory,options:new(){ComponentDirectories=new Dictionary<string,string>{{table.Name,destinationDirectory}}});
        var installed=false;
        try{
            using var transfer=this.PrepareStoreTransfer(table,destination,cancellationToken);
            report(StoreTransferPhase.Copying);
            var copyStarted=Stopwatch.GetTimestamp();
            transfer.CopyInitialRows(cancellationToken);
            var copyElapsed=Stopwatch.GetElapsedTime(copyStarted).TotalMilliseconds;
            report(StoreTransferPhase.CatchingUp);
            transfer.CatchUp(cancellationToken);
            transfer.SaveDestination();
            while(true){
                if(installed=await transfer.TryInstallAsync(cancellationToken,()=>report(StoreTransferPhase.ReadyForCutover)).ConfigureAwait(false)){
                    return transfer.Measurement(Stopwatch.GetElapsedTime(started).TotalMilliseconds,copyElapsed);
                }
                report(StoreTransferPhase.WaitingForCutover);
                // 受付を再開した後に、連続して切り替え枠を取得しない。
                await Task.Delay(100,cancellationToken).ConfigureAwait(false);
                report(StoreTransferPhase.CatchingUp);
            }
        }finally{if(!installed){destination.Dispose();}}
    }

    internal sealed class StoreTransfer<TKey,TRecord>(
        DatabaseContainer owner,StoredTable<TKey,TRecord> table,string sourcePath,TransactionCoordinator coordinator,
        TransactionCoordinator.StoreCopySource<TableSnapshot<TKey,TRecord>> source,ExecutionStore destination,
        ITableStorage<TKey,TRecord> rows,
        TransactionalTable<TKey,TRecord> participant):IDisposable
        where TKey:struct where TRecord:struct{
        private WalFileDevice.ReplayPosition? position;
        private StoreTransferCheckpoint? saved;
        private (ExecutionStore.PreparedPlacement File,Guid Baseline,Dictionary<string,long> TablePositions)? prepared;
        private bool copied,failed,disposed,installed;
        private long initialRows,initialPayloadBytes,walChanges,walPayloadBytes;
        private int cutoverAttempts;
        private double writePauseMilliseconds,longestWritePauseMilliseconds;
        internal long AppliedThrough{get;private set;}=source.BaselineLsn;

        internal StoreTransferMeasurement Measurement(double elapsed,double copyElapsed)=>
            new(elapsed,copyElapsed,this.initialRows,this.initialPayloadBytes,this.walChanges,this.walPayloadBytes,
                this.cutoverAttempts,this.writePauseMilliseconds,this.longestWritePauseMilliseconds);

        internal void CopyInitialRows(CancellationToken cancellationToken){
            this.RequireUsable();
            if(this.copied){throw new InvalidOperationException("The initial snapshot has already been copied.");}
            try{
                cancellationToken.ThrowIfCancellationRequested();
                for(var batch=source.Snapshot.ReadNext();!batch.IsEmpty;batch=source.Snapshot.ReadNext()){
                    foreach(var pair in batch.Span){
                        cancellationToken.ThrowIfCancellationRequested();
                        rows.TryAdd(pair.Key,pair.Value);
                    }
                    this.initialRows+=batch.Length;
                }
                this.initialPayloadBytes=source.Snapshot.PayloadBytes;
                source.ReleaseSnapshot();
                this.copied=true;
            }catch{this.failed=true;throw;}
        }

        internal bool ApplyNextChanges(CancellationToken cancellationToken)=>this.ApplyNextChanges(cancellationToken,null);

        internal void CatchUp(CancellationToken cancellationToken){
            cancellationToken.ThrowIfCancellationRequested();
            var ceiling=source.DurableLsn;
            while(this.AppliedThrough<ceiling&&this.ApplyNextChanges(cancellationToken,ceiling)){}
        }

        private bool ApplyNextChanges(CancellationToken cancellationToken,long? through){
            this.RequireCopied();
            cancellationToken.ThrowIfCancellationRequested();
            try{
                var (changes,next)=source.ReadChanges(this.AppliedThrough,this.position,through);
                foreach(var transaction in changes){
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach(var entry in transaction.Draft.Entries){
                        if(entry.Partition==participant.Partition&&entry.TableId==participant.TableId){
                            this.Replay(entry);
                        }
                    }
                    this.AppliedThrough=transaction.Lsn;
                }
                this.position=next;
                return next is not null;
            }catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested){throw;}
            catch{this.failed=true;throw;}
        }

        internal ValueTask<bool> TryFinishCatchUpAsync(Action<long> finalize,CancellationToken cancellationToken){
            ArgumentNullException.ThrowIfNull(finalize);
            this.CatchUp(cancellationToken);
            return this.TryFinishCatchUpAsync((through,_)=>{finalize(through);return true;},cancellationToken);
        }

        private async ValueTask<bool> TryFinishCatchUpAsync(Func<long,Func<bool>,bool> finalize,CancellationToken cancellationToken){
            this.RequireCopied();
            using var activity=StoreMoveActivities.StartActivity("Switch store placement");
            var timing=new TransactionCoordinator.StoreWritePauseTiming();
            this.cutoverAttempts++;
            var outcome="Faulted";
            var started=Stopwatch.GetTimestamp();
            long waitingEnded=0,followUpEnded=0,publishStarted=0,publishEnded=0;
            var walPending=false;
            var bufferedCommitApplied=false;
            var budget=TimeSpan.FromMilliseconds(100);
            using var window=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            window.CancelAfter(budget);
            bool WithinBudget()=>!window.IsCancellationRequested&&Stopwatch.GetElapsedTime(started)<budget;
            IDisposable? pause=null;
            try{
                try{
                    try{pause=await coordinator.PauseStoreWritesAsync(participant,window.Token,timing).ConfigureAwait(false);}
                    finally{waitingEnded=Stopwatch.GetTimestamp();}
                }catch(OperationCanceledException) when(window.IsCancellationRequested&&!cancellationToken.IsCancellationRequested){
                    outcome="Deferred";
                    return false;
                }
                using(pause){
                    cancellationToken.ThrowIfCancellationRequested();
                    // 最後の取引だけが残っていれば確定時に保持した行を使う。WAL を読む場合は受付を再開する。
                    if(source.TargetCommit is{} latest&&this.AppliedThrough<latest.Lsn){
                        walPending=this.AppliedThrough<latest.PreviousLsn;
                        if(!walPending){
                            foreach(var entry in latest.Entries){
                                if(!WithinBudget()){
                                    walPending=true;
                                    break;
                                }
                                try{this.Replay(entry);}
                                catch{this.failed=true;throw;}
                            }
                            if(!walPending){
                                this.AppliedThrough=latest.Lsn;
                                this.position=null;
                                bufferedCommitApplied=true;
                            }
                        }
                    }
                    followUpEnded=Stopwatch.GetTimestamp();
                    if(walPending||!WithinBudget()){
                        outcome="Deferred";
                        return false;
                    }
                    publishStarted=Stopwatch.GetTimestamp();
                    bool published;
                    try{published=finalize(this.AppliedThrough,WithinBudget);}
                    finally{publishEnded=Stopwatch.GetTimestamp();}
                    if(published){outcome="Published";}else{outcome="Deferred";}
                    return published;
                }
            }finally{
                var writePause=0d;
                if(timing is{Started:>0,Resumed:>0}){
                    writePause=Stopwatch.GetElapsedTime(timing.Started,timing.Resumed).TotalMilliseconds;
                    this.writePauseMilliseconds+=writePause;
                    this.longestWritePauseMilliseconds=Math.Max(this.longestWritePauseMilliseconds,writePause);
                }
                if(activity is not null){
                    activity.SetTag("store.move.outcome",outcome);
                    var writerWaitEnded=timing is{Started:>0}?timing.Started:waitingEnded;
                    activity.SetTag("store.move.wait_for_writer.ms",Stopwatch.GetElapsedTime(started,writerWaitEnded).TotalMilliseconds);
                    if(followUpEnded!=0){
                        activity.SetTag("store.move.wal_followup.ms",Stopwatch.GetElapsedTime(waitingEnded,followUpEnded).TotalMilliseconds);
                        activity.SetTag("store.move.wal_pending",walPending);
                        activity.SetTag("store.move.buffered_commit_applied",bufferedCommitApplied);
                    }
                    if(publishEnded!=0){activity.SetTag("store.move.publish.ms",Stopwatch.GetElapsedTime(publishStarted,publishEnded).TotalMilliseconds);}
                    activity.SetTag("store.move.write_pause.ms",writePause);
                }
            }
        }

        private void Replay(WalEntry entry){
            participant.ReplayTo(entry,this.Write,this.Remove);
            this.walChanges++;
            this.walPayloadBytes+=(long)entry.Key.Length+(entry.Row?.Length??0);
        }

        private void Write(TKey key,TRecord record)=>rows.Set(key,record);
        private void Remove(TKey key)=>rows.Remove(key);

        // 成功すると、宛先 Store と操作ハンドルの寿命を DB に移す。
        internal async ValueTask<bool> TryInstallAsync(CancellationToken cancellationToken,Action? readyForCutover=null){
            this.RequireCopied();
            var checkpoint=this.saved??throw new InvalidOperationException("Save the destination before switching the live table.");
            cancellationToken.ThrowIfCancellationRequested();
            if(this.prepared is{} old&&old.Baseline!=owner.sharedStore!.CurrentCheckpoint){this.ReleasePreparedPlacement();}
            if(this.prepared is null){
                var file=owner.PrepareStorePlacement(table.Name,checkpoint,out var baseline,out var positions);
                if(file is null){return false;}
                this.prepared=(file,baseline,positions);
            }
            var placement=this.prepared.Value;
            readyForCutover?.Invoke();
            this.CatchUp(cancellationToken);
            var liveComponent=new AdoptedStoreComponent(destination,rows.Component);
            ITableStorage<TKey,TRecord> Open()=>rows;
            return await this.TryFinishCatchUpAsync((through,withinBudget)=>{
                if(!Monitor.TryEnter(owner.gate)){return false;}
                try{
                    var activePath=Path.GetFullPath(owner.sharedStore!.GetComponentDirectory(table.Name));
                    if(!string.Equals(activePath,sourcePath,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)){
                        throw new InvalidOperationException("The source table placement changed while the copy was running.");
                    }
                    var previousRevision=owner.storeRevision;
                    var revision=checked(previousRevision+1);
                    var retired=table.PrepareStoreSwitch(revision);
                    cancellationToken.ThrowIfCancellationRequested();
                    owner.ValidateStorePlacement(table.Name,checkpoint,through);
                    var budget=owner.executionResources.Budget;
                    var calibration=budget.ストア移動後の校正を準備する(table.Name,previousRevision,revision);
                    if(!placement.File.TryPublish(liveComponent,out var previous,withinBudget)){return false;}
                    owner.sharedCheckpoint.TableLsn=placement.TablePositions;
                    table.SwitchStore(retired,previous!,rows,Open);
                    budget.ストア移動後の校正を反映する(calibration);
                    Volatile.Write(ref owner.storeRevision,revision);
                    this.installed=true;
                    table.RetireStoresAfter(coordinator.DrainCurrentStoreReaders(),revision);
                    return true;
                }finally{Monitor.Exit(owner.gate);}
            },cancellationToken).ConfigureAwait(false);
        }

        internal StoreTransferCheckpoint SaveDestination(){
            this.RequireCopied();
            this.ReleasePreparedPlacement();
            try{
                destination.Save();
                if(!destination.TryGetSavedState(table.Name,out var state)){
                    throw new InvalidDataException("The copied table is missing from the destination checkpoint.");
                }
                return this.saved=new(table.Name,destination.GetComponentDirectory(table.Name),source.WalId,this.AppliedThrough,state);
            }catch{this.failed=true;throw;}
        }

        private void RequireUsable(){
            ObjectDisposedException.ThrowIf(this.disposed,this);
            if(this.installed){throw new InvalidOperationException("The destination belongs to the running database.");}
            if(this.failed){throw new InvalidOperationException("The incomplete store copy must be restarted.");}
        }
        private void RequireCopied(){
            this.RequireUsable();
            if(!this.copied){throw new InvalidOperationException("Copy the initial snapshot before applying or saving changes.");}
        }
        public void Dispose(){
            if(this.disposed){return;}
            this.disposed=true;
            this.ReleasePreparedPlacement();
            try{if(!this.installed){rows.Dispose();}}
            finally{source.Dispose();}
        }

        private void ReleasePreparedPlacement(){
            if(this.prepared is{} placement){placement.File.Dispose();this.prepared=null;}
        }
    }

    private sealed class AdoptedStoreComponent(ExecutionStore staging,IStoreComponent component):IStoreComponent,global::Seamless.Collections.Partitioned.ISteppedSave{
        private global::Seamless.Collections.Partitioned.ISteppedSave Stepped=>(global::Seamless.Collections.Partitioned.ISteppedSave)component;
        public void Prepare()=>this.Stepped.Prepare();
        public void Capture()=>this.Stepped.Capture();
        public void Finish(bool committed)=>this.Stepped.Finish(committed);
        public string Name=>component.Name;
        public string Save()=>component.Save();
        public void Flush()=>component.Flush();
        public void Load(string state)=>component.Load(state);
        public bool InvalidatesOlderSaves=>component.InvalidatesOlderSaves;
        public void SaveCommitted()=>component.SaveCommitted();
        public void ValidateLoad(string state)=>component.ValidateLoad(state);
        public void Dispose()=>staging.Dispose();
    }
    private void EnsureSharedReady(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        lock(this.gate){
            if(this.sharedReady){return;}
            this.EnsureTransactionSchema();this.EnsureSharedStorage();this.EnsureImportedIdentityResets();
            if(this.Options.RecordSerialization==DatabaseRecordSerialization.RecordGraphV1&&this.sharedCheckpoint.Loaded&&this.sharedParticipants.Count!=this.sharedCheckpoint.RecordContracts.Count){throw new InvalidDataException("The saved record graph table set differs. Explicit migration is required.");}
            if(this.sharedStore!.Kind==StoreKind.Persistent&&this.sharedStore.CurrentCheckpoint is null){
                if((this.sharedJournal?.Device.RecoveredLsn??this.preparedSharedJournal?.DurableLsn??0)!=0){throw new InvalidDataException("Committed WAL requires the original initialized Store checkpoint.");}
                try{
                    foreach(var handle in this.sharedHandles){handle.Release();}
                    this.sharedStore.Save();foreach(var handle in this.sharedHandles){handle.Acquire();}
                }catch(Exception error){if(this.Options.GatewayVersionedBinding is null){this.sharedCoordinator!.Failure.Fail(error);this.sharedJournal?.Writer.Fail(error);}else{this.faulted=true;}throw;}
            }
            if(this.Options.GatewayVersionedBinding is not null){this.sharedReady=true;return;}
            if(this.Options.TransactionHistory is not null){this.sharedCoordinator!.RecoverVersioned(this.sharedCheckpoint.Lsn,this.sharedCheckpoint.CommitVersion);}
            else{this.sharedCoordinator!.Recover(this.sharedCheckpoint.Lsn);}this.sharedReady=true;
        }
    }
    private void EnsureSharedStorage(){
        if(this.sharedStore is not null){return;}
        if(this.Options.PreparedTransactionWal&&(this.Options.StorageMode!=DatabaseStorageMode.Storage||this.Options.GatewayProfile is not null
            ||this.Options.GatewayVersionedBinding is not null||this.Options.TransactionHistory is not null||this.Options.TransactionMetadataConsumer is not null)){
            throw new InvalidOperationException("The standalone prepared WAL requires persistent current-value storage without a Gateway or metadata consumer.");
        }
        this.Options.GatewayVersionedBinding?.Bind(this);
        this.Options.GatewayVersionedSeed?.Bind(this);
        var failure=new TransactionFailure();
        try{
            var versioned=this.Options.TransactionHistory is not null;this.sharedCheckpoint.Versioned=versioned;
            if(this.Options.StorageMode==DatabaseStorageMode.Storage){
                var root=this.ResolveStorageRoot();
                var walDirectory="wal-v2";var storeDirectory="store-v2";var catalog=this.TransactionCatalogIdentity;
                if(this.Options.PreparedTransactionWal){
                    if(Directory.Exists(Path.Combine(root,"wal-v2"))){throw new InvalidOperationException("Explicit migration is required before selecting the prepared WAL.");}
                    walDirectory="wal-prepared-v1";
                }else if(Directory.Exists(Path.Combine(root,"wal-prepared-v1"))){
                    throw new InvalidOperationException("This dataset requires the prepared WAL profile.");
                }
                if(versioned){
                    if(Directory.Exists(Path.Combine(root,"wal-v2"))||Directory.Exists(Path.Combine(root,"store-v2"))){throw new InvalidOperationException("Create the versioned profile in a fresh dataset; the current-value profile is not automatically converted.");}
                    walDirectory="wal-mvcc-v1";storeDirectory="store-mvcc-v1";catalog+="|DeferredMvccV1";
                }else if(Directory.Exists(Path.Combine(root,"wal-mvcc-v1"))||Directory.Exists(Path.Combine(root,"store-mvcc-v1"))){throw new InvalidOperationException("A versioned dataset requires TransactionHistory options even when opened with Exclusive concurrency.");}
                if(this.Options.GatewayProfile is not null&&Directory.Exists(Path.Combine(root,"wal-v2"))){throw new InvalidOperationException("A standalone SharedV2 WAL cannot be opened as a Gateway database.");}
                if(this.Options.GatewayProfile is not null&&Directory.Exists(Path.Combine(root,"wal-mvcc-v1"))){throw new InvalidOperationException("A standalone versioned WAL cannot be attached to a common Gateway domain.");}
                if(File.Exists(Path.Combine(root,"database.wal"))||Directory.Exists(root)&&Directory.EnumerateFiles(root,"checkpoint.token",SearchOption.AllDirectories).Any(path=>!IsDirectSetPath(root,path))){
                    throw new InvalidOperationException("Legacy database detected. Create SharedV2 in a separate new directory; automatic migration is disabled.");
                }
                if(this.Options.GatewayProfile is null){
                    var walOptions=new WalOptions{CatalogIdentity=catalog,MetadataConsumer=this.Options.TransactionMetadataConsumer};
                    if(this.Options.ExperimentalWalFrameBytes is int frameBytes){walOptions=walOptions with{MaxFrameBytes=frameBytes};}
                    if(this.Options.PreparedTransactionWal){
                        this.preparedSharedJournal=new(Path.Combine(root,walDirectory),walOptions,this.executionResources.Budget);
                        failure=this.preparedSharedJournal.Failure;
                    }else{this.sharedJournal=new(Path.Combine(root,walDirectory),walOptions,this.executionResources.Budget,failure);}
                }
                this.sharedStore=ExecutionStore.Open(Path.Combine(root,storeDirectory),this.SharedStoreLimits,this.Options.SharedStoreOptions,this.executionResources.Budget);
                this.sharedCheckpoint.DatabaseId=this.Options.GatewayProfile?.DatabaseId??0;
                this.sharedCheckpoint.GenerationId=this.Options.GatewayProfile?.GenerationId??Guid.Empty;
                this.sharedCheckpoint.GraphProfile=this.Options.RecordSerialization==DatabaseRecordSerialization.RecordGraphV1;
                this.sharedStore.Register(this.sharedCheckpoint);
                var walId=this.Options.GatewayProfile?.WalId??this.preparedSharedJournal?.WalId??this.sharedJournal!.Device.WalId;
                if(this.sharedCheckpoint.Loaded&&this.sharedCheckpoint.WalId!=walId){throw new InvalidDataException("Store and WAL belong to different datasets.");}
                if(this.sharedStore.CurrentCheckpoint is not null&&!this.sharedCheckpoint.Loaded){throw new InvalidDataException("SharedV2 checkpoint component is missing.");}
                this.sharedCheckpoint.WalId=walId;
            }else{this.sharedStore=ExecutionStore.CreateMemory(this.SharedStoreLimits,this.Options.SharedStoreOptions,parentBudget:this.executionResources.Budget);}
            if(this.Options.GatewayVersionedBinding is{} binding){this.sharedCoordinator=binding.Coordinator;}
            else{this.sharedCoordinator=new(this.sharedJournal,failure,this.preparedSharedJournal,new TransactionCoordinatorOptions{
                Concurrency=this.Options.TransactionConcurrency,History=this.Options.TransactionHistory,ParentBudget=this.executionResources.Budget,
                CaptureStoreRevision=()=>Volatile.Read(ref this.storeRevision)
            });this.sharedCoordinator.RegisterCommitValidator(this.ValidateRelations);this.sharedCoordinator.RegisterCommitValidator(this.UpdateFullTextIndexes);if(versioned){this.sharedCoordinator.ConfigureMaintenance(()=>this.SaveShared(false));}}
        }catch(Exception error){
            var errors=new List<Exception>{error};
            void Close(Action close){try{close();}catch(Exception cleanup){errors.Add(cleanup);}}
            Close(()=>this.sharedStore?.Dispose());
            Close(()=>this.sharedJournal?.DisposeAsync().AsTask().GetAwaiter().GetResult());
            Close(()=>this.preparedSharedJournal?.DisposeAsync().AsTask().GetAwaiter().GetResult());
            this.sharedStore=null;this.sharedJournal=null;this.preparedSharedJournal=null;
            if(errors.Count>1){throw new AggregateException("Shared storage initialization and cleanup failed.",errors);}
            throw;
        }
    }
    /// <summary>変更記録の中で表を見分ける番号。</summary>
    private static int TransactionTableId(string name)=>
        Math.Max(1,BinaryPrimitives.ReadInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(name)))&int.MaxValue);
    private StoredTable<TKey,TRecord> CreateSharedTable<TKey,TRecord>(Func<TRecord,TKey> keySelector,string name) where TKey:struct where TRecord:struct{
        if(this.Options.TransactionHistory is not null){var versioned=this.CreateVersionedParticipant(keySelector,name);return new(this,keySelector,versioned,name);}
        this.EnsureSharedStorage();
        var identity=this.TransactionCodecIdentity<TKey,TRecord>(name);this.CheckRecordGraphContract(name,identity);
        ITableStorage<TKey,TRecord>? data=null;
        ITableStorage<TKey,TRecord> Create()=>data??=this.CreateTableStorage<TKey,TRecord>(this.sharedStore!,name);
        var id=TransactionTableId(name);
        // 使う表だけを開く(設計 20261116-使う表だけを開く.md)：条件に合えば、保存の仕組み(メモリを取り置く)は初めて使うときに開き、
        // そのときに、この表の分の変更の記録だけを当て直す。登録(取引の調停への参加)は今までどおり最初の取引の前に行う。
        TransactionalTable<TKey,TRecord>? participant=null;
        StoredTable<TKey,TRecord> table;
        if(this.CanOpenTablesLazily){
            table=new StoredTable<TKey,TRecord>(this,keySelector,new SharedEmptyLease(),name,Create,()=>this.sharedCoordinator!.OpenDeferred(participant!),Create);
            this.sharedStore!.KeepUnopened([name]);this.lazyTables.Add(name,()=>table.IsStorageOpen);
        }else{
            table=new StoredTable<TKey,TRecord>(this,Create(),keySelector,new SharedEmptyLease(),name,Create);
        }
        participant=new TransactionalTable<TKey,TRecord>(0,id,identity,this.executionResources,this.Options.TransactionMemoryLimit,
            key=>{var found=table.DirectTryGetValue(key,out var row);return(found,row);},table.DirectSet,key=>table.DirectRemove(key),keySelector,
            ()=>table.DirectRows.GetEnumerator(),checkWrite:null,
            detachedBaseRows:this.Options.RecordSerialization==DatabaseRecordSerialization.CanonicalV1,
            knownRowCount:table.TryGetKnownRowCount,joinWorkload:table.結合の入力条件を取得する);
        this.sharedCoordinator!.Register(participant);this.sharedParticipants.Add(name,participant);
        if(this.lazyTables.ContainsKey(name)){this.sharedCoordinator.DeferReplay(participant,this.TableCheckpointLsn(name));}
        this.sharedHandles.Add((table.ReleaseSharedHandle,table.AcquireSharedHandle));return table;
    }
    private readonly global::System.Runtime.CompilerServices.ConditionalWeakTable<ExecutionStore,TableMemory> tableMemory=new();
    /// <summary>
    /// ストアごとに、表の行が使うメモリをまとめる。全体の上限の半分までにして、残りは取引の記録などが使う。
    /// 表は自分が確保するときだけ古い行をファイルへ移すので、上限を分けないと、表以外が確保できなくなる。
    /// </summary>
    private sealed class TableMemory(ResourceBudget budget){
        internal ResourceBudget Budget{get;}=budget.CreateChild(Math.Max(1,budget.MemoryLimitBytes/2),budget.TemporaryStorageLimitBytes);
        internal global::System.Collections.Concurrent.ConcurrentQueue<global::Seamless.Collections.Partitioned.IMemorySharer> Sharers{get;}=new();
    }
    /// <summary>直列化の指定に合う行の形で、キーのない表を作る。返す関数は、呼ぶたびに同じ表への操作を返す。</summary>
    private Func<StoredTable<TRecord>.CurrentRows> CreateKeyRows<TRecord>(ExecutionStore store,string name) where TRecord:notnull{
        if(this.Options.RecordSerialization==DatabaseRecordSerialization.RecordGraphV1){
            return OpenKeyRows<TRecord,global::Seamless.Collections.Partitioned.CodecKeyRow<TRecord,global::Seamless.Execution.Codecs.RecordGraphSerializer<TRecord>>>(store,name,true);
        }else if(this.Options.RecordSerialization==DatabaseRecordSerialization.CanonicalV1){
            return OpenKeyRows<TRecord,global::Seamless.Collections.Partitioned.CodecKeyRow<TRecord,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TRecord>>>(store,name,true);
        }else{
            return OpenKeyRows<TRecord,global::Seamless.Collections.Partitioned.WholeKeyRow<TRecord>>(store,name,false);
        }
    }
    private Func<StoredTable<TRecord>.CurrentRows> OpenKeyRows<TRecord,TStrategy>(ExecutionStore store,string name,bool usesCodecs) where TRecord:notnull where TStrategy:struct,global::Seamless.Collections.Partitioned.IRowStrategy<TRecord,TRecord,TRecord>{
        var memory=this.tableMemory.GetValue(store,static store=>new(store.Budget));
        var table=global::Seamless.Collections.Partitioned.StoreExtensions.CreateTable<TRecord,TRecord,TRecord,TStrategy,RangeLock>(store,name,0,PrefetchMode.Auto,sharers:memory.Sharers,usesCodecs:usesCodecs,budget:memory.Budget);
        memory.Sharers.Enqueue(table);
        if(table.Count>0){table.EnsureScanReserve();table.LoadResident();}
        var storage=new PartitionedKeyStorage<TRecord,TStrategy>(table);
        return storage.Rows;
    }
    /// <summary>直列化の指定に合う行の形で、表の保存先を作る。</summary>
    private ITableStorage<TKey,TRecord> CreateTableStorage<TKey,TRecord>(ExecutionStore store,string name) where TKey:notnull{
        if(this.Options.RecordSerialization==DatabaseRecordSerialization.RecordGraphV1){
            return OpenTableStorage<TKey,TRecord,global::Seamless.Collections.Partitioned.CodecRow<TKey,TRecord,global::Seamless.Execution.Codecs.RecordGraphSerializer<TKey>,global::Seamless.Execution.Codecs.RecordGraphSerializer<TRecord>>>(store,name,true);
        }else if(this.Options.RecordSerialization==DatabaseRecordSerialization.CanonicalV1){
            return OpenTableStorage<TKey,TRecord,global::Seamless.Collections.Partitioned.CodecRow<TKey,TRecord,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TKey>,SqlServer.Functions.SqlServerUdtBinary.StoreSerializer<TRecord>>>(store,name,true);
        }else{
            return OpenTableStorage<TKey,TRecord,global::Seamless.Collections.Partitioned.PairRow<TKey,TRecord>>(store,name,false);
        }
    }
    private ITableStorage<TKey,TRecord> OpenTableStorage<TKey,TRecord,TStrategy>(ExecutionStore store,string name,bool usesCodecs) where TKey:notnull where TStrategy:struct,global::Seamless.Collections.Partitioned.IRowStrategy<TKey,TRecord,KeyValuePair<TKey,TRecord>>{
        var memory=this.tableMemory.GetValue(store,static store=>new(store.Budget));
        var table=global::Seamless.Collections.Partitioned.StoreExtensions.CreateTable<TKey,TRecord,KeyValuePair<TKey,TRecord>,TStrategy,RangeLock>(store,name,0,PrefetchMode.Auto,sharers:memory.Sharers,usesCodecs:usesCodecs,budget:memory.Budget);
        memory.Sharers.Enqueue(table);
        if(table.Count>0){table.EnsureScanReserve();table.LoadResident();}
        return new PartitionedTableStorage<TKey,TRecord,TStrategy>(table,store.DirectoryPath,store.Budget);
    }
    public TransactionCollection<TKey,TRecord> GetTransactionCollection<TKey,TRecord>(TransactionScope scope,StoredTable<TKey,TRecord> table) where TKey:struct where TRecord:struct{
        this.EnsureAvailable();
        this.CheckGatewayVersionedAdmission();
        if(!this.tables.TryGetValue(table.Name,out var own)||!ReferenceEquals(own,table)||!this.sharedParticipants.TryGetValue(table.Name,out var participant)||participant is not ITransactionalTable<TKey,TRecord> typed){throw new InvalidOperationException("Table is not part of this typed transaction schema.");}
        var collection=this.ConnectTableRules(typed.For(scope),scope,table.Name);
        collection.FullTextSource=table;
        return collection;
    }
    /// <summary>生成器が表の CHECK を通常の書き込みに接続する。</summary>
    protected virtual Action<TRow>? GetTableCheck<TRow>(string tableName)=>null;
    /// <summary>生成器が挿入後ルールを取引の表に接続する。</summary>
    protected virtual Action<RowChanges<TRow>>? GetTableAfterInsert<TRow>(string tableName)=>null;
    /// <summary>生成器が更新後ルールを取引の表に接続する。</summary>
    protected virtual Action<RowChanges<TRow>>? GetTableAfterUpdate<TRow>(string tableName)=>null;
    /// <summary>生成器が削除後ルールを取引の表に接続する。</summary>
    protected virtual Action<RowChanges<TRow>>? GetTableAfterDelete<TRow>(string tableName)=>null;
    /// <summary>生成器が表プロパティで宣言された挿入後トリガーを接続する。</summary>
    protected virtual Action<RowChanges<TRow>>? GetDeclaredTableAfterInsert<TRow>(string tableName)=>null;
    /// <summary>生成器が表プロパティで宣言された更新後トリガーを接続する。</summary>
    protected virtual Action<RowChanges<TRow>>? GetDeclaredTableAfterUpdate<TRow>(string tableName)=>null;
    /// <summary>生成器が表プロパティで宣言された削除後トリガーを接続する。</summary>
    protected virtual Action<RowChanges<TRow>>? GetDeclaredTableAfterDelete<TRow>(string tableName)=>null;
    internal Action<RowChanges<TRow>>? AuthoredTableAfter<TRow>(string tableName,StatementType operation)=>RowChanges<TRow>.ScopeEachInvocation(operation switch{
        StatementType.Insert=>this.GetTableAfterInsert<TRow>(tableName)+this.GetDeclaredTableAfterInsert<TRow>(tableName),
        StatementType.Update=>this.GetTableAfterUpdate<TRow>(tableName)+this.GetDeclaredTableAfterUpdate<TRow>(tableName),
        StatementType.Delete=>this.GetTableAfterDelete<TRow>(tableName)+this.GetDeclaredTableAfterDelete<TRow>(tableName),
        _=>null
    });
    private Action<RowChanges<TRow>>? AuthoredAfterRowOperation<TRow>(string tableName,StatementType operation)=>
        SqlServer.SqlServerImportedAfterTriggers.CollectsPath(this,tableName)?null:this.AuthoredTableAfter<TRow>(tableName,operation);
    internal Action<RowChanges<TRow>>? TableAfterUpdate<TRow>(string tableName)=>this.AuthoredAfterRowOperation<TRow>(tableName,StatementType.Update);
    internal Action<RowChanges<TRow>>? TableAfterDelete<TRow>(string tableName)=>this.AuthoredAfterRowOperation<TRow>(tableName,StatementType.Delete);

    internal void InvokeAuthoredTableTrigger<TRow>(TransactionScope? scope,Action<RowChanges<TRow>> trigger,RowChanges<TRow> changes){
        if(scope is null){trigger(changes);return;}
        var previous=this.implicitScope.Value;
        this.implicitScope.Value=scope;
        try{trigger(changes);}
        finally{this.implicitScope.Value=previous;}
    }
    internal Action<RowChanges<TRow>>? ConnectLegacyAfter<TRow>(StatementType operation,Action<RowChanges<TRow>>? current){
        if(this.ambientTransaction.Value is not{} legacy||
           SqlServer.SqlServerImportedAfterTriggers.For<TRow>.Connect(this,null,legacy,operation) is not{} imported){return current;}
        return operation==StatementType.Insert
            ?changes=>{current?.Invoke(changes);imported(changes.Inserted,changes.Deleted,operation);}
            :changes=>{imported(changes.Inserted,changes.Deleted,operation);current?.Invoke(changes);};
    }

    internal void NotifyLegacyUpdate<TRow>(string tableName,IReadOnlyList<TRow> inserted,IReadOnlyList<TRow> deleted){
        this.ConnectLegacyAfter(StatementType.Update,this.TableAfterUpdate<TRow>(tableName))?.Invoke(new RowChanges<TRow>(inserted,deleted));
    }
    private global::System.Collections.Generic.HashSet<string>? gatewayChangeValidatedChecks;
    internal void DeferGatewayUntrustedChecks(string tableName)=>
        (this.gatewayChangeValidatedChecks??=new(StringComparer.Ordinal)).Add(tableName);

    private Action<TRow>? TableChecks<TRow>(string tableName)=>
        TextLengthChecks.For<TRow>.Connect(tableName,SqlServer.SqlServerImportedXmlChecks.For<TRow>.Connect(tableName,
            SqlServer.SqlServerImportedTableChecks.For<TRow>.Connect(tableName,this.GetTableCheck<TRow>(tableName),
                this.gatewayChangeValidatedChecks?.Contains(tableName)==true)));
    internal Action<RowChanges<TRow>>? TableAfterInsert<TRow>(string tableName)=>
        SqlServer.SqlServerImportedInsertTriggers.For<TRow>.Connect(this,
            this.AuthoredAfterRowOperation<TRow>(tableName,StatementType.Insert));
    internal void CheckTableRow<TRow>(string tableName,TRow row)=>this.TableChecks<TRow>(tableName)?.Invoke(row);
    internal bool ApplyLegacyInsteadOfDelete<TRow>(Func<bool> hasMatch){
        var rule=SqlServer.SqlServerImportedDeleteTriggers.For<TRow>.Resolve(this.GetType());
        if(rule is null){return false;}
        rule.Run(hasMatch()?1:0,()=>{
            var transaction=this.ambientTransaction.Value
                ??throw new InvalidOperationException("The delete trigger requires an active transaction.");
            this.ValidateTransactionContext(transaction);
            transaction.Aborted=true;
        });
        return true;
    }
    protected TransactionCollection<TKey,TRecord> GetTransactionCollection<TKey,TRecord>(TransactionScope scope,Relation<TKey,TRecord> relation)
        where TKey:struct where TRecord:struct=>this.GetTransactionCollection(scope,(StoredTable<TKey,TRecord>)relation.Backing);

    protected TransactionCollection<TRecord,TRecord> GetTransactionCollection<TRecord>(TransactionScope scope,Relation<TRecord> relation)
        where TRecord:notnull=>this.GetTransactionCollection(scope,(StoredTable<TRecord>)relation.Backing);

    protected Relation<TKey,TRecord> GetRelationCollection<TKey,TRecord>(TransactionScope scope,Relation<TKey,TRecord> relation)
        where TKey:struct where TRecord:struct=>new(this.GetTransactionCollection(scope,relation));

    protected Relation<TRecord> GetRelationCollection<TRecord>(TransactionScope scope,Relation<TRecord> relation)
        where TRecord:notnull=>new(this.GetTransactionCollection(scope,relation));

    internal long DeleteLegacyBatch<TKey,TRow>(string tableName,IEnumerable<TKey> keys,Func<TKey,(bool Found,TRow Row)> read,Func<TKey,bool> remove)=>this.RunLegacyRowStatement(()=>{
        var trigger=this.ConnectLegacyAfter(StatementType.Delete,this.TableAfterDelete<TRow>(tableName));
        if(trigger is null){return this.RemoveLegacyRows(keys,remove);}
        using var resources=this.executionResources.CreateChild();
        using var deleted=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources);
        var count=this.RemoveLegacyRows(keys,key=>{
            var before=read(key);
            if(!remove(key)){return false;}
            if(before.Found){deleted.Append(before.Row);}
            return true;
        });
        deleted.Seal();
        trigger(new RowChanges<TRow>([],deleted));
        return count;
    });

    internal long RemoveLegacyRows<TKey>(IEnumerable<TKey> keys,Func<TKey,bool> remove){
        using var resources=this.executionResources.CreateChild();
        using var selected=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TKey>(resources);
        foreach(var key in keys){selected.Append(key);}
        selected.Seal();
        var count=0L;
        foreach(var key in selected){
            if(remove(key)){count=checked(count+1);}
        }
        return count;
    }

    internal void PrepareNativeTruncate<TRow>(string tableName,TransactionScope? scope=null){
        if(this.Options.GatewayProfile is not null){throw new NotSupportedException("The Gateway has no transactional truncate route for this table.");}
        this.CheckTruncateReferences(tableName);
        if(SqlTableDeclarations.Read(typeof(TRow)) is not{} origin){return;}
        // [名前] 識別列の鍵は SQL の名前(スキーマ型・表のプロパティの名前)で作る。行型から表の宣言を引く(切り捨てだけで使う)。
        var declaration=DatabaseTableDeclaration.Read(this.GetType()).FirstOrDefault(static table=>table.Property.PropertyType.GenericTypeArguments[^1]==typeof(TRow));
        if(declaration is null){return;}
        var schema=DatabaseNames.SchemaOf(declaration);
        if(schema.Length==0){schema="dbo";}
        var table=DatabaseNames.TableOf(declaration);
        foreach(var column in ImportedIdentityColumns(origin)){
            scope??=this.ambientTransaction.Value?.SharedScope??throw new InvalidOperationException("Truncate requires a write transaction.");
            var key=IdentityKey(schema,table,column);
            this.IdentityResets(scope).SetStorageRow(key,new(key,scope.Id,null));
        }
    }

    internal TResult RunLegacyRowStatement<TResult>(Func<TResult> write){
        if(this.ambientTransaction.Value is not{} transaction){
            return this.RelationWrite(()=>this.RunLegacyRowStatement(write));
        }
        this.ValidateTransactionContext(transaction);
        var savepoint=Guid.NewGuid().ToString("N");
        transaction.CreateSavepoint(savepoint);
        try{return write();}
        catch{
            if(!transaction.Aborted){transaction.RollbackToSavepoint(savepoint);}
            throw;
        }finally{transaction.ReleaseSavepoint(savepoint);}
    }

    internal bool TryInsertLegacy<TRow>(string tableName,IEnumerable<TRow> input,Func<TRow,bool> insert,bool isBatch,out int count){
        var trigger=this.TableAfterInsert<TRow>(tableName);
        count=0;
        if(trigger is null&&!isBatch){return false;}
        count=checked((int)this.InsertLegacyBatch(tableName,input,insert,trigger,null));
        return true;
    }
    internal long InsertLegacyStrict<TRow>(string tableName,IEnumerable<TRow> input,Func<TRow,bool> insert,Func<TRow,object> keyOf,bool notify=true)=>
        this.InsertLegacyBatch(tableName,input,insert,notify?this.ConnectLegacyAfter(StatementType.Insert,this.TableAfterInsert<TRow>(tableName)):null,keyOf);

    private long InsertLegacyBatch<TRow>(string tableName,IEnumerable<TRow> input,Func<TRow,bool> insert,Action<RowChanges<TRow>>? trigger,Func<TRow,object>? keyOf){
        if(this.ambientTransaction.Value is not{} transaction){
            throw new NotSupportedException($"Table '{tableName}' requires a transaction scope for this insert.");
        }
        this.ValidateTransactionContext(transaction);
        var savepoint=Guid.NewGuid().ToString("N");
        transaction.CreateSavepoint(savepoint);
        try{
            using var resources=trigger is null?null:this.executionResources.CreateChild();
            using var inserted=resources is null?null:new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRow>(resources);
            var count=0L;
            foreach(var row in input){
                if(!insert(row)){
                    if(keyOf is not null){
                        var key=keyOf(row);
                        throw new PrimaryKeyViolationException(key,$"An item with key '{key}' already exists.");
                    }
                    continue;
                }
                count=checked(count+1);
                if(keyOf is null&&count>int.MaxValue){throw new OverflowException();}
                inserted?.Append(row);
            }
            if(inserted is not null&&(keyOf is not null||count>0)){
                inserted.Seal();
                trigger!(new RowChanges<TRow>(inserted));
            }
            return count;
        }catch{
            if(!transaction.Aborted){transaction.RollbackToSavepoint(savepoint);}
            throw;
        }finally{
            transaction.ReleaseSavepoint(savepoint);
        }
    }
    private TransactionCollection<TKey,TRow> ConnectTableRules<TKey,TRow>(TransactionCollection<TKey,TRow> rows,TransactionScope scope,string tableName) where TKey:notnull{
        var afterInsert=this.TableAfterInsert<TRow>(tableName);
        var afterUpdate=this.TableAfterUpdate<TRow>(tableName);
        var afterDelete=this.TableAfterDelete<TRow>(tableName);
        var statement=SqlServer.SqlServerImportedAfterTriggers.ForWrite(this,scope,tableName);
        var imported=statement is null
            ?SqlServer.SqlServerImportedAfterTriggers.For<TRow>.Connect(this,scope)
            :(Action<IReadOnlyList<TRow>,IReadOnlyList<TRow>,StatementType>)((inserted,deleted,_)=>statement.Capture(inserted,deleted));
        var afterWrite=imported;
        if(afterUpdate is not null||afterDelete is not null){afterWrite=NotifyAfterWrite;}
        var insteadOfDelete=SqlServer.SqlServerImportedDeleteTriggers.For<TRow>.Resolve(this.GetType());
        rows.CheckTruncate=()=>this.PrepareNativeTruncate<TRow>(tableName,scope);
        return rows.WithRules(this.TableChecks<TRow>(tableName),afterInsert is null?null:inserted=>this.InvokeAuthoredTableTrigger(scope,afterInsert,new RowChanges<TRow>(inserted)),
            insteadOfDelete is null?null:count=>insteadOfDelete.Run(count,scope.MarkRollbackOnly),afterWrite);

        void NotifyAfterWrite(IReadOnlyList<TRow> inserted,IReadOnlyList<TRow> deleted,StatementType operation){
            imported?.Invoke(inserted,deleted,operation);
            var trigger=operation switch{StatementType.Update=>afterUpdate,StatementType.Delete=>afterDelete,_=>null};
            if(trigger is not null){this.InvokeAuthoredTableTrigger(scope,trigger,new RowChanges<TRow>(inserted,deleted));}
        }
    }
    private StoredTable<TRecord> CreateSharedTable<TRecord>(string name) where TRecord:notnull{
        if(this.Options.TransactionHistory is not null){var versioned=this.CreateVersionedParticipant<TRecord,TRecord>(static row=>row,name);return new(this,versioned,name);}
        this.EnsureSharedStorage();
        var identity=this.TransactionCodecIdentity<TRecord,TRecord>(name);
        this.CheckRecordGraphContract(name,identity);
        Func<StoredTable<TRecord>.CurrentRows> create=this.CreateKeyRows<TRecord>(this.sharedStore!,name);
        var table=new StoredTable<TRecord>(this,create(),name,create);
        var id=TransactionTableId(name);
        var participant=new TransactionalTable<TRecord,TRecord>(0,id,identity,this.executionResources,this.Options.TransactionMemoryLimit,
            key=>(table.DirectContains(key),key),(key,row)=>table.DirectAdd(row),key=>table.DirectRemove(key),static row=>row,
            ()=>EnumerateTableRows(()=>table.DirectRows.GetEnumerator()).Select(static row=>new KeyValuePair<TRecord,TRecord>(row,row)).GetEnumerator(),checkWrite:null,
            detachedBaseRows:this.Options.RecordSerialization==DatabaseRecordSerialization.CanonicalV1);
        this.sharedCoordinator!.Register(participant);this.sharedParticipants.Add(name,participant);this.sharedHandles.Add((table.ReleaseSharedHandle,table.AcquireSharedHandle));return table;
    }
    // [関係代入] 表のプロパティの型は基底の Table。中身がこのDBの保存された表のときだけ取引の表にできる(式は不可)。
    public TransactionCollection<TKey,TRecord> GetTransactionCollection<TKey,TRecord>(TransactionScope scope,Table<TKey,TRecord> table) where TKey:struct where TRecord:struct=>
        this.GetTransactionCollection(scope,table as StoredTable<TKey,TRecord>??throw new InvalidOperationException("Only a stored table of this database can be opened in a transaction."));
    public TransactionCollection<TRecord,TRecord> GetTransactionCollection<TRecord>(TransactionScope scope,Table<TRecord> table) where TRecord:notnull=>
        this.GetTransactionCollection(scope,table as StoredTable<TRecord>??throw new InvalidOperationException("Only a stored table of this database can be opened in a transaction."));
    public TransactionCollection<TRecord,TRecord> GetTransactionCollection<TRecord>(TransactionScope scope,StoredTable<TRecord> table) where TRecord:notnull{
        this.EnsureAvailable();
        this.CheckGatewayVersionedAdmission();
        if(!this.tables.TryGetValue(table.Name,out var own)||!ReferenceEquals(own,table)||!this.sharedParticipants.TryGetValue(table.Name,out var participant)||participant is not ITransactionalTable<TRecord,TRecord> typed){throw new InvalidOperationException("Table is not part of this typed transaction schema.");}
        return this.ConnectTableRules(typed.For(scope),scope,table.Name);
    }
    public ValueTask<TransactionOutcome> GetTransactionOutcomeAsync(Guid id){
        if(this.Options.GatewayProfile is not null){throw new InvalidOperationException("Query the common Gateway transaction outcome.");}
        this.EnsureSharedReady();return this.sharedCoordinator!.GetOutcomeAsync(id);
    }
    public ValueTask ForgetTransactionOutcomesThroughAsync(long lsn){
        if(this.Options.GatewayVersionedBinding is not null){throw new InvalidOperationException("Use the common Gateway outcome owner.");}
        this.EnsureSharedReady();
        if(this.preparedSharedJournal is not null){return this.preparedSharedJournal.ForgetThroughAsync(lsn);}
        if(this.sharedJournal is null){return ValueTask.CompletedTask;}
        return this.sharedJournal.ForgetThroughAsync(lsn);
    }
    public async ValueTask CheckpointTransactionsAsync(){
        if(this.Options.GatewayVersionedBinding is not null){throw new InvalidOperationException("Use the common Gateway checkpoint owner.");}
        this.EnsureSharedReady();
        if(this.Options.TransactionHistory is not null){await this.sharedCoordinator!.CheckpointVersionedAsync().ConfigureAwait(false);return;}
        using var lease=this.sharedCoordinator!.EnterStoreMaintenance();
        if(this is global::Seamless.Database.Query.RuntimeSqlDatabaseContainer runtime&&this.Options.StorageMode==DatabaseStorageMode.Storage){
            using var read=this.BeginRuntimeMaintenanceRead();
            runtime.RuntimeSql.OpenCatalogForCheckpoint();
            await this.SaveShared().ConfigureAwait(false);
            runtime.RuntimeSql.CollectRetiredRowAssemblies();
        }else{
            await this.SaveShared().ConfigureAwait(false);
        }
    }
    internal long CaptureRuntimeBackup(Action capture,CancellationToken cancellationToken){
        return this.WithStorageBackupCheckpoint((position,_)=>{
            capture();
            ((global::Seamless.Database.Query.RuntimeSqlDatabaseContainer)this).RuntimeSql.CollectRetiredRowAssemblies();
            return position;
        },cancellationToken);
    }

    internal Predicate<string> StorageBackupExclusions(string root){
        var temporary=Path.TrimEndingDirectorySeparator(this.executionResources.TemporaryDirectory);
        var store=Path.Combine(root,"store-v2");
        var wal=Path.Combine(root,this.Options.PreparedTransactionWal?"wal-prepared-v1":"wal-v2");
        var identities=Path.Combine(root,"imported-identities-v1");
        var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        static bool IsPendingIdentity(ReadOnlySpan<char> name){
            // WriteImportedIdentityValue は SHA-256 のファイル名に一時識別子を付けてから置き換える。
            const int hashLength=SHA256.HashSizeInBytes*2;
            const string separator=".json.";
            const string suffix=".pending";
            return name.Length==hashLength+separator.Length+32+suffix.Length&&name.EndsWith(suffix,StringComparison.Ordinal)
                &&name[hashLength..].StartsWith(separator,StringComparison.Ordinal)
                &&name[..hashLength].IndexOfAnyExcept("0123456789ABCDEF")<0
                &&Guid.TryParseExact(name.Slice(hashLength+separator.Length,32),"N",out _);
        }
        return path=>{
            if(path.Equals(temporary,comparison)){return true;}
            var name=Path.GetFileName(path.AsSpan());
            var directory=Path.GetDirectoryName(path.AsSpan());
            return name switch{
                "store.lock" or ExecutionStore.PreparedPlacementFileName=>directory.SequenceEqual(store),
                "wal.lock"=>directory.SequenceEqual(wal),
                _=>directory.SequenceEqual(identities)&&IsPendingIdentity(name)
            };
        };
    }

    internal DatabaseBackupSnapshot PinStorageBackup(CancellationToken cancellationToken,
        Action<DatabaseBackupSnapshot>? pinPublishedFiles=null){
        if(this.Options.PreparedTransactionWal||this.Options.RecordSerialization!=DatabaseRecordSerialization.CanonicalV1
            ||DatabaseTableDeclaration.ReadDirectSets(this.GetType()).Length!=0){
            throw new NotSupportedException("このDBのストレージ構成ではオンラインバックアップを利用できません。");
        }
        return this.WithStorageBackupCheckpoint((position,savedAt)=>{
            var snapshot=new DatabaseBackupSnapshot(position,savedAt);
            try{
                cancellationToken.ThrowIfCancellationRequested();
                var root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.ResolveStorageRoot()));
                var runtime=(this as global::Seamless.Database.Query.RuntimeSqlDatabaseContainer)?.RuntimeSql;
                var exclude=this.StorageBackupExclusions(root);
                if(runtime is null){
                    snapshot.PinDirectory(root,"",exclude,cancellationToken);
                }else{
                    runtime.PinStorageFiles(snapshot,root,exclude,cancellationToken);
                }
                pinPublishedFiles?.Invoke(snapshot);
                return snapshot;
            }catch{
                snapshot.Dispose();
                throw;
            }
        },cancellationToken);
    }

    private T WithStorageBackupCheckpoint<T>(Func<long,DateTimeOffset,T> capture,CancellationToken cancellationToken){
        this.EnsureAvailable();
        if(this.Options.StorageMode!=DatabaseStorageMode.Storage||this.Options.GatewayProfile is not null
            ||this.Options.TransactionHistory is not null||this.Options.SharedStoreOptions?.ComponentDirectories?.Count>0){
            throw new NotSupportedException("An independent backup requires a standalone current-value storage directory.");
        }
        if(this.ambientTransaction.Value is not null||this.ambientReadSession.Value is not null){
            throw new InvalidOperationException("Finish the current transaction or read session before taking a backup.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        this.EnsureSharedReady();
        using var maintenance=this.sharedCoordinator!.EnterStoreMaintenance();
        using var read=this.BeginRuntimeMaintenanceRead();
        var catalog=(this as global::Seamless.Database.Query.RuntimeSqlDatabaseContainer)?.RuntimeSql;
        catalog?.OpenCatalogForCheckpoint();
        this.SaveShared().AsTask().GetAwaiter().GetResult();
        return capture(this.sharedCoordinator.AppliedLsn,DateTimeOffset.UtcNow);
    }
    private DatabaseReadSession BeginRuntimeMaintenanceRead(){
        var state=new DatabaseReadSessionState(null,global::System.Threading.Volatile.Read(ref this.storeRevision)){Depth=1};
        this.ambientReadSession.Value=state;
        return new(this,state);
    }
    internal long RuntimeBackupPosition=>this.sharedCoordinator!.AppliedLsn;

    internal DB校正位置? ReadCalibrationPosition(string[]? storageScope=null){
        if(this.sharedJournal is not{} journal||this.sharedCoordinator is not{SupportsTableAdmission:true} coordinator||
            (!coordinator.HasCurrentTransaction&&!this.HasPlainReadSnapshot)){return null;}
        var applied=coordinator.AppliedLsn;
        if(applied!=journal.Writer.DurableLsn){return null;}
        // LSN は行の版を示す。行の変更を伴わないストア移動は配置で区別する。
        if(storageScope is not null&&!storageScope.All(this.sharedParticipants.ContainsKey)){storageScope=null;}
        var names=storageScope??this.sharedParticipants.Keys.Order(StringComparer.Ordinal).ToArray();
        var directories=names
            .Select(name=>this.sharedStore!.GetComponentDirectory(name)).ToArray();
        var placement=Convert.ToHexString(SHA256.HashData(global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(directories)));
        var 読取媒体=directories.Distinct(StringComparer.Ordinal).Select(directory=>new{
            Directory=directory,Disks=PhysicalDiskIdentity.Resolve(directory,stable:true)?.Order(StringComparer.Ordinal).ToArray()
        }).ToArray();
        string? 物理配置=null;
        if(読取媒体.Any(entry=>entry.Disks is{Length:>0})){
            物理配置=Convert.ToHexString(SHA256.HashData(global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(読取媒体)));
        }
        return new(journal.Device.WalId,applied,placement){PhysicalStorageFingerprint=物理配置,
            StorageScopeFingerprint=storageScope is null?null:Convert.ToHexString(SHA256.HashData(global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(storageScope)))};
    }

    internal JoinStorageTable[]? DescribeJoinStorageTables(JoinStorageTableId[]? tables){
        if(tables is null){return null;}
        var matches=this.sharedParticipants.Where(entry=>tables.Contains(new(entry.Value.Partition,entry.Value.TableId)))
            .Select(entry=>new JoinStorageTable(entry.Value.Partition,entry.Value.TableId,entry.Key))
            .OrderBy(entry=>entry.Partition).ThenBy(entry=>entry.TableId).ToArray();
        if(!matches.Select(entry=>new JoinStorageTableId(entry.Partition,entry.TableId)).SequenceEqual(tables)){return null;}
        return matches;
    }

    public ValueTask ReclaimTransactionHistoryAsync(CancellationToken cancellationToken=default){if(this.Options.GatewayVersionedBinding is not null){throw new InvalidOperationException("Use the common Gateway history owner.");}this.EnsureSharedReady();return this.sharedCoordinator!.ReclaimHistoryAsync(cancellationToken);}
    /// <summary>Gateway接続時は共通owner、それ以外はこのDBの版付きdomainの診断を返す。障害停止中も既存ownerの状態を取得できる。</summary>
    public TransactionDomainDiagnostics GetTransactionDomainDiagnostics(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.Options.GatewayVersionedBinding is{} binding){return binding.Coordinator.GetDomainDiagnostics();}
        this.EnsureSharedReady();return this.sharedCoordinator!.GetDomainDiagnostics();
    }
    private async ValueTask SaveShared(bool reopenHandles=true){
        if(this.Options.GatewayProfile is not null){throw new InvalidOperationException("Only the Gateway common checkpoint may save this profile.");}
        if(this.sharedStore!.Kind!=StoreKind.Persistent){return;}
        this.sharedCoordinator!.Failure.ThrowIfFailed();var lsn=this.sharedCoordinator.AppliedLsn;var pruneLimit=long.MaxValue;
        try{
            void Save(long fence){
                // 開いていない表は前の位置のまま記録する(その表の分の記録は、開くまで当てていない)。WAL もその位置より前は消さない。
                Dictionary<string,long>? unopened=null;
                foreach(var (name,isOpen) in this.lazyTables){if(isOpen()){continue;}var own=this.TableCheckpointLsn(name);(unopened??=new(StringComparer.Ordinal))[name]=own;pruneLimit=Math.Min(pruneLimit,own);}
                this.sharedCheckpoint.TableLsn=unopened;
                this.sharedCheckpoint.Lsn=fence;
                if(this.Options.TransactionHistory is not null){this.sharedCheckpoint.CommitVersion=this.sharedCoordinator!.GetDomainDiagnostics().PublishedVersion;}
                foreach(var handle in this.sharedHandles){handle.Release();}
                this.sharedStore.Save();
                if(reopenHandles){foreach(var handle in this.sharedHandles){handle.Acquire();}}
            }
            if(this.preparedSharedJournal is not null){
                await this.preparedSharedJournal.CheckpointAsync((walId,fence)=>{
                    if(walId!=this.sharedCheckpoint.WalId){throw new InvalidDataException("Store and prepared WAL belong to different datasets.");}
                    Save(fence);return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            }else{
                await this.sharedJournal!.Writer.WaitForDurableAsync(lsn).ConfigureAwait(false);
                Save(lsn);
                await this.sharedJournal.CheckpointAndPruneAsync(Math.Min(lsn,pruneLimit)).ConfigureAwait(false);
            }
        }catch(Exception error){this.sharedCoordinator.Failure.Fail(error);this.sharedJournal?.Writer.Fail(error);throw;}
    }
    private void DisposeShared(){
        if(this.Options.GatewayVersionedBinding is not null){this.DisposeGatewayVersionedStorage();return;}
        if(this.ambientTransaction.Value is not null||this.ambientReadSession.Value is not null||this.sharedCoordinator?.HasCurrentTransaction==true){throw new InvalidOperationException("Finish active transactions/read sessions before disposing the database.");}
        var errors=new List<Exception>();
        this.sharedCoordinator?.StopAccepting();
        if(this.sharedCoordinator is not null){
            using var lease=this.sharedCoordinator.EnterReadForShutdown();
            foreach(var table in this.tables.Values.OfType<IOnlineStoreTable>()){
                try{table.WaitForRetiredStores().GetAwaiter().GetResult();}catch(Exception error){errors.Add(error);}
            }
            if(this.sharedReady&&!this.DiscardOnDispose&&this.sharedCoordinator.Failure.Error is null&&this.Options.GatewayProfile is null){try{this.SaveShared(this.Options.TransactionHistory is null).AsTask().GetAwaiter().GetResult();}catch(Exception error){errors.Add(error);}}
            this.disposed=true;
            foreach(var table in this.tables.Values){try{table.Dispose();}catch(Exception error){errors.Add(error);}}
            this.tables.Clear();
        }else{this.disposed=true;}
        lock(this.gate){this.DisposeDirectSets(errors);}
        try{this.sharedCoordinator?.DisposeAsync().AsTask().GetAwaiter().GetResult();}catch(Exception error){errors.Add(error);}
        try{this.sharedStore?.Dispose();}catch(Exception error){errors.Add(error);}
        try{this.sharedJournal?.DisposeAsync().AsTask().GetAwaiter().GetResult();}catch(Exception error){errors.Add(error);}
        try{this.preparedSharedJournal?.DisposeAsync().AsTask().GetAwaiter().GetResult();}catch(Exception error){errors.Add(error);}
        try{this.executionResources.Dispose();}catch(Exception error){errors.Add(error);}
        if(errors.Count>0){throw new AggregateException("Shared transaction database cleanup failed.",errors);}
    }
    private sealed class SharedEmptyLease:IDisposable{public void Dispose(){}}
    private sealed class SharedScopeLease(TransactionScope scope):IDisposable{public void Dispose()=>scope.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    private sealed class SharedLegacyChanges(DatabaseContainer owner,ITransactionOverlay[] overlays):ITransactionChanges{
        private readonly ResourceReservation walMemory=owner.executionResources.Budget.ReserveMemory(0);
        public IReadOnlyList<WalEntry> Encode()=>this.EncodeBounded(int.MaxValue);
        public IEnumerable<WalEntry> EnumerateEncoded(){
            try{
                foreach(var overlay in overlays){
                    foreach(var operation in overlay.CreateWalOperations(this.walMemory)){
                        var entry=this.CreateEntry(operation);
                        // 次の項目を作る間は内側の列挙子が前の Current を保持し得る。
                        this.walMemory.Resize(DatabaseWalOperation.MemoryBytes(entry.Key.Length,entry.Row?.Length??0));
                        yield return entry;
                    }
                }
            }finally{this.walMemory.Resize(0);}
        }
        public IReadOnlyList<WalEntry> EncodeBounded(int maximumBytes){
            var entries=new List<WalEntry>();long bytes=0;this.walMemory.Resize(0);
            try{
                foreach(var overlay in overlays){
                    foreach(var operation in overlay.CreateWalOperations(this.walMemory)){
                        var entry=this.CreateEntry(operation);
                        bytes=checked(bytes+WalFormat.EntryPayloadBytes(entry.Codec,entry.Key.Length,entry.Row?.Length??0));
                        if(bytes>maximumBytes){throw new InvalidDataException("Transaction exceeds the WAL frame bound.");}
                        entries.Add(entry);
                    }
                }
                return entries;
            }catch{
                this.walMemory.Resize(0);
                throw;
            }
        }
        private WalEntry CreateEntry(DatabaseWalOperation operation){
            var participant=owner.sharedParticipants[operation.TableName];
            var kind=WalMutation.Upsert;
            if(operation.Deleted){kind=WalMutation.Delete;}
            return new(participant.Partition,participant.TableId,kind,participant.CodecIdentity,operation.Key,operation.Row);
        }
        public void Apply(){foreach(var overlay in overlays){overlay.Apply();}}
        public void Dispose()=>this.walMemory.Dispose();
    }
    private sealed class SharedCheckpoint:IStoreComponent{
        internal const string ComponentName="~transaction-checkpoint-v2";
        public string Name=>ComponentName;
        public Guid WalId;
        public long Lsn;
        public int DatabaseId;
        public Guid GenerationId;
        public string? DataSha256;
        public bool Loaded;
        public bool Versioned;
        public long CommitVersion;
        public bool GraphProfile;
        public Dictionary<string,string> RecordContracts=new(StringComparer.Ordinal);
        // 使う表だけを開く：保存のときに開いていなかった表と、その表が当て直し済みの WAL の位置。無ければ全部の表が Lsn まで当て直し済み。
        public Dictionary<string,long>? TableLsn;
        public string Save()=>this.SaveWithTablePositions(this.TableLsn);
        private string SaveWithTablePositions(Dictionary<string,long>? tablePositions){
            var version=2;if(this.DatabaseId!=0){version=3;}if(this.GenerationId!=Guid.Empty){version=4;}if(this.DataSha256 is not null){version=5;}if(this.Versioned){version=6;}
            Dictionary<string,string>? contracts=null;if(this.GraphProfile){version=7;contracts=this.RecordContracts;}
            return global::System.Text.Json.JsonSerializer.Serialize(new CheckpointData(version,this.WalId,this.Lsn,this.DatabaseId,this.GenerationId,this.DataSha256,this.Versioned,this.CommitVersion,contracts){TableLsn=tablePositions});
        }
        internal static string AddTablePosition(string state,string tableName,long lsn,out Dictionary<string,long> tablePositions){
            var checkpoint=global::System.Text.Json.JsonSerializer.Deserialize<CheckpointData>(state)??throw new InvalidDataException("Missing transaction checkpoint.");
            tablePositions=checkpoint.TableLsn??new(StringComparer.Ordinal);
            tablePositions[tableName]=lsn;
            return global::System.Text.Json.JsonSerializer.Serialize(checkpoint with{TableLsn=tablePositions});
        }
        /// <summary>保存に入っている変更記録の位置と、それと違う位置の表。どの種類の DB の保存点でも読む。</summary>
        internal static (long Lsn,Dictionary<string,long> Tables) ReadPositions(string state){
            var checkpoint=global::System.Text.Json.JsonSerializer.Deserialize<CheckpointData>(state)??throw new InvalidDataException("Missing transaction checkpoint.");
            return (checkpoint.Lsn,checkpoint.TableLsn??new(StringComparer.Ordinal));
        }
        public void Load(string state){
            var value=global::System.Text.Json.JsonSerializer.Deserialize<CheckpointData>(state)??throw new InvalidDataException("Missing transaction checkpoint.");
            if(value.TableLsn is{} lsns&&lsns.Any(pair=>string.IsNullOrWhiteSpace(pair.Key)||pair.Value<0||
                (value.Versioned||value.DatabaseId!=0)&&pair.Value>value.Lsn)){throw new InvalidDataException("Invalid table WAL positions in the transaction checkpoint.");}
            this.TableLsn=value.TableLsn is null?null:new(value.TableLsn,StringComparer.Ordinal);
            if(value.Version==7){
                if(!this.GraphProfile||value.RecordContracts is null||value.Versioned!=this.Versioned||value.WalId==Guid.Empty||value.Lsn<0||value.CommitVersion<0||!this.Versioned&&value.CommitVersion!=0||value.DatabaseId!=this.DatabaseId||value.GenerationId!=this.GenerationId
                    ||value.DataSha256 is not null&&(value.DataSha256.Length!=64||!value.DataSha256.All(static character=>Uri.IsHexDigit(character)))
                    ||value.RecordContracts.Any(static pair=>string.IsNullOrWhiteSpace(pair.Key)||string.IsNullOrWhiteSpace(pair.Value))){throw new InvalidDataException("Invalid record graph checkpoint or storage profile.");}
                this.RecordContracts=new(value.RecordContracts,StringComparer.Ordinal);this.WalId=value.WalId;this.Lsn=value.Lsn;this.DataSha256=value.DataSha256;this.CommitVersion=value.CommitVersion;this.Loaded=true;return;
            }
            if(this.GraphProfile||value.RecordContracts is not null){throw new InvalidDataException("The saved record serialization profile differs. Explicit migration is required.");}
            if(value.Version==6){
                if(!this.Versioned||!value.Versioned||value.WalId==Guid.Empty||value.Lsn<0||value.CommitVersion<0||value.DatabaseId!=this.DatabaseId||value.GenerationId!=this.GenerationId){throw new InvalidDataException("Invalid versioned transaction checkpoint or dataset identity.");}
                this.WalId=value.WalId;this.Lsn=value.Lsn;this.DataSha256=value.DataSha256;this.CommitVersion=value.CommitVersion;this.Loaded=true;return;
            }
            if(this.Versioned||value.Versioned||value.CommitVersion!=0){throw new InvalidDataException("The transaction checkpoint belongs to a different storage profile.");}
            if(value.Version is not (2 or 3 or 4 or 5)||value.WalId==Guid.Empty||value.Lsn<0||value.DatabaseId!=this.DatabaseId||value.GenerationId!=this.GenerationId||value.Version>=3&&value.DatabaseId<=0||value.Version==2&&value.DatabaseId!=0||value.Version<4&&value.GenerationId!=Guid.Empty||value.Version==4&&value.GenerationId==Guid.Empty||value.Version==5&&(value.DataSha256 is not{Length:64}||!value.DataSha256.All(static character=>Uri.IsHexDigit(character)))){throw new InvalidDataException("Invalid transaction checkpoint or Gateway database/generation identity.");}
            this.WalId=value.WalId;this.Lsn=value.Lsn;this.DataSha256=value.DataSha256;this.Loaded=true;
        }
        public void Flush(){}
        public void Dispose(){}
        private sealed record CheckpointData(int Version,Guid WalId,long Lsn,int DatabaseId=0,Guid GenerationId=default,string? DataSha256=null,bool Versioned=false,long CommitVersion=0,
            [property:global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]Dictionary<string,string>? RecordContracts=null){
            [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public Dictionary<string,long>? TableLsn{get;init;}
        }
    }
}
