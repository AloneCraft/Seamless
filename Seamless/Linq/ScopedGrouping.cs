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
public partial class ScopedQuery<T>{
    public ScopedQuery<IGrouping<TKey,T>> GroupBy<TKey>(Func<T,TKey> selector,IEqualityComparer<TKey>? comparer=null)=>this.GroupBy(selector,static x=>x,comparer);
    public ScopedQuery<IGrouping<TKey,TElement>> GroupBy<TKey,TElement>(Func<T,TKey> keySelector,Func<T,TElement> elementSelector,IEqualityComparer<TKey>? comparer=null){
        ArgumentNullException.ThrowIfNull(keySelector);ArgumentNullException.ThrowIfNull(elementSelector);
        return new(this.Scope,Build);
        IEnumerable<IGrouping<TKey,TElement>> Build(){
            var lookup=ScopedLookup<TKey,TElement>.Create(this.Scope,comparer,storageSource:this.storageSource);
            var complete=false;
            try{
                foreach(var value in this.Items()){lookup.Add(keySelector(value),elementSelector(value));}
                complete=true;
                foreach(var group in lookup.Groups()){yield return group;}
            }finally{if(!complete){lookup.Dispose();}}
        }
    }
    public ScopedQuery<TResult> Join<TInner,TKey,TResult>(IEnumerable<TInner> inner,Func<T,TKey> outerKeySelector,Func<TInner,TKey> innerKeySelector,Func<T,TInner,TResult> resultSelector,IEqualityComparer<TKey>? comparer=null){
        ArgumentNullException.ThrowIfNull(inner);ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);ArgumentNullException.ThrowIfNull(resultSelector);
        return new(this.Scope,Build);
        IEnumerable<TResult> Build(){
            using var outer=this.Items().GetEnumerator();
            if(!outer.MoveNext()){yield break;}
            using var lookup=ScopedLookup<TKey,TInner>.Create(this.Scope,comparer);
            foreach(var value in this.Source(inner)){this.Scope.ThrowIfUnavailable();lookup.Add(innerKeySelector(value),value);}
            do{
                for(var at=lookup.FindFirst(outerKeySelector(outer.Current));at!=0;){
                    yield return resultSelector(outer.Current,lookup.ReadNext(ref at));
                }
            }while(outer.MoveNext());
        }
    }
    public ScopedQuery<T> Distinct(IEqualityComparer<T>? comparer=null)=>this.DistinctBy(static x=>x,comparer);
    public ScopedQuery<T> DistinctBy<TKey>(Func<T,TKey> selector,IEqualityComparer<TKey>? comparer=null){
        ArgumentNullException.ThrowIfNull(selector);
        return new(this.Scope,Build);
        IEnumerable<T> Build(){
            using var lookup=ScopedLookup<TKey,NoElement>.Create(this.Scope,comparer);
            foreach(var value in this.Items()){
                if(lookup.TryAddKey(selector(value),default)){yield return value;}
            }
        }
    }
    public ScopedQuery<T> Union(IEnumerable<T> second,IEqualityComparer<T>? comparer=null)=>this.Concat(second).Distinct(comparer);
    public ScopedQuery<T> Intersect(IEnumerable<T> second,IEqualityComparer<T>? comparer=null)=>this.SetFilter(second,comparer,true);
    public ScopedQuery<T> Except(IEnumerable<T> second,IEqualityComparer<T>? comparer=null)=>this.SetFilter(second,comparer,false);
    private ScopedQuery<T> SetFilter(IEnumerable<T> second,IEqualityComparer<T>? comparer,bool present){
        ArgumentNullException.ThrowIfNull(second);
        return new(this.Scope,Build);
        IEnumerable<T> Build(){
            using var lookup=ScopedLookup<T,NoElement>.Create(this.Scope,comparer);
            ScopedLookup<T,NoElement>? created=null;
            if(present){created=ScopedLookup<T,NoElement>.Create(this.Scope,comparer);}
            using var emitted=created;
            foreach(var value in this.Source(second)){
                this.Scope.ThrowIfUnavailable();
                lookup.TryAddKey(value,default);
            }
            foreach(var value in this.Items()){
                if(emitted is null){
                    if(lookup.TryAddKey(value,default)){yield return value;}
                }else if(lookup.ContainsKey(value)&&emitted.TryAddKey(value,default)){
                    yield return value;
                }
            }
        }
    }
}
