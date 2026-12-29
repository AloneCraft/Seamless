using global::System.Collections;
using global::System.Diagnostics.CodeAnalysis;
using global::System.Threading;
using global::Seamless.Collections.Partitioned;

namespace Seamless.Database;

// 取引を通さない表(db.X)。データ本体は範囲の錠の表で、1つの操作ごとに使用区間を開いて閉じる。
// 複数のスレッド(Manager・業務アプリ・複数のクライアント)から同時に使える。取引・WAL・版の管理は通らない(I6)。
// 列挙は始めた時点の内容を返す。行を読む間は錠を持たないので、列挙の途中で、同じ表や別の表を読み書きできる。
// 設計：Document/refactoring-designs/20261115-取引を通さない表の作り直し.md

internal static class DirectSetWrites{
    /// <summary>書き込みを断る DB なら、理由を付けて例外にする。</summary>
    internal static void Check(string? refusal){
        if(refusal is not null){
            throw new InvalidOperationException(refusal);
        }else{
        }
    }
}

/// <summary>成功した書き込みの回数。書く人どうしが同じ場所を奪い合わないように、置き場を分ける。</summary>
internal sealed class DirectSetVersion{
    private readonly PaddedLong[] counts=new PaddedLong[Environment.ProcessorCount];
    internal void Increment(){
        Interlocked.Increment(ref this.counts[(uint)Thread.GetCurrentProcessorId()%(uint)this.counts.Length].Value);
    }
    internal long Value{
        get{
            var sum=0L;
            for(var index=0;index<this.counts.Length;index++){
                sum+=Volatile.Read(ref this.counts[index].Value);
            }
            return sum;
        }
    }
}

/// <summary>キーで探索できる取引を通さない表。複数のスレッドから同時に使える。書き込みは取り消せず、障害後の復旧は保証しない。</summary>
public sealed class Set<TKey,TRecord>:IReadOnlyCollection<TRecord>,IDisposable where TRecord:global::Seamless.Collections.IRecord<TKey> {
    private readonly RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,RangeLock> table;
    private readonly string? writeRefusal;
    private readonly DirectSetVersion version=new();
    private bool disposed;
    internal Set(SetStore<TKey,TRecord,RangeLock> store,string? writeRefusal=null){
        this.table=store.Table;
        this.writeRefusal=writeRefusal;
    }
    private RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,RangeLock> Table{
        get{
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed),this);
            return this.table;
        }
    }
    /// <summary>件数。他のスレッドが書いている途中なら前後する。</summary>
    public long LongCount=>this.Table.Count;
    public int Count=>checked((int)this.Table.Count);
    /// <summary>表の版。成功した書き込みの回数の合計。値が同じなら、その間に書き込みが無かった。DB を開き直すと 0 から数える。</summary>
    public long Version=>this.version.Value;
    /// <summary>新規行を追加する。同じ行があれば false を返し、値の異なる同一キーの行があれば例外を送出する。</summary>
    public bool Add(TRecord item){
        DirectSetWrites.Check(this.writeRefusal);
        item=global::Seamless.Collections.StoredValue<TRecord>.Normalize(item);
        var table=this.Table;
        var use=table.Begin(true);
        try{
            while(true){
                if(table.Add(use,item.Key,item)){
                    this.version.Increment();
                    return true;
                }else if(table.TryGet(use,item.Key,out var existing)){
                    if(EqualityComparer<TRecord>.Default.Equals(existing,item)){
                        return false;
                    }else{
                        throw new PrimaryKeyViolationException(item.Key!,$"An item with key '{item.Key}' has different values.");
                    }
                }else{
                    // 足せなかった直後に、ほかの人が消した。もう一度足す。
                }
            }
        }finally{
            table.End(use);
        }
    }
    public bool Contains(TRecord item){
        item=global::Seamless.Collections.StoredValue<TRecord>.Normalize(item);
        return this.TryGetValue(item.Key,out var existing)&&EqualityComparer<TRecord>.Default.Equals(existing,item);
    }
    public bool ContainsKey(TKey key){
        var table=this.Table;
        var use=table.Begin(false);
        try{
            return table.Contains(use,key);
        }finally{
            table.End(use);
        }
    }
    public bool TryGetValue(TKey key,[MaybeNullWhen(false)] out TRecord value){
        var table=this.Table;
        var use=table.Begin(false);
        try{
            return table.TryGet(use,key,out value);
        }finally{
            table.End(use);
        }
    }
    /// <summary>キーと値が同じ行を消す。比べてから消すまで、ほかの人に変えさせないので、表全体を押さえる。</summary>
    public bool Remove(TRecord item){
        DirectSetWrites.Check(this.writeRefusal);
        item=global::Seamless.Collections.StoredValue<TRecord>.Normalize(item);
        if(!this.Contains(item)){
            return false;
        }else{
        }
        var table=this.Table;
        var use=table.Begin(true,true);
        try{
            if(table.TryGet(use,item.Key,out var existing)&&EqualityComparer<TRecord>.Default.Equals(existing,item)&&table.Remove(use,item.Key)){
                this.version.Increment();
                return true;
            }else{
                return false;
            }
        }finally{
            table.End(use);
        }
    }
    public bool RemoveKey(TKey key){
        DirectSetWrites.Check(this.writeRefusal);
        var table=this.Table;
        var use=table.Begin(true);
        try{
            if(table.Remove(use,key)){
                this.version.Increment();
                return true;
            }else{
                return false;
            }
        }finally{
            table.End(use);
        }
    }
    /// <summary>行を1つずつ渡す。FLinq の生成コードが呼ぶ。渡すのは、始めた時点の行。</summary>
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,TRecord> {
        using var rows=this.Table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            if(!TStrategy.Invoke(ref strategy,rows.Current)){
                return;
            }else{
            }
        }
    }
    /// <summary>始めた時点の行を列挙する。列挙を破棄するまで、変える前の行を残す分のメモリを使う。</summary>
    public IEnumerator<TRecord> GetEnumerator()=>this.Table.GetSnapshotEnumerator();
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    /// <summary>DB が閉じるときに呼ぶ。この後の操作は例外にする。</summary>
    public void Dispose()=>Volatile.Write(ref this.disposed,true);
}

/// <summary>キーの無い取引を通さない表。複数のスレッドから同時に使える。書き込みは取り消せず、障害後の復旧は保証しない。</summary>
public sealed class Set<TRecord>:IReadOnlyCollection<TRecord>,IDisposable where TRecord:notnull {
    private readonly RowTable<TRecord,TRecord,TRecord,WholeKeyRow<TRecord>,RangeLock> table;
    private readonly string? writeRefusal;
    private readonly DirectSetVersion version=new();
    private bool disposed;
    internal Set(HashSetStore<TRecord,RangeLock> store,string? writeRefusal=null){
        this.table=store.Table;
        this.writeRefusal=writeRefusal;
    }
    private RowTable<TRecord,TRecord,TRecord,WholeKeyRow<TRecord>,RangeLock> Table{
        get{
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed),this);
            return this.table;
        }
    }
    public long LongCount=>this.Table.Count;
    public int Count=>checked((int)this.Table.Count);
    /// <summary>表の版。成功した書き込みの回数の合計。DB を開き直すと 0 から数える。</summary>
    public long Version=>this.version.Value;
    /// <summary>追加する。すでにあれば false。</summary>
    public bool Add(TRecord item){
        DirectSetWrites.Check(this.writeRefusal);
        var table=this.Table;
        var use=table.Begin(true);
        try{
            if(table.Add(use,item,item)){
                this.version.Increment();
                return true;
            }else{
                return false;
            }
        }finally{
            table.End(use);
        }
    }
    public bool Contains(TRecord item){
        var table=this.Table;
        var use=table.Begin(false);
        try{
            return table.Contains(use,item);
        }finally{
            table.End(use);
        }
    }
    public bool Remove(TRecord item){
        DirectSetWrites.Check(this.writeRefusal);
        var table=this.Table;
        var use=table.Begin(true);
        try{
            if(table.Remove(use,item)){
                this.version.Increment();
                return true;
            }else{
                return false;
            }
        }finally{
            table.End(use);
        }
    }
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,TRecord> {
        using var rows=this.Table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            if(!TStrategy.Invoke(ref strategy,rows.Current)){
                return;
            }else{
            }
        }
    }
    public IEnumerator<TRecord> GetEnumerator()=>this.Table.GetSnapshotEnumerator();
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    public void Dispose()=>Volatile.Write(ref this.disposed,true);
}
