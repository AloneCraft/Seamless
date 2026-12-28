using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Seamless.Collections.Iteration;
namespace Seamless.Transactions.Collections;

public interface ITransactionalTable<TKey,TRecord>:ITransactionParticipant where TKey:notnull{
    TransactionCollection<TKey,TRecord> For(TransactionScope scope);
}
internal interface ITableChanges:ITransactionChanges{
    bool HasPendingWrites{get;}
    /// <summary>今の中身へ戻れる位置を覚える。行は写さない。</summary>
    IDisposable CreateUndoPoint();
    /// <summary>位置まで戻した中身を新しい変更集合へ引き渡す。途中だった列挙が続かないように、この変更集合は使えなくする。</summary>
    ITransactionChanges Rewind(IDisposable point);
}
internal interface ITableChanges<TKey,TRecord>:ITableChanges where TKey:notnull{
    (bool Found,TRecord Row) Read(TKey key);
    void VisitFinalChanges(Action<TKey,(bool Found,TRecord Row),(bool Found,TRecord Row)> visit);
    void Set(TKey key,TRecord row);
    bool Add(TRecord row);
    bool Remove(TKey key);
    IEnumerable<TRecord> Rows(global::Seamless.Execution.QueryScanInput? input=null);
    void Iterate<TStrategy>(ref TStrategy strategy,global::Seamless.Execution.QueryScanInput? input=null) where TStrategy:struct,IStrategy<TStrategy,TRecord>;
    void IterateParallel<TStrategy>(ref TStrategy strategy,global::Seamless.Execution.QueryScanInput? input=null) where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>;
    global::Seamless.Execution.QueryResultBuffer<TResult> CreateResultBuffer<TResult>();
    global::Seamless.Execution.ExecutionScope CreateQueryScope();
    global::Seamless.Execution.QueryDictionaryBuffer<TResultKey,TResultValue> CreateDictionaryBuffer<TResultKey,TResultValue>(IEqualityComparer<TResultKey>? comparer) where TResultKey:notnull;
}

/// <summary>共通演算最適化が認識する取引行ソース。件数はsnapshotと私有変更を反映して走査する。</summary>
public sealed class TransactionRows<TKey,TRecord>(TransactionCollection<TKey,TRecord> collection):IEnumerable<TRecord> where TKey:notnull{
    /// <summary>生成器が証明したキー関数を、読取り専用取引が実際に使う索引と照合する。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public bool TryGetJoinIndex(Func<TRecord,TKey> expectedKey,out JoinIndex index){
        if(collection.MatchesReadOnlyJoinIndex(expectedKey)){
            index=new(collection);
            return true;
        }
        index=default;
        return false;
    }
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public readonly struct JoinIndex{
        private readonly TransactionCollection<TKey,TRecord> source;
        internal JoinIndex(TransactionCollection<TKey,TRecord> source)=>this.source=source;
        public bool TryGetValue(TKey key,[global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TRecord row)=>this.source.TryGetValue(key,out row);
    }
    public void Iterate<TStrategy>(ref TStrategy strategy) where TStrategy:struct,IStrategy<TStrategy,TRecord>{collection.Iterate(ref strategy);}
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public void IterateMeasured<TStrategy>(ref TStrategy strategy,global::Seamless.Execution.QueryScanInput input)
        where TStrategy:struct,IStrategy<TStrategy,TRecord>{collection.Iterate(ref strategy,input);}
    public void IterateParallel<TStrategy>(ref TStrategy strategy) where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{collection.IterateParallel(ref strategy);}
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public void IterateParallelMeasured<TStrategy>(ref TStrategy strategy,global::Seamless.Execution.QueryScanInput input)
        where TStrategy:struct,IParallelStrategy<TStrategy,TRecord>{collection.IterateParallel(ref strategy,input);}
    internal long GetLongCount(global::Seamless.Execution.QueryScanInput? input=null)=>collection.GetLongCount(input);
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Execution.QueryResultBuffer<TResult> CreateResultBuffer<TResult>()=>collection.CreateResultBuffer<TResult>();
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Execution.ExecutionScope CreateQueryScope()=>collection.CreateQueryScope();
    /// <summary>queryのproducer/worker/合成/後始末を、一つの取引operation内で完了させる。</summary>
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public TResult ExecuteQuery<TResult>(Func<TResult> query)=>collection.ExecuteQuery(query);
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public global::Seamless.Execution.QueryDictionaryBuffer<TResultKey,TResultValue> CreateDictionaryBuffer<TResultKey,TResultValue>(IEqualityComparer<TResultKey>? comparer) where TResultKey:notnull{
        return collection.CreateDictionaryBuffer<TResultKey,TResultValue>(comparer);
    }
    public IEnumerator<TRecord> GetEnumerator()=>collection.GetEnumerator();
    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public IEnumerable<TRecord> EnumerateMeasured(global::Seamless.Execution.QueryScanInput input)=>collection.Enumerate(input);
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
}
