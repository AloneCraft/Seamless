using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Seamless.Execution;
namespace Seamless.Linq;

/// <summary>
/// 生成器用の集計の置き場。行は貯めず、グループごとに合計や件数の途中の値だけを持つ。
/// メモリの上限に達したら、もう出たグループは続けて集計し、新しいグループの行だけを <see cref="PartitionedLookupBuilder{TKey,TElement}"/> へ渡す。
/// 途中の値を持つグループは、渡した行のグループより必ず先に出ているので、続けて並べれば最初に出た順になる。
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class GroupTotals<TKey,TElement,TTotal>:IDisposable{
    private struct Entry{
        internal uint Hash;
        /// <summary>同じ桶の次のグループ。-1 は最後。</summary>
        internal int Next;
        internal TKey Key;
        internal TTotal Total;
    }
    private readonly ExecutionScope scope;
    /// <summary>値の型を標準の比べ方で比べるときは null。</summary>
    private readonly IEqualityComparer<TKey>? comparer;
    private readonly int maxExecutionSlots;
    private readonly ResourceReservation memory;
    /// <summary>途中の値に使う上限。</summary>
    private readonly long threshold;
    private readonly global::Seamless.Execution.Codecs.IAdapter<TKey>? keyCodec;
    /// <summary>使っている量。予約はこれより少し多めに取り、グループごとには予約しない。</summary>
    private long used=256;
    /// <summary>桶ごとの、最初のグループの番号に1を足したもの。0は空き。</summary>
    private int[] buckets=[];
    private Entry[] entries=[];
    private int count;
    /// <summary>もう新しいグループを増やさないか。</summary>
    private bool full;
    private bool built,read,disposed;
    private PartitionedLookupBuilder<TKey,TElement>? rest;
    public GroupTotals(ExecutionScope scope,IEqualityComparer<TKey>? comparer=null,bool allowParallel=false):this(scope,comparer,allowParallel?scope.MaximumQueryWorkers:1){}
    public GroupTotals(ExecutionScope scope,IEqualityComparer<TKey>? comparer,int maxExecutionSlots){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxExecutionSlots);
        scope.ThrowIfUnavailable();
        this.scope=scope;
        this.maxExecutionSlots=maxExecutionSlots;
        if(typeof(TKey).IsValueType){
            if(comparer is not null&&!ReferenceEquals(comparer,EqualityComparer<TKey>.Default)){
                this.comparer=comparer;
            }else{
            }
        }else{
            this.comparer=comparer??EqualityComparer<TKey>.Default;
        }
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()&&scope.Codecs.CanEncode<TKey>()){
            this.keyCodec=scope.Codecs.Get<TKey>();
        }else{
        }
        if(!RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()&&PartitionedLookupBuilder<TKey,TElement>.CanSpill(scope)){
            this.threshold=Math.Max(256,scope.Budget.AvailableMemoryBytes/4);
        }else{
            // 行をファイルへ逃がせないか、逃がしてもキーがメモリに残る。途中の値を持ち続けるほうが少なくて済む
            this.threshold=long.MaxValue;
        }
        this.memory=scope.Budget.ReserveMemory(this.used);
        try{
            scope.Own(this);
        }catch{
            this.memory.Dispose();
            throw;
        }
    }
    /// <summary>メモリに途中の値を持つグループの数。</summary>
    internal int Count=>this.count;
    /// <summary>新しいグループの行を、貯める側へ渡したか。</summary>
    internal bool HasRest=>this.rest is not null;
    public void Build(Action<GroupTotals<TKey,TElement,TTotal>> producer){
        ArgumentNullException.ThrowIfNull(producer);
        this.Check();
        if(this.built){
            throw new InvalidOperationException("The totals can only be built once.");
        }else{
        }
        this.built=true;
        try{
            producer(this);
            this.rest?.End();
        }catch(OperationCanceledException){
            this.rest?.Abort(true);
            throw;
        }catch{
            this.rest?.Abort(false);
            throw;
        }
    }
    /// <summary>グループの途中の値を返す。なければ作る。</summary>
    /// <returns>新しいグループを増やせなければ、どこも指さない参照。その行は <see cref="AddRest"/> へ渡す。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public ref TTotal Find(TKey key,out bool exists){
        var hash=this.HashOf(key);
        var buckets=this.buckets;
        if(buckets.Length!=0){
            var entries=this.entries;
            for(var group=buckets[hash&(uint)(buckets.Length-1)]-1;group>=0;group=entries[group].Next){
                ref var entry=ref entries[group];
                if(entry.Hash==hash&&this.IsSame(entry.Key,key)){
                    exists=true;
                    return ref entry.Total;
                }else{
                }
            }
        }else{
        }
        exists=false;
        return ref this.Add(key,hash);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private uint HashOf(TKey key){
        if(typeof(TKey).IsValueType&&this.comparer is null){
            return LookupKeys.Spread(EqualityComparer<TKey>.Default.GetHashCode(key!));
        }else if(key is null){
            return 0;
        }else{
            return LookupKeys.Spread(this.comparer!.GetHashCode(key));
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private bool IsSame(TKey stored,TKey key){
        if(typeof(TKey).IsValueType&&this.comparer is null){
            return EqualityComparer<TKey>.Default.Equals(stored,key);
        }else{
            return this.comparer!.Equals(stored,key);
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]private ref TTotal Add(TKey key,uint hash){
        if(this.full||!this.TryUse(key)){
            // 途中の値を持つグループが、渡した行のグループより先に出ているように、これからは増やさない
            this.full=true;
            return ref Unsafe.NullRef<TTotal>();
        }else{
        }
        var group=this.count;
        if(group==this.entries.Length){
            var size=Larger(group);
            Array.Resize(ref this.entries,size);
            this.buckets=new int[size];
            for(var i=0;i<group;i++){
                this.Link(i);
            }
        }else{
        }
        this.entries[group]=new(){Hash=hash,Key=key};
        this.Link(group);
        this.count++;
        return ref this.entries[group].Total;
    }
    private void Link(int group){
        ref var bucket=ref this.buckets[this.entries[group].Hash&(uint)(this.buckets.Length-1)];
        this.entries[group].Next=bucket-1;
        bucket=group+1;
    }
    private static int Larger(int size)=>checked(Math.Max(4,size*2));
    private bool TryUse(TKey key){
        var need=this.used;
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()){
            if(key is string text){
                need+=32+2L*text.Length;
            }else if(this.keyCodec is null||key is null){
                need+=128;
            }else{
                need=checked(need+32+4L*this.keyCodec.GetEncodedLength(key));
            }
        }else{
        }
        // 倍にして写す間は、前の配列も残っている
        var overlap=0L;
        if(this.count==this.entries.Length){
            need+=(Larger(this.count)-this.count)*(Unsafe.SizeOf<Entry>()+4L);
            overlap=this.count*(Unsafe.SizeOf<Entry>()+4L);
        }else{
        }
        var least=checked(need+overlap);
        if(need>this.threshold){
            return false;
        }else if(least<=this.memory.Bytes||this.memory.TryResize(Math.Max(least,Math.Min(least+least/4,this.threshold)))||this.memory.TryResize(least)){
            this.used=need;
            return true;
        }else{
            return false;
        }
    }
    /// <summary>途中の値を持てなかったグループの行を渡す。</summary>
    public void AddRest(TKey key,TElement element){
        if(this.rest is null){
            this.rest=new(this.scope,this.comparer,this.maxExecutionSlots);
            this.rest.Begin();
        }else{
        }
        this.rest.Add(key,element);
    }
    /// <summary>グループを、最初に出た順に返す。途中の値は、読み終えると手放すので、1回だけ読める。</summary>
    public Enumerator GetEnumerator(){
        this.Check();
        if(this.read){
            throw new InvalidOperationException("The totals can only be read once.");
        }else{
        }
        this.read=true;
        return new(this);
    }
    private void Clear(){
        this.entries=[];
        this.buckets=[];
        this.count=0;
        this.memory.Resize(0);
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
            this.rest?.Dispose();
        }finally{
            this.Clear();
            this.memory.Dispose();
            this.scope.Release(this);
        }
    }
    /// <summary>1つのグループ。<see cref="Rows"/> が null なら途中の値を、そうでなければ行を持つ。</summary>
    public readonly struct Group(TKey key,TTotal total,IGrouping<TKey,TElement>? rows){
        public readonly TKey Key=key;
        public readonly TTotal Total=total;
        public readonly IGrouping<TKey,TElement>? Rows=rows;
    }
    public struct Enumerator(GroupTotals<TKey,TElement,TTotal> owner):IDisposable{
        private readonly GroupTotals<TKey,TElement,TTotal> owner=owner;
        private int next=0;
        private IEnumerator<IGrouping<TKey,TElement>>? rest=null;
        public Group Current{get;private set;}=default;
        public bool MoveNext(){
            var owner=this.owner;
            owner.Check();
            if(this.next<owner.count){
                ref var entry=ref owner.entries[this.next++];
                this.Current=new(entry.Key,entry.Total,null);
                return true;
            }else if(owner.rest is null){
                return false;
            }else{
            }
            if(this.rest is null){
                // 行のまま残ったグループの番になったら、途中の値のメモリを、行と結果のために返す
                owner.Clear();
                this.rest=owner.rest.Groups().GetEnumerator();
            }else{
            }
            if(this.rest.MoveNext()){
                this.Current=new(default!,default!,this.rest.Current);
                return true;
            }else{
                return false;
            }
        }
        public void Dispose()=>this.rest?.Dispose();
    }
}
