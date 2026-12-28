using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections;
namespace Seamless.Collections.Persisted;

/// <summary>追加と検索を交互に行う、共通 Store 所有のディスク上の集合。等しい要素は一度だけ保存する。</summary>
public sealed class HashSet<T>:HashSet<T,global::Seamless.Collections.Serializers.Auto<T>>{
    internal HashSet(global::Seamless.Execution.Store owner,string name,IEqualityComparer<T> comparer,string comparerId,StorageTuning? tuning):base(owner,name,comparer,comparerId,tuning){}
}

/// <summary>要素の書き方を <typeparamref name="TSerializer"/> で選べる、ディスク上の集合。</summary>
public class HashSet<T,TSerializer>:IReadOnlyCollection<T>,IDisposable where TSerializer:global::Seamless.Collections.Serializers.IStrategy<T>{
    private readonly HashStore<T,TSerializer> store;
    internal HashSet(global::Seamless.Execution.Store owner,string name,IEqualityComparer<T> comparer,string comparerId,StorageTuning? tuning){
        this.store=new(owner,name,"set",comparerId,(path,quota)=>new Records(path,tuning,new HashKeyPolicy<T,TSerializer>(comparer,owner.Budget),quota));
    }
    public int Count=>checked((int)this.GetLongCount());
    public long GetLongCount()=>this.store.Records.DistinctCount;
    public bool IsDisposed=>this.store.IsDisposed;
    /// <summary>値をそろえて足す。もうあれば false。</summary>
    public bool Add(T item)=>this.AddAsIs(StoredValue<T>.Normalize(item));
    /// <summary>値をそろえずに足す。SQL の途中の行のキーに使う。</summary>
    internal bool AddAsIs(T item){
        var records=this.store.Records;
        var key=TSerializer.Serialize(ref item);
        using var memory=this.store.Budget.ReserveMemory(checked(128+3L*key.Length));
        if(records.Lookup(key,out _)){
            return false;
        }
        records.AddRawBytes(key);
        return true;
    }
    public bool Contains(T item){
        item=StoredValue<T>.Normalize(item);
        var records=this.store.Records;
        var key=TSerializer.Serialize(ref item);
        using var memory=this.store.Budget.ReserveMemory(checked(128+2L*key.Length));
        return records.Lookup(key,out _);
    }
    public IEnumerator<T> GetEnumerator()=>this.store.Enumerate().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    public void Dispose()=>this.store.Dispose();

    private sealed class Records(string path,StorageTuning? tuning,IPersistedKeyPolicy policy,IPersistedStorageQuota quota)
        :HashRecords<T,TSerializer>(path,tuning,policy,quota);
}
