using EqualityEmpty = Seamless.Collections.Tsavorite.EqualityEmpty;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SpanByteStoreAllocator = Tsavorite.core.SpanByteAllocator<
    Tsavorite.core.StoreFunctions<
        Tsavorite.core.SpanByteComparer,
        Tsavorite.core.DefaultRecordTriggers
    >
>;
using SpanByteStoreFunctions = Tsavorite.core.StoreFunctions<
    Tsavorite.core.SpanByteComparer,
    Tsavorite.core.DefaultRecordTriggers
>;
using Garnet.common;
using Seamless.Collections;
using Tsavorite.core;
namespace Seamless.Collections.Tsavorite;

/// <summary>
/// キーを持つレコードの集合のマルチ用の操作用オブジェクト。並列区間(<see cref="SetStore{TKey,TRecord}.BeginParallel"/>)の中で、スレッドごとに作る。
/// 件数を管理しないので、件数の窓口は持たない。件数は <see cref="ScanCount"/> が毎回全件を数える。
/// </summary>
[DebuggerDisplay("EntryCount={EntryCount}")]
public sealed class ParallelSet<TKey, TRecord>:Collection<TKey,TRecord,global::Seamless.Collections.Serializers.Auto<TKey>,global::Seamless.Collections.Serializers.KeyedRecord<TKey,TRecord>,ParallelAccess>, global::Seamless.Collections.IUnorderedEnumerable<TRecord>
    where TRecord : IRecord<TKey> {
    internal ParallelSet(CollectionStore<TKey,TRecord> collectionStore,ParallelRegionState region) : base(collectionStore,region) {
    }
    /// <summary>新規行を追加する。同じ行があれば false を返し、値の異なる同一キーの行があれば例外を送出する。</summary>
    public bool Add(TRecord item) {
        var key=item.Key;
        while(true){
            var result=this.PrivateTryAdd(key,item);
            if(result==TryAddResult.Success){return true;}
            if(result==TryAddResult.LogFull){throw this.ThrowLogFull();}
            // 重複の検出後に別スレッドが削除した場合は、新規追加を試し直す。
            if(!this.TryGetValue(key,out var existing)){continue;}
            if(global::System.Collections.Generic.EqualityComparer<TRecord>.Default.Equals(existing,item)){return false;}
            throw new global::Seamless.Database.PrimaryKeyViolationException(key!, $"An item with key '{key}' has different values.");
        }
    }
    public bool Contains(TRecord item) {
        if(!this.TryGetValue(item.Key,out var existing)){return false;}
        return global::System.Collections.Generic.EqualityComparer<TRecord>.Default.Equals(existing,item);
    }
    public bool Remove(TRecord item) {
        if(!this.TryGetValue(item.Key,out var existing)){return false;}
        if(!global::System.Collections.Generic.EqualityComparer<TRecord>.Default.Equals(existing,item)){return false;}
        return this.Remove(item.Key);
    }
    public bool RemoveKey(TKey key) => this.Remove(key);
    /// <summary>全件を数える(毎回全走査)。他のスレッドが書いている途中でも呼べるが、その時点の値ではない。</summary>
    public long ScanCount() => this.ScanCountCore();
    /// <summary>レコードを 1 つずつ <typeparamref name="TStrategy"/> へ渡す。FLinq の生成コードが呼ぶ。</summary>
    public void Iterate<TStrategy>(ref TStrategy strategy)
        where TStrategy : struct, global::Seamless.Collections.Iteration.IStrategy<TStrategy,TRecord> => this.IterateValuesCore(ref strategy);
    public IEnumerator<TRecord> GetEnumerator() {
        this.VerifyThreadAffinity();
        return new Enumerator<ValueIterator,TRecord>(this.ReadSession,new(this.SerializationBudget),this.Store.Log.TailAddress,this);
    }
    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    public override bool IsDisposed => this.disposed;
    private bool disposed;
    protected override void Dispose(bool disposing) {
        if(this.disposed)
            return;
        this.disposed=true;
        base.Dispose(disposing);
    }
}
