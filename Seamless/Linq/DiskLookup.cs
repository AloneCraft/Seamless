using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
namespace Seamless.Linq;
/// <summary>要素を持たず、キーがあるかどうかだけを調べる検索表の、要素の型。要素は保存しない。</summary>
internal readonly struct NoElement;
/// <summary>
/// メモリの上限から溢れた途中結果の検索表。1つのキーに、足した順に並ぶ要素を何件でも持つ。グループは、キーが最初に出た順に並ぶ。
/// 索引と中身を、別々のメモリマップした一時ファイルに置く。索引にはキーのハッシュ値を全部書くので、違うキーの中身はほとんど読まない。
/// 場所はファイルの先頭からの距離で表す。1つのスレッドからだけ使う。
/// </summary>
internal sealed unsafe class DiskLookup<TKey,TElement>:IDisposable{
    private struct Slot{
        public ulong Hash;
        /// <summary>グループの場所。0は空き。</summary>
        public long Group;
    }
    /// <summary>グループの先頭。すぐ後ろに比べるキーのバイト、元の値が違うときはそのバイト、その後ろに最初の要素が続く。</summary>
    private struct Header{
        public long First;
        public long Last;
        public long Count;
        /// <summary>次に出たキーのグループ。0は最後。</summary>
        public long Next;
        public int KeyLength;
        /// <summary>元の値のキーのバイトの長さ。比べるキーと同じで、別に書いていなければ -1。</summary>
        public int OriginalLength;
    }
    /// <summary>要素の先頭。すぐ後ろに要素のバイトが続く。</summary>
    private struct Element{
        /// <summary>同じキーの次の要素。0は最後。</summary>
        public long Next;
        public int Length;
    }
    private const int HeaderBytes=40;
    private const int ElementBytes=12;
    private const long FirstSlots=256;
    private readonly ExecutionScope scope;
    private readonly string? root;
    /// <summary>比べるキーを書く変換。</summary>
    private readonly global::Seamless.Execution.Codecs.IAdapter<TKey> keys;
    /// <summary>元の値のキーを読み書きする変換。<see cref="keys"/> が書いたバイトも読める。</summary>
    private readonly global::Seamless.Execution.Codecs.IAdapter<TKey> originals;
    /// <summary>比べるキーのバイトが、元の値のキーのバイトと違うことがあるか。</summary>
    private readonly bool writesOriginal;
    private readonly global::Seamless.Execution.Codecs.IAdapter<TElement>? elements;
    private readonly IEqualityComparer<TKey>? comparer;
    /// <summary>値に戻した要素のうち、いちばん大きいものの見積もり。</summary>
    private readonly ResourceReservation decoded;
    /// <summary>キーを書き出す場所。足りなくなるまで使い回す。</summary>
    private OwnedBuffer? buffer;
    private MappedTemporaryFile index;
    private readonly MappedTemporaryFile rows;
    private long slots=FirstSlots;
    private long groups;
    private long firstGroup;
    private long lastGroup;
    /// <summary>次に書く場所。0は「なし」を表すので使わない。</summary>
    private long end=8;
    private bool disposed;
    /// <param name="comparer">null なら、そろえた形のキーを書き出したバイトが同じかどうかで比べる。</param>
    /// <param name="root">置き場所。null なら、実行の設定に従う。</param>
    internal DiskLookup(ExecutionScope scope,IEqualityComparer<TKey>? comparer,string? root=null){
        this.scope=scope;
        this.root=root;
        this.comparer=comparer;
        this.originals=scope.Codecs.GetOriginal<TKey>();
        if(comparer is null){
            this.keys=scope.Codecs.Get<TKey>();
            this.writesOriginal=ComparedForm<TKey>.Differs||!ReferenceEquals(this.keys,this.originals)&&!LookupKeys.AreBytesEquality<TKey>();
        }else{
            // 比較器には、元の値のキーを渡す
            this.keys=this.originals;
        }
        if(typeof(TElement)!=typeof(NoElement)){
            this.elements=scope.Codecs.GetOriginal<TElement>();
        }else{
        }
        this.decoded=scope.Budget.ReserveMemory(0);
        try{
            this.index=new(scope,scope.CreateTemporaryFile(root),FirstSlots*sizeof(Slot));
            this.rows=new(scope,scope.CreateTemporaryFile(root),1<<12);
            scope.Own(this);
        }catch{
            this.Dispose();
            throw;
        }
    }
    internal void Add(TKey key,TElement value)=>this.Add(key,value,false);
    /// <summary>キーがなければ足す。あれば何も変えずに false。</summary>
    internal bool TryAddKey(TKey key,TElement value)=>this.Add(key,value,true);
    private bool Add(TKey key,TElement value,bool onlyNew){
        this.Check();
        return this.Add(key,this.Encode(this.Compared(key)),value,onlyNew);
    }
    /// <param name="key">元の値のキー。</param>
    /// <param name="bytes">比べる形で書き出したキー。</param>
    internal void AddEncoded(TKey key,ReadOnlySpan<byte> bytes,TElement value){
        this.Check();
        this.Add(key,bytes,value,false);
    }
    private bool Add(TKey key,ReadOnlySpan<byte> bytes,TElement value,bool onlyNew){
        var hash=this.HashOf(key,bytes);
        var group=this.Find(key,bytes,hash,out var slot);
        if(group!=0&&onlyNew){
            return false;
        }else{
        }
        if(group==0&&this.groups>=this.slots/2){
            this.GrowIndex();
            slot=this.FreeSlot((Slot*)this.index.Start,this.slots,hash);
        }else{
        }
        var length=0;
        if(typeof(TElement)!=typeof(NoElement)){
            length=this.elements!.GetEncodedLength(value);
        }else{
        }
        // 書き終えるまで、索引とグループからはたどれない。途中で例外になっても、前の内容がそのまま残る
        var at=this.end;
        var element=at;
        var originalLength=-1;
        if(group==0){
            var keyEnd=at+HeaderBytes+bytes.Length;
            if(this.writesOriginal){
                originalLength=this.WriteOriginal(keyEnd,key,bytes);
            }else{
            }
            element=Align(keyEnd+Math.Max(originalLength,0));
        }else{
        }
        var next=Align(checked(element+ElementBytes+length));
        this.rows.EnsureCapacity(next);
        if(typeof(TElement)!=typeof(NoElement)){
            var to=new Span<byte>(this.rows.Start+element+ElementBytes,length);
            // 前の書き込みが途中で失敗していても、書かれないすき間に残りを混ぜない
            to.Clear();
            this.elements!.Encode(value,to);
            this.Check();
        }else{
        }
        ref var written=ref *(Element*)(this.rows.Start+element);
        written.Next=0;
        written.Length=length;
        if(group==0){
            ref var header=ref this.HeaderAt(at);
            header.First=element;
            header.Last=element;
            header.Count=1;
            header.Next=0;
            header.KeyLength=bytes.Length;
            header.OriginalLength=originalLength;
            bytes.CopyTo(new Span<byte>(this.rows.Start+at+HeaderBytes,bytes.Length));
            if(this.lastGroup==0){
                this.firstGroup=at;
            }else{
                this.HeaderAt(this.lastGroup).Next=at;
            }
            this.lastGroup=at;
            this.groups++;
            ref var free=ref ((Slot*)this.index.Start)[slot];
            free.Hash=hash;
            free.Group=at;
        }else{
            ref var header=ref this.HeaderAt(group);
            ((Element*)(this.rows.Start+header.Last))->Next=element;
            header.Last=element;
            header.Count++;
        }
        this.end=next;
        this.scope.Budget.RecordTemporaryWrite((int)Math.Min(next-at,int.MaxValue));
        return true;
    }
    /// <summary>書いた量。</summary>
    internal long Bytes=>this.end+this.slots*sizeof(Slot);
    private TKey Compared(TKey key){
        if(this.comparer is null){
            return ComparedForm<TKey>.Of(key);
        }else{
            return key;
        }
    }
    /// <summary>元の値のキーを <paramref name="at"/> に書く。</summary>
    /// <returns>書いた長さ。比べるキーと同じバイトで、残さなくてよければ -1。</returns>
    private int WriteOriginal(long at,TKey key,ReadOnlySpan<byte> compared){
        var length=this.originals.GetEncodedLength(key);
        this.rows.EnsureCapacity(checked(at+length));
        var to=new Span<byte>(this.rows.Start+at,length);
        to.Clear();
        this.originals.Encode(key,to);
        this.Check();
        if(to.SequenceEqual(compared)){
            return -1;
        }else{
            return length;
        }
    }
    internal IEnumerable<IGrouping<TKey,TElement>> Groups(){
        this.Check();
        for(var group=this.firstGroup;group!=0;group=this.NextGroup(group)){
            yield return new Group(this,group);
        }
    }
    private long NextGroup(long group){
        this.Check();
        return this.HeaderAt(group).Next;
    }
    /// <summary>キーの最初の要素の場所。なければ0。</summary>
    internal long FindFirst(TKey key){
        var group=this.Find(key);
        if(group==0){
            return 0;
        }else{
            return this.HeaderAt(group).First;
        }
    }
    internal bool ContainsKey(TKey key)=>this.Find(key)!=0;
    /// <param name="identity">見つけたグループの番号。なければ -1。</param>
    internal IGrouping<TKey,TElement>? FindGroup(TKey key,out long identity){
        identity=this.Find(key);
        if(identity==0){
            identity=-1;
            return null;
        }else{
            return new Group(this,identity);
        }
    }
    private long Find(TKey key){
        this.Check();
        if(this.comparer is null){
            var bytes=this.Encode(ComparedForm<TKey>.Of(key));
            return this.Find(key,bytes,this.HashOf(key,bytes),out _);
        }else{
            return this.Find(key,default,this.HashOf(key,default),out _);
        }
    }
    /// <summary>キーを書き出す。次に書き出すまで使える。</summary>
    private ReadOnlySpan<byte> Encode(TKey key){
        var length=this.keys.GetEncodedLength(key);
        if(this.buffer is null||this.buffer.Memory.Length<length){
            var larger=this.scope.Rent(Math.Max(length,16));
            this.buffer?.Dispose();
            this.buffer=larger;
        }else{
        }
        var to=this.buffer.Memory.Span[..length];
        to.Clear();
        this.keys.Encode(key,to);
        return to;
    }
    private ulong HashOf(TKey key,ReadOnlySpan<byte> bytes){
        if(this.comparer is null){
            return RowBytes.Hash(bytes);
        }else if(key is null){
            return 0;
        }else{
            // 比較器のハッシュ値は偏ることがあるので、索引の全体へ散らす
            var hash=(uint)this.comparer.GetHashCode(key)*0x9E3779B97F4A7C15UL;
            return hash^hash>>32;
        }
    }
    /// <param name="slot">見つからなければ、足すときに使う枠。</param>
    /// <returns>グループの場所。なければ0。</returns>
    private long Find(TKey key,ReadOnlySpan<byte> bytes,ulong hash,out long slot){
        var slots=(Slot*)this.index.Start;
        slot=(long)(hash&(ulong)(this.slots-1));
        while(true){
            var group=slots[slot].Group;
            if(group==0){
                return 0;
            }else if(slots[slot].Hash==hash&&this.Matches(group,key,bytes)){
                return group;
            }else{
                slot=(slot+1)&(this.slots-1);
            }
        }
    }
    private bool Matches(long group,TKey key,ReadOnlySpan<byte> bytes){
        var stored=this.KeyBytes(group);
        this.scope.Budget.RecordTemporaryRead(stored.Length);
        if(this.comparer is null){
            return stored.SequenceEqual(bytes);
        }else{
            return this.comparer.Equals(key,this.DecodeKey(group));
        }
    }
    private long FreeSlot(Slot* table,long size,ulong hash){
        var slot=(long)(hash&(ulong)(size-1));
        while(table[slot].Group!=0){
            slot=(slot+1)&(size-1);
        }
        return slot;
    }
    private void GrowIndex(){
        var size=checked(this.slots*2);
        var larger=new MappedTemporaryFile(this.scope,this.scope.CreateTemporaryFile(this.root),checked(size*sizeof(Slot)));
        var from=(Slot*)this.index.Start;
        var to=(Slot*)larger.Start;
        for(var i=0L;i<this.slots;i++){
            if(from[i].Group!=0){
                to[this.FreeSlot(to,size,from[i].Hash)]=from[i];
            }else{
            }
        }
        this.index.Dispose();
        this.index=larger;
        this.slots=size;
    }
    private static long Align(long at)=>(at+7)&~7L;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private ref Header HeaderAt(long group)=>ref *(Header*)(this.rows.Start+group);
    private ReadOnlySpan<byte> KeyBytes(long group)=>new(this.rows.Start+group+HeaderBytes,this.HeaderAt(group).KeyLength);
    /// <summary>グループのキーを、最初に出た元の値に戻す。</summary>
    private TKey DecodeKey(long group){
        this.Check();
        var bytes=this.KeyBytes(group);
        var originalLength=this.HeaderAt(group).OriginalLength;
        if(originalLength>=0){
            bytes=new(this.rows.Start+group+HeaderBytes+bytes.Length,originalLength);
        }else{
        }
        this.ReserveDecoded(bytes.Length);
        return this.originals.Decode(bytes);
    }
    /// <summary>値に戻すときに使うメモリを予約する。いちばん大きいものの分だけを持ち続ける。</summary>
    private void ReserveDecoded(int length){
        var size=checked(96+4L*length);
        if(size<=this.decoded.Bytes){
        }else if(size>this.scope.Budget.MemoryLimitBytes){
            throw new ResourceLimitException(ResourceLimitKind.SingleElement,size,this.scope.Budget.MemoryLimitBytes);
        }else{
            this.decoded.Resize(size);
        }
    }
    private IEnumerable<TElement> ReadValues(long group){
        using var operation=this.scope.EnterDependent();
        for(var at=this.FirstElement(group);at!=0;){
            yield return this.ReadNext(ref at);
        }
    }
    private long FirstElement(long group){
        this.Check();
        return this.HeaderAt(group).First;
    }
    /// <summary>要素を値に戻し、<paramref name="at"/> を同じキーの次の要素へ進める。最後なら0にする。</summary>
    internal TElement ReadNext(ref long at){
        this.Check();
        ref var element=ref *(Element*)(this.rows.Start+at);
        var bytes=new ReadOnlySpan<byte>(this.rows.Start+at+ElementBytes,element.Length);
        at=element.Next;
        this.scope.Budget.RecordTemporaryRead(ElementBytes+bytes.Length);
        if(typeof(TElement)==typeof(NoElement)){
            return default!;
        }else{
            this.ReserveDecoded(bytes.Length);
            return this.elements!.Decode(bytes);
        }
    }
    private void Check(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        this.scope.ThrowIfUnavailable();
    }
    public void Dispose(){
        if(this.disposed){
            return;
        }else{
        }
        this.disposed=true;
        try{
            // 作る途中で失敗したときは null のものがある
            this.index?.Dispose();
        }finally{
            try{
                this.rows?.Dispose();
            }finally{
                this.buffer?.Dispose();
                this.decoded.Dispose();
                this.scope.Release(this);
            }
        }
    }
    private sealed class Group(DiskLookup<TKey,TElement> owner,long at):IGrouping<TKey,TElement>,IKnownGroupingCount{
        public TKey Key=>owner.DecodeKey(at);
        long IKnownGroupingCount.Count{
            get{
                owner.Check();
                return owner.HeaderAt(at).Count;
            }
        }
        public IEnumerator<TElement> GetEnumerator()=>owner.ReadValues(at).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}
