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
    private readonly IEqualityComparer<TKey> comparer;
    /// <summary>メモリー上の変更。一時ファイルへ退避した後と、RecordGraph の形で持つときは null。</summary>
    private TransactionChangeMap<TKey,DecodedEntry>? memoryChanges;
    /// <summary>古い順の保存点。退避した後は、位置だけを使う。</summary>
    private readonly List<UndoPoint> undoPoints=[];
    /// <summary>巻き戻した回数。列挙の途中の巻き戻しを見つける。</summary>
    private int rewinds;
    private readonly global::Seamless.Execution.ResourceReservation memory;
    private TransactionChangeSetSpill? spill;
    private bool disposed;
    private readonly record struct DecodedEntry(TransactionChange<TRecord> Change,long Size):ITransactionChangeValue{
        public long KeyBytes=>0;
        public long ChangeBytes=>this.Size;
        public void DisposeKey(){}
        public void DisposeChange(){}
    }
    public bool IsEmpty{
        get{
            this.Check();
            if(this.spill is{} spilled){return spilled.Position==0;}
            return this.UsesEncodedRecords?this.encodedChanges!.Count==0:this.memoryChanges!.Count==0;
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
        this.rewinds++;
    }

    /// <summary>保存点。中身は写さず、上書き前の値を変更集合の側に残す。</summary>
    internal sealed class UndoPoint(TransactionChangeSet<TKey,TRecord> owner):IDisposable{
        internal readonly TransactionChangeSet<TKey,TRecord> Owner=owner;
        /// <summary>一時ファイルの中の位置。退避するまでは使わない。</summary>
        internal long Position;
        public void Dispose()=>this.Owner.ReleaseUndoPoint(this);
    }
    private const long UndoPointBytes=64;
    /// <summary>今の中身へ戻れる保存点を作る。メモリーに収まっている間は、一時ファイルを使わない。</summary>
    internal UndoPoint CreateUndoPoint(){
        this.Check();
        this.memory.Resize(checked(this.memory.Bytes+UndoPointBytes));
        var point=new UndoPoint(this);
        if(this.spill is{} spilled){point.Position=spilled.Position;}
        this.memoryChanges?.OpenPoint();
        this.encodedChanges?.OpenPoint();
        this.undoPoints.Add(point);
        return point;
    }
    /// <summary>保存点の時点へ戻し、それより後の保存点をなくす。同じ保存点へ何度でも戻れる。</summary>
    internal void RollbackToUndoPoint(UndoPoint point){
        this.Check();
        var index=this.undoPoints.LastIndexOf(point);
        if(index<0){throw new InvalidOperationException("Invalid transaction savepoint.");}
        this.rewinds++;
        this.spill?.Rewind(point.Position);
        this.memoryChanges?.Rewind(index);
        this.encodedChanges?.Rewind(index);
        this.undoPoints.RemoveRange(index+1,this.undoPoints.Count-index-1);
        this.memory.Resize(this.RequiredMemory());
    }
    private void ReleaseUndoPoint(UndoPoint point){
        if(this.disposed){return;}
        var index=this.undoPoints.LastIndexOf(point);
        if(index<0){return;}
        this.memoryChanges?.ReleasePoint(index);
        this.encodedChanges?.ReleasePoint(index);
        this.undoPoints.RemoveAt(index);
        this.memory.Resize(this.RequiredMemory());
    }
    /// <summary>今の中身と、戻すための記録に要るメモリー。自分で予約を持つバッファは含まない。</summary>
    private long RequiredMemory(){
        var points=checked(this.undoPoints.Count*UndoPointBytes);
        if(this.memoryChanges is{} decoded){return checked(points+decoded.Bytes);}
        if(this.encodedChanges is{} encoded){return checked(points+EncodedMetadata(encoded.Count,encoded.RetainedCount));}
        return points;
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
        this.comparer=comparer;
        if(this.UsesEncodedRecords){this.encodedChanges=new(EncodedKeyComparer.Instance);}
        else{this.memoryChanges=new(comparer);}
        this.memory=resources.Budget.ReserveMemory(this.RequiredMemory());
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
        if(this.memoryChanges is{} changes){
            var index=changes.IndexOf(key);
            if(index<0){change=default;return false;}
            change=changes.At(index).Value.Change;
            return true;
        }
        using var encoded=this.resources.Encode(key);
        if(!this.spill!.TryGet(encoded.Memory.Span,out var offset)) {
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
        var changes=this.memoryChanges!;
        var index=changes.IndexOf(key);
        var next=checked(this.memory.Bytes+size);
        // 保存点のために残す値は、上書きの後もメモリーに居るので引かない。
        if(index>=0&&!changes.MustRetain(index)){next-=changes.At(index).Value.Size;}
        if(next>this.memoryLimit) {
            this.Spill();
            this.spill!.Set(encodedKey.Memory.Span,encodedChange.Memory.Span);
            return;
        }
        this.memory.Resize(next);
        if(index>=0){changes.Overwrite(index,new(change,size));}else{changes.Add(key,new(change,size));}
    }

    public IEnumerable<KeyValuePair<TKey,TransactionChange<TRecord>>> Enumerate() {
        this.Check();
        if(this.UsesEncodedRecords){foreach(var pair in this.EnumerateEncodedValues()){yield return pair;}yield break;}
        var rewinds=this.rewinds;
        var index=0;
        if(this.memoryChanges is{} changes){
            var count=changes.Count;
            while(this.memoryChanges is not null){
                if(index==count){yield break;}
                var pair=changes.At(index++);
                yield return new(pair.Key,pair.Value.Change);
                this.CheckEnumeration(rewinds,count);
            }
        }
        // 列挙の途中で退避しても、並びは変わらない。読み終えた分を飛ばして続ける。
        foreach(var entry in this.spill!.Entries(index)){
            var key=this.resources.Codecs.Get<TKey>().Decode(entry.Key.Memory.Span);
            yield return new(key,this.Decode(entry.Change.Memory.Span));
            this.CheckEnumeration(rewinds,null);
        }
    }
    /// <summary>列挙の途中で中身が巻き戻されたか、メモリー上の変更に行が増えたら止める。</summary>
    private void CheckEnumeration(int rewinds,int? count){
        this.Check();
        if(this.rewinds!=rewinds||count is{} expected&&(this.spill?.Count??this.memoryChanges?.Count??this.encodedChanges!.Count)!=expected){
            throw new InvalidOperationException("The transaction changes were modified during enumeration.");
        }
    }

    /// <summary>同じ資源予算内で、参照値も独立した保存点用の変更集合を作る。</summary>
    public TransactionChangeSet<TKey,TRecord> CreateSnapshot(){
        this.Check();
        if(this.UsesEncodedRecords){return this.SnapshotEncoded();}
        var snapshot=new TransactionChangeSet<TKey,TRecord>(this.resources,this.memoryLimit,this.comparer);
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
            void Reached(int index)=>this.undoPoints[index].Position=spilled.Position;
            if(this.encodedChanges is{} encodedChanges){
                encodedChanges.Replay((_,entry)=>spilled.Set(entry.Key.Memory.Span,entry.Change.Memory.Span),Reached);
                this.ReleaseEncodedMemory();
            }else{
                this.memoryChanges!.Replay((key,entry)=>{
                    using var encoded=this.Encode(entry.Change);
                    using var encodedKey=this.resources.Encode(key);
                    spilled.Set(encodedKey.Memory.Span,encoded.Memory.Span);
                },Reached);
                this.memoryChanges=null;
            }
            this.spill=spilled;
            this.memory.Resize(this.RequiredMemory());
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
        this.ReleaseEncodedMemory();
        this.memoryChanges=null;
        this.undoPoints.Clear();
        try{this.spill?.Dispose();}
        finally{try{this.memory.Dispose();}finally{this.resources.Release(this);}}
    }
}
