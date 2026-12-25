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

public static partial class StoreExtensions{
    /// <summary>完了操作を必要としない作業用集合を作る。comparerId は比較器の設定を区別する、再 open 時も同じ識別子。</summary>
    public static HashSet<T> CreatePersistedHashSet<T>(this global::Seamless.Execution.Store store,string name,IEqualityComparer<T>? comparer=null,string? comparerId=null,StorageTuning? tuning=null){
        ArgumentNullException.ThrowIfNull(store);
        comparer??=EqualityComparer<T>.Default;
        var identity=HashComparerIdentity(typeof(T),comparer,comparerId);
        return new(store,name,comparer,identity,tuning);
    }
    /// <summary>要素の書き方を選んで、完了操作を必要としない作業用集合を作る。</summary>
    public static HashSet<T,TSerializer> CreatePersistedHashSet<T,TSerializer>(this global::Seamless.Execution.Store store,string name,IEqualityComparer<T>? comparer=null,string? comparerId=null,StorageTuning? tuning=null)
        where TSerializer:global::Seamless.Collections.Serializers.IStrategy<T>{
        ArgumentNullException.ThrowIfNull(store);
        comparer??=EqualityComparer<T>.Default;
        return new(store,name,comparer,HashComparerIdentity(typeof(T),comparer,comparerId),tuning);
    }
    private static string HashComparerIdentity(Type key,object comparer,string? id){
        return string.Join("|",global::Seamless.Execution.PersistedTypeIdentity.Name(key),string.Empty,global::Seamless.Execution.PersistedTypeIdentity.Name(comparer.GetType()),id??string.Empty);
    }
}
