using System;
using System.Collections.Generic;
namespace Seamless.Collections.Partitioned;
/// <summary>錠の種類を選べる集合のデータ本体。使うたびに <see cref="BeginRead"/> か <see cref="BeginWrite"/> で使用区間を始める。</summary>
public sealed class HashSetStore<T,TLock>:IContainerTable,IDisposable where TLock:struct,ILockStrategy{
    private readonly RowTable<T,T,T,WholeKeyRow<T>,TLock> table;
    internal HashSetStore(RowTable<T,T,T,WholeKeyRow<T>,TLock> table)=>this.table=table;
    /// <summary>取引を通さない表は、使用区間のオブジェクトを作らずに、表を直接使う。</summary>
    internal RowTable<T,T,T,WholeKeyRow<T>,TLock> Table=>this.table;
    TableUse IContainerTable.Rent(bool writes,bool whole)=>RowTable<T,T,T,WholeKeyRow<T>,TLock>.Usage.Rent(this.table,writes,whole);
    bool IContainerTable.UsesRanges=>TLock.Ranges!=0;
    IMemorySharer IContainerTable.Memory=>this.table;
    ITableHandle IContainerTable.Open(TableUse use)=>new HashSet<T,TLock>(this.table,(RowTable<T,T,T,WholeKeyRow<T>,TLock>.Usage)use,group:true);
    /// <summary>読むために使い始める。1つのスレッドが同時に始められるのは1つだけ。待っている間は、スレッドを止める。</summary>
    public HashSet<T,TLock> BeginRead()=>new(this.table,this.table.Begin(false));
    /// <summary>変えるために使い始める。取り消しはないので、途中で例外になっても、それまでの変更は残る。</summary>
    public HashSet<T,TLock> BeginWrite()=>new(this.table,this.table.Begin(true));
    /// <summary>表全体を押さえて、変えるために使い始める。範囲の錠の表で、大量に変えるときや、複数の行を1つのまとまりとして扱うときに使う。ほかの錠では <see cref="BeginWrite"/> と同じ。</summary>
    public HashSet<T,TLock> BeginExclusive()=>new(this.table,this.table.Begin(true,true));
    /// <summary>始めた時点の全件を、使用区間の外で読む。読んでいる間も、ほかの人は表を変えられる。</summary>
    public IEnumerable<T> ReadSnapshot(){
        using var rows=this.table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current;
        }
    }
    /// <summary>始めた時点の全件を、使用区間の外で <typeparamref name="TStrategy"/> に渡す。読んでいる間も、ほかの人は表を変えられる。</summary>
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,T>{
        this.table.IterateSnapshot(ref strategy);
    }
    /// <summary>
    /// 始めた時点の全件を、区画を分けて複数のスレッドで読み、途中の結果をまとめる。<paramref name="workers"/> が0なら、論理CPUの数にする。
    /// </summary>
    public void IterateParallel<TStrategy>(ref TStrategy strategy,int workers=0) where TStrategy:struct,global::Seamless.Collections.Iteration.IParallelStrategy<TStrategy,T>{
        this.table.IterateParallel(ref strategy,workers);
    }
    /// <summary>錠を待った回数と時間の合計。</summary>
    public LockWaits Waits=>this.table.Waits;
    internal LockWaits HeldFiles=>this.table.HeldFiles;
    public void Dispose()=>this.table.Dispose();
}
/// <summary>錠の種類を選べる、キーを含む行の集合のデータ本体。使うたびに <see cref="BeginRead"/> か <see cref="BeginWrite"/> で使用区間を始める。</summary>
public sealed class SetStore<TKey,TRecord,TLock>:IContainerTable,IDisposable where TRecord:IRecord<TKey> where TLock:struct,ILockStrategy{
    private readonly RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> table;
    internal SetStore(RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> table)=>this.table=table;
    /// <summary>取引を通さない表は、使用区間のオブジェクトを作らずに、表を直接使う。</summary>
    internal RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> Table=>this.table;
    TableUse IContainerTable.Rent(bool writes,bool whole)=>RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock>.Usage.Rent(this.table,writes,whole);
    bool IContainerTable.UsesRanges=>TLock.Ranges!=0;
    IMemorySharer IContainerTable.Memory=>this.table;
    ITableHandle IContainerTable.Open(TableUse use)=>new Set<TKey,TRecord,TLock>(this.table,(RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock>.Usage)use,group:true);
    /// <summary>読むために使い始める。1つのスレッドが同時に始められるのは1つだけ。待っている間は、スレッドを止める。</summary>
    public Set<TKey,TRecord,TLock> BeginRead()=>new(this.table,this.table.Begin(false));
    /// <summary>変えるために使い始める。取り消しはないので、途中で例外になっても、それまでの変更は残る。</summary>
    public Set<TKey,TRecord,TLock> BeginWrite()=>new(this.table,this.table.Begin(true));
    /// <summary>表全体を押さえて、変えるために使い始める。範囲の錠の表で、大量に変えるときや、複数の行を1つのまとまりとして扱うときに使う。ほかの錠では <see cref="BeginWrite"/> と同じ。</summary>
    public Set<TKey,TRecord,TLock> BeginExclusive()=>new(this.table,this.table.Begin(true,true));
    /// <summary>始めた時点の全件を、使用区間の外で読む。読んでいる間も、ほかの人は表を変えられる。</summary>
    public IEnumerable<TRecord> ReadSnapshot(){
        using var rows=this.table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current;
        }
    }
    /// <summary>始めた時点の全件を、使用区間の外で <typeparamref name="TStrategy"/> に渡す。読んでいる間も、ほかの人は表を変えられる。</summary>
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,TRecord>{
        this.table.IterateSnapshot(ref strategy);
    }
    /// <summary>
    /// 始めた時点の全件を、区画を分けて複数のスレッドで読み、途中の結果をまとめる。<paramref name="workers"/> が0なら、論理CPUの数にする。
    /// </summary>
    public void IterateParallel<TStrategy>(ref TStrategy strategy,int workers=0) where TStrategy:struct,global::Seamless.Collections.Iteration.IParallelStrategy<TStrategy,TRecord>{
        this.table.IterateParallel(ref strategy,workers);
    }
    /// <summary>錠を待った回数と時間の合計。</summary>
    public LockWaits Waits=>this.table.Waits;
    internal LockWaits HeldFiles=>this.table.HeldFiles;
    public void Dispose()=>this.table.Dispose();
}
/// <summary>錠の種類を選べる辞書のデータ本体。使うたびに <see cref="BeginRead"/> か <see cref="BeginWrite"/> で使用区間を始める。</summary>
public sealed class DictionaryStore<TKey,TValue,TLock>:IContainerTable,IDisposable where TLock:struct,ILockStrategy{
    private readonly RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock> table;
    internal DictionaryStore(RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock> table)=>this.table=table;
    TableUse IContainerTable.Rent(bool writes,bool whole)=>RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock>.Usage.Rent(this.table,writes,whole);
    bool IContainerTable.UsesRanges=>TLock.Ranges!=0;
    IMemorySharer IContainerTable.Memory=>this.table;
    ITableHandle IContainerTable.Open(TableUse use)=>new Dictionary<TKey,TValue,TLock>(this.table,(RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock>.Usage)use,group:true);
    /// <summary>読むために使い始める。1つのスレッドが同時に始められるのは1つだけ。待っている間は、スレッドを止める。</summary>
    public Dictionary<TKey,TValue,TLock> BeginRead()=>new(this.table,this.table.Begin(false));
    /// <summary>変えるために使い始める。取り消しはないので、途中で例外になっても、それまでの変更は残る。</summary>
    public Dictionary<TKey,TValue,TLock> BeginWrite()=>new(this.table,this.table.Begin(true));
    /// <summary>表全体を押さえて、変えるために使い始める。範囲の錠の表で、大量に変えるときや、複数の行を1つのまとまりとして扱うときに使う。ほかの錠では <see cref="BeginWrite"/> と同じ。</summary>
    public Dictionary<TKey,TValue,TLock> BeginExclusive()=>new(this.table,this.table.Begin(true,true));
    /// <summary>始めた時点の全件を、使用区間の外で読む。読んでいる間も、ほかの人は表を変えられる。</summary>
    public IEnumerable<KeyValuePair<TKey,TValue>> ReadSnapshot(){
        using var rows=this.table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current;
        }
    }
    /// <summary>始めた時点の全件を、使用区間の外で <typeparamref name="TStrategy"/> に渡す。読んでいる間も、ほかの人は表を変えられる。</summary>
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,global::Seamless.Collections.Iteration.IStrategy<TStrategy,KeyValuePair<TKey,TValue>>{
        this.table.IterateSnapshot(ref strategy);
    }
    /// <summary>
    /// 始めた時点の全件を、区画を分けて複数のスレッドで読み、途中の結果をまとめる。<paramref name="workers"/> が0なら、論理CPUの数にする。
    /// </summary>
    public void IterateParallel<TStrategy>(ref TStrategy strategy,int workers=0) where TStrategy:struct,global::Seamless.Collections.Iteration.IParallelStrategy<TStrategy,KeyValuePair<TKey,TValue>>{
        this.table.IterateParallel(ref strategy,workers);
    }
    /// <summary>錠を待った回数と時間の合計。</summary>
    public LockWaits Waits=>this.table.Waits;
    internal LockWaits HeldFiles=>this.table.HeldFiles;
    public void Dispose()=>this.table.Dispose();
}
