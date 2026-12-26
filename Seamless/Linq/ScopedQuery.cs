using System;
using System.Buffers;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Seamless.Linq;
using Seamless.Execution;
namespace Seamless.Linq;
public static class ScopedQueryExtensions{
    public static ScopedQuery<T> Query<T>(this ExecutionScope scope,IEnumerable<T> source){
        ArgumentNullException.ThrowIfNull(scope);ArgumentNullException.ThrowIfNull(source);
        scope.ThrowIfUnavailable();
        if(source is ScopedQuery<T> query&&ReferenceEquals(query.Scope,scope)){return query;}
        return new(scope,()=>source,source as IQueryStorageSource);
    }
}
public partial class ScopedQuery<T>:IEnumerable<T>{
    private readonly Func<IEnumerable<T>> factory;
    private readonly IQueryStorageSource? storageSource;
    /// <summary>先頭の行数を渡すと、その行だけを作って返す。全部の行を作るのと手間が変わらない処理では null。</summary>
    private readonly Func<long,IEnumerable<T>>? readFirst;
    internal ScopedQuery(ExecutionScope scope,Func<IEnumerable<T>> factory,IQueryStorageSource? storageSource=null,Func<long,IEnumerable<T>>? readFirst=null){
        this.Scope=scope;this.factory=factory;this.storageSource=storageSource;this.readFirst=readFirst;
    }
    public ExecutionScope Scope{get;}
    internal IEnumerable<T> Items(){
        this.Scope.ThrowIfUnavailable();
        foreach(var value in this.factory()){this.Scope.ThrowIfUnavailable();yield return value;}
    }
    /// <summary>少なくとも先頭の <paramref name="count"/> 行を返す。呼び出し側は、それより後ろを読まない。</summary>
    internal IEnumerable<T> ReadFirst(long count){
        if(this.readFirst is null||count<1){
            return this.Items();
        }else{
            return this.readFirst(count);
        }
    }
    /// <summary>先頭だけを読む処理を、行の数を変えない処理の先へ伝える。</summary>
    private Func<long,IEnumerable<TResult>>? PassFirst<TResult>(Func<IEnumerable<T>,IEnumerable<TResult>> apply,long skip=0){
        if(this.readFirst is null){
            return null;
        }else{
            return count=>apply(this.ReadFirst(checked(count+skip)));
        }
    }
    internal IEnumerable<TItem> Source<TItem>(IEnumerable<TItem> source){
        if(source is ScopedQuery<TItem> query&&ReferenceEquals(query.Scope,this.Scope)){return query.Items();}
        return source;
    }
    public IEnumerator<T> GetEnumerator()=>this.Enumerate().GetEnumerator();
    private IEnumerable<T> Enumerate(){
        using var operation=this.Scope.Enter();
        foreach(var value in this.Items()){this.Scope.ThrowIfUnavailable();yield return value;}
    }
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    public ScopedQuery<T> Where(Func<T,bool> predicate){
        ArgumentNullException.ThrowIfNull(predicate);
        return new(this.Scope,()=>System.Linq.Enumerable.Where(this.Items(),predicate),this.storageSource);
    }
    public ScopedQuery<TResult> Select<TResult>(Func<T,TResult> selector){
        ArgumentNullException.ThrowIfNull(selector);
        return new(this.Scope,()=>System.Linq.Enumerable.Select(this.Items(),selector),this.storageSource,
            this.PassFirst(items=>System.Linq.Enumerable.Select(items,selector)));
    }
    public ScopedQuery<TResult> SelectMany<TCollection,TResult>(Func<T,IEnumerable<TCollection>> selector,Func<T,TCollection,TResult> resultSelector){
        ArgumentNullException.ThrowIfNull(selector);ArgumentNullException.ThrowIfNull(resultSelector);
        return new(this.Scope,()=>System.Linq.Enumerable.SelectMany(this.Items(),x=>this.Source(selector(x)),resultSelector));
    }
    public ScopedQuery<TResult> SelectMany<TResult>(Func<T,IEnumerable<TResult>> selector){
        ArgumentNullException.ThrowIfNull(selector);
        return new(this.Scope,()=>System.Linq.Enumerable.SelectMany(this.Items(),x=>this.Source(selector(x))));
    }
    public ScopedQuery<T> Take(int count)=>new(this.Scope,()=>System.Linq.Enumerable.Take(this.ReadFirst(count),count),this.storageSource,
        this.PassFirst(items=>System.Linq.Enumerable.Take(items,count)));
    public ScopedQuery<T> Skip(int count)=>new(this.Scope,()=>System.Linq.Enumerable.Skip(this.Items(),count),this.storageSource,
        this.PassFirst(items=>System.Linq.Enumerable.Skip(items,count),Math.Max(count,0)));
    public ScopedQuery<T> Concat(IEnumerable<T> other){
        ArgumentNullException.ThrowIfNull(other);
        if(other is ScopedQuery<T> right&&ReferenceEquals(this.Scope,right.Scope)
            &&this.CanShareSequentialSpill&&right.CanShareSequentialSpill){
            return new(this.Scope,()=>this.ConcatSequentialSpill(right));
        }
        return new(this.Scope,()=>System.Linq.Enumerable.Concat(this.Items(),this.Source(other)));
    }
    internal virtual bool CanShareSequentialSpill=>false;
    internal virtual IEnumerable<T> ReadWithSequentialSpill(SequentialTemporaryFiles files)=>this.Items();
    private IEnumerable<T> ConcatSequentialSpill(ScopedQuery<T> right){
        using var files=new SequentialTemporaryFiles(this.Scope,"ScopedConcat");
        foreach(var item in this.ReadWithSequentialSpill(files)){yield return item;}
        foreach(var item in files.ReadRight(()=>right.ReadWithSequentialSpill(files))){yield return item;}
    }
    public long LongCount(){
        long count=0;
        foreach(var value in this){count=checked(count+1);}
        return count;
    }
    public int Count()=>checked((int)this.LongCount());
    public bool Any(){
        using var enumerator=this.Take(1).GetEnumerator();
        return enumerator.MoveNext();
    }
    public bool Any(Func<T,bool> predicate)=>this.Where(predicate).Any();
    public T First(){
        using var enumerator=this.Take(1).GetEnumerator();
        if(!enumerator.MoveNext()){throw new InvalidOperationException("Sequence contains no elements.");}
        return enumerator.Current;
    }
    public List<T> ToList(){
        using var reservation=this.Scope.Budget.ReserveMemory(64);
        return this.Materialize(reservation);
    }
    public T[] ToArray(){
        using var reservation=this.Scope.Budget.ReserveMemory(64);
        var list=this.Materialize(reservation);
        reservation.Resize(checked(reservation.Bytes+32L+list.Count*(long)Unsafe.SizeOf<T>()));
        return list.ToArray();
    }
    private List<T> Materialize(ResourceReservation reservation){
        var result=new List<T>();
        long estimatedValues=0;
        var canEncode=this.Scope.Codecs.CanEncode<T>();
        foreach(var item in this){
            if(canEncode){estimatedValues=checked(estimatedValues+this.Scope.Codecs.Get<T>().GetEncodedLength(item)*4L);}
            var capacity=result.Capacity;
            if(result.Count==capacity){capacity=Math.Max(4,checked(capacity*2));}
            var steady=checked(64L+capacity*(long)(Unsafe.SizeOf<T>()+16)+estimatedValues);
            if(result.Capacity!=capacity){
                reservation.Resize(checked(steady+result.Capacity*(long)Unsafe.SizeOf<T>()));
                result.Capacity=capacity;
            }
            reservation.Resize(steady);
            result.Add(item);
        }
        return result;
    }
    public Seamless.Collections.Persisted.ScopedStoredSequence<T> ToStorage(){
        var storage=new Seamless.Collections.Persisted.ScopedStoredSequence<T>(this.Scope);
        try{
            foreach(var value in this){storage.Append(value);}
            storage.Seal();
            return storage;
        }catch{storage.Dispose();throw;}
    }
}
