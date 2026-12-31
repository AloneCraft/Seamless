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
/// 共通ストア(<see cref="Store"/>)から、独自の保存先のコレクションを作る。
/// 行はメモリに置き、ストアのメモリの上限に達したら、使っていない行から一時ファイルへ移す。メモリだけのストアでは、上限で例外になる。
/// <c>prefetch</c> は、まとめて引くときにメモリの先読みを使うかの設定。<c>index</c> は索引の置き場所で、1人で使う表だけで選べる。
/// 錠の型を渡すと、複数のスレッドから使える表になる。
/// 永続ストアで名前を付けて作った表は、<see cref="Store.Save"/> で保存され、同じ名前と型で作り直すと、最後に保存した内容から始まる。残る保存は最新の1つだけ。
/// 保存したファイルが壊れているか、足りないか、.NET の大きい版や行の形が違えば、ファイルを変えずに例外になる。
/// 複数の人が使う表は、保存している間、読む人も書く人も待たせる。1人で使う表は、使っているスレッドから保存する。
/// </summary>
public static class StoreExtensions{
    public static DictionaryStore<TKey,TValue> CreatePartitioned<TKey,TValue>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory)=>CreatePartitioned<TKey,TValue>(store,TemporaryName(store),expectedCount,prefetch,index);
    public static DictionaryStore<TKey,TValue> CreatePartitioned<TKey,TValue>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory)=>
        new(CreateTable<TKey,TValue,global::System.Collections.Generic.KeyValuePair<TKey,TValue>,PairRow<TKey,TValue>,SingleUser>(store,name,expectedCount,prefetch,index:index));
    public static HashSetStore<T> CreatePartitionedHashSet<T>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory)=>CreatePartitionedHashSet<T>(store,TemporaryName(store),expectedCount,prefetch,index);
    public static HashSetStore<T> CreatePartitionedHashSet<T>(this Store store,string name,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory)=>new(CreateTable<T,T,T,WholeKeyRow<T>,SingleUser>(store,name,expectedCount,prefetch,index:index));
    public static SetStore<TKey,TRecord> CreatePartitionedSet<TKey,TRecord>(this Store store,long expectedCount=0,PrefetchMode prefetch=PrefetchMode.Auto,IndexPlacement index=IndexPlacement.Memory) where TRecord:IRecord<TKey>{
        return CreatePartitionedSet<TKey,TRecord>(store,TemporaryName(store),expectedCount,prefetch,index);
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
    /// <summary>過去の時点を読める辞書を作る。行の形は <paramref name="schemaIdentity"/> で区別する。</summary>
    public static HistoryStore CreatePartitionedHistory(this Store store,string name,string schemaIdentity,int pageBytes=4096)=>
        HistoryStore.Create(store,name,schemaIdentity,pageBytes);
    private static string TemporaryName(Store store){
        ArgumentNullException.ThrowIfNull(store);
        if(store.Kind==StoreKind.Persistent){
            throw new InvalidOperationException("永続ストアの表には、開き直すときに使う名前が要ります。");
        }else{
            return "work-"+Guid.NewGuid().ToString("N");
        }
    }
    internal static RowTable<TKey,TRow,TItem,TStrategy,TLock> CreateTable<TKey,TRow,TItem,TStrategy,TLock>(Store store,string name,long expectedCount,PrefetchMode prefetch,SharedLock? gate=null,System.Collections.Generic.IReadOnlyCollection<IMemorySharer>? sharers=null,IndexPlacement index=IndexPlacement.Memory,bool usesCodecs=false,ResourceBudget? budget=null) where TStrategy:struct,IRowStrategy<TKey,TRow,TItem> where TLock:struct,ILockStrategy{
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        StoredValue<TKey>.ThrowIfRefused();
        StoredValue<TRow>.ThrowIfRefused();
        if(!usesCodecs){
            SavedForm<TKey>.ThrowIfRefused();
            SavedForm<TRow>.ThrowIfRefused();
            // MemoryPack で書く型は、黙って中身が消えるものを断る
            MemoryPackShape.ThrowIfTruncated<TKey>();
            MemoryPackShape.ThrowIfTruncated<TRow>();
        }else{
        }
        if(!Enum.IsDefined(index)){
            throw new ArgumentOutOfRangeException(nameof(index));
        }else if(index!=IndexPlacement.Memory&&TLock.IsShared){
            // 錠を持ったまま、ファイルの読み込みを待つことになる
            throw new NotSupportedException("Only a table for a single user can keep its index in a mapped file.");
        }else if(index!=IndexPlacement.Memory&&store.Kind==StoreKind.Memory){
            throw new NotSupportedException("A memory store cannot keep an index in a mapped file.");
        }else{
        }
        if(TLock.IsGuardedOutside!=gate is not null){
            throw new NotSupportedException("This lock strategy works only inside a container that holds the lock.");
        }else if(TLock.IsShared){
            gate??=new();
        }else{
        }
        string? directory;
        if(store.Kind==StoreKind.Memory){
            directory=null;
        }else{
            // フォルダーを作る前に、保存したときと同じ形かを確かめる。一時ストアは、保存した表を作り直すときだけ調べる
            var isSaved=store.TryGetSavedState(name,out _);
            if(isSaved||store.Kind==StoreKind.Persistent){
                store.CheckRows(name,TStrategy.Describe());
            }else{
            }
            directory=store.GetComponentDirectory(name,isSaved);
        }
        var table=new RowTable<TKey,TRow,TItem,TStrategy,TLock>(name,budget??store.Budget,directory,store,expectedCount,prefetch,gate,sharers,index);
        try{
            store.Register(table);
            if(store.Kind==StoreKind.Persistent){
                table.DeleteLeftovers();
            }else{
            }
            return table;
        }catch{
            table.Dispose();
            throw;
        }
    }
    /// <summary>演算の結果を入れる集合。自分だけの一時ストアを持ち、破棄すると一緒に片付ける。</summary>
    internal static HashSet<T> CreateOwnedHashSet<T>(){
        var store=Store.CreateTemporary();
        try{
            return new(CreateTable<T,T,T,WholeKeyRow<T>,SingleUser>(store,TemporaryName(store),0,PrefetchMode.Auto),store);
        }catch{
            store.Dispose();
            throw;
        }
    }
    internal static Set<TKey,TRecord> CreateOwnedSet<TKey,TRecord>() where TRecord:IRecord<TKey>{
        var store=Store.CreateTemporary();
        try{
            return new(CreateTable<TKey,TRecord,TRecord,RecordRow<TKey,TRecord>,SingleUser>(store,TemporaryName(store),0,PrefetchMode.Auto),store);
        }catch{
            store.Dispose();
            throw;
        }
    }
}
