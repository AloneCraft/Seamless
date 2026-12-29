using Seamless.Collections.Persisted;
using Seamless.Collections.Tsavorite;
using Seamless.Transactions.Collections;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>候補キーで探索できる物理テーブル。</summary>
public sealed class StoredTable<TKey,TRecord>:Table<TKey,TRecord>,global::System.Collections.Generic.IReadOnlyCollection<TRecord>,IDisposable,IOnlineStoreTable,IGatewayTruncatableTable,ILegacyRowTriggerTable,Query.IKnownSnapshotRowCount,IStoredTable
    where TKey:struct
    where TRecord:struct {
    private readonly DatabaseContainer database;
    TResult IStoredTable.Accept<TResult>(IStoredTableVisitor<TResult> visitor)=>visitor.Keyed(this);
    bool ILegacyRowTriggerTable.HasDmlTriggers=>this.database.HasTableDmlTriggers<TRecord>(this.Name);
    Task<StoreTransferMeasurement> IOnlineStoreTable.MoveStoreAsync(string workDirectory,string destinationDirectory,
        Action<StoreTransferPhase> report,global::System.Threading.CancellationToken cancellationToken)=>
        this.database.MoveStoreAsync(this,workDirectory,destinationDirectory,report,cancellationToken);
    Task IOnlineStoreTable.WaitForRetiredStores()=>this.WaitForRetiredStores();
    DatabaseStorePlacementResult IOnlineStoreTable.CompareStorePlacement(string baselineWorkRoot,string candidateWorkRoot,
        CancellationToken cancellationToken,bool captureReadDiagnostics)=>
        this.database.CompareStorePlacement(this,baselineWorkRoot,candidateWorkRoot,cancellationToken,captureReadDiagnostics);
    private global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord>? legacyRows;
    private RetiredStore? retiredStores;
    private readonly object retirementGate=new();
    private Task retirement=Task.CompletedTask;
    private global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> rows{
        get{
            var current=global::System.Threading.Volatile.Read(ref this.legacyRows);
            var retired=global::System.Threading.Volatile.Read(ref this.retiredStores);
            if(retired is not null){
                var revision=this.database.ReadStoreRevision;
                for(;retired is not null&&revision<retired.Revision;retired=retired.Previous){current=retired.Rows;}
            }
            return current is not null&&!this.opening?current:this.OpenRows();
        }
        set=>this.legacyRows=value;
    }
    // 使う表だけを開く(設計 20261116-使う表だけを開く.md)：保存の仕組みを初めて使うときに開く処理。開いた後に onOpened(当て直し)を呼ぶ。
    private Func<global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord>>? opener;
    private Action? onOpened;
    private readonly object openGate=new();
    private volatile bool opening;
    internal bool IsStorageOpen=>this.legacyRows is not null;
    bool Query.IKnownSnapshotRowCount.存在判定のストア条件と一致するか(Query.整数存在判定校正 校正){
        var 構成=this.database.Options;
        if(構成.StorageMode!=DatabaseStorageMode.Memory||this.retiredStores is not null||!this.database.HasPlainReadSnapshot)
            return false;
        return 構成.TableStorage.TryGetValue(this.Name,out var 領域設定)
            ?校正.PageBytes==領域設定.PageSize&&校正.SegmentBytes==領域設定.SegmentSize&&校正.StoreMemoryBytes==領域設定.MemorySize
            :校正.PageBytes==構成.PageSize&&校正.SegmentBytes==構成.SegmentSize&&校正.StoreMemoryBytes==構成.MemorySize;
    }
    long? Query.IKnownSnapshotRowCount.ReadKnownRowCount()=>
        this.database.HasPlainReadSnapshot&&this.IsStorageOpen&&this.rows is global::Seamless.Execution.IQueryStorageSource source
        &&source.TryGetKnownRowCount(out var count)?count:null;
    private global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> OpenRows(){
        lock(this.openGate){
            this.openFailure?.Throw();
            if(this.legacyRows is{} opened){return opened;}
            ObjectDisposedException.ThrowIf(this.disposed,this);
            if(this.opener is null){throw new InvalidOperationException("Use the generated versioned transaction collection.");}
            // 当て直しは行を書き込むので、先に開いた行の入れ物を置いてから呼ぶ。
            this.opening=true;
            try{
                this.legacyRows=this.opener();var after=this.onOpened;this.opener=null;this.onOpened=null;
                after?.Invoke();
                this.opening=false;
                return this.legacyRows;
            }catch(Exception error){
                // 他の取引に、当て直しの途中で止まった表を返さない。
                this.openFailure=global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                throw;
            }
        }
    }
    private global::System.Runtime.ExceptionServices.ExceptionDispatchInfo? openFailure;
    // 保存の仕組みを開かずに作る(使う表だけを開く)。sharedFactory は開いた後の取り直しに使う。
    internal StoredTable(DatabaseContainer database,Func<TRecord,TKey> keySelector,IDisposable ownedResources,string name,
        Func<global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord>> opener,Action onOpened,Func<global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord>> sharedFactory){
        this.database=database;this.keySelector=global::Seamless.Collections.StoredValue<TKey>.Key(keySelector);this.ownedResources=ownedResources;this.Name=name;this.opener=opener;this.onOpened=onOpened;this.sharedFactory=sharedFactory;
    }
    private Func<global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord>>? sharedFactory;
    private readonly Func<TRecord,TKey> keySelector;
    private readonly IDisposable ownedResources;
    private bool disposed;
    internal StoredTable(DatabaseContainer database,Func<TRecord,TKey> keySelector,IDisposable ownedResources,string name){this.database=database;this.keySelector=global::Seamless.Collections.StoredValue<TKey>.Key(keySelector);this.ownedResources=ownedResources;this.Name=name;}

    internal StoredTable(
        DatabaseContainer database,
        global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> rows,
        Func<TRecord,TKey> keySelector,
        IDisposable ownedResources,
        string name,Func<global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord>>? sharedFactory=null) {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(ownedResources);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        this.database=database;
        this.rows=rows;
        this.keySelector=global::Seamless.Collections.StoredValue<TKey>.Key(keySelector);
        this.ownedResources=ownedResources;
        this.Name=name;
        this.sharedFactory=sharedFactory;
    }

    public string Name { get; }
    internal DatabaseContainer Database=>this.database;
    internal IndexedStoreSnapshot<TKey,TRecord> OpenIndexedSnapshot(){
        if(this.rows is not IndexedStoreSnapshotSource<TKey,TRecord> source){
            throw new NotSupportedException("This table storage cannot open an indexed snapshot.");
        }
        return source.OpenIndexedSnapshot();
    }
    internal Action<TRecord?,TRecord?>? GatewayChanged{get;set;}
    internal Action<TRecord?,TRecord?>? GatewayValidateChange{get;set;}
    internal Action<IReadOnlyList<TRecord>,IReadOnlyList<TRecord>>? GatewayUpdateBatch{get;set;}
    internal Action<DatabaseContainer.UnpublishedSnapshotBuilder,TRecord>? SeedEqualityIndexes{get;set;}
    internal Action<TRecord?,TRecord?>? UpdateEqualityIndexes{get;set;}
    internal Func<TRecord,TRecord>? GatewayNormalize{get;set;}
    internal Action<TRecord?,TRecord>? GatewayCheckWrite{get;set;}
    internal IEqualityComparer<TKey>? GatewayKeyComparer{get;set;}
    internal bool KeysEqual(TKey first,TKey second)=>(this.GatewayKeyComparer??this.database.ExecutionResources.Codecs.GetEqualityComparer<TKey>()).Equals(first,second);
    internal TKey RecordKey(TRecord record)=>this.keySelector(record);
    // 固定長の列だけの行は、保存できる長さを超えない。
    private static readonly bool mayExceedStoredLength=global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()
        ||global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()||global::System.Runtime.CompilerServices.Unsafe.SizeOf<TKey>()>256;
    /// <summary>確定の記録を書いた後では断れないので、取引へ書くときに確かめる。</summary>
    internal void CheckStoredLength(TKey key,TRecord record){
        if(mayExceedStoredLength&&this.rows is global::Seamless.Collections.Tsavorite.IStoredEntryLimit<TKey,TRecord> limit){limit.ThrowIfTooLarge(key,record,this.Name);}
    }
    public override long LongCount {
        get {
            if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return global::System.Linq.Enumerable.LongCount(implicitRows);}
            if(this.database.TryGatewayVersionedCollection(this,false,out var native)){return global::System.Linq.Enumerable.LongCount(native.Rows);}
            var overlay=this.database.GetTransactionOverlay(this,create:false);
            if(overlay is not null){return overlay.LongCount;}
            return this.database.WithReadGate(()=>this.rows.GetLongCount());
        }
    }
    public override IEnumerable<TKey> Keys=>this.EnumerateKeys();
    /// <summary>生成queryが方式を一度だけ選択する入口。新しい取引は開始しない。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public DatabaseRows<TKey,TRecord> GetQueryRows(){
        ObjectDisposedException.ThrowIf(this.disposed,this);this.database.ValidateQueryAccess();
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return new(this.database,this,implicitRows.Rows);}
        if(this.database.TryGatewayVersionedCollection(this,false,out var native)){return new(this.database,this,native.Rows);}return new(this.database,this,null);
    }
    /// <summary>Gateway共通scopeのnative行ソース。FLinqの融合・予算・query内workerを同じ取引へ渡す。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Transactions.Collections.TransactionRows<TKey,TRecord> GetGatewayTransactionRows(){
        if(!this.database.TryGatewayVersionedCollection(this,false,out var native)){throw new InvalidOperationException("A versioned Gateway execution is required.");}return native.Rows;
    }
    public override TRecord this[TKey key] {
        get=>this.TryGetValue(key,out var record)?record:throw new KeyNotFoundException();
        set=>_=this.Update(key,_=>value);
    }

    internal override void SetStorageRow(TKey key,TRecord row)=>this.SetStorageRow(key,row,notifyLegacyGateway:false);
    internal void UpdateGatewayRelationRow(TKey key,TRecord row)=>this.SetStorageRow(key,row,notifyLegacyGateway:true);

    private void SetStorageRow(TKey key,TRecord row,bool notifyLegacyGateway){
        if(this.database.TryWriteImplicitly(this,collection=>{collection.SetStorageRow(key,row);return true;},out _)){return;}
        if(this.database.RequiresRelationTransaction){this.database.RelationWrite(()=>{this.SetStorageRow(key,row);return true;});return;}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        var normalize=this.GatewayNormalize;
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            if(normalize is not null){row=normalize(row);}
            row=global::Seamless.Collections.StoredValue<TRecord>.Normalize(row);
            var changed=this.GatewayChanged;
            TRecord? previous=(changed is not null||this.GatewayCheckWrite is not null)&&native.TryGetValue(key,out var old)?old:null;
            this.GatewayCheckWrite?.Invoke(previous,row);
            native.SetStorageRow(key,row);
            changed?.Invoke(previous,row);
            return;
        }
        if(normalize is not null){row=normalize(row);}
        row=global::Seamless.Collections.StoredValue<TRecord>.Normalize(row);
        this.database.CheckTableRow(this.Name,row);
        var overlay=this.database.GetTransactionOverlay(this,create:true);
        if(overlay is not null){
            var changed=notifyLegacyGateway?this.GatewayChanged:null;
            TRecord? previous=(changed is not null||this.GatewayCheckWrite is not null||this.UpdateEqualityIndexes is not null)&&overlay.TryGetValue(key,out var old)?old:null;
            this.GatewayCheckWrite?.Invoke(previous,row);
            overlay.Set(key,row);
            this.UpdateEqualityIndexes?.Invoke(previous,row);
            changed?.Invoke(previous,row);
            return;
        }
        this.database.WithWriteGate(()=>{this.DirectSet(key,row);return true;});
    }

    public override bool ContainsKey(TKey key)=>this.TryGetValue(key,out _);
    public override bool TryGetValue(TKey key,[global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TRecord record) {
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return implicitRows.TryGetValue(key,out record);}
        if(this.database.TryGatewayVersionedCollection(this,false,out var native)){return native.TryGetValue(key,out record);}
        var overlay=this.database.GetTransactionOverlay(this,create:false);
        if(overlay is not null) {
            return overlay.TryGetValue(key,out record);
        }
        TRecord found=default;
        var result=this.database.WithReadGate(()=>this.DirectTryGetValue(key,out found));
        record=found;
        return result;
    }

    internal override bool Add(TRecord record) {
        if(this.database.TryWriteImplicitly(this,collection=>collection.Add(record),out var implicitAdded)){return implicitAdded;}
        if(this.database.RequiresRelationTransaction){return this.database.RelationWrite(()=>this.Add(record));}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            record=this.PrepareGatewayWrite(null,record);var added=native.Add(record);if(added){this.GatewayChanged?.Invoke(null,record);}return added;
        }
        record=global::Seamless.Collections.StoredValue<TRecord>.Normalize(record);
        if(this.database.TryInsertLegacy(this.Name,[record],this.InsertLegacy,false,out var inserted)){return inserted!=0;}
        return this.InsertLegacy(record);
    }

    private bool InsertLegacy(TRecord record)=>this.InsertLegacy(record,notifyGateway:false);
    internal bool InsertGatewayRelationRow(TRecord record)=>this.InsertLegacy(record,notifyGateway:true);

    private bool InsertLegacy(TRecord record,bool notifyGateway){
        record=this.PrepareGatewayWrite(null,record);
        this.database.CheckTableRow(this.Name,record);
        var key=this.keySelector(record);
        var overlay=this.database.GetTransactionOverlay(this,create:true);
        if(overlay is null){return this.database.WithWriteGate(()=>this.DirectAdd(key,record));}
        var added=overlay.Add(key,record);
        if(added){
            this.UpdateEqualityIndexes?.Invoke(null,record);
            if(notifyGateway){this.GatewayChanged?.Invoke(null,record);}
        }
        return added;
    }

    internal override int AddRange(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        if(this.database.TryWriteImplicitly(this,collection=>collection.AddRange(rows),out var added)){return added;}
        if(this.database.TryGatewayVersionedCollection(this,true,out var collection)){
            var changed=this.GatewayChanged;
            var input=this.PrepareGatewayInserts(rows);
            return collection.InsertRange(input,changed is null?null:record=>changed(null,record));
        }
        ObjectDisposedException.ThrowIf(this.disposed,this);
        _=this.database.TryInsertLegacy(this.Name,global::Seamless.Collections.StoredValue<TRecord>.NormalizeStructs(rows),this.InsertLegacy,true,out var legacyAdded);
        return legacyAdded;
    }

    public override long InsertRange(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        if(this.database.TryWriteImplicitly(this,collection=>collection.InsertRange(rows),out var inserted)){return inserted;}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.database.TryGatewayVersionedCollection(this,true,out var collection)){
            var changed=this.GatewayChanged;
            var input=this.PrepareGatewayInserts(rows);
            return collection.InsertRangeCore(input,changed is null?null:record=>changed(null,record),true,true);
        }
        return this.database.InsertLegacyStrict(this.Name,global::Seamless.Collections.StoredValue<TRecord>.NormalizeStructs(rows),this.InsertLegacy,row=>this.keySelector(row));
    }

    private TRecord PrepareGatewayWrite(TRecord? previous,TRecord row){
        if(this.GatewayNormalize is{} normalize){row=normalize(row);}
        // 計算列を入れた後にそろえ、検査、副索引、トリガーにも同じ値を渡す
        row=global::Seamless.Collections.StoredValue<TRecord>.Normalize(row);
        this.GatewayCheckWrite?.Invoke(previous,row);
        return row;
    }

    private IEnumerable<TRecord> PrepareGatewayInserts(IEnumerable<TRecord> rows)=>
        this.GatewayNormalize is null&&this.GatewayCheckWrite is null?global::Seamless.Collections.StoredValue<TRecord>.NormalizeStructs(rows):
            global::System.Linq.Enumerable.Select(rows,row=>this.PrepareGatewayWrite(null,row));

    internal override bool Remove(TKey key)=>this.Remove(key,notifyLegacyGateway:false);
    internal bool RemoveGatewayRelationRow(TKey key)=>this.Remove(key,notifyLegacyGateway:true);

    private bool Remove(TKey key,bool notifyLegacyGateway){
        if(this.database.TryWriteImplicitly(this,collection=>collection.Remove(key),out var implicitRemoved)){return implicitRemoved;}
        if(this.database.RequiresRelationTransaction){return this.database.RelationWrite(()=>this.Remove(key));}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            if(this.GatewayChanged is null){return native.Remove(key);}if(!native.TryGetValue(key,out var old)){return false;}var removed=native.Remove(key);if(removed){this.GatewayChanged(old,null);}return removed;
        }
        var overlay=this.database.GetTransactionOverlay(this,create:true);
        if(this.database.ApplyLegacyInsteadOfDelete<TRecord>(()=>this.ContainsKey(key))){return false;}
        if(overlay is null){return this.database.WithWriteGate(()=>this.DirectRemove(key));}
        var changed=notifyLegacyGateway?this.GatewayChanged:null;
        TRecord? previous=(changed is not null||this.UpdateEqualityIndexes is not null)&&overlay.TryGetValue(key,out var legacyRow)?legacyRow:null;
        var deleted=overlay.Remove(key);
        if(deleted){
            this.UpdateEqualityIndexes?.Invoke(previous,null);
            changed?.Invoke(previous,null);
        }
        return deleted;
    }

    /// <summary>キーの変更も一つの更新として通知する。重複先または存在しない元では変更しない。</summary>
    public override bool Replace(TKey previousKey,TRecord record)=>this.database.InImplicitTransaction(()=>this.ReplaceCore(previousKey,record));
    private bool ReplaceCore(TKey previousKey,TRecord record){
        if(this.database.TryWriteImplicitly(this,collection=>collection.Replace(previousKey,record),out var replaced)){return replaced;}
        if(this.database.RequiresRelationTransaction){return this.database.RelationWrite(()=>this.Replace(previousKey,record));}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            if(!native.TryGetValue(previousKey,out var old)){return false;}
            record=this.PrepareGatewayWrite(old,record);
            if(!native.Replace(previousKey,record)){return false;}
            this.GatewayChanged?.Invoke(old,record);return true;
        }
        var overlay=this.database.GetTransactionOverlay(this,create:true);
        if(overlay is not null&&(this.GatewayCheckWrite is not null||this.UpdateEqualityIndexes is not null)){
            if(!overlay.TryGetValue(previousKey,out var old)){return false;}
            record=this.PrepareGatewayWrite(old,record);
            this.database.CheckTableRow(this.Name,record);
            var legacyReplaced=overlay.Replace(previousKey,this.keySelector(record),record);
            if(legacyReplaced){this.UpdateEqualityIndexes?.Invoke(old,record);}
            return legacyReplaced;
        }
        if(this.GatewayNormalize is{} normalize){record=normalize(record);}
        record=global::Seamless.Collections.StoredValue<TRecord>.Normalize(record);
        this.database.CheckTableRow(this.Name,record);
        var key=this.keySelector(record);if(overlay is not null){return overlay.Replace(previousKey,key,record);}return this.database.WithWriteGate(()=>{if(!this.DirectTryGetValue(previousKey,out _)){return false;}if(this.KeysEqual(previousKey,key)){this.DirectSet(key,record);return true;}if(!this.DirectAdd(key,record)){return false;}_=this.DirectRemove(previousKey);return true;});
    }

    // [暗黙の取引] 読んでから書く操作は、取引の外なら1回の呼び出し全体を1つの暗黙の取引で確定する。
    public override long UpdateRange([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TKey> keys,Func<TRecord,TRecord> updater)=>this.UpdateRange(keys,updater,null);

    internal long UpdateRange(IEnumerable<TKey> keys,Func<TRecord,TRecord> updater,Action<TRecord,TRecord>? captureLegacy){
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(updater);
        if(this.database.TryWriteImplicitly(this,collection=>collection.UpdateRange(keys,updater),out var updated)){return updated;}
        if(this.GatewayNormalize is not null||this.GatewayCheckWrite is not null){
            var update=updater;
            updater=row=>this.PrepareGatewayWrite(row,update(row));
        }
        var updateIndex=this.GatewayValidateChange is null?null:this.UpdateEqualityIndexes;
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            return native.UpdateRangeCore(keys,updater,
                updateIndex is null?null:(row,inserted)=>{if(inserted){updateIndex(null,row);}else{updateIndex(row,null);}},
                afterBatch:this.NotifyGatewayUpdates);
        }
        return this.database.RunLegacyRowStatement<long>(()=>{
            ObjectDisposedException.ThrowIf(this.disposed,this);
            var overlay=this.database.GetTransactionOverlay(this,create:true)??throw new InvalidOperationException("The table requires a write transaction.");
            var comparer=this.GatewayKeyComparer??this.database.ExecutionResources.Codecs.GetEqualityComparer<TKey>();
            using var resources=this.database.ExecutionResources.CreateChild();
            using var original=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
            using var updated=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
            this.PlanUpdates(resources,keys,updater,comparer,row=>this.database.CheckTableRow(this.Name,row),original,updated);
            foreach(var key in this.ReplacedKeys(original,updated,comparer)){overlay.Remove(key,notifyGateway:false);}
            foreach(var row in updated){overlay.Set(this.keySelector(row),row,notifyGateway:false);}
            if(updateIndex is not null){
                foreach(var row in original){updateIndex(row,null);}
                foreach(var row in updated){updateIndex(null,row);}
            }
            this.NotifyGatewayUpdates(original,updated);
            if(captureLegacy is not null){VisitUpdates(original,updated,captureLegacy);}
            this.database.NotifyLegacyUpdate(this.Name,updated,original);
            return updated.LongCount;
        });
    }

    internal void ApplyGatewayMergeRange(TransactionCollection<TKey,TRecord> table,
        ScopedBufferedSequence<(TKey OldKey,TKey NewKey,TRecord NewRecord)> updates,ScopedBufferedSequence<(TKey NewKey,TRecord NewRecord)> inserts){
        var changed=this.GatewayValidateChange??this.GatewayChanged;
        var updateIndex=this.GatewayValidateChange is null?null:this.UpdateEqualityIndexes;
        var prepare=this.GatewayNormalize is not null||this.GatewayCheckWrite is not null;
        table.ApplyMergeRange(updates,inserts,prepare?(old,row)=>this.PrepareGatewayWrite(old,row):null,
            prepare?row=>this.PrepareGatewayWrite(null,row):null,
            this.NotifyGatewayUpdates,changed is null?null:row=>changed(null,row),
            updateIndex is null?null:(row,inserted)=>{if(inserted){updateIndex(null,row);}else{updateIndex(row,null);}});
    }

    // MergeRange の呼び出し側の保存点で、照合、反映、トリガーをまとめて取り消す。
    internal void ApplyLegacyMergeRange(ScopedBufferedSequence<(TKey OldKey,TKey NewKey,TRecord NewRecord)> updates,
        ScopedBufferedSequence<(TKey NewKey,TRecord NewRecord)> inserts){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        var overlay=this.database.GetTransactionOverlay(this,create:true)??throw new InvalidOperationException("The table requires a write transaction.");
        var afterUpdate=updates.LongCount>0?this.database.ConnectLegacyAfter(global::System.Data.StatementType.Update,this.database.TableAfterUpdate<TRecord>(this.Name)):null;
        var afterInsert=inserts.LongCount>0?this.database.ConnectLegacyAfter(global::System.Data.StatementType.Insert,this.database.TableAfterInsert<TRecord>(this.Name)):null;
        var updateIndex=this.UpdateEqualityIndexes;
        using var resources=this.database.ExecutionResources.CreateChild();
        using var previous=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
        using var updated=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
        using var added=afterInsert is null?null:new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
        foreach(var update in updates){
            if(!overlay.TryGetValue(update.OldKey,out var old)){throw new InvalidOperationException("A merge source row no longer exists.");}
            previous.Append(old);
            updated.Append(Normalize(update.NewRecord,old));
        }
        previous.Seal();
        updated.Seal();
        foreach(var update in updates){overlay.Remove(update.OldKey,notifyGateway:false);}
        foreach(var row in updated){Add(row,notifyGateway:false);}
        if(updateIndex is not null){
            foreach(var row in previous){updateIndex(row,null);}
            foreach(var row in updated){updateIndex(null,row);}
        }
        foreach(var insert in inserts){
            var row=Normalize(insert.NewRecord,null);
            Add(row,notifyGateway:true);
            updateIndex?.Invoke(null,row);
            added?.Append(row);
        }
        updates.Dispose();
        inserts.Dispose();
        this.NotifyGatewayUpdates(previous,updated);
        if(afterUpdate is not null){afterUpdate(new RowChanges<TRecord>(updated,previous));}
        updated.Dispose();
        previous.Dispose();
        if(afterInsert is not null){
            added!.Seal();
            afterInsert(new RowChanges<TRecord>(added));
        }

        void Add(TRecord row,bool notifyGateway){
            var key=this.keySelector(row);
            if(!overlay.Add(key,row,notifyGateway)){
                throw new PrimaryKeyViolationException(key,$"An item with key '{key}' already exists.");
            }
        }

        TRecord Normalize(TRecord row,TRecord? previousRow){
            row=this.PrepareGatewayWrite(previousRow,row);
            this.database.CheckTableRow(this.Name,row);
            return row;
        }
    }

    private void NotifyGatewayUpdates(IReadOnlyList<TRecord> original,IReadOnlyList<TRecord> updated){
        if(this.GatewayUpdateBatch is{} notify){notify(original,updated);}
        else if((this.GatewayValidateChange??this.GatewayChanged) is{} changed){VisitUpdates(original,updated,(old,row)=>changed(old,row));}
    }

    private static void VisitUpdates(IEnumerable<TRecord> original,IEnumerable<TRecord> updated,Action<TRecord,TRecord> visit){
        using var previous=original.GetEnumerator();
        foreach(var row in updated){
            if(!previous.MoveNext()){throw new InvalidOperationException("The update plan lost an original row.");}
            visit(previous.Current,row);
        }
    }

    public override long DeleteRange([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TKey> keys){
        ArgumentNullException.ThrowIfNull(keys);
        if(this.database.TryWriteImplicitly(this,collection=>collection.DeleteRange(keys),out var deleted)){return deleted;}
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){return this.DeleteGatewayRows(native,keys);}
        return this.DeleteLegacyRows(keys);
    }

    public override long DeleteAll(){
        if(this.database.TryWriteImplicitly(this,collection=>collection.DeleteAll(),out var deleted)){return deleted;}
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){return this.DeleteGatewayRows(native,null);}
        return this.DeleteLegacyRows(global::System.Linq.Enumerable.Select(this,this.keySelector));
    }

    private long DeleteLegacyRows(IEnumerable<TKey> keys)=>
        this.database.DeleteLegacyBatch(this.Name,keys,key=>(this.TryGetValue(key,out var row),row),this.Remove);

    private long DeleteGatewayRows(TransactionCollection<TKey,TRecord> table,IEnumerable<TKey>? keys){
        var changed=this.GatewayChanged;
        return table.DeleteRows(keys,changed is null?null:row=>changed(row,null));
    }

    public override void Truncate(){
        if(this.database.TryWriteImplicitly(this,collection=>{collection.Truncate();return true;},out _)){return;}
        _=this.database.RunLegacyRowStatement(()=>{
            this.database.PrepareNativeTruncate<TRecord>(this.Name);
            ObjectDisposedException.ThrowIf(this.disposed,this);
            var overlay=this.database.GetTransactionOverlay(this,create:true)??throw new InvalidOperationException("The table requires a write transaction.");
            return this.TruncateLegacyRows(overlay);
        });
    }

    private long TruncateLegacyRows(TableTransactionOverlay<TKey,TRecord> overlay){
        var updateIndex=this.UpdateEqualityIndexes;
        if(updateIndex is null){return this.database.RemoveLegacyRows(overlay.Keys,overlay.Remove);}
        return this.database.RemoveLegacyRows(overlay.Keys,key=>{
            if(!overlay.TryGetValue(key,out var row)||!overlay.Remove(key)){return false;}
            updateIndex(row,null);
            return true;
        });
    }

    void IGatewayTruncatableTable.TruncateGatewayRows(Action prepare){
        if(this.database.TryGatewayVersionedCollection(this,true,out var rows)){
            var changed=this.GatewayChanged;
            rows.TruncateRows(prepare,changed is null?null:row=>changed(row,null));
            return;
        }
        _=this.database.RunLegacyRowStatement(()=>{
            var overlay=this.database.GetTransactionOverlay(this,create:true)??throw new InvalidOperationException("Truncate requires a Gateway write transaction.");
            var removed=this.TruncateLegacyRows(overlay);
            prepare();
            return removed;
        });
    }

    public override MergeResult Merge(TKey key,Func<TKey,TRecord> create,Func<TRecord,TRecord> update)=>
        this.database.InImplicitTransaction(()=>base.Merge(key,create,update));

    public override bool Contains(TRecord record){
        record=global::Seamless.Collections.StoredValue<TRecord>.Normalize(record);
        var key=this.keySelector(record);
        if(!this.TryGetValue(key,out var existing)){return false;}
        return this.database.ExecutionResources.Codecs.GetEqualityComparer<TRecord>().Equals(existing,record);
    }

    protected internal override TKey KeyOf(TRecord row)=>this.keySelector(row);
    protected internal override bool AreSameKey(TKey first,TKey second)=>this.KeysEqual(first,second);

    /// <summary>関係代入。取引の外なら、この1回の代入を1つの暗黙の取引で確定する。取引が開いている流れでは例外。</summary>
    internal override void Assign(Table<TKey,TRecord> value){
        ArgumentNullException.ThrowIfNull(value);ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.database.TryWriteImplicitly(this,collection=>{ApplyAssignment(collection,this,value);return true;},out _)){return;}
        ApplyAssignment(this,this,value);
    }

    internal bool DirectAdd(TKey key,TRecord record)=>
        this.rows.TryAdd(key,record) switch {
            global::Seamless.Collections.Tsavorite.TryAddResult.Success=>true,
            global::Seamless.Collections.Tsavorite.TryAddResult.KeyAlreadyExists=>false,
            global::Seamless.Collections.Tsavorite.TryAddResult.LogFull=>
                throw new OutOfMemoryException($"Table '{this.Name}' storage is full."),
            _=>throw new InvalidOperationException(),
        };

    internal void DirectSet(TKey key,TRecord record)=>this.rows[key]=record;
    internal bool DirectRemove(TKey key)=>this.rows.Remove(key);
    internal void DirectClear()=>this.rows.Clear();
    internal bool DirectTryGetValue(TKey key,out TRecord record)=>this.rows.TryGetValue(key,out record);
    internal long DirectLongCount=>this.rows.GetLongCount();
    // rows は、この読取に固定されたストア世代を参照する。件数不明時に再集計はしない。
    internal long? TryGetKnownRowCount()=>this.rows is global::Seamless.Execution.IQueryStorageSource source
        &&source.TryGetKnownRowCount(out var count)?count:null;
    internal (long Rows,ulong Residency)? 結合の入力条件を取得する()=>this.rows is global::Seamless.Execution.IQueryStorageSource source
        &&source.TryGetJoinStorageWorkload(out var count,out var residency)?(count,(ulong)residency):null;
    internal IEnumerable<KeyValuePair<TKey,TRecord>> DirectRows=>this.rows;
    internal TKey DirectKey(TRecord record)=>this.keySelector(record);

    public override IEnumerator<TRecord> GetEnumerator() {
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return implicitRows.GetEnumerator();}
        if(this.database.TryGatewayVersionedCollection(this,false,out var native)){return native.Rows.GetEnumerator();}
        var overlay=this.database.GetTransactionOverlay(this,create:false);
        if(overlay is not null){return overlay.Rows.GetEnumerator();}
        return this.database.StreamTableRows(()=>this.rows.Values.GetEnumerator());
    }

    internal void IterateForMigration<TStrategy>(ref TStrategy strategy)
        where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,TRecord>{
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){
            implicitRows.Rows.Iterate(ref strategy);
            return;
        }
        if(this.database.TryGatewayVersionedCollection(this,false,out var native)){
            native.Rows.Iterate(ref strategy);
            return;
        }
        using var iterator=this.GetEnumerator();
        while(iterator.MoveNext()&&TStrategy.Invoke(ref strategy,iterator.Current)){}
    }

    internal IEnumerable<TRecord> BindMigrationRows(){
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return implicitRows.BindMigrationRows();}
        if(this.database.TryBindGatewayMigrationRows<TKey,TRecord>(this.Name,out var native)){return native;}
        return this;
    }

    private IEnumerable<TKey> EnumerateKeys() {
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){foreach(var row in implicitRows){yield return this.keySelector(row);}yield break;}
        if(this.database.TryGatewayVersionedCollection(this,false,out var native)){foreach(var row in native.Rows){yield return this.keySelector(row);}yield break;}
        var overlay=this.database.GetTransactionOverlay(this,create:false);
        if(overlay is not null){
            foreach(var key in overlay.Keys){yield return key;}
            yield break;
        }
        using var iterator=this.database.Stream(()=>this.rows.Keys.GetEnumerator());
        while(iterator.MoveNext()){yield return iterator.Current;}
    }

    public void Dispose() {
        if(this.disposed) {
            return;
        }
        this.disposed=true;
        this.ReleaseRetiredStores();
        if(this.sharedFactory is not null){this.legacyRows?.Dispose();}
        this.ownedResources.Dispose();
    }
    // 開いていない表は、保存のときに手放す・取り直すものが無い。
    internal void ReleaseSharedHandle(){this.ReleaseRetiredStores();this.legacyRows?.Dispose();}
    internal void AcquireSharedHandle(){if(this.legacyRows is not null){this.rows=this.sharedFactory!();}}

    internal RetiredStore PrepareStoreSwitch(long revision)=>new(this.legacyRows??throw new InvalidOperationException("The source table is closed."),revision);
    internal void SwitchStore(RetiredStore retired,global::Seamless.Execution.IStoreComponent previous,
        global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> replacement,
        Func<global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord>> factory){
        lock(this.retirementGate){
            retired.Component=previous;
            retired.Previous=this.retiredStores;
            this.sharedFactory=factory;
            global::System.Threading.Volatile.Write(ref this.retiredStores,retired);
            global::System.Threading.Volatile.Write(ref this.legacyRows,replacement);
        }
    }

    internal void RetireStoresAfter(Task readers,long revision){
        lock(this.retirementGate){
            var previous=this.retirement;
            this.retirement=Task.Run(async()=>{
                try{await previous.ConfigureAwait(false);}
                finally{
                    await readers.ConfigureAwait(false);
                    this.ReleaseRetiredStores(revision);
                }
            });
        }
    }

    internal Task WaitForRetiredStores(){lock(this.retirementGate){return this.retirement;}}

    private void ReleaseRetiredStores(long through=long.MaxValue){
        RetiredStore? released;
        lock(this.retirementGate){
            RetiredStore? kept=null;
            released=this.retiredStores;
            while(released is not null&&released.Revision>through){kept=released;released=released.Previous;}
            if(kept is null){global::System.Threading.Volatile.Write(ref this.retiredStores,null);}
            else{kept.Previous=null;}
        }
        List<Exception>? errors=null;
        for(var retired=released;retired is not null;retired=retired.Previous){
            try{retired.Rows.Dispose();}catch(Exception error){(errors??=[]).Add(error);}
            try{retired.Component!.Dispose();}catch(Exception error){(errors??=[]).Add(error);}
        }
        if(errors is not null){throw new AggregateException("Unable to close one or more retired stores.",errors);}
    }

    internal sealed class RetiredStore(global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> rows,long revision){
        internal global::Seamless.Collections.Tsavorite.IDictionary<TKey,TRecord> Rows{get;}=rows;
        internal long Revision{get;}=revision;
        internal volatile RetiredStore? Previous;
        internal global::Seamless.Execution.IStoreComponent? Component{get;set;}
    }
}
