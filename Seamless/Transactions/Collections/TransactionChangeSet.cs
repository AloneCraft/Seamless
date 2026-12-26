using System;
using System.Collections.Generic;
using System.IO;
namespace Seamless.Transactions.Collections;
public readonly record struct TransactionChange<TRecord>(bool Deleted,TRecord Record);

/// <summary>
/// トランザクション変更を小さいDictionaryから一時バイト索引へ退避する変更集合。
/// 退避値は世代のcodecのバイト列で保持し、変更集合自体はトランザクション終了時に破棄する。
/// </summary>
public sealed partial class TransactionChangeSet<TKey,TRecord>:IDisposable
    where TKey:notnull {
    private readonly global::Seamless.Execution.ExecutionScope resources;
    private readonly long memoryLimit;
    private readonly Dictionary<TKey,TransactionChange<TRecord>> memoryChanges;
    private readonly Dictionary<TKey,long> memorySizes;
    private readonly global::Seamless.Execution.ResourceReservation memory;
    private TransactionChangeSetSpill? spill;
    private bool disposed;
    public bool IsEmpty{
        get{
            this.Check();
            if(this.spill is{} spilled){return spilled.Position==0;}
            return this.UsesEncodedRecords?this.encodedChanges!.Count==0:this.memoryChanges.Count==0;
        }
    }

    public sealed class HistoryPoint:IDisposable{
        internal readonly TransactionChangeSet<TKey,TRecord> Owner;
        private readonly global::Seamless.Execution.ResourceReservation reservation;
        public long Position{get;}
        internal bool IsDisposed;
        internal HistoryPoint(TransactionChangeSet<TKey,TRecord> owner){
            this.Owner=owner;this.Position=owner.spill!.Position;this.reservation=owner.resources.Budget.ReserveMemory(64);
        }
        public void Dispose(){if(this.IsDisposed){return;}this.IsDisposed=true;this.reservation.Dispose();}
    }

    /// <summary>Retains an undo position. The existing row payload is spilled once and shared by all positions.</summary>
    public HistoryPoint CreateHistoryPoint(){
        this.Check();this.Spill();return new HistoryPoint(this);
    }
    public void RollbackToHistoryPoint(HistoryPoint point){
        this.Check();if(point.IsDisposed||!ReferenceEquals(point.Owner,this)){throw new InvalidOperationException("Invalid transaction savepoint.");}
        this.spill!.Rewind(point.Position);
    }

    public TransactionChangeSet(global::Seamless.Execution.ExecutionScope resources,long memoryLimit):this(resources,memoryLimit,null){}
    public TransactionChangeSet(global::Seamless.Execution.ExecutionScope resources,long memoryLimit,IEqualityComparer<TKey>? comparer) {
        this.resources=resources;
        this.memoryLimit=memoryLimit;
        var fixedComparer=resources.Codecs.GetEqualityComparer<TKey>();
        if(resources.Codecs.UsesRecordGraphSerialization&&comparer is not null&&!ReferenceEquals(comparer,fixedComparer)){throw new ArgumentException("Record graph keys use their fixed type contract.",nameof(comparer));}
        comparer??=fixedComparer;
        resources.Codecs.Get<TKey>();
        resources.Codecs.Get<TRecord>();
        this.UsesEncodedRecords=resources.Codecs.UsesRecordGraphSerialization;
        this.memoryChanges=null!;this.memorySizes=null!;
        if(this.UsesEncodedRecords){this.encodedChanges=new(EncodedKeyComparer.Instance);}
        else{this.memoryChanges=new(comparer);this.memorySizes=new(comparer);}
        var baseline=0L;if(this.UsesEncodedRecords){baseline=256;}
        this.memory=resources.Budget.ReserveMemory(baseline);
        try{resources.Own(this);}catch{this.memory.Dispose();throw;}
    }

    public bool TryGetValue(TKey key,out TransactionChange<TRecord> change) {
        if(this.UsesEncodedRecords){return this.TryGetNormalized(key,out change);}
        return this.TryGetNormalized(global::Seamless.Collections.StoredValue<TKey>.Normalize(key),out change);
    }
    /// <summary>もうそろえてあるキーで引く。RecordGraph の変換は自分でそろえるので、そのまま渡してよい。</summary>
    internal bool TryGetNormalized(TKey key,out TransactionChange<TRecord> change) {
        this.Check();
        if(this.UsesEncodedRecords){return this.TryReadEncoded(key,out change);}
        if(this.spill is null){return this.memoryChanges.TryGetValue(key,out change);}
        using var encoded=this.resources.Encode(key);
        if(!this.spill.TryGet(encoded.Memory.Span,out var offset)) {
            change=default;
            return false;
        }
        change=this.ReadChange(offset);
        return true;
    }

    public void Set(TKey key,TransactionChange<TRecord> change) {
        this.Check();
        if(this.UsesEncodedRecords){this.SetEncoded(key,change);return;}
        // 途中経過も WAL も、等しい値を同じバイトにする。RecordGraph の変換は自分でそろえる
        key=global::Seamless.Collections.StoredValue<TKey>.Normalize(key);
        if(!change.Deleted){change=new(false,global::Seamless.Collections.StoredValue<TRecord>.Normalize(change.Record));}
        using var encodedChange=this.Encode(change);
        using var encodedKey=this.resources.Encode(key);
        if(this.spill is{} spilled) {
            spilled.Set(encodedKey.Memory.Span,encodedChange.Memory.Span);
            return;
        }
        var size=checked(96L+4L*encodedKey.Memory.Length+4L*encodedChange.Memory.Length);
        var previous=0L;
        this.memorySizes.TryGetValue(key,out previous);
        var next=checked(this.memory.Bytes-previous+size);
        if(next>this.memoryLimit) {
            this.Spill();
            this.spill!.Set(encodedKey.Memory.Span,encodedChange.Memory.Span);
            return;
        }
        this.memory.Resize(next);
        this.memoryChanges[key]=change;
        this.memorySizes[key]=size;
    }

    public IEnumerable<KeyValuePair<TKey,TransactionChange<TRecord>>> Enumerate() {
        this.Check();
        if(this.UsesEncodedRecords){foreach(var pair in this.EnumerateEncodedValues()){yield return pair;}yield break;}
        if(this.spill is{} spilled){
            foreach(var entry in spilled.Entries()){
                var key=this.resources.Codecs.Get<TKey>().Decode(entry.Key.Memory.Span);
                yield return new(key,this.Decode(entry.Change.Memory.Span));
            }
            yield break;
        }
        foreach(var change in this.memoryChanges){yield return change;}
    }

    /// <summary>同じ資源予算内で、参照値も独立した保存点用の変更集合を作る。</summary>
    public TransactionChangeSet<TKey,TRecord> CreateSnapshot(){
        this.Check();
        if(this.UsesEncodedRecords){return this.SnapshotEncoded();}
        var snapshot=new TransactionChangeSet<TKey,TRecord>(this.resources,this.memoryLimit,this.memoryChanges.Comparer);
        try{
            foreach(var pair in this.Enumerate()){
                using var keyBytes=this.resources.Encode(pair.Key);
                var key=this.resources.Codecs.Get<TKey>().Decode(keyBytes.Memory.Span);
                var change=pair.Value;
                if(!change.Deleted){using var rowBytes=this.resources.Encode(change.Record);change=new(false,this.resources.Codecs.Get<TRecord>().Decode(rowBytes.Memory.Span));}
                snapshot.Set(key,change);
            }
            return snapshot;
        }catch{snapshot.Dispose();throw;}
    }

    private void Spill() {
        if(this.spill is not null){return;}
        var spilled=new TransactionChangeSetSpill(this.resources);
        try {
            if(this.UsesEncodedRecords){
                foreach(var pair in this.encodedChanges!.Values){spilled.Set(pair.Key.Memory.Span,pair.Change.Memory.Span);}
                this.ReleaseEncodedMemory();
            }else{
                foreach(var pair in this.memoryChanges){
                    using var encoded=this.Encode(pair.Value);
                    using var key=this.resources.Encode(pair.Key);
                    spilled.Set(key.Memory.Span,encoded.Memory.Span);
                }
                this.memoryChanges.Clear();this.memorySizes.Clear();
            }
            this.memory.Resize(0);
            this.spill=spilled;
        }catch{spilled.Dispose();throw;}
    }

    private TransactionChange<TRecord> ReadChange(long offset) {
        using var buffer=this.spill!.ReadValue(offset);
        return this.Decode(buffer.Memory.Span);
    }

    private void ValidateSingleElement(int length) {
        var requested=checked((long)length+96);
        if(requested>this.resources.Budget.MemoryLimitBytes) {
            throw new global::Seamless.Execution.ResourceLimitException(global::Seamless.Execution.ResourceLimitKind.SingleElement,requested,this.resources.Budget.MemoryLimitBytes);
        }
    }

    private global::Seamless.Execution.OwnedBuffer Encode(TransactionChange<TRecord> change) {
        var length=1;
        if(!change.Deleted){length=checked(this.resources.Codecs.Get<TRecord>().GetEncodedLength(change.Record)+1);}
        this.ValidateSingleElement(length);
        var buffer=this.resources.Rent(length);
        try{
            buffer.Memory.Span[0]=change.Deleted?(byte)1:(byte)0;
            if(!change.Deleted){this.resources.Codecs.Get<TRecord>().Encode(change.Record,buffer.Memory.Span[1..]);}
            return buffer;
        }catch{buffer.Dispose();throw;}
    }

    private TransactionChange<TRecord> Decode(ReadOnlySpan<byte> bytes) {
        if(bytes.Length==0){throw new InvalidDataException("The transaction spill store contains an empty change.");}
        if(bytes[0]!=0){return new(true,default!);}
        return new(false,this.resources.Codecs.Get<TRecord>().Decode(bytes[1..])!);
    }

    private void Check(){ObjectDisposedException.ThrowIf(this.disposed,this);this.resources.ThrowIfUnavailable();}

    public void Dispose() {
        if(this.disposed){return;}
        this.disposed=true;
        if(this.UsesEncodedRecords){this.ReleaseEncodedMemory();}
        else{this.memoryChanges.Clear();this.memorySizes.Clear();}
        try{this.spill?.Dispose();}
        finally{try{this.memory.Dispose();}finally{this.resources.Release(this);}}
    }
}
