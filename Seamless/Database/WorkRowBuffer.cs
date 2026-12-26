using System.Collections;
using System.Runtime.CompilerServices;
using Seamless.Collections;
using Seamless.Collections.Persisted;
using Seamless.Execution;

namespace Seamless.Database;

/// <summary>作業表がメモリーに置ける量の見張り。上限に届いたら、持ち主がファイルへ移す。</summary>
internal sealed class WorkMemory:IDisposable{
    private const long Step=4096;
    private readonly ExecutionScope scope;
    private readonly ResourceReservation reservation;
    private long used;
    private bool disposed;
    internal WorkMemory(ExecutionScope scope){
        this.scope=scope;
        this.reservation=scope.Budget.ReserveMemory(0);
        try{scope.Own(this);}
        catch{this.reservation.Dispose();throw;}
    }
    /// <summary>これだけ増やせるか。増やせなければ、量は変わらない。</summary>
    internal bool TryAdd(long bytes){
        var required=checked(this.used+bytes);
        if(required>this.reservation.Bytes){
            var limit=Math.Max(1,this.scope.Budget.MemoryLimitBytes/3);
            if(required>limit){return false;}
            // 1行ごとに予約し直さないように、まとめて増やす。
            var wide=Math.Min(limit,Math.Max(checked(required+Step),Math.Min(this.reservation.Bytes*2,this.reservation.Bytes+(1L<<20))));
            if(!this.reservation.TryResize(wide)&&!this.reservation.TryResize(required)){return false;}
        }
        this.used=required;
        return true;
    }
    internal void Remove(long bytes)=>this.used-=bytes;
    public void Dispose(){
        if(this.disposed){return;}
        this.disposed=true;
        try{this.reservation.Dispose();}
        finally{this.scope.Release(this);}
    }
}

/// <summary>足した順に並ぶ行。少ないうちはメモリーに置き、増えたら Persisted の並びへ移す。</summary>
internal sealed class WorkRowBuffer<T>:IDisposable where T:struct{
    private readonly ExecutionScope scope;
    private readonly WorkMemory memory;
    private readonly Func<T,long> extraBytes;
    private List<T>? rows=[];
    private global::Seamless.Execution.Store? store;
    private RandomAccessList<T>? disk;
    private int readers;

    internal WorkRowBuffer(ExecutionScope scope,Func<T,long> extraBytes){
        (this.scope,this.extraBytes)=(scope,extraBytes);
        this.memory=new(scope);
    }
    internal long Count=>this.disk?.Count??this.rows!.Count;
    internal T this[long index]=>this.disk is{} disk?disk[index]:this.rows![(int)index];
    /// <summary>行をその場で書き換えてよいか。ファイルに移った後と、読んでいる途中は、新しい並びを作る。</summary>
    internal bool CanEdit=>this.disk is null&&Volatile.Read(ref this.readers)==0;

    // List は倍に伸びるので、2行分とみなす。
    private long BytesOf(T row)=>2L*Unsafe.SizeOf<T>()+this.extraBytes(row);
    internal void Add(T row){
        if(this.disk is null){
            if(this.rows!.Count<int.MaxValue/2&&this.memory.TryAdd(this.BytesOf(row))){
                this.rows.Add(row);
                return;
            }
            this.Spill();
        }
        this.disk!.AddAsIs(row);
    }
    private void Spill(){
        var store=this.scope.CreateWorkStore();
        try{
            var disk=RuntimeHelpers.IsReferenceOrContainsReferences<T>()
                ?store.CreatePersistedRandomAccessList<T,WorkRowFormat<T>>("rows")
                :store.CreatePersistedRandomAccessList<T>("rows");
            // メモリーに置いたときと同じ値で読めるように、そろえずに移す
            foreach(var row in this.rows!){disk.AddAsIs(row);}
            (this.store,this.disk)=(store,disk);
        }catch{
            store.Dispose();
            throw;
        }
        this.rows=null;
        this.memory.Dispose();
    }

    /// <summary>行をその場で書き換える。<see cref="CanEdit"/> のときだけ使う。</summary>
    internal bool TrySet(long index,T row){
        var (before,after)=(this.BytesOf(this.rows![(int)index]),this.BytesOf(row));
        if(after>before&&!this.memory.TryAdd(after-before)){return false;}
        if(after<before){this.memory.Remove(before-after);}
        this.rows[(int)index]=row;
        return true;
    }
    /// <summary>始めの <paramref name="count"/> 行だけを残す。ファイルに移っていれば残せないので、false を返す。</summary>
    internal bool TryTruncate(long count){
        if(this.Count==count){return true;}
        if(this.disk is not null){return false;}
        for(var index=(int)count;index<this.rows!.Count;index++){this.memory.Remove(this.BytesOf(this.rows[index]));}
        this.rows.RemoveRange((int)count,this.rows.Count-(int)count);
        return true;
    }
    /// <summary>残さない行を、その場で詰める。<see cref="CanEdit"/> のときだけ使う。<paramref name="removed"/> は小さい順。</summary>
    internal void Remove(IEnumerable<long> removed){
        using var next=removed.GetEnumerator();
        var pending=next.MoveNext();
        var kept=0;
        for(var index=0;index<this.rows!.Count;index++){
            if(pending&&next.Current==index){
                this.memory.Remove(this.BytesOf(this.rows[index]));
                pending=next.MoveNext();
            }else{this.rows[kept++]=this.rows[index];}
        }
        this.rows.RemoveRange(kept,this.rows.Count-kept);
    }

    /// <summary>始めの <paramref name="count"/> 行を読む。読んでいる間に行を足しても、足した行は読まない。</summary>
    internal IUnorderedEnumerable<T> Read(long count)=>new Rows(this,count);
    private sealed class Rows(WorkRowBuffer<T> source,long count):IUnorderedEnumerable<T>{
        public IEnumerator<T> GetEnumerator(){
            Interlocked.Increment(ref source.readers);
            try{
                for(var index=0L;index<count;index++){
                    if((index&1023)==0){source.scope.ThrowIfUnavailable();}
                    yield return source[index];
                }
            }finally{Interlocked.Decrement(ref source.readers);}
        }
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }

    /// <summary>もう使わない並びを片付ける。まだ読んでいる途中なら、手続きが終わるときに片付ける。</summary>
    internal void Release(){if(Volatile.Read(ref this.readers)==0){this.Dispose();}}
    public void Dispose(){
        this.memory.Dispose();
        this.store?.Dispose();
    }
}

/// <summary>作業表のキー。全部のキーを1つの集合に入れる。少ないうちはメモリーに置き、増えたら Persisted の集合へ移す。</summary>
internal sealed class WorkKeySet<TRow>:IDisposable where TRow:struct{
    private readonly ExecutionScope scope;
    private readonly WorkMemory memory;
    private global::System.Collections.Generic.HashSet<WorkKey<TRow>>? keys=new(WorkRowShape<TRow>.KeyComparer);
    private global::Seamless.Execution.Store? store;
    private Seamless.Collections.Persisted.HashSet<WorkKey<TRow>,WorkKeyFormat<TRow>>? disk;

    internal WorkKeySet(ExecutionScope scope){
        this.scope=scope;
        this.memory=new(scope);
    }
    /// <summary>キーを1つずつ消せるか。ファイルに移った後は消せないので、作り直す。</summary>
    internal bool CanRemove=>this.disk is null;
    private static long BytesOf(WorkKey<TRow> key)=>2L*(Unsafe.SizeOf<WorkKey<TRow>>()+12)+WorkRowShape<TRow>.ExtraBytes(key.Columns);
    /// <summary>キーを足す。もうあれば false。</summary>
    internal bool Add(WorkKey<TRow> key){
        if(this.disk is null){
            if(this.keys!.Contains(key)){return false;}
            if(this.memory.TryAdd(BytesOf(key))){return this.keys.Add(key);}
            this.Spill();
        }
        return this.disk!.AddAsIs(key);
    }
    internal void Remove(WorkKey<TRow> key){if(this.keys!.Remove(key)){this.memory.Remove(BytesOf(key));}}
    private void Spill(){
        var store=this.scope.CreateWorkStore();
        try{
            var disk=store.CreatePersistedHashSet<WorkKey<TRow>,WorkKeyFormat<TRow>>("keys",WorkRowShape<TRow>.KeyComparer);
            foreach(var key in this.keys!){disk.AddAsIs(key);}
            (this.store,this.disk)=(store,disk);
        }catch{
            store.Dispose();
            throw;
        }
        this.keys=null;
        this.memory.Dispose();
    }
    public void Dispose(){
        this.memory.Dispose();
        this.store?.Dispose();
    }
}
