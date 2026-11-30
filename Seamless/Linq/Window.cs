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

    internal (int Start,int End) Bounds(int position,int count,int peerStart,int peerEnd) {
        if(this.IsRange) {
            return(this.start.Offset==long.MinValue?0:peerStart,this.end.Offset==long.MaxValue?count:peerEnd);
        }
        var first=this.start.Offset==long.MinValue?0:(int)Math.Clamp(position+this.start.Offset,0,count);
        var last=this.end.Offset==long.MaxValue?count:(int)Math.Clamp(position+this.end.Offset+1,0,count);
        return(first,last);
    }
}

/// <summary>現在行のフレームに標準 LINQ の集計を適用する。</summary>
public sealed partial class WindowContext<T> {
    private readonly IEnumerable<T> rows;
    private readonly int count;
    internal WindowContext(IEnumerable<T> rows,int count) {
        this.rows=rows;
        this.count=count;
    }

    public int Count()=>this.count;
    public long LongCount()=>this.count;
    public int Count(Func<T,bool> predicate)=>SystemEnumerable.Count(this.rows,predicate);
    public long LongCount(Func<T,bool> predicate)=>SystemEnumerable.LongCount(this.rows,predicate);
    public TResult? Min<TResult>(Func<T,TResult> selector)=>SystemEnumerable.Min(this.rows,selector);
    public TResult? Max<TResult>(Func<T,TResult> selector)=>SystemEnumerable.Max(this.rows,selector);
}

public static partial class Enumerable {
    /// <summary>各入力要素をそのフレームの集計で射影し、入力順で返す。</summary>
    public static IEnumerable<TResult> SelectWindow<T,TKey,TOrder,TResult>(this IEnumerable<T> source,
        WindowDefinition<T,TKey,TOrder> window,WindowFrame frame,Func<T,WindowContext<T>,TResult> selector) {
        ArgumentNullException.ThrowIfNull(selector);
        return SelectWindowCore(source,window,frame,frame,(row,context,_)=>selector(row,context),false);
    }

    /// <summary>共通の分割と順序で二つのフレームを計算し、入力順で返す。</summary>
    public static IEnumerable<TResult> SelectWindow<T,TKey,TOrder,TResult>(this IEnumerable<T> source,
        WindowDefinition<T,TKey,TOrder> window,(WindowFrame First,WindowFrame Second) frames,
        Func<T,WindowContext<T>,WindowContext<T>,TResult> selector)=>
        SelectWindowCore(source,window,frames.First,frames.Second,selector,false);

    internal static IEnumerable<TResult> SelectWindowCore<T,TKey,TOrder,TResult>(IEnumerable<T> source,
        WindowDefinition<T,TKey,TOrder> window,WindowFrame first,WindowFrame second,
        Func<T,WindowContext<T>,WindowContext<T>,TResult> selector,bool requireUniqueOrder) {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(selector);
        return Execute();

        IEnumerable<TResult> Execute() {
            var input=SystemEnumerable.ToArray(SystemEnumerable.Select(source,(value,index)=>new WindowRow<T,TOrder>(value,index,window.OrderKey(value))));
            foreach(var partition in SystemEnumerable.GroupBy(input,row=>window.PartitionKey(row.Value),window.PartitionComparer)) {
                var ordered=SystemEnumerable.ToArray(partition);
                Array.Sort(ordered,(left,right)=>{
                    var compare=window.OrderComparer.Compare(left.Key,right.Key);
                    return compare!=0?compare:left.Index.CompareTo(right.Index);
                });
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
                        row.First=Frame(first);
                        row.Second=first==second?row.First:Frame(second);
                        WindowContext<T> Frame(WindowFrame frame) {
                            var bounds=frame.Bounds(position,ordered.Length,peerStart,peerEnd);
                            return new(Read(ordered,bounds.Start,bounds.End),bounds.End-bounds.Start);
                        }
                    }
                    peerStart=peerEnd;
                }
            }
            foreach(var row in input) {
                yield return selector(row.Value,row.First!,row.Second!);
            }
        }
    }

    private static IEnumerable<T> Read<T,TOrder>(WindowRow<T,TOrder>[] partition,int start,int end) {
        for(var position=start;position<end;position++) {
            yield return partition[position].Value;
        }
    }

    private sealed class WindowRow<T,TOrder>(T value,int index,TOrder key) {
        internal readonly T Value=value;
        internal readonly int Index=index;
        internal readonly TOrder Key=key;
        internal WindowContext<T>? First;
        internal WindowContext<T>? Second;
    }
}

public static partial class Set {
    /// <summary>各入力行を射影し、等しい結果を一件にまとめる。</summary>
    public static SeamlessSet.ISet<TResult> SelectWindow<T,TKey,TOrder,TResult>(this SeamlessSet.ISet<T> source,
        WindowDefinition<T,TKey,TOrder> window,WindowFrame frame,Func<T,WindowContext<T>,TResult> selector) {
        ArgumentNullException.ThrowIfNull(selector);
        return SelectWindow(source,window,(frame,frame),(row,context,_)=>selector(row,context));
    }

    /// <summary>二つのフレームで射影する。分割内の並べ替えキーは一意であること。</summary>
    public static SeamlessSet.ISet<TResult> SelectWindow<T,TKey,TOrder,TResult>(this SeamlessSet.ISet<T> source,
        WindowDefinition<T,TKey,TOrder> window,(WindowFrame First,WindowFrame Second) frames,
        Func<T,WindowContext<T>,WindowContext<T>,TResult> selector) {
        RequireSet(source,nameof(source));
        var rows=Enumerable.SelectWindowCore(source,window,frames.First,frames.Second,selector,true);
        return new DistinctSequenceSet<TResult>(()=>rows);
    }
}
