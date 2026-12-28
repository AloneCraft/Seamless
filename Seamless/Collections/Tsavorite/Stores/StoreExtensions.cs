using EqualityEmpty = Seamless.Collections.Tsavorite.EqualityEmpty;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SpanByteStoreAllocator = Tsavorite.core.SpanByteAllocator<
    Tsavorite.core.StoreFunctions<
        Tsavorite.core.SpanByteComparer,
        Tsavorite.core.DefaultRecordTriggers
    >
>;
using SpanByteStoreFunctions = Tsavorite.core.StoreFunctions<
    Tsavorite.core.SpanByteComparer,
    Tsavorite.core.DefaultRecordTriggers
>;
using Garnet.common;
using Seamless.Collections;
using Tsavorite.core;
namespace Seamless.Collections.Tsavorite;
/// <summary>
/// 共通ストア(<see cref="global::Seamless.Execution.Store"/>)から Tsavorite のデータ本体を作る。
/// デバイス・保存フォルダ・大きさはストアの種類と上限から自動で決まり、データ本体はストアの子資源として登録される。
/// 永続ストアで同じ名前を保存済みなら、登録時にその状態へ復元される。
/// </summary>
public static class StoreExtensions{
    /// <summary>作業ストアに、利用者の名前指定が不要な独立した辞書を作る。</summary>
    public static DictionaryStore<TKey,TValue> CreateTsavorite<TKey,TValue>(this global::Seamless.Execution.Store store,long expectedCount=0,TsavoriteTuning? tuning=null)=>
        CreateTsavorite<TKey,TValue>(store,TemporaryComponentName(store),tuning??TsavoriteTuning.Default,expectedCount);
    /// <summary>作業ストアに、利用者の名前指定が不要なハッシュ集合を作る。</summary>
    public static HashSetStore<T> CreateTsavoriteHashSet<T>(this global::Seamless.Execution.Store store,long expectedCount=0,TsavoriteTuning? tuning=null)=>
        CreateTsavoriteHashSet<T>(store,TemporaryComponentName(store),tuning??TsavoriteTuning.Default,expectedCount);
    /// <summary>作業ストアに、利用者の名前指定が不要なキー付き集合を作る。</summary>
    public static SetStore<TKey,TRecord> CreateTsavoriteSet<TKey,TRecord>(this global::Seamless.Execution.Store store,long expectedCount=0,TsavoriteTuning? tuning=null)
        where TRecord:IRecord<TKey>{
        return CreateTsavoriteSet<TKey,TRecord>(store,TemporaryComponentName(store),tuning??TsavoriteTuning.Default,expectedCount);
    }
    private static string TemporaryComponentName(global::Seamless.Execution.Store store){
        ArgumentNullException.ThrowIfNull(store);
        if(store.Kind==global::Seamless.Execution.StoreKind.Persistent){throw new InvalidOperationException("A persistent store requires a component name for reopening.");}
        return "work-"+Guid.NewGuid().ToString("N");
    }
    /// <summary>版付き共通取引用の新規保存プロファイル。通常辞書の保存形式とは別のschema identityを使う。</summary>
    public static HistoryStore CreateTsavoriteHistory(this global::Seamless.Execution.Store store,string name,TsavoriteTuning? tuning=null,string schemaIdentity=""){
        var layout=TsavoriteLayout.Resolve(store,name,0,tuning??TsavoriteTuning.Default,"SeamlessHistoryV1","SeamlessHistoryV1|"+schemaIdentity);HistoryStore? data=null;
        try{data=new(layout);return store.Register(data);}catch{if(data is not null){data.Dispose();}else{layout.Dispose();}throw;}
    }
    /// <summary>Tsavorite の辞書のデータ本体を作る。<paramref name="expectedCount"/> はプロファイルの適用条件と拡張時の推定に使う。Minimumの初期容量は増やさない。</summary>
    public static DictionaryStore<TKey,TValue> CreateTsavorite<TKey,TValue>(this global::Seamless.Execution.Store store,string name,long expectedCount=0)=>
        CreateTsavorite<TKey,TValue>(store,name,TsavoriteTuning.Default,expectedCount);
    /// <summary>Tsavorite のハッシュセットのデータ本体を作る。<paramref name="expectedCount"/> はプロファイルの適用条件と拡張時の推定に使う。Minimumの初期容量は増やさない。</summary>
    public static HashSetStore<T> CreateTsavoriteHashSet<T>(this global::Seamless.Execution.Store store,string name,long expectedCount=0)=>
        CreateTsavoriteHashSet<T>(store,name,TsavoriteTuning.Default,expectedCount);
    /// <summary>キーを持つレコードの集合(<see cref="Set{TKey,TRecord}"/>)のデータ本体を作る。</summary>
    public static SetStore<TKey,TRecord> CreateTsavoriteSet<TKey,TRecord>(this global::Seamless.Execution.Store store,string name,long expectedCount=0)
        where TRecord:IRecord<TKey>{
        return CreateTsavoriteSet<TKey,TRecord>(store,name,TsavoriteTuning.Default,expectedCount);
    }
    /// <summary>指定した詳細設定で、キーを持つレコードの集合のデータ本体を作る。</summary>
    public static SetStore<TKey,TRecord> CreateTsavoriteSet<TKey,TRecord>(this global::Seamless.Execution.Store store,string name,TsavoriteTuning tuning,long expectedCount=0)
        where TRecord:IRecord<TKey>{
        StoredValue<TKey>.ThrowIfRefused();
        StoredValue<TRecord>.ThrowIfRefused();
        MemoryPackShape.ThrowIfTruncated<TKey>();
        MemoryPackShape.ThrowIfTruncated<TRecord>();
        CheckRows(store,name,static ()=>RowShape.Of<TKey,TRecord>());
        var layout=TsavoriteLayout.Resolve(store,name,expectedCount,tuning,typeof(TRecord).FullName??typeof(TRecord).Name,global::Seamless.Collections.Serializers.KeyedRecord<TKey,TRecord>.FormatId);
        SetStore<TKey,TRecord>? data=null;
        try{
            data=new SetStore<TKey,TRecord>(layout);
            return store.Register(data);
        }catch{
            if(data is not null){
                data.Dispose();
            }else{
                layout.Dispose();
            }
            throw;
        }
    }
    /// <summary>指定した詳細設定で、Tsavorite の辞書のデータ本体を作る。</summary>
    public static DictionaryStore<TKey,TValue> CreateTsavorite<TKey,TValue>(this global::Seamless.Execution.Store store,string name,TsavoriteTuning tuning,long expectedCount=0)=>
        CreateTsavorite<TKey,TValue>(store,name,tuning,expectedCount,null,static ()=>RowShape.Of<TKey,TValue>());
    /// <summary>永続ストアなら、ファイルに触る前に、保存したときと同じ形かを確かめる。ほかのストアは開き直せないので調べない。</summary>
    internal static void CheckRows(global::Seamless.Execution.Store store,string name,Func<RowShape> shape){
        ArgumentNullException.ThrowIfNull(store);
        if(store.Kind==global::Seamless.Execution.StoreKind.Persistent){
            store.CheckRows(name,shape());
        }else{
        }
    }

    internal static DictionaryStore<TKey,TValue> CreateTsavorite<TKey,TValue>(this global::Seamless.Execution.Store store,string name,TsavoriteTuning tuning,long expectedCount,string? recordFormat,Func<RowShape> shape){
        StoredValue<TKey>.ThrowIfRefused();
        StoredValue<TValue>.ThrowIfRefused();
        CheckRows(store,name,shape);
        var layout=TsavoriteLayout.Resolve(store,name,expectedCount,tuning,$"{typeof(TKey).FullName}|{typeof(TValue).FullName}",recordFormat);
        DictionaryStore<TKey,TValue>? data=null;
        try{
            data=new DictionaryStore<TKey,TValue>(layout);
            return store.Register(data);
        }catch{
            if(data is not null){
                data.Dispose();
            }else{
                layout.Dispose();
            }
            throw;
        }
    }
    /// <summary>指定した詳細設定で、Tsavorite のハッシュセットのデータ本体を作る。</summary>
    public static HashSetStore<T> CreateTsavoriteHashSet<T>(this global::Seamless.Execution.Store store,string name,TsavoriteTuning tuning,long expectedCount=0){
        StoredValue<T>.ThrowIfRefused();
        MemoryPackShape.ThrowIfTruncated<T>();
        CheckRows(store,name,static ()=>RowShape.Of<T>());
        var layout=TsavoriteLayout.Resolve(store,name,expectedCount,tuning,typeof(T).FullName??typeof(T).Name);
        HashSetStore<T>? data=null;
        try{
            data=new HashSetStore<T>(layout);
            return store.Register(data);
        }catch{
            if(data is not null){
                data.Dispose();
            }else{
                layout.Dispose();
            }
            throw;
        }
    }
}
