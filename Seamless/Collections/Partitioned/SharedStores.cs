using System;
using System.Collections.Generic;
namespace Seamless.Collections.Partitioned;
/// <summary>複数のスレッドから使える集合のデータ本体。使うたびに <see cref="BeginRead"/> か <see cref="BeginWrite"/> で使用区間を始める。</summary>
public sealed class HashSetStore<T,TLock>:IDisposable where TLock:struct,ISharedLockStrategy{
    private readonly RowTable<T,T,T,WholeKeyRow<T>,TLock> table;
    internal HashSetStore(RowTable<T,T,T,WholeKeyRow<T>,TLock> table)=>this.table=table;
    /// <summary>読むために使い始める。1つのスレッドが同時に始められるのは1つだけ。待っている間は、スレッドを止める。</summary>
    public HashSet<T,TLock> BeginRead()=>new(this.table,this.table.BeginRead());
    /// <summary>変えるために使い始める。取り消しはないので、途中で例外になっても、それまでの変更は残る。</summary>
    public HashSet<T,TLock> BeginWrite()=>new(this.table,this.table.BeginWrite());
    /// <summary>始めた時点の全件を、使用区間の外で読む。読んでいる間も、ほかの人は表を変えられる。</summary>
    public IEnumerable<T> ReadSnapshot(){
        using var rows=this.table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current;
        }
    }
    /// <summary>錠を待った回数と時間の合計。</summary>
    public LockWaits Waits=>this.table.Waits;
    public void Dispose()=>this.table.Dispose();
}
/// <summary>複数のスレッドから使える、キーを含む行の集合のデータ本体。使うたびに <see cref="BeginRead"/> か <see cref="BeginWrite"/> で使用区間を始める。</summary>
public sealed class SetStore<TKey,TRecord,TLock>:IDisposable where TRecord:IRecord<TKey> where TLock:struct,ISharedLockStrategy{
    private readonly RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> table;
    internal SetStore(RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock> table)=>this.table=table;
    /// <summary>読むために使い始める。1つのスレッドが同時に始められるのは1つだけ。待っている間は、スレッドを止める。</summary>
    public Set<TKey,TRecord,TLock> BeginRead()=>new(this.table,this.table.BeginRead());
    /// <summary>変えるために使い始める。取り消しはないので、途中で例外になっても、それまでの変更は残る。</summary>
    public Set<TKey,TRecord,TLock> BeginWrite()=>new(this.table,this.table.BeginWrite());
    /// <summary>始めた時点の全件を、使用区間の外で読む。読んでいる間も、ほかの人は表を変えられる。</summary>
    public IEnumerable<TRecord> ReadSnapshot(){
        using var rows=this.table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current;
        }
    }
    /// <summary>錠を待った回数と時間の合計。</summary>
    public LockWaits Waits=>this.table.Waits;
    public void Dispose()=>this.table.Dispose();
}
/// <summary>複数のスレッドから使える辞書のデータ本体。使うたびに <see cref="BeginRead"/> か <see cref="BeginWrite"/> で使用区間を始める。</summary>
public sealed class DictionaryStore<TKey,TValue,TLock>:IDisposable where TLock:struct,ISharedLockStrategy{
    private readonly RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock> table;
    internal DictionaryStore(RowTable<TKey,TValue,KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock> table)=>this.table=table;
    /// <summary>読むために使い始める。1つのスレッドが同時に始められるのは1つだけ。待っている間は、スレッドを止める。</summary>
    public Dictionary<TKey,TValue,TLock> BeginRead()=>new(this.table,this.table.BeginRead());
    /// <summary>変えるために使い始める。取り消しはないので、途中で例外になっても、それまでの変更は残る。</summary>
    public Dictionary<TKey,TValue,TLock> BeginWrite()=>new(this.table,this.table.BeginWrite());
    /// <summary>始めた時点の全件を、使用区間の外で読む。読んでいる間も、ほかの人は表を変えられる。</summary>
    public IEnumerable<KeyValuePair<TKey,TValue>> ReadSnapshot(){
        using var rows=this.table.GetSnapshotEnumerator();
        while(rows.MoveNext()){
            yield return rows.Current;
        }
    }
    /// <summary>錠を待った回数と時間の合計。</summary>
    public LockWaits Waits=>this.table.Waits;
    public void Dispose()=>this.table.Dispose();
}
