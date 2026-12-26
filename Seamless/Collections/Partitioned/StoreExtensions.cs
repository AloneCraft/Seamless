using System;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary><see cref="HashSet{T}"/> のデータ本体。</summary>
public sealed class HashSetStore<T>:IDisposable{
    private readonly RowTable<T,T,T,WholeKeyRow<T>> table;
    internal HashSetStore(RowTable<T,T,T,WholeKeyRow<T>> table)=>this.table=table;
    /// <summary>使うためのオブジェクトを作る。同時に1つだけ作れる。</summary>
    public HashSet<T> Create()=>new(this.table);
    /// <summary><see cref="Create"/> と合わせて、同時に1つだけ作れる。</summary>
    public Set<T> CreateSet()=>new(this.table);
    public void Dispose()=>this.table.Dispose();
}
/// <summary><see cref="Set{TKey,TRecord}"/> のデータ本体。</summary>
public sealed class SetStore<TKey,TRecord>:IDisposable where TRecord:IRecord<TKey>{
    private readonly RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>> table;
    internal SetStore(RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>> table)=>this.table=table;
    /// <summary>使うためのオブジェクトを作る。同時に1つだけ作れる。</summary>
    public Set<TKey,TRecord> Create()=>new(this.table);
    public void Dispose()=>this.table.Dispose();
}
/// <summary><see cref="Dictionary{TKey,TValue}"/> のデータ本体。</summary>
public sealed class DictionaryStore<TKey,TValue>:IDisposable{
    private readonly RowTable<TKey,TValue,global::System.Collections.Generic.KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>> table;
    internal DictionaryStore(RowTable<TKey,TValue,global::System.Collections.Generic.KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>> table)=>this.table=table;
    /// <summary>使うためのオブジェクトを作る。同時に1つだけ作れる。</summary>
    public Dictionary<TKey,TValue> Create()=>new(this.table);
    public void Dispose()=>this.table.Dispose();
}
/// <summary>
/// 共通ストア(<see cref="Store"/>)から、独自の保存先のコレクションを作る。使い方は Tsavorite 版と同じ。
/// 行はメモリに置き、ストアのメモリの上限に達したら、使っていない行から一時ファイルへ移す。メモリだけのストアでは、上限で例外になる。
/// <c>prefetch</c> は、まとめて引くときにメモリの先読みを使うかの設定。
/// 保存と開き直しにはまだ対応していないので、永続ストアでは作れない。
/// </summary>
public static class StoreExtensions{
    public static DictionaryStore<TKey,TValue> CreatePartitioned<TKey,TValue>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto)=>CreatePartitioned<TKey,TValue>(store,TemporaryName(),expectedCount,prefetch);
    public static DictionaryStore<TKey,TValue> CreatePartitioned<TKey,TValue>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto)=>
        new(CreateTable<TKey,TValue,global::System.Collections.Generic.KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>>(store,name,expectedCount,prefetch));
    public static HashSetStore<T> CreatePartitionedHashSet<T>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto)=>CreatePartitionedHashSet<T>(store,TemporaryName(),expectedCount,prefetch);
    public static HashSetStore<T> CreatePartitionedHashSet<T>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto)=>new(CreateTable<T,T,T,WholeKeyRow<T>>(store,name,expectedCount,prefetch));
    public static SetStore<TKey,TRecord> CreatePartitionedSet<TKey,TRecord>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto) where TRecord:IRecord<TKey>{
        return CreatePartitionedSet<TKey,TRecord>(store,TemporaryName(),expectedCount,prefetch);
    }
    public static SetStore<TKey,TRecord> CreatePartitionedSet<TKey,TRecord>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto) where TRecord:IRecord<TKey>{
        return new(CreateTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>>(store,name,expectedCount,prefetch));
    }
    private static string TemporaryName()=>"work-"+Guid.NewGuid().ToString("N");
    private static RowTable<TKey,TRow,TItem,TStrategy> CreateTable<TKey,TRow,TItem,TStrategy>(Store store,string name,long expectedCount,PrefetchMode prefetch) where TStrategy:struct,IRowStrategy<TKey,TRow,TItem>{
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string? directory;
        if(store.Kind==StoreKind.Persistent){
            throw new NotSupportedException("Partitioned collections cannot be saved yet, so a persistent store cannot hold them.");
        }else if(store.Kind==StoreKind.Memory){
            directory=null;
        }else{
            directory=store.GetComponentDirectory(name);
        }
        var table=new RowTable<TKey,TRow,TItem,TStrategy>(name,store.Budget,directory,store,expectedCount,prefetch);
        try{
            return store.Register(table);
        }catch{
            table.Dispose();
            throw;
        }
    }
    /// <summary>演算の結果を入れる集合。自分だけの一時ストアを持ち、破棄すると一緒に片付ける。</summary>
    internal static HashSet<T> CreateOwnedHashSet<T>(){
        var store=Store.CreateTemporary();
        try{
            return new(CreateTable<T,T,T,WholeKeyRow<T>>(store,TemporaryName(),0,PrefetchMode.Auto),store);
        }catch{
            store.Dispose();
            throw;
        }
    }
    internal static Set<TKey,TRecord> CreateOwnedSet<TKey,TRecord>() where TRecord:IRecord<TKey>{
        var store=Store.CreateTemporary();
        try{
            return new(CreateTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>>(store,TemporaryName(),0,PrefetchMode.Auto),store);
        }catch{
            store.Dispose();
            throw;
        }
    }
}
