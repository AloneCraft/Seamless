using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Seamless.Execution;
namespace Seamless.Linq;
/// <summary>
/// クエリの途中結果の検索表。1つのキーに、足した順に並ぶ要素を何件でも持つ。グループは、キーが最初に出た順に並ぶ。
/// 少ないうちは値のままメモリに置き、上限に達したら全部を <see cref="DiskLookup{TKey,TElement}"/> へ移す。どちらでも結果は同じ。
/// 要素を <see cref="NoElement"/> にすると、キーがあるかどうかだけを覚える。1つのスレッドからだけ使う。
/// </summary>
internal abstract class ScopedLookup<TKey,TElement>:IDisposable{
    /// <summary>キーの比べ方を1回だけ選んで作る。</summary>
    /// <param name="comparer">null なら、そろえた形のキーを書き出したバイトが同じかどうかで比べる。グループのキーは、最初に出た元の値を返す。</param>
    internal static ScopedLookup<TKey,TElement> Create(ExecutionScope scope,IEqualityComparer<TKey>? comparer,bool allowSpill=true,ResourceBudget.MemoryPool? retentionPool=null,long maxRetention=0,IQueryStorageSource? storageSource=null){
        if(comparer is null){
            if(LookupKeys.AreBytesEquality<TKey>()&&!scope.Codecs.HasCustomCodecs){
                return new ScopedLookup<TKey,TElement,DefaultKeys<TKey>>(scope,default,null,allowSpill,retentionPool,maxRetention,storageSource);
            }else{
                return new ScopedLookup<TKey,TElement,EncodedKeys<TKey>>(scope,new(scope),null,allowSpill,retentionPool,maxRetention,storageSource);
            }
        }else if(typeof(TKey).IsValueType&&ReferenceEquals(comparer,EqualityComparer<TKey>.Default)){
            // クラスのキーでは機械語が共有され、標準の比較器を毎回取り出すことになるので、下で比較器を持っておく
            return new ScopedLookup<TKey,TElement,DefaultKeys<TKey>>(scope,default,comparer,allowSpill,retentionPool,maxRetention,storageSource);
        }else{
            return new ScopedLookup<TKey,TElement,ComparedKeys<TKey>>(scope,new(comparer),comparer,allowSpill,retentionPool,maxRetention,storageSource);
        }
    }
    internal abstract void Add(TKey key,TElement element);
    /// <summary>キーがなければ足す。あれば何も変えずに false。</summary>
    internal abstract bool TryAddKey(TKey key,TElement element);
    internal abstract bool ContainsKey(TKey key);
    /// <summary>一時ファイルへ書いた量。メモリにあれば0。</summary>
    internal abstract long FileBytes{get;}
    /// <summary>キーの最初の要素の場所。なければ0。全部を足し終えてから使う。</summary>
    internal abstract long FindFirst(TKey key);
    /// <summary>要素を読み、<paramref name="at"/> を同じキーの次の要素へ進める。最後なら0にする。</summary>
    internal abstract TElement ReadNext(ref long at);
    internal abstract IEnumerable<IGrouping<TKey,TElement>> Groups();
    /// <param name="identity">見つけたグループの番号。なければ -1。</param>
    internal abstract IGrouping<TKey,TElement>? FindGroup(TKey key,out long identity);
    public abstract void Dispose();
}
internal sealed class ScopedLookup<TKey,TElement,TKeys>:ScopedLookup<TKey,TElement> where TKeys:struct,ILookupKeys<TKey>{
    private struct Entry{
        public uint Hash;
        /// <summary>同じ桶の次のグループ。-1 は最後。</summary>
        public int Next;
        /// <summary>要素の番号。</summary>
        public int First;
        public int Last;
        public int Count;
        public TKey Key;
    }
    private struct Item{
        /// <summary>同じグループの次の要素。-1 は最後。</summary>
        public int Next;
        public TElement Value;
    }
    private readonly ExecutionScope scope;
    private readonly IEqualityComparer<TKey>? comparer;
    private readonly IQueryStorageSource? storageSource;
    private readonly global::Seamless.Execution.Codecs.IAdapter<TKey>? keyCodec;
    private readonly global::Seamless.Execution.Codecs.IAdapter<TElement>? elementCodec;
    private readonly bool spillAllowed;
    private readonly bool canSpill;
    /// <summary>メモリに置く上限。</summary>
    private readonly long threshold;
    private readonly ResourceReservation memory;
    private TKeys keys;
    /// <summary>使っている量。予約はこれより少し多めに取り、1行ごとには予約しない。</summary>
    private long used=256;
    /// <summary>桶ごとの、最初のグループの番号に1を足したもの。0は空き。</summary>
    private int[] buckets=[];
    private Entry[] entries=[];
    private Item[] items=[];
    private int groups;
    private int count;
    private DiskLookup<TKey,TElement>? disk;
    private bool disposed;
    internal ScopedLookup(ExecutionScope scope,TKeys keys,IEqualityComparer<TKey>? comparer,bool allowSpill,ResourceBudget.MemoryPool? retentionPool,long maxRetention,IQueryStorageSource? storageSource){
        this.scope=scope;
        this.keys=keys;
        this.comparer=comparer;
        this.storageSource=storageSource;
        if(scope.Codecs.CanEncode<TKey>()){
            this.keyCodec=scope.Codecs.Get<TKey>();
        }else{
        }
        if(typeof(TElement)!=typeof(NoElement)&&scope.Codecs.CanEncode<TElement>()){
            this.elementCodec=scope.Codecs.Get<TElement>();
        }else{
        }
        this.spillAllowed=allowSpill;
        this.canSpill=allowSpill&&this.keyCodec is not null&&(this.elementCodec is not null||typeof(TElement)==typeof(NoElement));
        if(retentionPool is null){
            this.threshold=Math.Max(256,(scope.Budget.MemoryLimitBytes-scope.Budget.MemoryBytes)/3);
            this.memory=scope.Budget.ReserveMemory(this.used);
        }else{
            this.threshold=maxRetention;
            this.memory=scope.Budget.ReserveMemory(this.used,retentionPool);
        }
        try{
            scope.Own(this);
        }catch{
            this.memory.Dispose();
            throw;
        }
    }
    internal override void Add(TKey key,TElement element){
        this.Check();
        if(this.disk is not null){
            this.disk.Add(key,element);
        }else{
            var hash=this.keys.Prepare(key);
            this.Append(key,hash,this.Find(key,hash),element);
        }
    }
    internal override long FileBytes=>this.disk?.Bytes??0;
    internal override bool TryAddKey(TKey key,TElement element){
        this.Check();
        if(this.disk is not null){
            return this.disk.TryAddKey(key,element);
        }else{
        }
        var hash=this.keys.Prepare(key);
        if(this.Find(key,hash)>=0){
            return false;
        }else{
            this.Append(key,hash,-1,element);
            return true;
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private int Find(TKey key,uint hash){
        var buckets=this.buckets;
        if(buckets.Length==0){
            return -1;
        }else{
        }
        var entries=this.entries;
        for(var group=buckets[hash&(uint)(buckets.Length-1)]-1;group>=0;group=entries[group].Next){
            ref var entry=ref entries[group];
            if(entry.Hash==hash&&this.keys.Matches(group,key,entry.Key)){
                return group;
            }else{
            }
        }
        return -1;
    }
    private void Append(TKey key,uint hash,int group,TElement element){
        var need=this.used+this.PayloadOf(key,group<0,element);
        // 倍にして写す間は、前の配列も残っている
        var overlap=0L;
        if(group<0){
            need+=this.keys.GrowthBytes(this.groups);
            if(this.groups==this.entries.Length){
                need+=(Larger(this.groups)-this.groups)*(Unsafe.SizeOf<Entry>()+4L);
                overlap=this.groups*(Unsafe.SizeOf<Entry>()+4L);
            }else{
            }
        }else{
        }
        if(typeof(TElement)!=typeof(NoElement)&&this.count==this.items.Length){
            need+=(Larger(this.count)-this.count)*(long)Unsafe.SizeOf<Item>();
            overlap=Math.Max(overlap,this.count*(long)Unsafe.SizeOf<Item>());
        }else{
        }
        if(!this.TryUse(need,overlap)){
            this.Spill();
            this.disk!.Add(key,element);
            return;
        }else{
        }
        if(group<0){
            group=this.AddGroup(key,hash);
        }else{
        }
        ref var entry=ref this.entries[group];
        if(typeof(TElement)!=typeof(NoElement)){
            if(this.count==this.items.Length){
                Array.Resize(ref this.items,Larger(this.count));
            }else{
            }
            this.items[this.count]=new(){Next=-1,Value=element};
            if(entry.Count==0){
                entry.First=this.count;
            }else{
                this.items[entry.Last].Next=this.count;
            }
            entry.Last=this.count;
        }else{
        }
        entry.Count=checked(entry.Count+1);
        this.count++;
    }
    private int AddGroup(TKey key,uint hash){
        var group=this.groups;
        if(group==this.entries.Length){
            var size=Larger(group);
            Array.Resize(ref this.entries,size);
            this.buckets=new int[size];
            for(var i=0;i<group;i++){
                this.Link(i);
            }
        }else{
        }
        this.keys.Keep(group);
        this.entries[group]=new(){Hash=hash,Key=key};
        this.Link(group);
        this.groups++;
        return group;
    }
    private void Link(int group){
        ref var bucket=ref this.buckets[this.entries[group].Hash&(uint)(this.buckets.Length-1)];
        this.entries[group].Next=bucket-1;
        bucket=group+1;
    }
    private static int Larger(int size)=>checked(Math.Max(4,size*2));
    /// <summary>配列の外にある、参照の先の大きさの見積もり。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private long PayloadOf(TKey key,bool isNew,TElement element){
        var size=0L;
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()&&isNew){
            size+=EstimateOf(this.keyCodec,key);
        }else{
        }
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TElement>()){
            size+=EstimateOf(this.elementCodec,element);
        }else{
        }
        return size;
    }
    private static long EstimateOf<T>(global::Seamless.Execution.Codecs.IAdapter<T>? codec,T value){
        if(codec is null){
            return 128;
        }else{
            return checked(32+4L*codec.GetEncodedLength(value));
        }
    }
    /// <returns>メモリに置けず、ファイルへ移す必要があれば false。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool TryUse(long need,long overlap){
        if(need+overlap<=this.memory.Bytes){
            this.used=need;
            return true;
        }else{
            return this.TryReserve(need,overlap);
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]private bool TryReserve(long need,long overlap){
        var least=checked(need+overlap);
        if(this.canSpill){
            if(need>this.threshold){
                return false;
            }else{
            }
        }else if(!this.spillAllowed){
            this.memory.Resize(least);
            this.used=need;
            return true;
        }else{
        }
        // 1行ごとに予約しないように、少し多めに取る
        if(this.memory.TryResize(Math.Max(least,Math.Min(least+least/4,this.threshold)))||this.memory.TryResize(least)){
            this.used=need;
            return true;
        }else if(this.canSpill){
            return false;
        }else if(this.keyCodec is null){
            throw new CodecUnavailableException(typeof(TKey));
        }else{
            throw new CodecUnavailableException(typeof(TElement));
        }
    }
    internal override bool ContainsKey(TKey key){
        this.Check();
        if(this.disk is not null){
            return this.disk.ContainsKey(key);
        }else{
            return this.Find(key,this.keys.Prepare(key))>=0;
        }
    }
    internal override long FindFirst(TKey key){
        this.Check();
        if(this.disk is not null){
            return this.disk.FindFirst(key);
        }else{
        }
        var group=this.Find(key,this.keys.Prepare(key));
        if(group<0){
            return 0;
        }else{
            return this.entries[group].First+1L;
        }
    }
    internal override TElement ReadNext(ref long at){
        this.Check();
        if(this.disk is not null){
            return this.disk.ReadNext(ref at);
        }else{
            ref var item=ref this.items[at-1];
            at=item.Next+1L;
            return item.Value;
        }
    }
    internal override IEnumerable<IGrouping<TKey,TElement>> Groups(){
        this.Check();
        if(this.disk is not null){
            return this.disk.Groups();
        }else{
            return this.ReadGroups();
        }
    }
    private IEnumerable<IGrouping<TKey,TElement>> ReadGroups(){
        for(var group=0;group<this.groups;group++){
            this.Check();
            yield return new Group(this,group);
        }
    }
    internal override IGrouping<TKey,TElement>? FindGroup(TKey key,out long identity){
        this.Check();
        if(this.disk is not null){
            return this.disk.FindGroup(key,out identity);
        }else{
        }
        var group=this.Find(key,this.keys.Prepare(key));
        identity=group;
        if(group<0){
            return null;
        }else{
            return new Group(this,group);
        }
    }
    private void Spill(){
        QuerySpillPlacementChoice placement=new(null,"GroupByCalibrationIneligible");
        if(this.storageSource is {} source&&this.comparer is null&&typeof(TKey)==typeof(int)&&typeof(TElement)==typeof(int)&&this.scope.Codecs.UsesDefaultInt32Codec){
            var snapshot=QuerySpillPlacement.Snapshot(source,this.scope.Budget);
            if(snapshot is not {HasRules:true}){
                placement=new(null,"NoPlacementCalibration");
            }else if(this.groups>=16&&this.groups==this.count){
                placement=QuerySpillPlacement.SelectMeasured(snapshot,source,QuerySpillPlacement.GroupBy,"distinct-prefix",
                    this.scope.TemporaryDirectory,this.scope.Budget.MemoryLimitBytes,this.scope.Budget.TemporaryStorageLimitBytes);
            }else{
            }
        }else{
        }
        var disk=new DiskLookup<TKey,TElement>(this.scope,this.comparer,placement.Directory);
        try{
            for(var group=0;group<this.groups;group++){
                ref var entry=ref this.entries[group];
                if(typeof(TElement)==typeof(NoElement)){
                    this.Move(disk,group,entry.Key,default!);
                }else{
                    for(var at=entry.First;at>=0;at=this.items[at].Next){
                        this.Move(disk,group,entry.Key,this.items[at].Value);
                    }
                }
            }
            if(this.storageSource is not null){
                QuerySpillPlacement.RecordOpened("GroupBySpillPlacement",placement);
            }else{
            }
        }catch{
            disk.Dispose();
            throw;
        }
        this.disk=disk;
        this.Clear();
        this.memory.Resize(0);
    }
    private void Move(DiskLookup<TKey,TElement> disk,int group,TKey key,TElement value){
        if(TKeys.UsesBytes){
            disk.AddEncoded(key,this.keys.BytesOf(group),value);
        }else{
            disk.Add(key,value);
        }
    }
    private void Clear(){
        this.keys.Clear();
        this.buckets=[];
        this.entries=[];
        this.items=[];
    }
    private void Check(){
        ObjectDisposedException.ThrowIf(this.disposed,this);
        this.scope.ThrowIfUnavailable();
    }
    public override void Dispose(){
        if(this.disposed){
            return;
        }else{
        }
        this.disposed=true;
        try{
            this.disk?.Dispose();
        }finally{
            this.Clear();
            this.memory.Dispose();
            this.scope.Release(this);
        }
    }
    private sealed class Group(ScopedLookup<TKey,TElement,TKeys> owner,int number):IGrouping<TKey,TElement>,IKnownGroupingCount{
        private ref Entry Entry{
            get{
                owner.Check();
                if(owner.disk is not null){
                    throw new InvalidOperationException("The group was read before the lookup was complete.");
                }else{
                    return ref owner.entries[number];
                }
            }
        }
        public TKey Key=>this.Entry.Key;
        long IKnownGroupingCount.Count=>this.Entry.Count;
        public IEnumerator<TElement> GetEnumerator()=>this.Read().GetEnumerator();
        private IEnumerable<TElement> Read(){
            using var operation=owner.scope.EnterDependent();
            for(var at=this.Entry.First+1L;at!=0;){
                yield return owner.ReadNext(ref at);
            }
        }
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}
