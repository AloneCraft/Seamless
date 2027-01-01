using System;
using System.Collections.Generic;
using System.ComponentModel;
using SeamlessSet = Seamless.Collections;

namespace Seamless.Linq;

/// <summary>並べ替え済みの一区画。FLinq が生成するコードと <see cref="WindowContext{T}"/> が使う。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class WindowRows<T> {
    private readonly T[] values;
    private object? cache;
    internal WindowRows(T[] values)=>this.values=values;
    public int Count=>this.values.Length;
    public T this[int position]=>this.values[position];
    /// <summary>区画ごとに一つだけ作る、集計の途中結果の控え。</summary>
    public TCache Cache<TCache>() where TCache:class,new() {
        lock(this.values) {
            this.cache??=new TCache();
            return(TCache)this.cache;
        }
    }
}

/// <summary>現在行の位置と、その行の一つの範囲。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct WindowSlot<T> {
    private readonly int position;
    private readonly int peerStart;
    private readonly bool ambiguous;
    internal WindowSlot(WindowRows<T> rows,int start,int end,int position,int peerStart,bool ambiguous) {
        this.Rows=rows;
        this.Start=start;
        this.End=end;
        this.position=position;
        this.peerStart=peerStart;
        this.ambiguous=ambiguous;
    }
    public WindowRows<T> Rows{get;}
    /// <summary>範囲の最初の位置。</summary>
    public int Start{get;}
    /// <summary>範囲の最後の次の位置。</summary>
    public int End{get;}
    public int Rank=>this.peerStart+1;
    public int RowNumber{
        get{
            if(this.ambiguous) {
                throw new InvalidOperationException("RowNumber on a set window requires unique ordering keys within each partition.");
            }
            return this.position+1;
        }
    }
}

/// <summary>FLinq が展開した <c>SelectWindow</c> の入口。手で呼ぶためのものではない。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WindowExpansion {
    public static IEnumerable<TResult> SelectSequence<T,TKey,TOrder,TContext,TResult>(IEnumerable<T> source,
        WindowDefinition<T,TKey,TOrder> window,WindowFrame frame,Func<T,TContext,TResult> selector,Func<WindowSlot<T>,TContext> context) {
        ArgumentNullException.ThrowIfNull(selector);
        return Enumerable.SelectWindowCore(source,window,frame,frame,context,(row,first,_)=>selector(row,first),false);
    }

    public static IEnumerable<TResult> SelectSequence<T,TKey,TOrder,TContext,TResult>(IEnumerable<T> source,
        WindowDefinition<T,TKey,TOrder> window,(WindowFrame First,WindowFrame Second) frames,
        Func<T,TContext,TContext,TResult> selector,Func<WindowSlot<T>,TContext> context)=>
        Enumerable.SelectWindowCore(source,window,frames.First,frames.Second,context,selector,false);

    public static SeamlessSet.ISet<TResult> SelectSet<T,TKey,TOrder,TContext,TResult>(SeamlessSet.ISet<T> source,
        WindowDefinition<T,TKey,TOrder> window,WindowFrame frame,Func<T,TContext,TResult> selector,Func<WindowSlot<T>,TContext> context) {
        ArgumentNullException.ThrowIfNull(selector);
        return Set.SelectWindowCore(source,window,(frame,frame),context,(row,first,_)=>selector(row,first));
    }

    public static SeamlessSet.ISet<TResult> SelectSet<T,TKey,TOrder,TContext,TResult>(SeamlessSet.ISet<T> source,
        WindowDefinition<T,TKey,TOrder> window,(WindowFrame First,WindowFrame Second) frames,
        Func<T,TContext,TContext,TResult> selector,Func<WindowSlot<T>,TContext> context)=>
        Set.SelectWindowCore(source,window,frames,context,selector);
}
