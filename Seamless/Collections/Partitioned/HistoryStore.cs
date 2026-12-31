using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Seamless.Collections.Iteration;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;

/// <summary>ある確定番号の1行。消した行は <see cref="Deleted"/> が true で、<see cref="Row"/> は空。</summary>
public readonly record struct HistoryRecord(byte[] Key,byte[] Row,long CommitVersion,bool Deleted);

/// <summary>1件ずつ受け取る側。false を返すと打ち切る。</summary>
public interface IHistoryStrategy<TSelf> where TSelf:struct,IHistoryStrategy<TSelf>{
    static abstract bool Invoke(ref TSelf self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long commitVersion,bool deleted);
}

/// <summary>
/// 過去の時点を読める辞書。キーの最新の行と、置き換えられた古い行を、2つの退避できる表に持つ。
/// 版は確定番号でたどる。足す操作は1つずつ行い、読むのは何人でもよい。古い行は <see cref="Reclaim"/> でまとめて捨てる。
/// 保存するのは最新の行と、いちばん大きい確定番号だけ。開き直すと、古い版はない。
/// </summary>
public sealed class HistoryStore{
    private const int ValueHeader=17;
    private readonly RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,CodecRow<byte[],byte[],RawBytes,RawBytes>,RangeLock> latest;
    private readonly RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,CodecRow<byte[],byte[],RawBytes,RawBytes>,RangeLock> old;
    /// <summary>行の版ごとの、削除した確定番号。キーは <see cref="OldKey"/> と同じ。版ごとに1回しか書かないので、読み手は途中の値を見ない。</summary>
    private readonly RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,CodecRow<byte[],byte[],RawBytes,RawBytes>,RangeLock>? deletions;
    private readonly StoredRow<byte[],byte[],KeyValuePair<byte[],byte[]>,CodecRow<byte[],byte[],RawBytes,RawBytes>> peek=new();
    /// <summary>削除の番号が1つでもあるか。番号を書く前に立てる。</summary>
    private volatile bool hasDeletions;
    private readonly ResourceBudget budget;
    private readonly object writes=new();
    private long maximumCommittedVersion;

    private HistoryStore(global::Seamless.Execution.Store store,string name,string schemaIdentity,int pageBytes){
        this.SchemaIdentity=schemaIdentity;
        this.PageBytes=pageBytes;
        this.Kind=store.Kind;
        this.budget=store.Budget;
        string? directory=null;
        string? oldDirectory=null;
        var isSaved=false;
        if(store.Kind!=StoreKind.Memory){
            isSaved=store.TryGetSavedState(name,out _);
            directory=store.GetComponentDirectory(name,isSaved);
            oldDirectory=store.GetComponentDirectory(name+"-old-versions",false);
        }else{
        }
        this.latest=new(name,store.Budget,directory,store,0,PrefetchMode.Auto,new());
        try{
            this.old=new(name+"-old-versions",store.Budget,oldDirectory,store,0,PrefetchMode.Auto,new());
            if(Trial.Watches){
                Trial.Usage.Add(()=>$"DB全体 {store.Budget.MemoryBytes>>20} MB / 最新の行 {this.latest.Count} 件 {this.latest.HeldMemoryForTrial>>20} MB / 古い版 {this.old.Count} 件 {this.old.HeldMemoryForTrial>>20} MB");
            }else{
            }
            if(Trial.NumbersDeletions){
                string? deletionDirectory=null;
                if(store.Kind!=StoreKind.Memory){
                    deletionDirectory=store.GetComponentDirectory(name+"-deletions",store.TryGetSavedState(name+"-deletions",out _));
                }else{
                }
                this.deletions=new(name+"-deletions",store.Budget,deletionDirectory,store,0,PrefetchMode.Auto,new());
            }else{
            }
        }catch{
            this.latest.Dispose();
            this.old?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// ストアに辞書を作る。同じ名前で保存してあれば、保存した最新の行から始まる。行の形が保存したときと違えば、ファイルを変えずに例外になる。
    /// </summary>
    internal static HistoryStore Create(global::Seamless.Execution.Store store,string name,string schemaIdentity,int pageBytes){
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageBytes);
        var history=new HistoryStore(store,name,schemaIdentity,pageBytes);
        try{
            store.Register(history.latest);
            if(history.deletions is not null){
                store.Register(history.deletions);
                history.hasDeletions=history.deletions.Count!=0;
            }else{
            }
            store.Register(new Mark(history,name+"-version"));
            if(store.Kind==StoreKind.Persistent){
                history.latest.DeleteLeftovers();
                history.old.DeleteLeftovers();
                history.deletions?.DeleteLeftovers();
            }else{
            }
        }catch{
            history.latest.Dispose();
            history.old.Dispose();
            history.deletions?.Dispose();
            throw;
        }
        return history;
    }

    public string SchemaIdentity{get;}
    public StoreKind Kind{get;}
    public long PageBytes{get;}
    public long MaximumCommittedVersion=>Interlocked.Read(ref this.maximumCommittedVersion);
    public bool HasRecoveredCheckpoint{get;private set;}
    /// <summary>最新の行の件数。消した行も含む。</summary>
    internal long LatestCount=>this.latest.Count;

    private static byte[] OldKey(ReadOnlySpan<byte> key,long version){
        var combined=new byte[checked(key.Length+8)];
        key.CopyTo(combined);
        BinaryPrimitives.WriteInt64LittleEndian(combined.AsSpan(key.Length),version);
        return combined;
    }
    private static byte[] EncodeValue(ReadOnlySpan<byte> row,long version,long previous,bool deleted){
        var value=new byte[checked(ValueHeader+row.Length)];
        BinaryPrimitives.WriteInt64LittleEndian(value,version);
        BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(8),previous);
        if(deleted){
            value[16]=1;
        }else{
        }
        row.CopyTo(value.AsSpan(ValueHeader));
        return value;
    }
    private static (long Version,long Previous,bool Deleted) Header(ReadOnlySpan<byte> value){
        if(value.Length<ValueHeader||value[16]>1){
            throw new InvalidDataException("The versioned row format is invalid.");
        }else{
        }
        var version=BinaryPrimitives.ReadInt64LittleEndian(value);
        if(version<0){
            throw new InvalidDataException("The committed version is invalid.");
        }else{
        }
        return (version,BinaryPrimitives.ReadInt64LittleEndian(value[8..]),value[16]!=0);
    }
    private static HistoryRecord Record(byte[] key,byte[] value){
        var header=Header(value);
        return new(key,value[ValueHeader..],header.Version,header.Deleted);
    }
    private static bool TryRead(RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,CodecRow<byte[],byte[],RawBytes,RawBytes>,RangeLock> table,byte[] key,out byte[] value){
        var use=table.Begin(false);
        try{
            return table.TryGet(use,key,out value!);
        }finally{
            table.End(use);
        }
    }
    private static void Put(RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,CodecRow<byte[],byte[],RawBytes,RawBytes>,RangeLock> table,byte[] key,byte[] value){
        var use=table.Begin(true);
        try{
            table.Put(use,key,value);
        }finally{
            table.End(use);
            table.EnsureScanReserve();
        }
    }

    /// <summary>キーの最新の行。消した行も返す。一度も足していないキーは null。</summary>
    public HistoryRecord? ReadRecord(ReadOnlySpan<byte> key){
        var own=key.ToArray();
        if(TryRead(this.latest,own,out var value)){
            var header=Header(value);
            if(!header.Deleted&&this.DeletedAt(own,header.Version,long.MaxValue) is {} deletedAt){
                return new(own,[],deletedAt,true);
            }else{
                return Record(own,value);
            }
        }else{
            return null;
        }
    }
    /// <summary><paramref name="readVersion"/> の時点で見える行。その時点になかったキーは null。</summary>
    public HistoryRecord? ReadVisibleRecord(ReadOnlySpan<byte> key,long readVersion){
        var own=key.ToArray();
        if(TryRead(this.latest,own,out var value)){
            return this.Visible(own,value,readVersion);
        }else{
            return null;
        }
    }
    /// <summary>行の版を消した確定番号。読む時点より後の削除と、消していない行は null。</summary>
    private long? DeletedAt(byte[] key,long version,long readVersion){
        if(this.hasDeletions&&TryRead(this.deletions!,OldKey(key,version),out var number)){
            var deletedAt=BinaryPrimitives.ReadInt64LittleEndian(number);
            if(deletedAt<=readVersion){
                return deletedAt;
            }else{
                return null;
            }
        }else{
            return null;
        }
    }
    /// <summary>最新の行に、削除の番号だけを付ける。付けられる行がなければ false。書く錠の中で呼ぶ。</summary>
    private bool NumberDeletion(byte[] key,long commitVersion){
        var use=this.latest.Begin(false);
        try{
            if(!this.latest.TryRead(use,key,this.peek)){
                return false;
            }else{
            }
        }finally{
            this.latest.End(use);
        }
        var header=Header(this.peek.Rest);
        if(header.Deleted||header.Version>=commitVersion){
            return false;
        }else{
        }
        var numbered=OldKey(key,header.Version);
        if(this.hasDeletions&&TryRead(this.deletions!,numbered,out _)){
            // もう消してある
            return true;
        }else{
        }
        var number=new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(number,commitVersion);
        this.hasDeletions=true;
        Put(this.deletions!,numbered,number);
        return true;
    }
    private HistoryRecord? Visible(byte[] key,byte[] value,long readVersion){
        while(true){
            var header=Header(value);
            if(header.Version<=readVersion){
                if(!header.Deleted&&this.DeletedAt(key,header.Version,readVersion) is {} deletedAt){
                    return new(key,[],deletedAt,true);
                }else{
                }
                return new(key,value[ValueHeader..],header.Version,header.Deleted);
            }else if(header.Previous<0){
                return null;
            }else if(!TryRead(this.old,OldKey(key,header.Previous),out value)){
                throw new InvalidDataException("A retained history record could not be read.");
            }else{
            }
        }
    }
    /// <summary>確定番号を付けて行を足す。<paramref name="deleted"/> は、消した印を足す。</summary>
    public void AppendCommittedVersion(ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long commitVersion,bool deleted){
        ArgumentOutOfRangeException.ThrowIfNegative(commitVersion);
        var own=key.ToArray();
        lock(this.writes){
            if(deleted&&this.deletions is not null&&this.NumberDeletion(own,commitVersion)){
                this.Installed(commitVersion);
                return;
            }else{
            }
            var previous=-1L;
            if(TryRead(this.latest,own,out var current)){
                var header=Header(current);
                if(header.Version==commitVersion){
                    previous=header.Previous;
                }else{
                    // 読み手が新しい最新の行を見たときには、たどる先がもうあるようにする
                    previous=header.Version;
                    Put(this.old,OldKey(own,header.Version),current);
                }
            }else{
            }
            Put(this.latest,own,EncodeValue(row,commitVersion,previous,deleted));
            this.Installed(commitVersion);
        }
    }
    private void Installed(long version){
        long before;
        do{
            before=Interlocked.Read(ref this.maximumCommittedVersion);
            if(version<=before){
                return;
            }else{
            }
        }while(Interlocked.CompareExchange(ref this.maximumCommittedVersion,version,before)!=before);
    }

    /// <summary>1件の追加に必要になる、保守的なバイト数。</summary>
    public long EstimateAppendBytes(int keyBytes,int rowBytes){
        ArgumentOutOfRangeException.ThrowIfNegative(keyBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(rowBytes);
        return checked(((long)keyBytes+rowBytes+ValueHeader+128)*2);
    }
    /// <summary>
    /// 確定の記録を書いた後の反映が、空き不足で失敗しないように、先に場所を借りる。反映の直前に返す。
    /// ディスクへ逃がせるストアでは、何も借りない。
    /// </summary>
    public HistoryAppendReservation ReserveAppend(long bytes){
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if(this.Kind==StoreKind.Memory&&bytes!=0){
            return new(this.budget.ReserveMemory(bytes));
        }else{
            return new(null);
        }
    }

    /// <summary>始めた時点の行を、まとめて読む写し。</summary>
    public HistorySnapshotCursor OpenSnapshot(long readVersion)=>new(this,readVersion);
    /// <summary><paramref name="readVersion"/> の時点の全件を1件ずつ渡す。消した行も渡す。</summary>
    public void IterateRecords<TStrategy>(ref TStrategy strategy,long readVersion) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        var visit=new Visit<TStrategy>(this,readVersion,strategy);
        try{
            this.latest.IterateSnapshot(ref visit);
        }finally{
            strategy=visit.Strategy;
        }
    }
    internal bool Invoke<TStrategy>(ref TStrategy strategy,long readVersion,KeyValuePair<byte[],byte[]> item) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        if(this.Visible(item.Key,item.Value,readVersion) is {} record){
            return TStrategy.Invoke(ref strategy,record.Key,record.Row,record.CommitVersion,record.Deleted);
        }else{
            return true;
        }
    }
    private struct Visit<TStrategy>(HistoryStore store,long readVersion,TStrategy strategy):IStrategy<Visit<TStrategy>,KeyValuePair<byte[],byte[]>> where TStrategy:struct,IHistoryStrategy<TStrategy>{
        private readonly HistoryStore store=store;
        private readonly long readVersion=readVersion;
        internal TStrategy Strategy=strategy;
        public static bool Invoke(ref Visit<TStrategy> self,KeyValuePair<byte[],byte[]> item)=>self.store.Invoke(ref self.Strategy,self.readVersion,item);
    }
    /// <summary>始めた時点の最新の行を、<paramref name="count"/> 個に分けて読む列挙。</summary>
    internal IEnumerator<KeyValuePair<byte[],byte[]>>[] OpenParts(int count)=>this.latest.GetSnapshotParts(count);
    internal IEnumerator<KeyValuePair<byte[],byte[]>> OpenItems()=>this.latest.GetSnapshotEnumerator();
    internal HistoryRecord? VisibleRecord(KeyValuePair<byte[],byte[]> item,long readVersion)=>this.Visible(item.Key,item.Value,readVersion);

    /// <summary>読み手がいないときに呼ぶ。消した行と、古い版を捨てる。</summary>
    public void Reclaim(){
        lock(this.writes){
            var rows=this.latest.GetSnapshotEnumerator();
            using(rows){
                while(rows.MoveNext()){
                    if(Header(rows.Current.Value).Deleted){
                        var use=this.latest.Begin(true);
                        try{
                            this.latest.Remove(use,rows.Current.Key);
                        }finally{
                            this.latest.End(use);
                        }
                    }else{
                    }
                }
            }
            if(this.hasDeletions){
                this.RemoveNumbered();
            }else{
            }
            var clear=this.old.Begin(true,true);
            try{
                this.old.Clear(clear);
            }finally{
                this.old.End(clear);
            }
        }
    }

    /// <summary>削除の番号が付いた最新の行を捨ててから、番号を捨てる。</summary>
    private void RemoveNumbered(){
        using(var numbers=this.deletions!.GetSnapshotEnumerator()){
            while(numbers.MoveNext()){
                var numbered=numbers.Current.Key;
                var key=numbered[..^8];
                var version=BinaryPrimitives.ReadInt64LittleEndian(numbered.AsSpan(numbered.Length-8));
                var use=this.latest.Begin(true);
                try{
                    if(this.latest.TryRead(use,key,this.peek)&&Header(this.peek.Rest).Version==version){
                        this.latest.Remove(use,key);
                    }else{
                    }
                }finally{
                    this.latest.End(use);
                }
            }
        }
        var clear=this.deletions.Begin(true,true);
        try{
            this.deletions.Clear(clear);
        }finally{
            this.deletions.End(clear);
        }
        this.hasDeletions=false;
    }

    /// <summary>いちばん大きい確定番号を保存し、古い行の表を片付ける子資源。</summary>
    private sealed class Mark(HistoryStore history,string name):IStoreComponent{
        public string Name=>name;
        public string Save()=>history.MaximumCommittedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public void Flush(){
        }
        public void Load(string state){
            if(!long.TryParse(state,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var version)){
                throw new InvalidDataException("The versioned checkpoint is missing its publication version.");
            }else{
            }
            history.maximumCommittedVersion=version;
            history.HasRecoveredCheckpoint=true;
        }
        public void Dispose()=>history.old.Dispose();
    }

    /// <summary>バイトの列を、そのまま書く。</summary>
    private readonly struct RawBytes:global::Seamless.Collections.Serializers.IStrategy<byte[]>{
        public static ReadOnlySpan<byte> Serialize(ref byte[] value)=>value;
        public static byte[] Deserialize(ReadOnlySpan<byte> bytes)=>bytes.ToArray();
    }
}

/// <summary>反映の前に借りた場所。</summary>
public sealed class HistoryAppendReservation:IDisposable{
    private ResourceReservation? reservation;
    internal HistoryAppendReservation(ResourceReservation? reservation)=>this.reservation=reservation;
    public void Dispose()=>Interlocked.Exchange(ref this.reservation,null)?.Dispose();
}

/// <summary>始めた時点の行を、まとめて読む写し。</summary>
public sealed class HistorySnapshotCursor:IDisposable{
    private readonly HistoryStore store;
    private readonly long version;
    private IEnumerator<KeyValuePair<byte[],byte[]>>? rows;
    private bool finished,disposed;
    internal HistorySnapshotCursor(HistoryStore store,long version){
        this.store=store;
        this.version=version;
    }
    /// <summary>次のまとまりを読む。もうなければ空。</summary>
    public IReadOnlyList<HistoryRecord> ReadBatch(int maximumRows=64){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumRows,256);
        if(this.finished){
            return [];
        }else{
        }
        this.rows??=this.store.OpenItems();
        var batch=new List<HistoryRecord>(maximumRows);
        while(batch.Count<maximumRows&&this.rows.MoveNext()){
            if(this.store.VisibleRecord(this.rows.Current,this.version) is {} record){
                batch.Add(record);
            }else{
            }
        }
        if(batch.Count<maximumRows){
            this.finished=true;
            this.rows.Dispose();
            this.rows=null;
        }else{
        }
        return batch;
    }
    public void Dispose(){
        if(this.disposed){
            return;
        }else{
        }
        this.disposed=true;
        this.rows?.Dispose();
        this.rows=null;
    }
}
