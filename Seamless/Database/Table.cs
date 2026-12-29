using Seamless.Collections.Persisted;
using Seamless.Collections.Tsavorite;
using Tsavorite.core;
namespace Seamless.Database;

/// <summary>
/// 宣言コンテナで行全体をキーとする表。読み取り、更新、列挙を所有するデータベースの取引へ接続する。
/// </summary>
public sealed class StoredTable<TRecord>:Table<TRecord>,
    global::Seamless.Collections.ISet<TRecord>,
    IDisposable,IGatewayTruncatableTable,IStoredTable
    where TRecord:notnull {
    private readonly DatabaseContainer database;
    TResult IStoredTable.Accept<TResult>(IStoredTableVisitor<TResult> visitor)=>FullRowDispatch<TRecord>.Current.Accept(this,visitor);
    internal DatabaseContainer Database=>this.database;
    internal Func<TRecord,TRecord>? GatewayNormalize{get;set;}
    internal Action<TRecord>? GatewayInserted{get;set;}
    internal Action<TRecord,TRecord>? GatewayCheckUpdate{get;set;}
    internal Action<TRecord,TRecord>? GatewayUpdated{get;set;}
    internal Action<IReadOnlyList<TRecord>,IReadOnlyList<TRecord>>? GatewayUpdateBatch{get;set;}
    internal Action<TRecord>? GatewayRemoved{get;set;}
    internal Action<DatabaseContainer.UnpublishedSnapshotBuilder,TRecord>? SeedEqualityIndexes{get;set;}
    internal Action<TRecord>? InsertEqualityIndexes{get;set;}
    internal Action<TRecord>? RemoveEqualityIndexes{get;set;}
    private CurrentRows? legacyRows;
    private CurrentRows rows{get=>this.legacyRows??throw new InvalidOperationException("Use the generated versioned transaction collection.");set=>this.legacyRows=value;}
    private readonly IDisposable? versionedOwner;
    private readonly Func<CurrentRows>? sharedFactory;

    internal sealed record CurrentRows(IEnumerable<TRecord> Items,Func<long> GetLongCount,Func<TRecord,bool> Add,
        Func<TRecord,bool> Contains,Func<TRecord,bool> Remove,Action Clear,Action Dispose,Func<TRecord,int> GetEncodedKeyLength);
    private bool disposed;
    internal StoredTable(DatabaseContainer database,IDisposable versionedOwner,string name){this.database=database;this.versionedOwner=versionedOwner;this.Name=name;}

    internal StoredTable(
        DatabaseContainer database,
        CurrentRows rows,string name,Func<CurrentRows> sharedFactory) {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        this.database=database;
        this.rows=rows;
        this.Name=name;
        this.sharedFactory=sharedFactory;
    }

    /// <summary>宣言プロパティ名。</summary>
    public string Name { get; }
    public override long LongCount {
        get {
            if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return global::System.Linq.Enumerable.LongCount(implicitRows);}
            if(this.database.TryGatewayVersionedCollection(this,false,out var nativeRows)){return global::System.Linq.Enumerable.LongCount(nativeRows);}
            var overlay=this.database.GetTransactionOverlay(this,create:false);
            if(overlay is not null){return overlay.LongCount;}
            return this.database.WithReadGate(()=>this.rows.GetLongCount());
        }
    }

    public long GetLongCount()=>this.LongCount;

    internal override bool Add(TRecord item) {
        if(this.database.TryWriteImplicitly(this,collection=>collection.Add(item),out var implicitAdded)){return implicitAdded;}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            item=this.NormalizeGatewayRow(item);
            var added=native.Add(item);
            if(added){this.OnGatewayInserted(item);}
            return added;
        }
        item=this.NormalizeGatewayRow(item);
        if(this.database.TryInsertLegacy(this.Name,[item],this.InsertLegacy,false,out var inserted)){return inserted!=0;}
        return this.InsertLegacy(item);
    }

    private bool InsertLegacy(TRecord item){
        this.database.CheckTableRow(this.Name,item);
        var overlay=this.database.GetTransactionOverlay(this,create:true);
        if(overlay is not null){
            var added=overlay.Add(item);
            if(added){
                this.OnGatewayInserted(item);
                if(this.GatewayNormalize is not null){this.CaptureNormalizedLegacyWrite(item,null);}
            }
            return added;
        }
        this.CheckNativeInlineKey(item);
        return this.database.WithWriteGate(()=>this.rows.Add(item));
    }

    internal void CheckNativeInlineKey(TRecord key){
        if(this.database.Options.GatewayProfile is not null||this.legacyRows is not{} rows){return;}
        var length=rows.GetEncodedKeyLength(key);
        if(length>RecordDataHeader.MaximumInlineKeySize){
            throw new InvalidOperationException($"The encoded key for '{this.Name}' requires {length} bytes. The storage format can hold up to {RecordDataHeader.MaximumInlineKeySize} bytes.");
        }
    }

    internal override int AddRange(IEnumerable<TRecord> rows){
        ArgumentNullException.ThrowIfNull(rows);
        if(this.database.TryWriteImplicitly(this,collection=>collection.AddRange(rows),out var added)){return added;}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        rows=this.NormalizeGatewayRows(rows);
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            return checked((int)native.InsertRangeCore(rows,this.GatewayInsertCallback,true,false));
        }
        _=this.database.TryInsertLegacy(this.Name,rows,this.InsertLegacy,true,out var legacyAdded);
        return legacyAdded;
    }

    public override long InsertRange(IEnumerable<TRecord> rows)=>this.InsertRange(rows,null);

    internal long InsertRange(IEnumerable<TRecord> rows,Action<TRecord>? capture,bool notify=true){
        ArgumentNullException.ThrowIfNull(rows);
        if(this.database.TryWriteImplicitly(this,collection=>collection.InsertRangeCore(rows,capture,notify,true,notify),out var inserted)){return inserted;}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        rows=this.NormalizeGatewayRows(rows);
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){return native.InsertRangeCore(rows,this.GatewayInsertCallback+capture,notify,true,notify);}
        return this.database.InsertLegacyStrict(this.Name,rows,capture is null?this.InsertLegacy:InsertAndCapture,static row=>row,notify);

        bool InsertAndCapture(TRecord row){
            if(!this.InsertLegacy(row)){return false;}
            capture!(row);
            return true;
        }
    }

    public override long DeleteRange([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRecord> keys){
        ArgumentNullException.ThrowIfNull(keys);
        if(this.database.TryWriteImplicitly(this,collection=>collection.DeleteRange(keys),out var deleted)){return deleted;}
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){return native.DeleteRows(keys,this.GatewayRemoved,this.RemoveEqualityIndexes);}
        return this.DeleteLegacyRows(keys);
    }

    public override long DeleteAll(){
        if(this.database.TryWriteImplicitly(this,collection=>collection.DeleteAll(),out var deleted)){return deleted;}
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){return native.DeleteRows(null,this.GatewayRemoved,this.RemoveEqualityIndexes);}
        return this.DeleteLegacyRows(this);
    }

    private long DeleteLegacyRows(IEnumerable<TRecord> keys)=>
        this.database.DeleteLegacyBatch(this.Name,global::Seamless.Collections.StoredValue<TRecord>.NormalizeStructs(keys),row=>(this.Contains(row),row),this.Remove);

    public override void Truncate(){
        if(this.database.TryWriteImplicitly(this,collection=>{collection.Truncate();return true;},out _)){return;}
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            var prepare=native.CheckTruncate??throw new InvalidOperationException("Truncate requires a declared table.");
            native.TruncateRows(prepare,this.RemoveEqualityIndexes);
            return;
        }
        this.TruncateLegacy(()=>this.database.PrepareNativeTruncate<TRecord>(this.Name),null);
    }

    void IGatewayTruncatableTable.TruncateGatewayRows(Action prepare){
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){native.TruncateRows(prepare,this.RemoveEqualityIndexes);return;}
        this.TruncateLegacy(null,prepare);
    }

    private void TruncateLegacy(Action? before,Action? after)=>_=this.database.RunLegacyRowStatement(()=>{
        before?.Invoke();
        ObjectDisposedException.ThrowIf(this.disposed,this);
        var overlay=this.database.GetTransactionOverlay(this,create:true)??throw new InvalidOperationException("The table requires a write transaction.");
        var count=this.database.RemoveLegacyRows(overlay.Rows,row=>{
            var removed=overlay.Remove(row);
            if(removed){this.RemoveEqualityIndexes?.Invoke(row);}
            return removed;
        });
        after?.Invoke();
        return count;
    });

    public override long UpdateRange([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TRecord> keys,Func<TRecord,TRecord> updater)=>this.UpdateRange(keys,updater,null);

    internal long UpdateRange(IEnumerable<TRecord> keys,Func<TRecord,TRecord> updater,Action<TRecord,TRecord>? capture,bool notifyAfterWrite=true){
        ArgumentNullException.ThrowIfNull(updater);
        if(this.database.TryWriteImplicitly(this,collection=>collection.UpdateRangeCore(keys,updater,null,capture,notifyAfterWrite),out var updated)){return updated;}
        var batch=this.GatewayUpdateBatch;
        var notify=(batch is null?this.GatewayUpdated:null)+capture;
        if(this.GatewayNormalize is not null||this.GatewayCheckUpdate is not null||this.database.Options.GatewayProfile is not null){
            var update=updater;
            updater=row=>this.PrepareGatewayUpdate(row,update(row));
        }
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            Action<TRecord,bool>? updateIndex=this.InsertEqualityIndexes is null?null:this.UpdateEqualityIndex;
            return native.UpdateRangeCore(keys,updater,updateIndex,notify,notifyAfterWrite,batch);
        }
        return this.database.RunLegacyRowStatement<long>(()=>{
            ObjectDisposedException.ThrowIf(this.disposed,this);
            var overlay=this.database.GetTransactionOverlay(this,create:true)??throw new InvalidOperationException("The table requires a write transaction.");
            using var resources=this.database.ExecutionResources.CreateChild();
            var comparer=resources.Codecs.GetEqualityComparer<TRecord>();
            using var original=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
            using var updated=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<TRecord>(resources);
            this.PlanUpdates(resources,keys,updater,comparer,row=>this.database.CheckTableRow(this.Name,row),original,updated);
            foreach(var key in this.ReplacedKeys(original,updated,comparer)){overlay.Remove(key);}
            foreach(var row in updated){overlay.Add(row);}
            if(this.RemoveEqualityIndexes is{} removeIndex){
                foreach(var row in original){removeIndex(row);}
                foreach(var row in updated){this.InsertEqualityIndexes!(row);}
            }
            batch?.Invoke(original,updated);
            if(notify is{} onUpdated){
                using var previous=original.GetEnumerator();
                foreach(var row in updated){
                    if(!previous.MoveNext()){throw new InvalidOperationException("The update plan lost an original row.");}
                    onUpdated(previous.Current,row);
                }
            }
            if(notifyAfterWrite){this.database.NotifyLegacyUpdate(this.Name,updated,original);}
            return updated.LongCount;
        });
    }

    internal void NotifyMergedRows(ScopedBufferedSequence<TRecord> updated,ScopedBufferedSequence<TRecord> previous,IReadOnlyList<TRecord> inserted){
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            native.NotifyMergedRows(updated,previous,inserted);
            return;
        }
        if(updated.Count>0){this.database.NotifyLegacyUpdate(this.Name,updated,previous);}
        updated.Dispose();
        previous.Dispose();
        if(inserted.Count>0){this.database.ConnectLegacyAfter(global::System.Data.StatementType.Insert,this.database.TableAfterInsert<TRecord>(this.Name))?.Invoke(new RowChanges<TRecord>(inserted));}
    }

    public override bool Replace(TRecord previousKey,TRecord row){
        if(this.database.TryWriteImplicitly(this,collection=>collection.Replace(previousKey,row),out var replaced)){return replaced;}
        previousKey=global::Seamless.Collections.StoredValue<TRecord>.NormalizeStruct(previousKey);
        if(this.GatewayNormalize is null&&this.GatewayCheckUpdate is null&&this.GatewayUpdated is null&&this.InsertEqualityIndexes is null&&
            this.database.Options.GatewayProfile is null){
            return this.database.TryGatewayVersionedCollection(this,true,out var unnormalized)
                ?unnormalized.Replace(previousKey,row):base.Replace(previousKey,row);
        }
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            if(!native.TryGetValue(previousKey,out var previous)){return false;}
            var next=this.PrepareGatewayUpdate(previous,row);
            return this.GatewayUpdated is not null||this.InsertEqualityIndexes is not null
                ?native.ReplaceWithCallback(previousKey,next,this.OnGatewayUpdated)
                :native.Replace(previousKey,next);
        }
        return this.database.RunLegacyRowStatement(()=>{
            ObjectDisposedException.ThrowIf(this.disposed,this);
            var overlay=this.database.GetTransactionOverlay(this,create:true)??throw new InvalidOperationException("The table requires a write transaction.");
            if(!overlay.Contains(previousKey)){return false;}
            var next=this.PrepareGatewayUpdate(previousKey,row);
            this.database.CheckTableRow(this.Name,next);
            if(!this.AreSameKey(previousKey,next)){
                if(overlay.Contains(next)){return false;}
                overlay.Remove(previousKey);
                if(!overlay.Add(next)){throw new PrimaryKeyViolationException(next,"The replacement row already exists.");}
            }
            this.OnGatewayUpdated(previousKey,next);
            this.database.NotifyLegacyUpdate(this.Name,new[]{next},new[]{previousKey});
            if(this.GatewayNormalize is not null){this.CaptureNormalizedLegacyWrite(next,previousKey);}
            return true;
        });
    }
    private TRecord PrepareGatewayUpdate(TRecord previous,TRecord next){
        next=this.NormalizeGatewayRow(next);
        this.GatewayCheckUpdate?.Invoke(previous,next);
        return next;
    }

    private Action<TRecord>? GatewayInsertCallback=>this.InsertEqualityIndexes is null?this.GatewayInserted:this.OnGatewayInserted;
    private void OnGatewayInserted(TRecord row){
        this.InsertEqualityIndexes?.Invoke(row);
        this.GatewayInserted?.Invoke(row);
    }
    private void OnGatewayUpdated(TRecord before,TRecord after){
        this.RemoveEqualityIndexes?.Invoke(before);
        this.InsertEqualityIndexes?.Invoke(after);
        this.GatewayUpdated?.Invoke(before,after);
    }
    private void UpdateEqualityIndex(TRecord row,bool inserted){
        if(inserted){this.InsertEqualityIndexes!(row);}
        else{this.RemoveEqualityIndexes!(row);}
    }

    private void CaptureNormalizedLegacyWrite(TRecord inserted,object? deleted)=>
        SqlServer.SqlServerImportedAfterTriggers.CaptureLegacyGatewayRow(this.database,this.Name,inserted,deleted);

    private TRecord NormalizeGatewayRow(TRecord row){
        if(this.GatewayNormalize is{} normalize){row=normalize(row);}
        // 計算列を入れた後にそろえ、検査、副索引、トリガーにも同じ値を渡す
        row=global::Seamless.Collections.StoredValue<TRecord>.NormalizeStruct(row);
        this.database.CheckGatewayInlineKey(this.Name,row);
        return row;
    }

    private IEnumerable<TRecord> NormalizeGatewayRows(IEnumerable<TRecord> rows)=>
        this.GatewayNormalize is not null||this.database.Options.GatewayProfile is not null
            ?global::System.Linq.Enumerable.Select(rows,this.NormalizeGatewayRow):global::Seamless.Collections.StoredValue<TRecord>.NormalizeStructs(rows);

    public override MergeResult Merge(TRecord key,Func<TRecord,TRecord> create,Func<TRecord,TRecord> update)=>
        this.database.InImplicitTransaction(()=>base.Merge(key,create,update));

    internal override bool Remove(TRecord item)=>this.Remove(item,hasGatewaySavepoint:false);
    internal bool RemoveGatewayRelationRow(TRecord item)=>this.Remove(item,hasGatewaySavepoint:true);

    private bool Remove(TRecord item,bool hasGatewaySavepoint){
        if(this.database.TryWriteImplicitly(this,collection=>collection.Remove(item),out var implicitRemoved)){return implicitRemoved;}
        ObjectDisposedException.ThrowIf(this.disposed,this);
        item=global::Seamless.Collections.StoredValue<TRecord>.NormalizeStruct(item);
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){
            if(!hasGatewaySavepoint&&(this.GatewayRemoved is not null||this.RemoveEqualityIndexes is not null)){
                return native.DeleteRows([item],this.GatewayRemoved,this.RemoveEqualityIndexes)!=0;
            }
            var removed=native.Remove(item);
            if(removed&&hasGatewaySavepoint){this.NotifyGatewayRemoval(item);}
            return removed;
        }
        var overlay=this.database.GetTransactionOverlay(this,create:true);
        if(overlay is not null){
            var removed=overlay.Remove(item);
            if(removed){this.NotifyGatewayRemoval(item);}
            return removed;
        }
        return this.database.WithWriteGate(()=>this.rows.Remove(item));
    }

    private void NotifyGatewayRemoval(TRecord item){
        this.RemoveEqualityIndexes?.Invoke(item);
        this.GatewayRemoved?.Invoke(item);
    }

    public override bool Contains(TRecord item) {
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return implicitRows.ContainsKey(item);}
        if(this.database.TryGatewayVersionedCollection(this,false,out var native)){return native.ContainsKey(item);}
        var overlay=this.database.GetTransactionOverlay(this,create:false);
        if(overlay is not null){return overlay.Contains(item);}
        return this.database.WithReadGate(()=>this.rows.Contains(item));
    }

    /// <summary>関係代入。取引の外なら、この1回の代入を1つの暗黙の取引で確定する。取引が開いている流れでは例外。</summary>
    internal override void Assign(Table<TRecord,TRecord> value){
        ArgumentNullException.ThrowIfNull(value);ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.database.TryWriteImplicitly(this,collection=>{ApplyAssignment(collection,this,value);return true;},out _)){return;}
        if(this.database.TryGatewayVersionedCollection(this,true,out var native)){ApplyAssignment(native,this,value);return;}
        ApplyAssignment(this,this,value);
    }
    public bool IsSubsetOf(IEnumerable<TRecord> other)=>this.database.WithReadGate(()=>this.IsSubsetOfCore(other,proper:false));
    public bool IsSupersetOf(IEnumerable<TRecord> other)=>this.database.WithReadGate(()=>this.IsSupersetOfCore(other,proper:false));
    public bool IsProperSubsetOf(IEnumerable<TRecord> other)=>this.database.WithReadGate(()=>this.IsSubsetOfCore(other,proper:true));
    public bool IsProperSupersetOf(IEnumerable<TRecord> other)=>this.database.WithReadGate(()=>this.IsSupersetOfCore(other,proper:true));
    public bool Overlaps(IEnumerable<TRecord> other)=>this.database.WithReadGate(()=>{
        ArgumentNullException.ThrowIfNull(other);
        foreach(var item in other){if(this.Contains(item)){return true;}}
        return false;
    });
    public bool SetEquals(IEnumerable<TRecord> other)=>this.database.WithReadGate(()=>{
        ArgumentNullException.ThrowIfNull(other);
        var set=other as global::System.Collections.Generic.ISet<TRecord>??new global::System.Collections.Generic.HashSet<TRecord>(other);
        return this.LongCount==set.Count&&this.IsSubsetOfCore(set,proper:false);
    });

    public override IEnumerator<TRecord> GetEnumerator() {
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return implicitRows.GetEnumerator();}
        if(this.database.TryGatewayVersionedCollection(this,false,out var native)){return native.Rows.GetEnumerator();}
        var overlay=this.database.GetTransactionOverlay(this,create:false);
        if(overlay is not null){return overlay.Rows.GetEnumerator();}
        return this.database.StreamTableRows(()=>this.rows.Items.GetEnumerator());
    }

    internal IEnumerable<TRecord> BindMigrationRows(){
        if(this.database.TryGetImplicitCollection(this,out var implicitRows)){return implicitRows.BindMigrationRows();}
        if(this.database.TryBindGatewayMigrationRows<TRecord,TRecord>(this.Name,out var native)){return native;}
        return this;
    }

    global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();

    internal long DirectLongCount=>this.rows.GetLongCount();
    internal IEnumerable<TRecord> DirectRows=>this.rows.Items;
    internal bool DirectContains(TRecord item)=>this.rows.Contains(item);
    internal bool DirectAdd(TRecord item)=>this.rows.Add(item);
    internal bool DirectRemove(TRecord item)=>this.rows.Remove(item);
    internal void DirectClear()=>this.rows.Clear();
    internal void ReleaseSharedHandle()=>this.rows.Dispose();
    internal void AcquireSharedHandle(){this.rows=this.sharedFactory!();}

    private bool IsSubsetOfCore(IEnumerable<TRecord> other,bool proper) {
        ArgumentNullException.ThrowIfNull(other);
        var set=other as global::System.Collections.Generic.ISet<TRecord>??new global::System.Collections.Generic.HashSet<TRecord>(other);
        if(proper&&this.LongCount>=set.Count){return false;}
        if(!proper&&this.LongCount>set.Count){return false;}
        foreach(var item in this){if(!set.Contains(item)){return false;}}
        return true;
    }

    private bool IsSupersetOfCore(IEnumerable<TRecord> other,bool proper) {
        ArgumentNullException.ThrowIfNull(other);
        var set=other as global::System.Collections.Generic.ISet<TRecord>??new global::System.Collections.Generic.HashSet<TRecord>(other);
        if(proper&&this.LongCount<=set.Count){return false;}
        if(!proper&&this.LongCount<set.Count){return false;}
        foreach(var item in set){if(!this.Contains(item)){return false;}}
        return true;
    }

    public void Dispose() {
        if(this.disposed){return;}
        this.disposed=true;
        if(this.versionedOwner is not null){this.versionedOwner.Dispose();}else{this.rows.Dispose();}
    }
}
