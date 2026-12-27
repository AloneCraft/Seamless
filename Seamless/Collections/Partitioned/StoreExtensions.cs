using System;
using Seamless.Execution;
namespace Seamless.Collections.Partitioned;
/// <summary><see cref="HashSet{T}"/> のデータ本体。</summary>
public sealed class HashSetStore<T>:IDisposable{
    private readonly RowTable<T,T,T,WholeKeyRow<T>,SingleUser> table;
    internal HashSetStore(RowTable<T,T,T,WholeKeyRow<T>,SingleUser> table)=>this.table=table;
    /// <summary>索引のうち、メモリマップした一時ファイルに置いている量。OS が載せるのに使うメモリは、ストアの上限では数えられない。</summary>
    public long MappedIndexBytes=>this.table.MappedIndexBytes;
    /// <summary>使うためのオブジェクトを作る。同時に1つだけ作れる。</summary>
    public HashSet<T> Create()=>new(this.table);
    /// <summary><see cref="Create"/> と合わせて、同時に1つだけ作れる。</summary>
    public Set<T> CreateSet()=>new(this.table);
    public void Dispose()=>this.table.Dispose();
}
/// <summary><see cref="Set{TKey,TRecord}"/> のデータ本体。</summary>
public sealed class SetStore<TKey,TRecord>:IDisposable where TRecord:IRecord<TKey>{
    private readonly RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,SingleUser> table;
    internal SetStore(RowTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,SingleUser> table)=>this.table=table;
    /// <summary>索引のうち、メモリマップした一時ファイルに置いている量。OS が載せるのに使うメモリは、ストアの上限では数えられない。</summary>
    public long MappedIndexBytes=>this.table.MappedIndexBytes;
    /// <summary>使うためのオブジェクトを作る。同時に1つだけ作れる。</summary>
    public Set<TKey,TRecord> Create()=>new(this.table);
    public void Dispose()=>this.table.Dispose();
}
/// <summary><see cref="Dictionary{TKey,TValue}"/> のデータ本体。</summary>
public sealed class DictionaryStore<TKey,TValue>:IDisposable{
    private readonly RowTable<TKey,TValue,global::System.Collections.Generic.KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,SingleUser> table;
    internal DictionaryStore(RowTable<TKey,TValue,global::System.Collections.Generic.KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,SingleUser> table)=>this.table=table;
    /// <summary>索引のうち、メモリマップした一時ファイルに置いている量。OS が載せるのに使うメモリは、ストアの上限では数えられない。</summary>
    public long MappedIndexBytes=>this.table.MappedIndexBytes;
    /// <summary>使うためのオブジェクトを作る。同時に1つだけ作れる。</summary>
    public Dictionary<TKey,TValue> Create()=>new(this.table);
    public void Dispose()=>this.table.Dispose();
}
/// <summary>
/// 共通ストア(<see cref="Store"/>)から、独自の保存先のコレクションを作る。使い方は Tsavorite 版と同じ。
/// 行はメモリに置き、ストアのメモリの上限に達したら、使っていない行から一時ファイルへ移す。メモリだけのストアでは、上限で例外になる。
/// <c>prefetch</c> は、まとめて引くときにメモリの先読みを使うかの設定。<c>index</c> は索引の置き場所で、1人で使う表だけで選べる。
/// 錠の型を渡すと、複数のスレッドから使える表になる。
/// 保存と開き直しにはまだ対応していないので、永続ストアでは作れない。
/// </summary>
public static class StoreExtensions{
    public static DictionaryStore<TKey,TValue> CreatePartitioned<TKey,TValue>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory)=>CreatePartitioned<TKey,TValue>(store,TemporaryName(),expectedCount,prefetch,index);
    public static DictionaryStore<TKey,TValue> CreatePartitioned<TKey,TValue>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory)=>
        new(CreateTable<TKey,TValue,global::System.Collections.Generic.KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,SingleUser>(store,name,expectedCount,prefetch,index:index));
    public static HashSetStore<T> CreatePartitionedHashSet<T>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory)=>CreatePartitionedHashSet<T>(store,TemporaryName(),expectedCount,prefetch,index);
    public static HashSetStore<T> CreatePartitionedHashSet<T>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory)=>new(CreateTable<T,T,T,WholeKeyRow<T>,SingleUser>(store,name,expectedCount,prefetch,index:index));
    public static SetStore<TKey,TRecord> CreatePartitionedSet<TKey,TRecord>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory) where TRecord:IRecord<TKey>{
        return CreatePartitionedSet<TKey,TRecord>(store,TemporaryName(),expectedCount,prefetch,index);
    }
    public static SetStore<TKey,TRecord> CreatePartitionedSet<TKey,TRecord>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory) where TRecord:IRecord<TKey>{
        return new(CreateTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,SingleUser>(store,name,expectedCount,prefetch,index:index));
    }
    /// <summary>錠の種類を選んで、辞書を作る。</summary>
    public static DictionaryStore<TKey,TValue,TLock> CreatePartitioned<TKey,TValue,TLock>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto) where TLock:struct,ILockStrategy=>
        new(CreateTable<TKey,TValue,global::System.Collections.Generic.KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,TLock>(store,name,expectedCount,prefetch));
    /// <summary>錠の種類を選んで、集合を作る。</summary>
    public static HashSetStore<T,TLock> CreatePartitionedHashSet<T,TLock>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto) where TLock:struct,ILockStrategy=>
        new(CreateTable<T,T,T,WholeKeyRow<T>,TLock>(store,name,expectedCount,prefetch));
    /// <summary>錠の種類を選んで、キーを含む行の集合を作る。</summary>
    public static SetStore<TKey,TRecord,TLock> CreatePartitionedSet<TKey,TRecord,TLock>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto) where TRecord:IRecord<TKey> where TLock:struct,ILockStrategy=>
        new(CreateTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,TLock>(store,name,expectedCount,prefetch));
    private static string TemporaryName()=>"work-"+Guid.NewGuid().ToString("N");
    internal static RowTable<TKey,TRow,TItem,TStrategy,TLock> CreateTable<TKey,TRow,TItem,TStrategy,TLock>(Store store,string name,long expectedCount,PrefetchMode prefetch,SharedLock? gate=null,System.Collections.Generic.List<IMemorySharer>? sharers=null,IndexPlacement index=IndexPlacement.Memory) where TStrategy:struct,IRowStrategy<TKey,TRow,TItem> where TLock:struct,ILockStrategy{
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        StoredValue<TKey>.ThrowIfRefused();
        StoredValue<TRow>.ThrowIfRefused();
        SavedForm<TKey>.ThrowIfRefused();
        SavedForm<TRow>.ThrowIfRefused();
        string? directory;
        if(store.Kind==StoreKind.Persistent){
            throw new NotSupportedException("Partitioned collections cannot be saved yet, so a persistent store cannot hold them.");
        }else if(store.Kind==StoreKind.Memory){
            directory=null;
        }else{
            directory=store.GetComponentDirectory(name);
        }
        if(!Enum.IsDefined(index)){
            throw new ArgumentOutOfRangeException(nameof(index));
        }else if(index!=IndexPlacement.Memory&&TLock.IsShared){
            // 錠を持ったまま、ファイルの読み込みを待つことになる
            throw new NotSupportedException("Only a table for a single user can keep its index in a mapped file.");
        }else if(index!=IndexPlacement.Memory&&directory is null){
            throw new NotSupportedException("A memory store cannot keep an index in a mapped file.");
        }else{
        }
        if(TLock.IsGuardedOutside!=gate is not null){
            throw new NotSupportedException("This lock strategy works only inside a container that holds the lock.");
        }else if(TLock.IsShared){
            gate??=new();
        }else{
        }
        var table=new RowTable<TKey,TRow,TItem,TStrategy,TLock>(name,store.Budget,directory,store,expectedCount,prefetch,gate,sharers,index);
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
            return new(CreateTable<T,T,T,WholeKeyRow<T>,SingleUser>(store,TemporaryName(),0,PrefetchMode.Auto),store);
        }catch{
            store.Dispose();
            throw;
        }
    }
    internal static Set<TKey,TRecord> CreateOwnedSet<TKey,TRecord>() where TRecord:IRecord<TKey>{
        var store=Store.CreateTemporary();
        try{
            return new(CreateTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,SingleUser>(store,TemporaryName(),0,PrefetchMode.Auto),store);
        }catch{
            store.Dispose();
            throw;
        }
    }
}
