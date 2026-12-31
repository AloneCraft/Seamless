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
    // 17バイト目の印。消した行は、中身を捨てた形と、その場に残した形がある
    private const byte Live=0;
    private const byte Erased=1;
    /// <summary>消した行の中身を残した形。1つ前の版の番号は、残した中身の版。中身より前の版はない。</summary>
    private const byte Kept=2;
    /// <summary><see cref="Kept"/> と同じで、中身より前の版もある。その番号を、中身の後ろの8バイトに置く。</summary>
    private const byte KeptWithOlder=3;
    private readonly RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,HistoryRow,RangeLock> latest;
    private readonly RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,HistoryRow,RangeLock> old;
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
        }catch{
            this.latest.Dispose();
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
            store.Register(new Mark(history,name+"-version"));
            if(store.Kind==StoreKind.Persistent){
                history.latest.DeleteLeftovers();
                history.old.DeleteLeftovers();
            }else{
            }
        }catch{
            history.latest.Dispose();
            history.old.Dispose();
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
            value[16]=Erased;
        }else{
        }
        row.CopyTo(value.AsSpan(ValueHeader));
        return value;
    }
    private static (long Version,long Previous,bool Deleted) Header(ReadOnlySpan<byte> value){
        if(value.Length<ValueHeader||value[16]>KeptWithOlder){
            throw new InvalidDataException("The versioned row format is invalid.");
        }else{
        }
        var version=BinaryPrimitives.ReadInt64LittleEndian(value);
        if(version<0){
            throw new InvalidDataException("The committed version is invalid.");
        }else{
        }
        return (version,BinaryPrimitives.ReadInt64LittleEndian(value[8..]),value[16]!=Live);
    }
    /// <summary>消した行は、中身を残していても空にして返す。</summary>
    private static HistoryRecord Record(byte[] key,byte[] value){
        var header=Header(value);
        if(header.Deleted){
            return new(key,[],header.Version,true);
        }else{
            return new(key,value[ValueHeader..],header.Version,false);
        }
    }
    /// <summary>最新の行に、中身を残したまま消した印を付ける。書き換えるのは先頭だけで、前の版がある行には8バイト足す。</summary>
    private static byte[] Erase(byte[] value,long version,(long Version,long Previous,bool Deleted) header){
        if(header.Previous>=0){
            var length=value.Length;
            Array.Resize(ref value,checked(length+8));
            BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(length),header.Previous);
            value[16]=KeptWithOlder;
        }else{
            value[16]=Kept;
        }
        BinaryPrimitives.WriteInt64LittleEndian(value,version);
        BinaryPrimitives.WriteInt64LittleEndian(value.AsSpan(8),header.Version);
        return value;
    }
    /// <summary>消した行に残した中身を、消す前の形に戻す。中身を残していなければ null。</summary>
    private static byte[]? Restore(byte[] value){
        var version=BinaryPrimitives.ReadInt64LittleEndian(value.AsSpan(8));
        if(value[16]==Kept){
            return EncodeValue(value.AsSpan(ValueHeader),version,-1,false);
        }else if(value[16]==KeptWithOlder){
            if(value.Length<ValueHeader+8){
                throw new InvalidDataException("The versioned row format is invalid.");
            }else{
            }
            return EncodeValue(value.AsSpan(ValueHeader..^8),version,BinaryPrimitives.ReadInt64LittleEndian(value.AsSpan(^8)),false);
        }else{
            return null;
        }
    }
    private static bool TryRead(RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,HistoryRow,RangeLock> table,byte[] key,out byte[] value){
        var use=table.Begin(false);
        try{
            return table.TryGet(use,key,out value!);
        }finally{
            table.End(use);
        }
    }
    private static void Put(RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,HistoryRow,RangeLock> table,byte[] key,byte[] value){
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
            return Record(own,value);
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
    private HistoryRecord? Visible(byte[] key,byte[] value,long readVersion){
        while(true){
            var header=Header(value);
            if(header.Version<=readVersion){
                return Record(key,value);
            }else if(header.Previous<0){
                return null;
            }else if(Restore(value) is {} kept){
                // 消す前の行は、消した行の中に残っている
                value=kept;
            }else if(!TryRead(this.old,OldKey(key,header.Previous),out value)){
                throw new InvalidDataException("A retained history record could not be read.");
            }else{
            }
        }
    }
    /// <summary>
    /// 全件読みで受け取った行の、<paramref name="readVersion"/> の時点の姿。消した行は中身を読み出していないので、消す前の行が要るときだけ引き直す。
    /// 引き直しは確定番号をたどるので、読み始めた後に足し直されていても、同じ行に着く。
    /// </summary>
    private HistoryRecord? VisibleItem(KeyValuePair<byte[],byte[]> item,long readVersion){
        if(HasKeptRow(item.Value)&&Header(item.Value).Version>readVersion){
            return this.ReadVisibleRecord(item.Key,readVersion);
        }else{
            return this.Visible(item.Key,item.Value,readVersion);
        }
    }
    private static bool HasKeptRow(ReadOnlySpan<byte> value)=>value.Length>=ValueHeader&&value[16] is (Kept or KeptWithOlder);
    /// <summary>確定番号を付けて行を足す。<paramref name="deleted"/> は、消した印を足す。</summary>
    public void AppendCommittedVersion(ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long commitVersion,bool deleted){
        ArgumentOutOfRangeException.ThrowIfNegative(commitVersion);
        var own=key.ToArray();
        lock(this.writes){
            var previous=-1L;
            if(TryRead(this.latest,own,out var current)){
                var header=Header(current);
                if(deleted&&!header.Deleted&&header.Version!=commitVersion){
                    Put(this.latest,own,Erase(current,commitVersion,header));
                    this.Installed(commitVersion);
                    return;
                }else if(header.Version==commitVersion){
                    if(deleted&&header.Deleted){
                        return;
                    }else if(Restore(current) is {} kept){
                        // 同じ確定の中で消してから足し直した。残した中身は、ここで古い版の表へ移す
                        Put(this.old,OldKey(own,header.Previous),kept);
                    }else{
                    }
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
        if(this.VisibleItem(item,readVersion) is {} record){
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
    internal HistoryRecord? VisibleRecord(KeyValuePair<byte[],byte[]> item,long readVersion)=>this.VisibleItem(item,readVersion);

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
            var clear=this.old.Begin(true,true);
            try{
                this.old.Clear(clear);
            }finally{
                this.old.End(clear);
            }
        }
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

    /// <summary>キーと行を、そのままのバイトで置く。全件読みでは、消した行に残した中身を写さず、先頭の印だけを渡す。</summary>
    private readonly struct HistoryRow:IRowStrategy<byte[],byte[],KeyValuePair<byte[],byte[]>>{
        public static string Kind=>CodecRow<byte[],byte[],RawBytes,RawBytes>.Kind;
        public static RowShape Describe()=>CodecRow<byte[],byte[],RawBytes,RawBytes>.Describe();
        public static int Size=>0;
        public static bool IsCopied=>false;
        public static bool HasRow=>true;
        public static int RowAt=>0;
        public static RowLayout<byte[]>? Layout=>null;
        public static bool Matches(ref byte row,ref byte[] key)=>throw FixedOnly();
        public static ulong Hash(ref byte row)=>throw FixedOnly();
        public static ulong HashKey(ref byte[] key)=>throw FixedOnly();
        public static void Write(ref byte to,ref byte[] key,ref byte[] row)=>throw FixedOnly();
        public static byte[] Read(ref byte row)=>throw FixedOnly();
        public static void Read(ref byte row,ref byte[] to)=>throw FixedOnly();
        public static void ReadItem(ref byte row,ref KeyValuePair<byte[],byte[]> to)=>throw FixedOnly();
        public static byte[] ReadKey(ref byte row)=>throw FixedOnly();
        public static ReadOnlySpan<byte> EncodeKey(ref byte[] key)=>key;
        public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref byte[] row)=>row;
        public static byte[] Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>rest.ToArray();
        public static KeyValuePair<byte[],byte[]> DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest){
            if(HasKeptRow(rest)){
                rest=rest[..ValueHeader];
            }else{
            }
            return new(key.ToArray(),rest.ToArray());
        }
        private static NotSupportedException FixedOnly()=>new("A versioned row has no fixed length.");
    }
    /// <summary>バイトの列を、そのまま書く。保存の目録に載せる形を、前と同じに保つ。</summary>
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
