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
using Seamless.Execution;
using Seamless.Execution.Codecs;

namespace Seamless.Collections.Tsavorite;

/// <summary>操作オブジェクトとコールバックで同じ所有ストアの予算を使う。</summary>
internal readonly struct StoreSerializer<T,TStrategy> where TStrategy:global::Seamless.Collections.Serializers.IStrategy<T>{
    private static readonly Func<ResourceBudget,IAdapter<T>>? Factory=CreateFactory();
    // 登録した変換や、利用者が渡した書き方は、要素を全部書けるので調べない
    private static readonly bool IsMemoryPack=typeof(TStrategy)==typeof(global::Seamless.Collections.Serializers.Auto<T>)||typeof(TStrategy)==typeof(global::Seamless.Collections.Serializers.MemoryPack<T>)
        ||typeof(TStrategy).IsGenericType&&typeof(TStrategy).GetGenericTypeDefinition()==typeof(global::Seamless.Collections.Serializers.KeyedRecord<,>);
    private readonly ResourceBudget? budget;
    private readonly IAdapter<T>? codec;

    internal StoreSerializer(ResourceBudget? budget){
        this.budget=budget;this.codec=null;
        StoredValue<T>.ThrowIfRefused();
        if(IsMemoryPack){MemoryPackShape.ThrowIfTruncated<T>();}
        if(budget is not null&&Factory is not null){this.codec=Factory(budget);}
    }

    private static Func<ResourceBudget,IAdapter<T>>? CreateFactory(){
        if(!typeof(IResourceSerializer<T>).IsAssignableFrom(typeof(TStrategy))){return null;}
        return typeof(StoreSerializer<T,TStrategy>).GetMethod(nameof(CreateCodec),BindingFlags.Static|BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(TStrategy)).CreateDelegate<Func<ResourceBudget,IAdapter<T>>>();
    }
    private static IAdapter<T> CreateCodec<TResourceSerializer>(ResourceBudget budget) where TResourceSerializer:IResourceSerializer<T>{return TResourceSerializer.CreateCodec(budget);}

    /// <summary>等しい値が同じバイトになるように、渡された場所の値をそろえる。RecordGraph の変換は、書くときに自分でそろえる。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]private void Normalize(ref T value){
        if(this.codec is null){
            value=StoredValue<T>.Normalize(value);
        }else{
        }
    }
    /// <summary><paramref name="value"/> は、呼び出し側が持つ写し。そろえた値に書き換え、返すバイト列がそこを指すこともある。</summary>
    internal SerializedStoreValue Serialize(ref T value){
        this.Normalize(ref value);
        if(this.codec is null){return new(TStrategy.Serialize(ref value),null);}
        var length=this.GetEncodedLength(ref value);
        var reservation=this.budget!.ReserveMemory(checked(64L+length));
        try{
            var bytes=new byte[length];this.codec.Encode(value,bytes);return new(bytes,reservation);
        }catch{reservation.Dispose();throw;}
    }

    internal int GetEncodedLength(ref T value){
        this.Normalize(ref value);
        if(this.codec is null){return TStrategy.Serialize(ref value).Length;}
        var length=this.codec.GetEncodedLength(value);ArgumentOutOfRangeException.ThrowIfNegative(length);return length;
    }

    /// <summary>レコードの値を書く。行からキーを省く形式だけがキーを使う。</summary>
    internal SerializedStoreValue Serialize(scoped ReadOnlySpan<byte> key,ref T value){
        if(TStrategy.RebuildsFromKey){this.Normalize(ref value);return new(TStrategy.Serialize(key,ref value),null);}
        return this.Serialize(ref value);
    }
    internal int GetEncodedLength(scoped ReadOnlySpan<byte> key,ref T value){
        if(TStrategy.RebuildsFromKey){this.Normalize(ref value);return TStrategy.Serialize(key,ref value).Length;}
        return this.GetEncodedLength(ref value);
    }

    /// <summary>レコードの値を戻す。行からキーを省く形式だけがキーを使う。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T Deserialize(ReadOnlySpan<byte> key,ReadOnlySpan<byte> bytes){
        if(TStrategy.RebuildsFromKey){return TStrategy.Deserialize(key,bytes);}
        return this.Deserialize(bytes);
    }

    internal T Deserialize(ReadOnlySpan<byte> bytes){
        if(this.codec is null){return TStrategy.Deserialize(bytes);}
        return this.codec.Decode(bytes);
    }
}

/// <summary>ログへのコピーと Pending 完了まで符号化バッファの予約を保持する。</summary>
internal readonly ref struct SerializedStoreValue(ReadOnlySpan<byte> bytes,ResourceReservation? reservation){
    internal ReadOnlySpan<byte> Bytes{get;}=bytes;
    public void Dispose()=>reservation?.Dispose();
}
