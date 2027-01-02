using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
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
/// 更新で置き換えた古い行は、1つ新しい版と違う範囲だけを残すことがある。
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
    /// <summary>
    /// 1つ新しい版と違う範囲だけを残した形。古い版の表だけにある。
    /// 前から同じバイト数4、後ろから同じバイト数4、その間の中身の順に置く。
    /// </summary>
    private const byte Range=4;
    private const int RangeHeader=8;
    /// <summary>行を丸ごと残すより、これだけ減らなければ丸ごと残す。読むときに戻す手間に見合わないため。</summary>
    private const int LeastSavedBytes=64;
    private readonly RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,CodecRow<byte[],byte[],RawBytes,RawBytes>,RangeLock> latest;
    private readonly RowTable<byte[],byte[],KeyValuePair<byte[],byte[]>,CodecRow<byte[],byte[],RawBytes,RawBytes>,RangeLock> old;
    private readonly ResourceBudget budget;
    private readonly object writes=new();
    private long maximumCommittedVersion;
    /// <summary>最新の行の表に、消した印の行が残っているかもしれないか。なければ、片付けで全件を読まなくてよい。</summary>
    private bool mayHaveDeleted;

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
    /// <summary>後ろから同じバイトが続く数。</summary>
    private static int CommonSuffixLength(ReadOnlySpan<byte> first,ReadOnlySpan<byte> second){
        var most=Math.Min(first.Length,second.Length);
        first=first[^most..];
        second=second[^most..];
        var rest=most;
        while(rest>=Vector<byte>.Count&&Vector.EqualsAll(new Vector<byte>(first[(rest-Vector<byte>.Count)..]),new Vector<byte>(second[(rest-Vector<byte>.Count)..]))){
            rest-=Vector<byte>.Count;
        }
        while(rest>0&&first[rest-1]==second[rest-1]){
            rest--;
        }
        return most-rest;
    }
    /// <summary>古い版の表に残す値。次の行 <paramref name="next"/> と違う範囲だけで足りれば、その範囲だけにする。</summary>
    private static byte[] Reduce(byte[] value,ReadOnlySpan<byte> next){
        var row=value.AsSpan(ValueHeader);
        if(row.Length<RangeHeader+LeastSavedBytes){
            return value;
        }else{
        }
        var before=row.CommonPrefixLength(next);
        var after=CommonSuffixLength(row[before..],next[before..]);
        if(before+after<RangeHeader+LeastSavedBytes){
            return value;
        }else{
        }
        var changed=row[before..^after];
        var reduced=new byte[ValueHeader+RangeHeader+changed.Length];
        value.AsSpan(0,16).CopyTo(reduced);
        reduced[16]=Range;
        BinaryPrimitives.WriteInt32LittleEndian(reduced.AsSpan(ValueHeader),before);
        BinaryPrimitives.WriteInt32LittleEndian(reduced.AsSpan(ValueHeader+4),after);
        changed.CopyTo(reduced.AsSpan(ValueHeader+RangeHeader));
        return reduced;
    }
    /// <summary>
    /// 違う範囲だけを残した <paramref name="reduced"/> を、1つ新しい版 <paramref name="next"/> から丸ごとの形に戻す。
    /// 長さが同じなら <paramref name="next"/> を書き換えて返す。
    /// </summary>
    private static byte[] Expand(byte[] next,byte[] reduced){
        if(reduced.Length<ValueHeader+RangeHeader){
            throw new InvalidDataException("The versioned row format is invalid.");
        }else{
        }
        var before=BinaryPrimitives.ReadInt32LittleEndian(reduced.AsSpan(ValueHeader));
        var after=BinaryPrimitives.ReadInt32LittleEndian(reduced.AsSpan(ValueHeader+4));
        if(before<0||after<0||(long)before+after>next.Length-ValueHeader){
            throw new InvalidDataException("The versioned row format is invalid.");
        }else{
        }
        var changed=reduced.AsSpan(ValueHeader+RangeHeader);
        var length=checked(ValueHeader+before+changed.Length+after);
        var value=next;
        if(length!=next.Length){
            value=new byte[length];
            next.AsSpan(ValueHeader,before).CopyTo(value.AsSpan(ValueHeader));
            next.AsSpan(next.Length-after).CopyTo(value.AsSpan(length-after));
        }else{
        }
        changed.CopyTo(value.AsSpan(ValueHeader+before));
        reduced.AsSpan(0,16).CopyTo(value);
        value[16]=Live;
        return value;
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
        var latestVersion=Header(value).Version;
        while(true){
            var header=Header(value);
            if(header.Version<=readVersion){
                return Record(key,value);
            }else if(header.Previous<0){
                return null;
            }else if(Restore(value) is {} kept){
                // 消す前の行は、消した行の中に残っている
                value=kept;
            }else if(!TryRead(this.old,OldKey(key,header.Previous),out var older)){
                // たどっている間に、どの取引も見ていない途中の版が外れた。そのときは必ず最新の行が先に変わっているので、たどり直す
                if(TryRead(this.latest,key,out var changed)&&Header(changed).Version!=latestVersion){
                    value=changed;
                    latestVersion=Header(changed).Version;
                }else{
                    throw new InvalidDataException("A retained history record could not be read.");
                }
            }else if(older[16]==Range){
                value=Expand(value,older);
            }else{
                value=older;
            }
        }
    }
    /// <summary>確定番号を付けて行を足す。<paramref name="deleted"/> は、消した印を足す。</summary>
    /// <param name="newestOlderReader">最新の時点より前を見ている取引のうち、いちばん新しい時点。いなければ -1。分からなければ最大値で、古い版を外さない。</param>
    /// <returns>どの取引も見ていないので外した、途中の版の量。数え方は <see cref="EstimateAppendBytes"/> と同じ。</returns>
    public long AppendCommittedVersion(ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long commitVersion,bool deleted,long newestOlderReader=long.MaxValue){
        ArgumentOutOfRangeException.ThrowIfNegative(commitVersion);
        var own=key.ToArray();
        lock(this.writes){
            if(deleted){
                this.mayHaveDeleted=true;
            }else{
            }
            var previous=-1L;
            byte[]? unlinked=null;
            var unlinkedBytes=0L;
            if(TryRead(this.latest,own,out var current)){
                var header=Header(current);
                if(header.Version!=commitVersion){
                    current=this.Unlink(own,current,newestOlderReader,out unlinked,out unlinkedBytes);
                    header=Header(current);
                }else{
                }
                if(deleted&&!header.Deleted&&header.Version!=commitVersion){
                    Put(this.latest,own,Erase(current,commitVersion,header));
                    this.RemoveOld(unlinked);
                    this.Installed(commitVersion);
                    return unlinkedBytes;
                }else if(header.Version==commitVersion){
                    if(deleted&&header.Deleted){
                        return 0;
                    }else if(Restore(current) is {} kept){
                        // 同じ確定の中で消してから足し直した。残した中身は、ここで古い版の表へ移す
                        Put(this.old,OldKey(own,header.Previous),kept);
                    }else{
                        // 同じ確定の中で書き直すと、違う範囲の元にした行がなくなる。先に丸ごとの形へ戻す
                        this.MakeWhole(own,current,header.Previous);
                    }
                    previous=header.Previous;
                }else{
                    // 読み手が新しい最新の行を見たときには、たどる先がもうあるようにする
                    previous=header.Version;
                    if(header.Deleted||deleted){
                        Put(this.old,OldKey(own,header.Version),current);
                    }else{
                        Put(this.old,OldKey(own,header.Version),Reduce(current,row));
                    }
                }
            }else{
            }
            Put(this.latest,own,EncodeValue(row,commitVersion,previous,deleted));
            this.RemoveOld(unlinked);
            this.Installed(commitVersion);
            return unlinkedBytes;
        }
    }
    /// <summary>違う範囲だけを残した版 <paramref name="version"/> を、1つ新しい版 <paramref name="next"/> から丸ごとの形へ戻す。next は書き換えることがある。</summary>
    private void MakeWhole(byte[] key,byte[] next,long version){
        if(version>=0&&TryRead(this.old,OldKey(key,version),out var older)&&older[16]==Range){
            Put(this.old,OldKey(key,version),Expand(next,older));
        }else{
        }
    }
    /// <summary>
    /// 最新の行 <paramref name="current"/> の1つ前の版を、どの取引も見ていなければ、つながりから外した行を返す。
    /// 外した版 <paramref name="unlinked"/> は、最新の行を置き換えた後に消す。途中を読んでいる取引は、置き換わった最新の行からたどり直せる。
    /// </summary>
    private byte[] Unlink(byte[] key,byte[] current,long newestOlderReader,out byte[]? unlinked,out long unlinkedBytes){
        unlinked=null;
        unlinkedBytes=0;
        var header=Header(current);
        if(header.Deleted||header.Previous<0||newestOlderReader>=header.Previous||!TryRead(this.old,OldKey(key,header.Previous),out var between)){
            return current;
        }else if(between[16]==Range){
            between=Expand((byte[])current.Clone(),between);
        }else if(between[16]!=Live){
            // 消した行は、その前の中身も一緒に持っている
            return current;
        }else{
        }
        var older=Header(between).Previous;
        this.MakeWhole(key,between,older);
        unlinked=OldKey(key,header.Previous);
        unlinkedBytes=this.EstimateAppendBytes(key.Length,between.Length-ValueHeader);
        current=(byte[])current.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(current.AsSpan(8),older);
        return current;
    }
    private void RemoveOld(byte[]? key){
        if(key is not null){
            var use=this.old.Begin(true);
            try{
                this.old.Remove(use,key);
            }finally{
                this.old.End(use);
            }
        }else{
        }
    }
    /// <summary>古い版を全部捨てる。最新の時点より前を見ている取引がなく、これから増えることもないときに呼ぶ。</summary>
    internal void DiscardOld(){
        lock(this.writes){
            if(this.old.Count!=0){
                this.ClearOld();
            }else{
            }
        }
    }
    private void ClearOld(){
        var clear=this.old.Begin(true,true);
        try{
            this.old.Clear(clear);
        }finally{
            this.old.End(clear);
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

    /// <summary>始めた時点の行を、少しずつ読む列挙。</summary>
    public HistorySnapshotCursor OpenSnapshot(long readVersion)=>new(this,readVersion);
    /// <summary><paramref name="readVersion"/> の時点の全件を1件ずつ渡す。消した行も渡す。</summary>
    public void IterateRecords<TStrategy>(ref TStrategy strategy,long readVersion) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        var visit=new Visit<TStrategy>(this,readVersion,strategy);
        try{
            this.latest.IterateBorrowed(ref visit);
        }finally{
            strategy=visit.Strategy;
        }
    }
    /// <summary>1件を、<paramref name="readVersion"/> の時点の行にして渡す。いまの行は写さず、古い版だけを辞書から引いて渡す。</summary>
    internal bool Invoke<TStrategy>(ref TStrategy strategy,long readVersion,BorrowedRow item) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        var header=Header(item.Rest);
        if(header.Version<=readVersion){
            // 消した行は、中身を残していても空にして渡す
            var row=header.Deleted?default:item.Rest[ValueHeader..];
            return TStrategy.Invoke(ref strategy,item.Key,row,header.Version,header.Deleted);
        }else if(this.Visible(item.Key.ToArray(),item.Rest.ToArray(),readVersion) is {} record){
            return TStrategy.Invoke(ref strategy,record.Key,record.Row,record.CommitVersion,record.Deleted);
        }else{
            return true;
        }
    }
    private struct Visit<TStrategy>(HistoryStore store,long readVersion,TStrategy strategy):IStrategy<Visit<TStrategy>,BorrowedRow> where TStrategy:struct,IHistoryStrategy<TStrategy>{
        private readonly HistoryStore store=store;
        private readonly long readVersion=readVersion;
        internal TStrategy Strategy=strategy;
        public static bool Invoke(ref Visit<TStrategy> self,BorrowedRow item)=>self.store.Invoke(ref self.Strategy,self.readVersion,item);
    }
    /// <summary>始めた時点の最新の行を、<paramref name="count"/> 個に分けて読む列挙。</summary>
    internal IEnumerator<BorrowedRow>[] OpenParts(int count)=>this.latest.GetSnapshotParts(count);
    internal IEnumerator<BorrowedRow> OpenItems()=>this.latest.GetBorrowedEnumerator();

    /// <summary>読み手がいないときに呼ぶ。消した行と、古い版を捨てる。</summary>
    public void Reclaim(){
        lock(this.writes){
            if(this.mayHaveDeleted){
                // 行の中身は使わないので、写さずに印だけを見る
                using(var rows=this.latest.GetBorrowedEnumerator()){
                    while(rows.MoveNext()){
                        if(Header(rows.Current.Rest).Deleted){
                            var use=this.latest.Begin(true);
                            try{
                                this.latest.Remove(use,rows.Current.Key.ToArray());
                            }finally{
                                this.latest.End(use);
                            }
                        }else{
                        }
                    }
                }
                this.mayHaveDeleted=false;
            }else{
            }
            this.ClearOld();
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
            // 消した印の行があるかは保存していないので、開いた後の最初の片付けでは全件を見る
            history.mayHaveDeleted=true;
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

/// <summary>始めた時点の行を、1件ずつ読む列挙。</summary>
public sealed class HistorySnapshotCursor:IDisposable{
    private readonly HistoryStore store;
    private readonly long version;
    private IEnumerator<BorrowedRow>? rows;
    private bool finished,disposed;
    internal HistorySnapshotCursor(HistoryStore store,long version){
        this.store=store;
        this.version=version;
    }
    /// <summary>
    /// 次の1件を <paramref name="strategy"/> に渡す。始めた時点になかった行は、渡さずに true を返す。
    /// 渡す場所は、受け取る処理が終わるまでしか読めない。
    /// </summary>
    /// <returns>もうなければ false。</returns>
    public bool Read<TStrategy>(ref TStrategy strategy) where TStrategy:struct,IHistoryStrategy<TStrategy>{
        ObjectDisposedException.ThrowIf(this.disposed,this);
        if(this.finished){
            return false;
        }else{
        }
        this.rows??=this.store.OpenItems();
        if(this.rows.MoveNext()){
            this.store.Invoke(ref strategy,this.version,this.rows.Current);
            return true;
        }else{
            this.finished=true;
            this.rows.Dispose();
            this.rows=null;
            return false;
        }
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
