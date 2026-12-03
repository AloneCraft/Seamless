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
    public static Work.HashSet<T> CreatePersistedHashSet<T>(this global::Seamless.Execution.Store store,string name,IEqualityComparer<T>? comparer=null,string? comparerId=null,StorageTuning? tuning=null){
        ArgumentNullException.ThrowIfNull(store);
        comparer??=EqualityComparer<T>.Default;
        var identity=HashComparerIdentity(typeof(T),comparer,comparerId);
        return new(store,name,comparer,identity,tuning);
    }
    private static string HashComparerIdentity(Type key,object comparer,string? id){
        return string.Join("|",global::Seamless.Execution.PersistedTypeIdentity.Name(key),string.Empty,global::Seamless.Execution.PersistedTypeIdentity.Name(comparer.GetType()),id??string.Empty);
    }
}
