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
using Seamless.Collections.Tsavorite;
namespace Seamless.Collections.Tsavorite;

public class DictionaryStore<TKey, TValue>:CollectionStore<TKey,TValue> {
    private readonly bool keyUsesMemoryPackSerializer;
    private readonly bool valueUsesMemoryPackSerializer;

    internal DictionaryStore(long IndexSize,long PageSize,long SegmentSize,long MemorySize,double MutableFraction) :
        this(IndexSize,PageSize,SegmentSize,MemorySize,MutableFraction,keyUsesMemoryPackSerializer: true,valueUsesMemoryPackSerializer: true) { }

    internal DictionaryStore(long IndexSize,long PageSize,long SegmentSize,long MemorySize,double MutableFraction,bool keyUsesMemoryPackSerializer,bool valueUsesMemoryPackSerializer) :
        base(IndexSize,PageSize,SegmentSize,MemorySize,MutableFraction,new MemoryOnlyDevice(SegmentSize*2),new MemoryOnlyDevice(Const.MinObjectLogCapacity),null,OverflowMutableStrategyKind.Memory) {
        this.keyUsesMemoryPackSerializer=keyUsesMemoryPackSerializer;
        this.valueUsesMemoryPackSerializer=valueUsesMemoryPackSerializer;
    }

    internal DictionaryStore(long IndexSize,long PageSize,long SegmentSize,long MemorySize,double MutableFraction,IDevice LogDevice,IDevice ObjectLogDevice,string? CheckpointDir,double StorageLimitFraction = StorageOverflowMutableStrategy.DefaultLimitFraction,long StorageReserveBytes = StorageOverflowMutableStrategy.DefaultReserveBytes,long? ObjectLogSegmentSize = null) :
        this(IndexSize,PageSize,SegmentSize,MemorySize,MutableFraction,LogDevice,ObjectLogDevice,CheckpointDir,StorageLimitFraction,StorageReserveBytes,keyUsesMemoryPackSerializer: true,valueUsesMemoryPackSerializer: true,ObjectLogSegmentSize) { }

    internal DictionaryStore(long IndexSize,long PageSize,long SegmentSize,long MemorySize,double MutableFraction,IDevice LogDevice,IDevice ObjectLogDevice,string? CheckpointDir,double StorageLimitFraction,long StorageReserveBytes,bool keyUsesMemoryPackSerializer,bool valueUsesMemoryPackSerializer,long? ObjectLogSegmentSize = null) :
        base(IndexSize,PageSize,SegmentSize,MemorySize,MutableFraction,LogDevice,ObjectLogDevice,CheckpointDir,OverflowMutableStrategyKind.Storage,StorageLimitFraction,StorageReserveBytes,ObjectLogSegmentSize) {
        this.keyUsesMemoryPackSerializer=keyUsesMemoryPackSerializer;
        this.valueUsesMemoryPackSerializer=valueUsesMemoryPackSerializer;
    }

    internal DictionaryStore(TsavoriteLayout layout) : base(layout) {
        this.keyUsesMemoryPackSerializer=RuntimeHelpers.IsReferenceOrContainsReferences<TKey>();
        this.valueUsesMemoryPackSerializer=RuntimeHelpers.IsReferenceOrContainsReferences<TValue>();
    }

    /// <summary>
    /// シングル用の操作用オブジェクト。データ本体に同時に 1 つだけ作れる(2 つ目は InvalidOperationException)。
    /// 件数をデータ本体で管理し O(1)。複数スレッドから書くときは <see cref="BeginParallel"/> を使う。
    /// </summary>
    public IDictionary<TKey,TValue> Create() {
        if(this.keyUsesMemoryPackSerializer&&this.valueUsesMemoryPackSerializer) {
            return new Dictionary<TKey,TValue,global::Seamless.Collections.Serializers.MemoryPack<TKey>,global::Seamless.Collections.Serializers.MemoryPack<TValue>>(this);
        }
        return (IDictionary<TKey,TValue>)this.CreateAccessor(typeof(Dictionary<,,,>),[this]);
    }

    public IDictionary<TKey,TValue> Create<TKeySerializer,TValueSerializer>()
        where TKeySerializer:global::Seamless.Collections.Serializers.IStrategy<TKey>
        where TValueSerializer:global::Seamless.Collections.Serializers.IStrategy<TValue>{
        return new Dictionary<TKey,TValue,TKeySerializer,TValueSerializer>(this);
    }

    /// <summary>
    /// 並列区間を開く。区間の <see cref="ParallelRegion{TAccessor}.Create"/> で、スレッドごとにマルチ用の操作用オブジェクトを作る。
    /// <paramref name="expectedCount"/> は区間を閉じたときの全体の見込み件数で、索引をその件数に合う大きさまで先に広げる。
    /// </summary>
    public ParallelRegion<IParallelDictionary<TKey,TValue>> BeginParallel(long expectedCount = 0) {
        MemoryPackShape.ThrowIfTruncated<TKey>();
        MemoryPackShape.ThrowIfTruncated<TValue>();
        return this.BeginParallelCore(expectedCount,this.CreateParallel);
    }

    /// <summary>指定した serializer を全ワーカーへ引き継ぐ並列区間。</summary>
    public ParallelRegion<IParallelDictionary<TKey,TValue>> BeginParallel<TKeySerializer,TValueSerializer>(long expectedCount=0)
        where TKeySerializer:global::Seamless.Collections.Serializers.IStrategy<TKey>
        where TValueSerializer:global::Seamless.Collections.Serializers.IStrategy<TValue>{
        return this.BeginParallelCore<IParallelDictionary<TKey,TValue>>(expectedCount,region=>new ParallelDictionary<TKey,TValue,TKeySerializer,TValueSerializer>(this,region));
    }

    private IParallelDictionary<TKey,TValue> CreateParallel(ParallelRegionState region) {
        if(this.keyUsesMemoryPackSerializer&&this.valueUsesMemoryPackSerializer) {
            return new ParallelDictionary<TKey,TValue,global::Seamless.Collections.Serializers.MemoryPack<TKey>,global::Seamless.Collections.Serializers.MemoryPack<TValue>>(this,region);
        }
        return (IParallelDictionary<TKey,TValue>)this.CreateAccessor(typeof(ParallelDictionary<,,,>),[this,region]);
    }

    // 実行時に決まるシリアライザの組み合わせで作る。コンストラクタの例外(作れないときの InvalidOperationException など)は包まずにそのまま投げる。
    private object CreateAccessor(Type dictionaryOpenType,object[] args) {
        Type keySerializerOpenType;
        if(this.keyUsesMemoryPackSerializer) {
            keySerializerOpenType=typeof(global::Seamless.Collections.Serializers.MemoryPack<>);
        } else {
            keySerializerOpenType=typeof(global::Seamless.Collections.Serializers.Blittable<>);
        }
        Type valueSerializerOpenType;
        if(this.valueUsesMemoryPackSerializer) {
            valueSerializerOpenType=typeof(global::Seamless.Collections.Serializers.MemoryPack<>);
        } else {
            valueSerializerOpenType=typeof(global::Seamless.Collections.Serializers.Blittable<>);
        }
        var dictionaryType = dictionaryOpenType.MakeGenericType(
            typeof(TKey),
            typeof(TValue),
            keySerializerOpenType.MakeGenericType(typeof(TKey)),
            valueSerializerOpenType.MakeGenericType(typeof(TValue)));
        try {
            return Activator.CreateInstance(
                dictionaryType,
                BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,
                binder: null,
                args: args,
                culture: null)!;
        } catch(TargetInvocationException exception) when(exception.InnerException is not null) {
            global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

}
