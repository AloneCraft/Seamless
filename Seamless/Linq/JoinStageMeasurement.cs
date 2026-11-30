using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;

namespace Seamless.Linq;

/// <summary>段階の詳細実行で、標準 LINQ の Join が実際に進めた列挙子を観測する。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class JoinStageMeasurement:IDisposable{
    private static readonly AsyncLocal<JoinStageMeasurement?> current=new();
    private readonly JoinStageMeasurement? parent;
    private readonly List<Counts> observations=new();
    private bool closed;
    private long dropped;
    public const int MaximumJoins=16;

    public JoinStageMeasurement(){
        this.parent=current.Value;
        current.Value=this;
    }

    public static IEnumerable<TResult> Join<TOuter,TInner,TKey,TResult>(IEnumerable<TOuter> outer,IEnumerable<TInner> inner,
        Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner,TResult> resultSelector)=>
        Join(outer,inner,outerKeySelector,innerKeySelector,resultSelector,null);

    public static IEnumerable<TResult> Join<TOuter,TInner,TKey,TResult>(IEnumerable<TOuter> outer,IEnumerable<TInner> inner,
        Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner,TResult> resultSelector,IEqualityComparer<TKey>? comparer){
        var scope=current.Value;
        if(scope is null||outer is null||inner is null||outerKeySelector is null||innerKeySelector is null||resultSelector is null){
            return global::System.Linq.Enumerable.Join(outer!,inner!,outerKeySelector!,innerKeySelector!,resultSelector!,comparer);
        }
        var counts=scope.Enter();
        if(counts is null){return global::System.Linq.Enumerable.Join(outer,inner,outerKeySelector,innerKeySelector,resultSelector,comparer);}
        // Enumerable.Join は空の外側配列を特別扱いする。その型を保ち、内側の取得順と検証順も標準 LINQ に任せる。
        var left=outer is TOuter[] {Length:0}?outer:new Measured<TOuter>(outer,counts.Left);
        var right=new Measured<TInner>(inner,counts.Right);
        var result=global::System.Linq.Enumerable.Join(left,right,outerKeySelector,innerKeySelector,resultSelector,comparer);
        return new Measured<TResult>(result,counts.Output);
    }

    private Counts? Enter(){
        lock(this.observations){
            if(this.closed){return null;}
            if(this.observations.Count==MaximumJoins){this.dropped++;return null;}
            var counts=new Counts();
            this.observations.Add(counts);
            return counts;
        }
    }

    public static GeneratedCounter? EnterGenerated()=>current.Value?.Enter() is {} counts?new(counts):null;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class GeneratedCounter{
        private readonly Counts counts;
        private int finished;
        internal GeneratedCounter(Counts counts){
            this.counts=counts;
            counts.Output.Open();
        }
        public void Left()=>Interlocked.Increment(ref this.counts.Left.Count);
        public void Right()=>Interlocked.Increment(ref this.counts.Right.Count);
        public void Output()=>Interlocked.Increment(ref this.counts.Output.Count);
        public void Complete(){
            if(Interlocked.Exchange(ref this.finished,1)==0){this.counts.Output.Close(exhausted:true);}
        }
    }

    public (long Left,long Right,long Output,bool Complete)[] Snapshot(){
        lock(this.observations){
            return this.observations.ConvertAll(counts=>(counts.Left.Count,counts.Right.Count,counts.Output.Count,counts.Output.Complete)).ToArray();
        }
    }
    public long Dropped{
        get{lock(this.observations){return this.dropped;}}
    }

    public void Dispose(){
        lock(this.observations){this.closed=true;}
        if(ReferenceEquals(current.Value,this)){current.Value=this.parent;}
    }

    internal sealed class Counts{
        internal Counter Left{get;}=new();
        internal Counter Right{get;}=new();
        internal Counter Output{get;}=new();
    }
    internal sealed class Counter{
        internal long Count;
        private int open,abandoned,finished;
        internal bool Complete=>this.finished!=0&&this.open==0&&this.abandoned==0;
        internal void Open()=>Interlocked.Increment(ref this.open);
        internal void Close(bool exhausted){
            if(exhausted){Interlocked.Increment(ref this.finished);}
            else{Interlocked.Increment(ref this.abandoned);}
            Interlocked.Decrement(ref this.open);
        }
    }
    private sealed class Measured<T>(IEnumerable<T> source,Counter counter):IEnumerable<T>{
        public IEnumerator<T> GetEnumerator()=>new Enumerator<T>(source.GetEnumerator(),counter);
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
    private sealed class Enumerator<T>:IEnumerator<T>{
        private readonly IEnumerator<T> inner;
        private readonly Counter counter;
        private bool exhausted,disposed;
        internal Enumerator(IEnumerator<T> inner,Counter counter){
            this.inner=inner;
            this.counter=counter;
            this.counter.Open();
        }
        public T Current=>this.inner.Current;
        object? IEnumerator.Current=>((IEnumerator)this.inner).Current;
        public bool MoveNext(){
            if(this.inner.MoveNext()){
                Interlocked.Increment(ref this.counter.Count);
                return true;
            }
            this.exhausted=true;
            return false;
        }
        public void Reset(){
            this.inner.Reset();
            this.exhausted=false;
        }
        public void Dispose(){
            if(this.disposed){return;}
            this.disposed=true;
            try{this.inner.Dispose();}
            finally{this.counter.Close(this.exhausted);}
        }
    }
}
