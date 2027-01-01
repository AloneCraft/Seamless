using System;
using System.Collections.Generic;
using SeamlessSet = Seamless.Collections;
using SystemEnumerable = global::System.Linq.Enumerable;

namespace Seamless.Linq;

/// <summary>ウィンドウを分割するキーを指定する。</summary>
public static class Window {
    public static WindowPartition<T,TKey> PartitionBy<T,TKey>(Func<T,TKey> selector,IEqualityComparer<TKey>? comparer=null) {
        ArgumentNullException.ThrowIfNull(selector);
        return new(selector,comparer);
    }
}

/// <summary>分割の指定にウィンドウ内の並べ替えを追加する。</summary>
public sealed class WindowPartition<T,TKey> {
    private readonly Func<T,TKey> selector;
    private readonly IEqualityComparer<TKey>? comparer;

    internal WindowPartition(Func<T,TKey> selector,IEqualityComparer<TKey>? comparer) {
        this.selector=selector;
        this.comparer=comparer;
    }

    public WindowDefinition<T,TKey,TOrder> OrderBy<TOrder>(Func<T,TOrder> selector,IComparer<TOrder>? comparer=null) {
        ArgumentNullException.ThrowIfNull(selector);
        return new(this.selector,this.comparer,selector,comparer??Comparer<TOrder>.Default);
    }
}

/// <summary>複数のフレームで再利用できる分割と並べ替えの指定。</summary>
public sealed class WindowDefinition<T,TKey,TOrder> {
    internal readonly Func<T,TKey> PartitionKey;
    internal readonly IEqualityComparer<TKey>? PartitionComparer;
    internal readonly Func<T,TOrder> OrderKey;
    internal readonly IComparer<TOrder> OrderComparer;

    internal WindowDefinition(Func<T,TKey> partitionKey,IEqualityComparer<TKey>? partitionComparer,
        Func<T,TOrder> orderKey,IComparer<TOrder> orderComparer) {
        this.PartitionKey=partitionKey;
        this.PartitionComparer=partitionComparer;
        this.OrderKey=orderKey;
        this.OrderComparer=orderComparer;
    }
}

/// <summary>現在行を基準としたフレームの境界。</summary>
public readonly record struct WindowBound {
    internal long Offset{get;}
    private WindowBound(long offset)=>this.Offset=offset;

    public static WindowBound UnboundedPreceding=>new(long.MinValue);
    public static WindowBound UnboundedFollowing=>new(long.MaxValue);
    public static WindowBound CurrentRow=>default;

    public static WindowBound Preceding(int rows) {
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        return new(-(long)rows);
    }

    public static WindowBound Following(int rows) {
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        return new(rows);
    }
}

/// <summary>ウィンドウの中で集計に含める範囲。</summary>
public readonly record struct WindowFrame {
    private readonly WindowBound start;
    private readonly WindowBound end;
    internal bool IsRange{get;}

    private WindowFrame(WindowBound start,WindowBound end,bool isRange) {
        if(start==WindowBound.UnboundedFollowing||end==WindowBound.UnboundedPreceding||start.Offset>end.Offset) {
            throw new ArgumentException("The window frame boundaries are out of order.");
        }
        if(isRange&&(start.Offset is not (long.MinValue or 0)||end.Offset is not (0 or long.MaxValue))) {
            throw new ArgumentException("RANGE requires CURRENT ROW or an unbounded boundary.");
        }
        this.start=start;
        this.end=end;
        this.IsRange=isRange;
    }

    public static WindowFrame Rows(WindowBound start,WindowBound end)=>new(start,end,false);
    public static WindowFrame Range(WindowBound start,WindowBound end)=>new(start,end,true);

    // 順序で範囲の中身が変わるか。RANGE と区画全体の範囲は、同じ並べ替え値があっても中身が一つに決まる。
    internal bool DependsOnRowOrder=>!this.IsRange&&!(this.start.Offset==long.MinValue&&this.end.Offset==long.MaxValue);
    internal (int Start,int End) Bounds(int position,int count,int peerStart,int peerEnd) {
        if(this.IsRange) {
            return(this.start.Offset==long.MinValue?0:peerStart,this.end.Offset==long.MaxValue?count:peerEnd);
        }
        var first=this.start.Offset==long.MinValue?0:(int)Math.Clamp(position+this.start.Offset,0,count);
        var last=this.end.Offset==long.MaxValue?count:(int)Math.Clamp(position+this.end.Offset+1,0,count);
        return(first,last);
    }
}

/// <summary>現在行のフレームに標準 LINQ の集計を適用し、現在行の順位を返す。</summary>
/// <remarks>
/// 区画の先頭から始まる範囲の集計は、何も捕まえていないラムダに限り、区画内の途中結果を控えて行数に比例する手間にする。
/// そのようなラムダが書き換わる静的な値を読むと、控えた後の変化は反映されない。
/// 何かを捕まえたラムダと、区画の途中から始まる範囲は、呼ぶたびに範囲の行を足し直す。
/// </remarks>
public sealed partial class WindowContext<T> {
    private readonly WindowSlot<T> slot;
    internal WindowContext(WindowSlot<T> slot)=>this.slot=slot;

    public int Count()=>this.slot.End-this.slot.Start;
    public long LongCount()=>this.slot.End-this.slot.Start;
    /// <summary>現在行の順位。同じ並べ替え値の行は同じ順位になり、範囲の指定には左右されない。</summary>
    public int Rank()=>this.slot.Rank;
    /// <summary>区画内の現在行の番号。範囲の指定には左右されない。集合で現在行と同じ並べ替え値の行があるときは例外にする。</summary>
    public int RowNumber()=>this.slot.RowNumber;
    public int Count(Func<T,bool> predicate)=>
        this.TryPrefix(predicate,0,static(state,row,test)=>test(row)?checked(state+1):state,out var count)?count:SystemEnumerable.Count(this.Rows(),predicate);
    public long LongCount(Func<T,bool> predicate)=>
        this.TryPrefix(predicate,0L,static(state,row,test)=>test(row)?checked(state+1):state,out var count)?count:SystemEnumerable.LongCount(this.Rows(),predicate);
    public TResult? Min<TResult>(Func<T,TResult> selector)=>
        this.Count()>0&&this.TryPrefix(selector,default((bool Has,TResult Value)),static(state,row,select)=>{
            var value=select(row);
            if(value is null) {
                return state;
            }
            if(!state.Has||Comparer<TResult>.Default.Compare(value,state.Value)<0) {
                return(true,value);
            }
            return state;
        },out var result)?result.Value:SystemEnumerable.Min(this.Rows(),selector);
    public TResult? Max<TResult>(Func<T,TResult> selector)=>
        this.Count()>0&&this.TryPrefix(selector,default((bool Has,TResult Value)),static(state,row,select)=>{
            var value=select(row);
            if(value is null) {
                return state;
            }
            if(!state.Has||Comparer<TResult>.Default.Compare(value,state.Value)>0) {
                return(true,value);
            }
            return state;
        },out var result)?result.Value:SystemEnumerable.Max(this.Rows(),selector);

    private IEnumerable<T> Rows() {
        var(partition,start,end)=(this.slot.Rows,this.slot.Start,this.slot.End);
        for(var position=start;position<end;position++) {
            yield return partition[position];
        }
    }

    // 先頭から始まる範囲なら、区画内の途中結果を順に伸ばして控える。控えはラムダと集計の組ごとに持つ。
    private bool TryPrefix<TSelector,TState>(TSelector selector,TState seed,Func<TState,T,TSelector,TState> step,out TState state) where TSelector:Delegate {
        ArgumentNullException.ThrowIfNull(selector,selector is Func<T,bool>?"predicate":"selector");
        if(this.slot.Start!=0||!CapturesNothing(selector)) {
            state=seed;
            return false;
        }
        var caches=this.slot.Rows.Cache<Dictionary<(Delegate Selector,Delegate Step),object>>();
        lock(caches) {
            if(!caches.TryGetValue((selector,step),out var cached)) {
                cached=new List<TState>{seed};
                caches.Add((selector,step),cached);
            }
            var prefixes=(List<TState>)cached;
            while(prefixes.Count<=this.slot.End) {
                var next=step(prefixes[prefixes.Count-1],this.slot.Rows[prefixes.Count-1],selector);
                prefixes.Add(next);
            }
            state=prefixes[this.slot.End];
        }
        return true;
    }

    // 静的メソッドか、C# のコンパイラが「何も捕まえていないラムダ」を置く型のメソッドだけを控える。
    // ローカル変数や this を捕まえたラムダは、行ごとに値が変わり得るので控えない。
    private static bool CapturesNothing(Delegate selector) {
        if(!selector.HasSingleTarget) {
            return false;
        }
        var name=selector.Target?.GetType().Name;
        return name is null||name=="<>c"||name.StartsWith("<>c__",StringComparison.Ordinal)&&!name.StartsWith("<>c__DisplayClass",StringComparison.Ordinal);
    }
}

public static partial class Enumerable {
    /// <summary>各入力要素をそのフレームの集計で射影し、入力順で返す。</summary>
    public static IEnumerable<TResult> SelectWindow<T,TKey,TOrder,TResult>(this IEnumerable<T> source,
        WindowDefinition<T,TKey,TOrder> window,WindowFrame frame,Func<T,WindowContext<T>,TResult> selector) {
        ArgumentNullException.ThrowIfNull(selector);
        return SelectWindowCore(source,window,frame,frame,static slot=>new WindowContext<T>(slot),(row,context,_)=>selector(row,context),false);
    }

    /// <summary>共通の分割と順序で二つのフレームを計算し、入力順で返す。</summary>
    public static IEnumerable<TResult> SelectWindow<T,TKey,TOrder,TResult>(this IEnumerable<T> source,
        WindowDefinition<T,TKey,TOrder> window,(WindowFrame First,WindowFrame Second) frames,
        Func<T,WindowContext<T>,WindowContext<T>,TResult> selector)=>
        SelectWindowCore(source,window,frames.First,frames.Second,static slot=>new WindowContext<T>(slot),selector,false);

    // 直接呼び出しと FLinq の展開が共有する、区画分け・並べ替え・同順位の検査。集計の持ち方だけが context で変わる。
    internal static IEnumerable<TResult> SelectWindowCore<T,TKey,TOrder,TContext,TResult>(IEnumerable<T> source,
        WindowDefinition<T,TKey,TOrder> window,WindowFrame first,WindowFrame second,
        Func<WindowSlot<T>,TContext> context,Func<T,TContext,TContext,TResult> selector,bool isSet) {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(selector);
        return Execute();

        IEnumerable<TResult> Execute() {
            var input=SystemEnumerable.ToArray(SystemEnumerable.Select(source,(value,index)=>new WindowRow<T,TOrder>(value,index,window.OrderKey(value))));
            var requireUniqueOrder=isSet&&(first.DependsOnRowOrder||second.DependsOnRowOrder);
            foreach(var partition in SystemEnumerable.GroupBy(input,row=>window.PartitionKey(row.Value),window.PartitionComparer)) {
                var ordered=SystemEnumerable.ToArray(partition);
                Array.Sort(ordered,(left,right)=>{
                    var compare=window.OrderComparer.Compare(left.Key,right.Key);
                    return compare!=0?compare:left.Index.CompareTo(right.Index);
                });
                var values=new T[ordered.Length];
                for(var position=0;position<ordered.Length;position++) {
                    values[position]=ordered[position].Value;
                }
                var rows=new WindowRows<T>(values);
                var peerStart=0;
                while(peerStart<ordered.Length) {
                    var peerEnd=peerStart+1;
                    while(peerEnd<ordered.Length&&window.OrderComparer.Compare(ordered[peerStart].Key,ordered[peerEnd].Key)==0) {
                        peerEnd++;
                    }
                    if(requireUniqueOrder&&peerEnd-peerStart>1) {
                        throw new InvalidOperationException("A set window requires unique ordering keys within each partition.");
                    }
                    for(var position=peerStart;position<peerEnd;position++) {
                        var row=ordered[position];
                        row.Rows=rows;
                        row.Position=position;
                        row.PeerStart=peerStart;
                        row.PeerEnd=peerEnd;
                    }
                    peerStart=peerEnd;
                }
            }
            foreach(var row in input) {
                var firstContext=Context(first);
                var secondContext=first==second?firstContext:Context(second);
                yield return selector(row.Value,firstContext,secondContext);
                TContext Context(WindowFrame frame) {
                    var bounds=frame.Bounds(row.Position,row.Rows!.Count,row.PeerStart,row.PeerEnd);
                    return context(new(row.Rows!,bounds.Start,bounds.End,row.Position,row.PeerStart,isSet&&row.PeerEnd-row.PeerStart>1));
                }
            }
        }
    }

    private sealed class WindowRow<T,TOrder>(T value,int index,TOrder key) {
        internal readonly T Value=value;
        internal readonly int Index=index;
        internal readonly TOrder Key=key;
        internal WindowRows<T>? Rows;
        internal int Position;
        internal int PeerStart;
        internal int PeerEnd;
    }
}

public static partial class Set {
    /// <summary>各入力行を射影し、等しい結果を一件にまとめる。</summary>
    public static SeamlessSet.ISet<TResult> SelectWindow<T,TKey,TOrder,TResult>(this SeamlessSet.ISet<T> source,
        WindowDefinition<T,TKey,TOrder> window,WindowFrame frame,Func<T,WindowContext<T>,TResult> selector) {
        ArgumentNullException.ThrowIfNull(selector);
        return SelectWindow(source,window,(frame,frame),(row,context,_)=>selector(row,context));
    }

    /// <summary>二つのフレームで射影する。どちらかが ROWS の区画全体でない範囲なら、分割内の並べ替えキーは一意であること。</summary>
    public static SeamlessSet.ISet<TResult> SelectWindow<T,TKey,TOrder,TResult>(this SeamlessSet.ISet<T> source,
        WindowDefinition<T,TKey,TOrder> window,(WindowFrame First,WindowFrame Second) frames,
        Func<T,WindowContext<T>,WindowContext<T>,TResult> selector)=>
        SelectWindowCore(source,window,frames,static slot=>new WindowContext<T>(slot),selector);

    internal static SeamlessSet.ISet<TResult> SelectWindowCore<T,TKey,TOrder,TContext,TResult>(SeamlessSet.ISet<T> source,
        WindowDefinition<T,TKey,TOrder> window,(WindowFrame First,WindowFrame Second) frames,
        Func<WindowSlot<T>,TContext> context,Func<T,TContext,TContext,TResult> selector) {
        RequireSet(source,nameof(source));
        var rows=Enumerable.SelectWindowCore(source,window,frames.First,frames.Second,context,selector,true);
        return new DistinctSequenceSet<TResult>(()=>rows);
    }
}
