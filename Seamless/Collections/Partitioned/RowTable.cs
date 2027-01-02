using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// キーで探す行の置き場。<see cref="HashSet{T}"/>・<see cref="Set{TKey,TRecord}"/>・<see cref="Dictionary{TKey,TValue}"/> の本体で、違いは <typeparamref name="TStrategy"/> だけ。
/// 錠は <typeparamref name="TLock"/> で決まる。錠は使用区間の最初に取り、行の操作の中では取らない。読む使用区間の中では、行の移動も索引の変更もしない。
/// </summary>
/// <remarks>
/// 索引は [キーを混ぜた数の上16ビット][行の場所48ビット] の8バイトの枠を続けて並べる。行の場所は [塊の番号][塊の中の位置÷8] で、塊がファイルへ移っても変わらない。
/// 行は塊の後ろへ足す。固定長の行には見出しがない。可変長の行の見出しは [器の大きさ][キーの長さ][残りの長さ] の12バイト。
/// メモリにある行はその場で上書きする。開いている列挙がこれから読む行だけ、変える前の行を丸ごと、列だけの更新では変える列の前の値を、別に残す。残すのは、列挙1つにつき、同じ行や列を1回まで。
/// 残した行はファイルへ移せない。長い列挙の途中で多くの行を変えて上限に達したら、変える側が例外になる。
/// メモリの上限に達したら、最近使っていない塊をファイルへ書いて手放す。溢れた塊の行は書き換えず、更新したり読んだりしたら、行をメモリへ置き直す。
/// 保存した塊も書き換えない。更新した行は新しい塊へ置き、読んだ塊は丸ごとメモリへ写す。読むだけでは表が変わらないので、次の保存で書かずに済む。
/// </remarks>
internal sealed unsafe partial class RowTable<TKey,TRow,TItem,TStrategy,TLock>:IStoreComponent,IMemorySharer,ISteppedSave,IQueryStorageSource where TStrategy:struct,IRowStrategy<TKey,TRow,TItem> where TLock:struct,ILockStrategy{
    private const int PartitionCount=RowBlocks.PartitionCount;
    private const int BlockBytes=RowBlocks.BlockBytes;
    private const int FirstBlockBytes=1<<10;
    private const int FirstIndexSlots=16;
    private const int Header=12;
    private const int ReadBytes=1<<12;
    /// <summary>詰め直しが使うために、ふだんの確保では残しておくメモリ。</summary>
    private const long SpareBytes=3*BlockBytes;
    private const ulong AddressMask=(1UL<<48)-1;
    /// <summary>消した枠。塊の番号は1から始まるので、行の場所とは重ならない。</summary>
    private const ulong Removed=1;
    internal struct Block{
        /// <summary>メモリにある間の中身。ファイルへ移したら null。</summary>
        public byte* Memory;
        /// <summary>不要になった行の印。行の先頭の8バイト単位の位置に1ビット。</summary>
        public ulong* Dead;
        public int Size;
        public int Used;
        public int DeadBytes;
        /// <summary>同じ中身が置いてある、ファイルの中の位置。まだ書いていなければ -1。メモリにも中身がある間は、書き換えず、書き直さずにメモリを手放せる。</summary>
        public long File;
        /// <summary>塊を作ったときの版。使っていない番号は最大値。</summary>
        public long Born;
        public bool Hot;
        public bool Pinned;
        /// <summary>錠を持たずに一時ファイルか保存のファイルへ書いている途中。読んでよいが、書き換えも手放しもしない。</summary>
        public bool Spilling;
        /// <summary>保存したファイルから行を読んだ回数。<see cref="LoadReads"/> 回目に、塊を丸ごとメモリへ写す。</summary>
        public byte Reads;
    }
    internal sealed class Partition(int number){
        public readonly int Number=number;
        public ulong* Index;
        public int Mask;
        /// <summary>索引を、メモリマップしたファイルに置いているか。引くときには見ない。</summary>
        public bool IsIndexMapped;
        public int UsedSlots;
        public Block[] Blocks=new Block[4];
        /// <summary>塊ごとに違う番号。塊の番号は使い回すので、前に見た塊かどうかはこれで確かめる。めったに見ないので、行を引くときに使う <see cref="Blocks"/> とは分ける。</summary>
        public long[] Ids=new long[4];
        /// <summary>保存したファイルにある塊の、検査用の数と、不要な行も含めた行の数。</summary>
        public (ulong Hash,int Rows)[] Saved=new (ulong,int)[4];
        public int Top=1;
        public int Current;
        /// <summary>この区画の生きた行の数。</summary>
        public long Count;
        /// <summary>行がこれより減ったら索引を縮める。いちばん小さい索引と、件数の見込みに合わせて先に作った索引では 0 で、縮めない。</summary>
        public long NextShrink;
        /// <summary>不要な行がここまで増えたら片付ける。範囲の錠のときだけ使う。</summary>
        public long NextSweep=BlockBytes;
        public long LiveBytes;
        public long DeadBytes;
        public readonly Stack<int> FreeNumbers=new();
        /// <summary>塊ごとの、残した前の行。塊の中の位置で引く。</summary>
        public System.Collections.Generic.Dictionary<int,Old>?[]? Olds;
        public int OldCount;
    }
    /// <summary>
    /// 変える前の行。Columns があれば、Bytes はその列の前の値だけで、ほかの列は元の場所か、これより新しい前の行にある。
    /// Bytes が null のものは、行が元の場所にそのまま残り、索引からだけ外れたことを表す。
    /// </summary>
    internal sealed class Old(long until,byte[]? bytes,ColumnSet<TRow>? columns,int size,Old? older){
        public readonly ColumnSet<TRow>? Columns=columns;
        public readonly long Until=until;
        public readonly byte[]? Bytes=bytes;
        public readonly int Size=size;
        public Old? Older=older;
        /// <summary>予算から引いた量。</summary>
        public long Charged;
    }
    private readonly global::Seamless.Execution.Store? owner;
    private readonly ResourceBudget budget;
    private readonly ResourceReservation memory;
    /// <summary>メモリだけのストアでは null。</summary>
    private readonly BlockFiles? files;
    private readonly PrefetchMode prefetch;
    private readonly IndexPlacement placement;
    /// <summary>索引をファイルに置かない表では null。</summary>
    private readonly MappedIndexFile? indexFile;
    /// <summary>同じコンテナーの表。この表も含む。</summary>
    private readonly IReadOnlyCollection<IMemorySharer>? sharers;
    private Partition[] partitions;
    /// <summary>全件を消した後も、開いている列挙が読む区画。</summary>
    private readonly List<Partition[]> cleared=[];
    /// <summary>開いている列挙。開いた順に並ぶ。</summary>
    private readonly List<Cursor> cursors=[];
    /// <summary>版の番号。読み取りを開くたびに1つ増える。</summary>
    private long version;
    private long count;
    private int evictPartition;
    private int evictBlock;
    /// <summary>最後に作った塊の番号。</summary>
    private long lastBlock;
    /// <summary>いままででいちばん大きい、1行だけの塊。</summary>
    private int largestBlock=BlockBytes;
    /// <summary>いままででいちばん大きい可変長の行。範囲の錠のときだけ数える。</summary>
    private int largestRow;
    internal bool IsDisposed{get;private set;}
    public string Name{get;}
    internal RowTable(string name,ResourceBudget budget,string? spillDirectory,global::Seamless.Execution.Store? owner,long expectedCount,PrefetchMode prefetch,SharedLock? gate,IReadOnlyCollection<IMemorySharer>? sharers=null,IndexPlacement placement=IndexPlacement.Memory){
        ArgumentOutOfRangeException.ThrowIfNegative(expectedCount);
        this.Name=name;
        this.budget=budget;
        this.owner=owner;
        this.prefetch=prefetch;
        this.placement=placement;
        this.gate=gate;
        this.sharers=sharers;
        if(gate is null){
            this.lent=[];
        }else{
            this.lent=new PaddedLong[gate.Slots];
        }
        if(TLock.Ranges!=0){
            this.ranges=new(TLock.Ranges);
            this.ledgers=new PaddedLong[PartitionCount];
        }else{
            this.ledgers=[];
        }
        this.memory=budget.ReserveMemory(0);
        try{
            if(spillDirectory is not null){
                this.files=new(spillDirectory,budget);
                this.saved=new(spillDirectory,TStrategy.Kind,budget,this.files);
                if(placement!=IndexPlacement.Memory){
                    this.indexFile=new(spillDirectory,budget.ReserveTemporaryStorage(0));
                }else{
                }
            }else{
            }
            this.partitions=NewPartitions();
            var slots=(int)BitOperations.RoundUpToPowerOf2((ulong)Math.Min(expectedCount/PartitionCount*3/2,1L<<29));
            if(slots>FirstIndexSlots){
                foreach(var p in this.partitions){
                    this.NewIndex(p,slots,placement==IndexPlacement.Mapped);
                    p.NextShrink=0;
                }
            }else{
            }
        }catch{
            this.Dispose();
            throw;
        }
    }
    private static Partition[] NewPartitions(){
        var partitions=new Partition[PartitionCount];
        for(var i=0;i<partitions.Length;i++){
            partitions[i]=new(i);
        }
        return partitions;
    }
    /// <summary>件数。範囲の錠では、ほかの人が変えている間はおよその値になる。</summary>
    internal long Count{
        get{
            if(TLock.Ranges!=0){
                var sum=0L;
                foreach(var p in this.partitions){
                    sum+=p.Count;
                }
                return sum;
            }else{
                return this.count;
            }
        }
    }
    // ---- キー ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static ulong HashOf(ref TKey key,scoped ReadOnlySpan<byte> bytes){
        if(TStrategy.Size!=0){
            return TStrategy.HashKey(ref key);
        }else{
            return RowBytes.Hash(bytes);
        }
    }
    /// <summary>キーをそろえて、比べられる形にする。可変長の行では、書き出したバイトの列を返す。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static ReadOnlySpan<byte> BytesOf(ref TKey key){
        key=StoredValue<TKey>.Normalize(key);
        if(TStrategy.Size!=0){
            return default;
        }else{
            return TStrategy.EncodeKey(ref key);
        }
    }
    private static ulong HashOf(byte* row){
        if(TStrategy.Size!=0){
            return TStrategy.Hash(ref *row);
        }else{
            return RowBytes.Hash(new ReadOnlySpan<byte>(row+Header,KeyLength(row)));
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static int Round(int size)=>(size+7)&~7;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static ref int Capacity(byte* row)=>ref *(int*)row;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static ref int KeyLength(byte* row)=>ref *(int*)(row+4);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static ref int RestLength(byte* row)=>ref *(int*)(row+8);
    /// <summary>行が塊の中で占める大きさ。固定長の型では定数。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static int SizeOf(byte* row){
        if(TStrategy.Size!=0){
            return Round(TStrategy.Size);
        }else{
            return Header+Capacity(row);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static TRow Read(byte* row){
        if(TStrategy.Size!=0){
            return TStrategy.Read(ref *row);
        }else{
            var key=KeyLength(row);
            return TStrategy.Decode(new(row+Header,key),new(row+Header+key,RestLength(row)));
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static void Read(byte* row,ref TRow to){
        if(TStrategy.Size!=0){
            TStrategy.Read(ref *row,ref to);
        }else{
            to=Read(row);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static void ReadItem(byte* row,ref TItem to){
        if(TStrategy.Size!=0){
            TStrategy.ReadItem(ref *row,ref to);
        }else{
            var key=KeyLength(row);
            to=TStrategy.DecodeItem(new(row+Header,key),new(row+Header+key,RestLength(row)));
        }
    }
    /// <summary>行の中で、キーのほかの部分が始まる場所。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static int RowStart(byte* row){
        if(TStrategy.Size!=0){
            return TStrategy.RowAt;
        }else{
            return Header+KeyLength(row);
        }
    }
    // ---- 探す ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private byte* Locate(Usage u,Partition p,long address){
        ref var block=ref p.Blocks[(int)(address>>16)];
        if(block.Memory!=null){
            if(!block.Hot){
                block.Hot=true;
            }else{
            }
            return block.Memory+(address&0xFFFF)*8;
        }else{
            return this.Load(u,p,address,ref block);
        }
    }
    /// <summary>ファイルにある1行を読む。直前に読んだ行は読み直さない。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]private byte* Load(Usage u,Partition p,long address,ref Block block){
        var id=p.Ids[(int)(address>>16)];
        var offset=(int)(address&0xFFFF)*8;
        if(u.LoadedBlock==id&&u.LoadedOffset==offset){
            return u.Loaded;
        }else{
        }
        u.LoadedBlock=0;
        u.FileReads++;
        if(TStrategy.Size!=0){
            this.Grow(u,ref u.Loaded,ref u.LoadedCapacity,Round(TStrategy.Size));
            this.ReadFile(u,new(u.Loaded,Round(TStrategy.Size)),block.File+offset);
        }else{
            var first=Math.Min(ReadBytes,block.Used-offset);
            this.Grow(u,ref u.Loaded,ref u.LoadedCapacity,first);
            this.ReadFile(u,new(u.Loaded,first),block.File+offset);
            var length=Header+KeyLength(u.Loaded)+RestLength(u.Loaded);
            if(length>first){
                this.Grow(u,ref u.Loaded,ref u.LoadedCapacity,length);
                this.ReadFile(u,new(u.Loaded,length),block.File+offset);
            }else{
            }
        }
        u.LoadedBlock=id;
        u.LoadedOffset=offset;
        return u.Loaded;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static bool Matches(byte* row,ref TKey key,scoped ReadOnlySpan<byte> bytes){
        if(TStrategy.Size!=0){
            return TStrategy.Matches(ref *row,ref key);
        }else{
            return KeyLength(row)==bytes.Length&&new ReadOnlySpan<byte>(row+Header,bytes.Length).SequenceEqual(bytes);
        }
    }
    /// <summary>キーの行を探す。見つからなければ、足すときに使う枠を返す。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool Find(Usage u,Partition p,ulong hash,ref TKey key,scoped ReadOnlySpan<byte> bytes,out int slot,out long address,out byte* row){
        slot=-1;
        address=0;
        row=null;
        if(p.Index==null){
            return false;
        }else{
        }
        var tag=hash&~AddressMask;
        var i=(int)(hash>>6)&p.Mask;
        while(true){
            var entry=p.Index[i];
            if(entry==0){
                if(slot<0){
                    slot=i;
                }else{
                }
                return false;
            }else if(entry==Removed){
                if(slot<0){
                    slot=i;
                }else{
                }
            }else if((entry&~AddressMask)==tag){
                address=(long)(entry&AddressMask);
                row=this.Locate(u,p,address);
                if(Matches(row,ref key,bytes)){
                    slot=i;
                    return true;
                }else{
                }
            }else{
            }
            i=(i+1)&p.Mask;
        }
    }
    internal bool TryGet(Usage u,TKey key,[MaybeNullWhen(false)]out TRow row){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var bytes=BytesOf(ref key);
        return this.TryGetNormalized(u,ref key,bytes,HashOf(ref key,bytes),out row);
    }
    /// <summary>正規化済みのキーと、この表の符号化方式で書いたバイト列を使用区間の中で検索する。</summary>
    internal bool TryGetNormalized(Usage u,ref TKey key,scoped ReadOnlySpan<byte> bytes,ulong hash,[MaybeNullWhen(false)]out TRow row){
        row=default!;
        var reader=new ValueReader(ref row);
        if(this.TryRead(u,ref key,hash,bytes,ref reader)){
            return true;
        }else{
            // 錠なしで読んだ途中の値が残っているかもしれない
            row=default!;
            return false;
        }
    }
    internal bool Contains(Usage u,TKey key){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var bytes=BytesOf(ref key);
        var reader=default(NoReader);
        return this.TryRead(u,ref key,HashOf(ref key,bytes),bytes,ref reader);
    }
    /// <summary>キーの行を探し、見つけた行を <paramref name="reader"/> に渡す。範囲の錠では、読み直すために何度か渡すことがある。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool TryRead<TReader>(Usage u,ref TKey key,ulong hash,scoped ReadOnlySpan<byte> bytes,ref TReader reader) where TReader:struct,IRowReader,allows ref struct{
        if(UsesRanges(u)){
            return this.TryReadByRange(u,ref key,hash,bytes,ref reader);
        }else{
        }
        var p=this.partitions[hash&(PartitionCount-1)];
        if(this.Find(u,p,hash,ref key,bytes,out var slot,out var address,out var at)){
            reader.Read(at);
            if(p.Blocks[(int)(address>>16)].Memory==null){
                this.MoveOrRemember(u,p,slot,hash,address,at);
            }else{
            }
            return true;
        }else{
            return false;
        }
    }
    /// <summary>
    /// ファイルから読んだ行をメモリへ写し、次からはメモリで読めるようにする。ファイルの行は不要になる。
    /// 列挙が開いている間は、不要になった行を覚えておく分だけメモリが要るので、写さない。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]private void Promote(Usage u,Partition p,int slot,ulong hash,long address,byte* row){
        var size=SizeOf(row);
        if(size>BlockBytes||this.cursors.Count!=0||!this.TryMakeRoomToRead(BlockCost(BlockBytes)+SpareBytes)){
            return;
        }else{
        }
        var to=this.Append(p,size,SpareBytes,out var copied);
        Unsafe.CopyBlockUnaligned(to,row,(uint)(size-Unused(row)));
        this.Replace(u,p,slot,hash,address,copied,size);
    }
    /// <summary>器のうち、使っていない後ろの長さ。</summary>
    private static int Unused(byte* row){
        if(TStrategy.Size!=0){
            return 0;
        }else{
            return Capacity(row)-KeyLength(row)-RestLength(row);
        }
    }
    // ---- 書く ----
    /// <summary>キーがなければ足す。あれば何も変えずに false。</summary>
    internal bool Add(Usage u,TKey key,TRow row){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var bytes=BytesOf(ref key);
        return this.Add<NewRow>(u,ref key,HashOf(ref key,bytes),bytes,ref row,default);
    }
    /// <param name="rest">書き出した形の行を足すときの、キーのほかの部分。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool Add<TSource>(Usage u,ref TKey key,ulong hash,scoped ReadOnlySpan<byte> bytes,ref TRow row,scoped ReadOnlySpan<byte> rest) where TSource:struct,IRowSource{
        if(UsesRanges(u)){
            return this.ChangeByRange<TSource>(u,Change.Add,ref key,hash,bytes,ref row,rest,null,false,out _);
        }else{
        }
        var p=this.partitions[hash&(PartitionCount-1)];
        this.EnsureSlot(u,p);
        if(this.Find(u,p,hash,ref key,bytes,out var slot,out _,out _)){
            return false;
        }else{
            this.Insert<TSource>(p,slot,hash,ref key,bytes,ref row,rest);
            return true;
        }
    }
    /// <summary>キーの行を書く。新しく足したら true、書き換えたら false。</summary>
    internal bool Put(Usage u,TKey key,TRow row){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        var bytes=BytesOf(ref key);
        var hash=HashOf(ref key,bytes);
        if(UsesRanges(u)){
            return this.ChangeByRange<NewRow>(u,Change.Put,ref key,hash,bytes,ref row,default,null,false,out _);
        }else{
        }
        var p=this.partitions[hash&(PartitionCount-1)];
        this.EnsureSlot(u,p);
        if(!this.Find(u,p,hash,ref key,bytes,out var slot,out var address,out var at)){
            this.Insert<NewRow>(p,slot,hash,ref key,bytes,ref row,default);
            return true;
        }else{
        }
        this.Overwrite(u,p,slot,hash,address,at,ref key,bytes,ref row);
        return false;
    }
    /// <returns>新しい場所が要るのに、空いているメモリがなければ false。範囲の錠のときだけ起きる。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool Overwrite(Usage u,Partition p,int slot,ulong hash,long address,byte* at,ref TKey key,scoped ReadOnlySpan<byte> bytes,ref TRow row){
        if(TStrategy.Size!=0){
            if(this.CanOverwrite(p,address,ref at)){
                TStrategy.Write(ref *at,ref key,ref row);
                return true;
            }else{
                return this.Replace(u,p,slot,hash,address,this.AppendFixed(p,ref key,ref row),Round(TStrategy.Size));
            }
        }else{
            var rest=TStrategy.EncodeRow(bytes,ref row);
            var size=SizeOf(at);
            if(rest.Length<=Capacity(at)-bytes.Length&&this.CanOverwrite(p,address,ref at)){
                RestLength(at)=rest.Length;
                rest.CopyTo(new Span<byte>(at+Header+bytes.Length,rest.Length));
                return true;
            }else{
                // 器に入らない。伸び続けても毎回は移さないように、残りの部分に1.25倍の余裕を持たせる
                return this.Replace(u,p,slot,hash,address,this.AppendBytes(p,bytes,rest,checked(rest.Length+rest.Length/4)),size);
            }
        }
    }
    /// <returns>空いているメモリがなければ false。範囲の錠のときだけ起きる。</returns>
    private bool Insert<TSource>(Partition p,int slot,ulong hash,ref TKey key,scoped ReadOnlySpan<byte> bytes,ref TRow row,scoped ReadOnlySpan<byte> rest) where TSource:struct,IRowSource{
        long address;
        if(TStrategy.Size!=0){
            address=this.AppendFixed(p,ref key,ref row);
        }else{
            var encoded=TSource.Encode(bytes,ref row,rest);
            address=this.AppendBytes(p,bytes,encoded,encoded.Length);
        }
        if(TLock.Ranges!=0&&address==0){
            return false;
        }else{
        }
        if(p.Index[slot]==0){
            p.UsedSlots++;
        }else{
        }
        Point(p,slot,hash,address);
        p.Count++;
        if(TLock.Ranges==0){
            this.count++;
        }else{
        }
        return true;
    }
    /// <summary>索引の枠に行の場所を書く。範囲の錠では、ほかの範囲の人が同時に索引をたどるので、行を書き終えてから1つの命令で書く。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static void Point(Partition p,int slot,ulong hash,long address)=>Volatile.Write(ref p.Index[slot],hash&~AddressMask|(ulong)address);
    /// <summary>その場で上書きしてよいか。ファイルにある行は書き換えない。読み取りが開いていれば、先に前の行を残す。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool CanOverwrite(Partition p,long address,ref byte* row){
        if(this.cursors.Count!=0){
            return this.KeepOld(p,address,ref row,null);
        }else{
            return IsWritable(ref p.Blocks[(int)(address>>16)]);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static bool IsWritable(ref Block block)=>block.Memory!=null&&block.File<0&&(!TLock.IsShared||!block.Spilling);
    [MethodImpl(MethodImplOptions.NoInlining)]private bool KeepOld(Partition p,long address,ref byte* row,ColumnSet<TRow>? columns){
        ref var block=ref p.Blocks[(int)(address>>16)];
        if(!IsWritable(ref block)){
            return false;
        }else{
        }
        // 残した後に新しい読み取りが開いていない行と、これから読まれない行は、残さなくてよい
        if(this.IsKept(p,address,columns)||!this.WillBeRead(p,address)){
            return true;
        }else{
        }
        var newest=OldOf(p,address);
        var size=SizeOf(row);
        byte[] bytes;
        if(columns is null){
            bytes=new Span<byte>(row,size).ToArray();
        }else{
            bytes=columns.Keep(row+RowStart(row));
        }
        var old=new Old(this.version,bytes,columns,size,newest);
        if(!this.Charge(old,128+bytes.Length)){
            // 残せないので、上書きせずに新しい場所へ書いてもらう。元の行はそのまま残る
            return false;
        }else{
        }
        SetOld(p,address,old);
        // 場所を空けるために、この塊がファイルへ移ったかもしれない
        if(block.Memory==null){
            return false;
        }else{
            row=block.Memory+(address&0xFFFF)*8;
            return true;
        }
    }
    private bool Charge(Old old,long bytes){
        if(TLock.Ranges!=0&&!this.whole){
            if(!this.HasRoom(bytes+SpareBytes)||!this.memory.TryAdd(bytes)){
                return false;
            }else{
            }
        }else{
            this.Borrow(bytes,SpareBytes);
        }
        old.Charged=bytes;
        return true;
    }
    /// <returns>新しい場所がなければ、何もせずに false。</returns>
    private bool Replace(Usage u,Partition p,int slot,ulong hash,long from,long to,int size){
        if(TLock.Ranges!=0&&to==0){
            return false;
        }else{
        }
        Point(p,slot,hash,to);
        this.End(u,p,from,size);
        return true;
    }
    internal bool Remove(Usage u,TKey key)=>this.Remove(u,key,false,out _);
    internal bool Remove(Usage u,TKey key,[MaybeNullWhen(false)]out TRow row)=>this.Remove(u,key,true,out row);
    private bool Remove(Usage u,TKey key,bool read,out TRow row){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        row=default!;
        var bytes=BytesOf(ref key);
        var hash=HashOf(ref key,bytes);
        if(UsesRanges(u)){
            return this.ChangeByRange<NewRow>(u,Change.Remove,ref key,hash,bytes,ref row,default,null,read,out row);
        }else{
        }
        var p=this.partitions[hash&(PartitionCount-1)];
        if(!this.Find(u,p,hash,ref key,bytes,out var slot,out var address,out var at)){
            return false;
        }else{
        }
        var size=SizeOf(at);
        if(read){
            row=Read(at);
        }else{
        }
        if(p.Index[(slot+1)&p.Mask]==0){
            // 次の枠が空なら、続いている消した枠もまとめて空に戻せる
            p.Index[slot]=0;
            p.UsedSlots--;
            for(var i=(slot-1)&p.Mask;p.Index[i]==Removed;i=(i-1)&p.Mask){
                p.Index[i]=0;
                p.UsedSlots--;
            }
        }else{
            p.Index[slot]=Removed;
        }
        p.Count--;
        if(TLock.Ranges==0){
            this.count--;
        }else{
        }
        this.End(u,p,address,size);
        if(p.Count<p.NextShrink){
            this.ShrinkIndexIfNeeded(u,p);
        }else{
        }
        return true;
    }
    /// <summary>索引から外した行を不要にする。読み取りが開いていれば、閉じるまで元の場所に残す。</summary>
    private void End(Usage u,Partition p,long address,int size){
        if(this.cursors.Count!=0&&(OldOf(p,address) is not null||this.WillBeRead(p,address))){
            var newest=OldOf(p,address);
            var old=new Old(this.version,null,null,size,newest);
            if(this.memory.TryAdd(104)){
                old.Charged=104;
            }else{
                // 行はもう索引から外れているので、ここでは止めない。足りない分は次の確保で例外になる
            }
            SetOld(p,address,old);
        }else{
            this.Kill(p,address,size);
            if(this.cursors.Count==0&&(TLock.Ranges==0||this.whole)){
                this.CompactIfNeeded(u,p);
            }else{
            }
        }
    }
    private static Old? OldOf(Partition p,long address){
        var number=(int)(address>>16);
        if(p.Olds is {} all&&number<all.Length&&all[number] is {} olds&&olds.TryGetValue((int)(address&0xFFFF),out var old)){
            return old;
        }else{
            return null;
        }
    }
    private static void SetOld(Partition p,long address,Old old){
        var number=(int)(address>>16);
        var all=p.Olds??=[];
        if(number>=all.Length){
            Array.Resize(ref all,p.Blocks.Length);
            p.Olds=all;
        }else{
        }
        var olds=all[number]??=[];
        if(!olds.ContainsKey((int)(address&0xFFFF))){
            p.OldCount++;
        }else{
        }
        olds[(int)(address&0xFFFF)]=old;
    }
    internal void Clear(Usage u){
        ObjectDisposedException.ThrowIf(this.IsDisposed,this);
        if(UsesRanges(u)){
            this.EnterWhole(u);
            try{
                this.Clear(u);
                return;
            }finally{
                this.ExitWhole(u);
            }
        }else{
        }
        if(this.cursors.Count!=0){
            // 開いている列挙は行だけを読むので、索引は先に手放す
            foreach(var p in this.partitions){
                this.FreeIndex(p);
            }
            this.cleared.Add(this.partitions);
        }else{
            this.FreeAll(this.partitions);
        }
        this.partitions=NewPartitions();
        this.count=0;
        this.liveBytes=0;
        this.spilledBytes=0;
        this.evictPartition=0;
        this.evictBlock=0;
    }
    // ---- 索引 ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private void EnsureSlot(Usage u,Partition p){
        if(p.Index==null||(long)(p.UsedSlots+1)*4>(p.Mask+1L)*3){
            this.GrowIndex(u,p);
        }else{
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]private void GrowIndex(Usage u,Partition p){
        if(p.Index==null){
            this.NewIndex(p,FirstIndexSlots,this.placement==IndexPlacement.Mapped);
            return;
        }else{
        }
        var live=0L;
        for(var i=0;i<=p.Mask;i++){
            if(p.Index[i]>Removed){
                live++;
            }else{
            }
        }
        // 消した枠が多いだけなら、同じ大きさで並べ直す
        var slots=p.Mask+1L;
        if(live*2>=slots){
            slots*=2;
        }else{
        }
        if(slots>1L<<30){
            throw new InvalidOperationException("The index of one partition cannot hold more rows.");
        }else{
        }
        this.RebuildIndex(u,p,(int)slots,this.placement==IndexPlacement.Mapped||p.IsIndexMapped);
    }
    /// <summary>行に比べて索引が大きすぎるか。錠を持たずに見るときは、目安としてだけ使う。</summary>
    private static bool IsSparse(Partition p)=>p.NextShrink!=0&&p.Index!=null&&p.Count*8<p.Mask+1L;
    /// <summary>
    /// 行が枠の8分の1より減った区画の索引を、行の数の2倍から4倍の枠で作り直す。広げる境目からも縮める境目からも離れるので、足し引きを繰り返しても作り直しは続かない。
    /// 列挙が開いているときと、場所の足りないときは、次の機会に回す。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]private void ShrinkIndexIfNeeded(Usage u,Partition p){
        if(!IsSparse(p)||this.cursors.Count!=0||p.OldCount!=0){
            return;
        }else{
        }
        if(p.Count==0){
            // 次に足すときに、いちばん小さい索引から作る
            this.FreeIndex(p);
            return;
        }else{
        }
        var slots=(int)Math.Max(FirstIndexSlots,(long)BitOperations.RoundUpToPowerOf2((ulong)p.Count*2+2));
        // メモリが足りずにファイルへ移した索引も、小さくなって余裕があればメモリへ戻す
        var mapped=this.placement==IndexPlacement.Mapped||!this.HasRoom(slots*8L+SpareBytes)||p.IsIndexMapped&&this.IsIndexLarge(slots*8L);
        // 縮めてもファイルは小さくならない。ファイルを足さずに置けるときだけ使う
        if(mapped&&!(p.IsIndexMapped&&this.indexFile!.HasRoom(slots*8L))){
            return;
        }else{
        }
        try{
            this.RebuildIndex(u,p,slots,mapped);
        }catch(ResourceLimitException){
            // 空きを確かめた後に、ほかの表が使った。元の索引のまま使えるので、行がもっと減ってからやり直す
            p.NextShrink=Math.Max(1,p.Count/2);
        }
    }
    private void RebuildIndex(Usage u,Partition p,int slots,bool mapped){
        var before=p.Index;
        var beforeMapped=p.IsIndexMapped;
        var beforeBytes=(p.Mask+1L)*8;
        // 混ぜた数は枠に一部しか残らないので、行から求め直す
        var beforeShrink=p.NextShrink;
        this.NewIndex(p,slots,mapped);
        try{
            for(var b=1;b<p.Top;b++){
                if(p.Blocks[b].Size==0){
                    continue;
                }else{
                }
                var data=this.Whole(u,ref p.Blocks[b]);
                var used=p.Blocks[b].Used;
                for(var offset=0;offset<used;offset+=SizeOf(data+offset)){
                    var address=(long)b<<16|(uint)offset>>3;
                    if(!IsDead(ref p.Blocks[b],offset)&&!IsEnded(p,address)){
                        var hash=HashOf(data+offset);
                        PlaceRow(p,hash,address);
                    }else{
                    }
                }
            }
        }catch{
            // ファイルを読めなかった。前の索引に戻せば、表は変わっていない
            this.ReleaseIndex(p.Index,(p.Mask+1L)*8,p.IsIndexMapped);
            p.Index=before;
            p.IsIndexMapped=beforeMapped;
            p.Mask=(int)(beforeBytes/8)-1;
            p.UsedSlots=this.CountSlots(p);
            p.NextShrink=beforeShrink;
            throw;
        }
        this.ReleaseIndex(before,beforeBytes,beforeMapped);
    }
    /// <summary>索引にまだない行を、空いている枠に入れる。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static void PlaceRow(Partition p,ulong hash,long address){
        var i=(int)(hash>>6)&p.Mask;
        while(p.Index[i]!=0){
            i=(i+1)&p.Mask;
        }
        p.Index[i]=hash&~AddressMask|(ulong)address;
        p.UsedSlots++;
    }
    private int CountSlots(Partition p){
        var used=0;
        for(var i=0;i<=p.Mask;i++){
            if(p.Index[i]!=0){
                used++;
            }else{
            }
        }
        return used;
    }
    private void NewIndex(Partition p,int slots,bool mapped){
        var bytes=slots*8L;
        if(this.placement==IndexPlacement.MoveWhenFull&&!mapped){
            mapped=!this.HasRoom(bytes+SpareBytes)&&this.IsIndexLarge(bytes)||!this.TryMakeRoom(bytes+SpareBytes)||!this.memory.TryAdd(bytes);
        }else if(!mapped){
            this.Borrow(bytes,SpareBytes);
        }else{
        }
        if(mapped){
            p.Index=(ulong*)this.indexFile!.Allocate(bytes);
            this.mappedIndexBytes+=bytes;
        }else{
            p.Index=(ulong*)NativeMemory.AlignedAlloc((nuint)bytes,64);
            NativeMemory.Clear(p.Index,(nuint)bytes);
        }
        p.IsIndexMapped=mapped;
        this.indexBytes+=bytes;
        p.Mask=slots-1;
        p.UsedSlots=0;
        if(slots>FirstIndexSlots){
            p.NextShrink=slots/8;
        }else{
            p.NextShrink=0;
        }
    }
    private void ReleaseIndex(ulong* index,long bytes,bool mapped){
        if(mapped){
            this.indexFile!.Free((nint)index,bytes);
            this.mappedIndexBytes-=bytes;
        }else{
            NativeMemory.AlignedFree(index);
            this.memory.Add(-bytes);
        }
        this.indexBytes-=bytes;
    }
    /// <summary>メモリにある索引のうち、いちばん大きいものをメモリマップしたファイルへ移す。移せるものがなければ false。</summary>
    private bool TryMoveIndex(){
        Partition? largest=null;
        foreach(var p in this.partitions){
            if(p.Index!=null&&!p.IsIndexMapped&&(largest is null||p.Mask>largest.Mask)){
                largest=p;
            }else{
            }
        }
        if(largest is null){
            return false;
        }else{
        }
        var bytes=(largest.Mask+1L)*8;
        var before=largest.Index;
        var index=(ulong*)this.indexFile!.Allocate(bytes);
        new ReadOnlySpan<byte>(before,checked((int)bytes)).CopyTo(new(index,(int)bytes));
        largest.Index=index;
        largest.IsIndexMapped=true;
        this.indexBytes+=bytes;
        this.mappedIndexBytes+=bytes;
        this.ReleaseIndex(before,bytes,false);
        return true;
    }
    private static bool IsEnded(Partition p,long address)=>p.Olds is not null&&OldOf(p,address) is {Bytes:null};
    // ---- 行を足す ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private long AppendFixed(Partition p,ref TKey key,ref TRow row){
        var at=this.Append(p,Round(TStrategy.Size),SpareBytes,out var address);
        if(TLock.Ranges!=0&&at==null){
            return 0;
        }else{
        }
        TStrategy.Write(ref *at,ref key,ref row);
        return address;
    }
    private long AppendBytes(Partition p,scoped ReadOnlySpan<byte> key,scoped ReadOnlySpan<byte> rest,int restCapacity){
        var size=Round(checked(Header+key.Length+restCapacity));
        if(TLock.Ranges!=0){
            for(var seen=this.largestRow;size>seen;seen=this.largestRow){
                Interlocked.CompareExchange(ref this.largestRow,size,seen);
            }
        }else{
        }
        var at=this.Append(p,size,SpareBytes,out var address);
        if(TLock.Ranges!=0&&at==null){
            return 0;
        }else{
        }
        Capacity(at)=size-Header;
        KeyLength(at)=key.Length;
        RestLength(at)=rest.Length;
        key.CopyTo(new Span<byte>(at+Header,key.Length));
        rest.CopyTo(new Span<byte>(at+Header+key.Length,rest.Length));
        return address;
    }
    /// <returns>範囲の錠で、空いているメモリだけでは新しい塊を作れなければ null。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private byte* Append(Partition p,int size,long spare,out long address){
        var number=p.Current;
        ref var block=ref p.Blocks[number];
        if(number==0||block.Size-block.Used<size){
            if(TLock.Ranges!=0&&!this.whole){
                if(!this.TryNewBlock(p,size,out number)){
                    address=0;
                    return null;
                }else{
                }
            }else{
                number=this.NewBlock(p,size,spare);
            }
            block=ref p.Blocks[number];
        }else{
        }
        var offset=block.Used;
        block.Used=offset+size;
        p.LiveBytes+=size;
        if(TLock.Ranges==0){
            this.liveBytes+=size;
        }else{
        }
        address=(long)number<<16|(uint)offset>>3;
        return block.Memory+offset;
    }
    /// <summary>次の塊の大きさ。1行で塊より大きい行には、その行だけの塊を作る。</summary>
    private static int NewBlockSize(Partition p,int rowSize){
        int size;
        if(rowSize>BlockBytes){
            size=rowSize;
        }else if(p.Current==0){
            size=FirstBlockBytes;
        }else{
            size=Math.Min(BlockBytes,p.Blocks[p.Current].Size*2);
        }
        while(size<rowSize){
            size*=2;
        }
        return size;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]private int NewBlock(Partition p,int rowSize,long spare){
        var size=NewBlockSize(p,rowSize);
        this.Borrow(BlockCost(size),spare);
        return this.CreateBlock(p,size,rowSize);
    }
    /// <summary>新しい塊を作る。予算からはもう引いてある。</summary>
    private int CreateBlock(Partition p,int size,int rowSize){
        var number=this.TakeNumber(p);
        p.Blocks[number]=new(){Memory=(byte*)NativeMemory.AlignedAlloc((nuint)size,64),Size=size,File=-1,Born=this.version};
        if(size>this.largestBlock){
            this.largestBlock=size;
        }else{
        }
        this.grown=true;
        if(rowSize<=BlockBytes){
            p.Current=number;
        }else{
        }
        return number;
    }
    /// <summary>塊の番号を決め、ほかの塊と違う <see cref="Partition.Ids"/> を付ける。</summary>
    private int TakeNumber(Partition p){
        if(p.FreeNumbers.TryPop(out var number)){
        }else{
            number=p.Top;
            if(number==p.Blocks.Length){
                Array.Resize(ref p.Blocks,number*2);
                Array.Resize(ref p.Ids,number*2);
                Array.Resize(ref p.Saved,number*2);
            }else{
            }
            p.Top++;
        }
        if(TLock.Ranges!=0){
            p.Ids[number]=Interlocked.Increment(ref this.lastBlock);
        }else{
            p.Ids[number]=++this.lastBlock;
        }
        return number;
    }
    /// <summary>不要の印の分も、塊と一緒に数える。</summary>
    private static long BlockCost(int size)=>size+DeadMapBytes(size);
    private static int DeadMapBytes(int size)=>RowBlocks.DeadWords(size)*8;
    // ---- 不要な行 ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private static bool IsDead(ref Block block,int offset)=>block.Dead!=null&&(block.Dead[offset>>9]>>(offset>>3)&1)!=0;
    private void Kill(Partition p,long address,int size){
        var number=(int)(address>>16);
        this.Mark(p,number,(int)(address&0xFFFF)<<3,size);
        if(p.Blocks[number].DeadBytes==p.Blocks[number].Used&&(!TLock.IsShared||!p.Blocks[number].Spilling)&&(TLock.Ranges==0||this.whole)){
            this.FreeBlock(p,number);
        }else{
        }
    }
    private void Mark(Partition p,int number,int offset,int size){
        ref var block=ref p.Blocks[number];
        if(block.Dead==null){
            block.Dead=(ulong*)NativeMemory.AllocZeroed((nuint)DeadMapBytes(block.Size));
        }else{
        }
        block.Dead[offset>>9]|=1UL<<(offset>>3);
        block.DeadBytes+=size;
        p.LiveBytes-=size;
        p.DeadBytes+=size;
        if(TLock.Ranges==0){
            this.liveBytes-=size;
        }else{
        }
        if(block.Memory!=null){
        }else if(TLock.Ranges!=0){
            Interlocked.Add(ref this.spilledBytes,-size);
        }else{
            this.spilledBytes-=size;
        }
    }
    private void FreeBlock(Partition p,int number){
        ref var block=ref p.Blocks[number];
        p.DeadBytes-=block.DeadBytes;
        if(p.Current==number){
            p.Current=0;
        }else{
        }
        if(p.Olds is {} all&&number<all.Length&&all[number] is {} olds){
            // 列挙を閉じた後の片付けが、まだここへ来ていなかった
            this.memory.Add(-ChargedOf(olds));
            p.OldCount-=olds.Count;
            all[number]=null;
        }else{
        }
        p.Ids[number]=0;
        this.FreeMemory(ref block);
        if(block.File>=0){
            this.files!.Free(block.File,block.Size);
        }else{
        }
        block=new(){Born=long.MaxValue};
        p.FreeNumbers.Push(number);
    }
    private void FreeMemory(ref Block block){
        var bytes=0L;
        if(block.Memory!=null){
            NativeMemory.AlignedFree(block.Memory);
            block.Memory=null;
            bytes+=block.Size;
        }else{
        }
        NativeMemory.Free(block.Dead);
        block.Dead=null;
        this.memory.Add(-bytes-DeadMapBytes(block.Size));
    }
    /// <summary>不要な行が生きた行より多くなった区画を詰め直す。場所の足りないときは、次の機会に回す。</summary>
    private void CompactIfNeeded(Usage u,Partition p){
        if(p.OldCount!=0||p.DeadBytes<=p.LiveBytes||p.DeadBytes<BlockBytes||!this.HasRoom(SpareBytes)){
            return;
        }else{
        }
        var top=p.Top;
        for(var number=1;number<top;number++){
            ref var block=ref p.Blocks[number];
            if(block.Size==0||block.Spilling||block.DeadBytes*2L<block.Used){
                continue;
            }else{
            }
            if(!this.HasRoom(SpareBytes)){
                return;
            }else{
            }
            this.MoveRows(u,p,number);
        }
    }
    /// <summary>塊に残った生きた行を新しい塊へ写し、元の塊を手放す。途中で例外になっても、写した行には不要の印が付いているので表は壊れない。</summary>
    private void MoveRows(Usage u,Partition p,int number){
        if(p.Current==number){
            p.Current=0;
        }else{
        }
        p.Blocks[number].Pinned=true;
        try{
            var data=this.Whole(u,ref p.Blocks[number]);
            var used=p.Blocks[number].Used;
            for(var offset=0;offset<used;){
                var row=data+offset;
                var size=SizeOf(row);
                var at=offset;
                offset+=size;
                if(IsDead(ref p.Blocks[number],at)){
                    continue;
                }else{
                }
                var from=(ulong)((long)number<<16|(uint)at>>3);
                var to=this.Append(p,size,0,out var address);
                Unsafe.CopyBlockUnaligned(to,row,(uint)size);
                var i=(int)(HashOf(row)>>6)&p.Mask;
                while((p.Index[i]&AddressMask)!=from){
                    i=(i+1)&p.Mask;
                }
                p.Index[i]=p.Index[i]&~AddressMask|(ulong)address;
                this.Mark(p,number,at,size);
            }
        }finally{
            p.Blocks[number].Pinned=false;
        }
        this.FreeBlock(p,number);
    }
    /// <summary>塊の中身。ファイルにあれば、使う人の作業用の置き場へ読む。</summary>
    private byte* Whole(Usage u,ref Block block){
        if(block.Memory!=null){
            return block.Memory;
        }else{
            this.Grow(u,ref u.Work,ref u.WorkCapacity,block.Used);
            u.FileReads++;
            this.ReadFile(u,new(u.Work,block.Used),block.File);
            return u.Work;
        }
    }
}
