using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;

namespace Seamless.Linq;

/// <summary>段階の詳細実行で、標準 LINQ の Join が実際に進めた列挙子を観測する。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class JoinStageMeasurement:IDisposable{
    private static readonly AsyncLocal<JoinStageMeasurement?> current=new();
    private readonly JoinStageMeasurement? parent;
    private readonly List<Counts> observations=new();
    private readonly (int Number,string Site,PortKind Port,Action<object?> Observe)? sample;
    private bool closed;
    private long dropped;
    public const int MaximumJoins=16;
    public enum PortKind{Left,Right,Output}
    public enum LookupRoute{PrimaryKey,Hash,EmptyRight}

    public JoinStageMeasurement(){
        this.parent=current.Value;
        current.Value=this;
    }

    public JoinStageMeasurement(int number,string site,PortKind port,Action<object?> observe):this(){
        this.sample=(number,site,port,observe);
    }

    public static IEnumerable<TResult> Join<TOuter,TInner,TKey,TResult>(IEnumerable<TOuter> outer,IEnumerable<TInner> inner,
        Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner,TResult> resultSelector)=>
        Join(outer,inner,outerKeySelector,innerKeySelector,resultSelector,null);

    public static IEnumerable<TResult> Join<TOuter,TInner,TKey,TResult>(IEnumerable<TOuter> outer,IEnumerable<TInner> inner,
        Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner,TResult> resultSelector,IEqualityComparer<TKey>? comparer){
        return JoinAt(null,outer,inner,outerKeySelector,innerKeySelector,resultSelector,comparer);
    }

    public static IEnumerable<TResult> JoinAt<TOuter,TInner,TKey,TResult>(string? site,IEnumerable<TOuter> outer,IEnumerable<TInner> inner,
        Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<TOuter,TInner,TResult> resultSelector,IEqualityComparer<TKey>? comparer=null)=>
        JoinCore(site,null,outer,inner,outerKeySelector,innerKeySelector,resultSelector,comparer);

    /// <summary>標準 LINQ が進めた結合ポートを、段階の演算ノードへの引き渡しとして観測する。</summary>
    public static IEnumerable<TResult> JoinAtObserved<TOuter,TInner,TKey,TResult>(string? site,Action<PortKind>? observe,
        IEnumerable<TOuter> outer,IEnumerable<TInner> inner,Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,
        Func<TOuter,TInner,TResult> resultSelector,IEqualityComparer<TKey>? comparer=null)=>
        JoinCore(site,observe,outer,inner,outerKeySelector,innerKeySelector,resultSelector,comparer);

    private static IEnumerable<TResult> JoinCore<TOuter,TInner,TKey,TResult>(string? site,Action<PortKind>? observe,
        IEnumerable<TOuter> outer,IEnumerable<TInner> inner,Func<TOuter,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,
        Func<TOuter,TInner,TResult> resultSelector,IEqualityComparer<TKey>? comparer){
        var scope=current.Value;
        if(scope is null||outer is null||inner is null||outerKeySelector is null||innerKeySelector is null||resultSelector is null){
            return global::System.Linq.Enumerable.Join(outer!,inner!,outerKeySelector!,innerKeySelector!,resultSelector!,comparer);
        }
        var counts=scope.Enter(site);
        if(counts is null){return global::System.Linq.Enumerable.Join(outer,inner,outerKeySelector,innerKeySelector,resultSelector,comparer);}
        if(observe is not null){
            counts.Left.Advanced=()=>observe(PortKind.Left);
            counts.Right.Advanced=()=>observe(PortKind.Right);
            counts.Output.Advanced=()=>observe(PortKind.Output);
        }
        // Enumerable.Join は空の外側配列を特別扱いする。その型を保ち、内側の取得順と検証順も標準 LINQ に任せる。
        var left=outer is TOuter[] {Length:0}?outer:new Measured<TOuter>(outer,counts.Left);
        var right=new Measured<TInner>(inner,counts.Right);
        var result=global::System.Linq.Enumerable.Join(left,right,outerKeySelector,innerKeySelector,resultSelector,comparer);
        return new Measured<TResult>(result,counts.Output);
    }

    private Counts? Enter(string? site){
        lock(this.observations){
            if(this.closed){return null;}
            if(this.observations.Count==MaximumJoins){this.dropped++;return null;}
            var counts=new Counts{Site=site};
            if(this.sample is {} target&&target.Number==this.observations.Count+1&&target.Site==site){
                (target.Port switch{PortKind.Left=>counts.Left,PortKind.Right=>counts.Right,_=>counts.Output}).Sample=target.Observe;
            }
            this.observations.Add(counts);
            return counts;
        }
    }

    public static GeneratedCounter? EnterGenerated()=>EnterGenerated(null);
    public static GeneratedCounter? EnterGenerated(string? site)=>current.Value?.Enter(site) is {} counts?new(counts):null;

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
        public void Left<T>(T value)=>this.counts.Left.Add(value);
        public void Right<T>(T value)=>this.counts.Right.Add(value);
        public void Output<T>(T value)=>this.counts.Output.Add(value);
        public void RecordLookupRoute(LookupRoute route,int pointProbes=0){
            lock(this.counts){
                this.counts.LookupRoutes??=new(2);
                if(this.counts.LookupRoutes.Count<2){
                    this.counts.LookupRoutes.Add((route,Stopwatch.GetTimestamp(),pointProbes));
                }
            }
        }
        public void Complete(){
            if(Interlocked.Exchange(ref this.finished,1)==0){this.counts.Output.Close(exhausted:true);}
        }
    }

    public (long Left,long Right,long Output,bool Complete)[] Snapshot(){
        lock(this.observations){
            return this.observations.ConvertAll(counts=>(counts.Left.Count,counts.Right.Count,counts.Output.Count,counts.Output.Complete)).ToArray();
        }
    }
    public string?[] Sites(){
        lock(this.observations){return this.observations.ConvertAll(counts=>counts.Site).ToArray();}
    }
    internal (int JoinNumber,LookupRoute Route,long Timestamp,int PointProbes)[] LookupRouteChanges(){
        lock(this.observations){
            var events=new List<(int,LookupRoute,long,int)>();
            for(var index=0;index<this.observations.Count;index++){
                var counts=this.observations[index];
                lock(counts){
                    if(counts.LookupRoutes is not {} routes){continue;}
                    foreach(var route in routes){events.Add((index+1,route.Route,route.Timestamp,route.PointProbes));}
                }
            }
            return events.ToArray();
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
        internal string? Site{get;init;}
        internal List<(LookupRoute Route,long Timestamp,int PointProbes)>? LookupRoutes;
        internal Counter Left{get;}=new();
        internal Counter Right{get;}=new();
        internal Counter Output{get;}=new();
    }
    internal sealed class Counter{
        internal long Count;
        internal Action<object?>? Sample;
        internal Action? Advanced;
        private int open,abandoned,finished,sampled;
        internal void Add<T>(T value){
            Interlocked.Increment(ref this.Count);
            this.Observe(value);
        }
        internal void Observe<T>(T value){
            if(this.Sample is not {} observe){return;}
            lock(this){
                if(this.sampled>=3){return;}
                this.sampled++;
                observe(value);
            }
        }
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
        private bool exhausted,disposed,unobserved;
        internal Enumerator(IEnumerator<T> inner,Counter counter){
            this.inner=inner;
            this.counter=counter;
            this.counter.Open();
        }
        public T Current=>this.Observe(this.inner.Current);
        object? IEnumerator.Current=>this.Observe(((IEnumerator)this.inner).Current);
        private TValue Observe<TValue>(TValue value){
            // 元の利用側が Current を要求したときだけ、その呼び出しで返った値を記録する。
            if(this.unobserved){this.unobserved=false;this.counter.Observe(value);}
            return value;
        }
        public bool MoveNext(){
            if(this.inner.MoveNext()){
                this.unobserved=this.counter.Sample is not null;
                Interlocked.Increment(ref this.counter.Count);
                this.counter.Advanced?.Invoke();
                return true;
            }
            this.unobserved=false;
            this.exhausted=true;
            return false;
        }
        public void Reset(){
            this.inner.Reset();
            this.unobserved=false;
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
