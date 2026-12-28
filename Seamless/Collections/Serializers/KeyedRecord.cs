using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
namespace Seamless.Collections.Serializers;

/// <summary>
/// 行の中のキーを省き、残りだけを値として書く。読むときは、保存先が持つキーとつないで元の行に戻す。
/// 参照を含まない型は先頭のキーを省く。キーの並びが行の先頭と違う行は全体を書き、値の長さで見分ける。
/// 参照を含む型は、省いた位置を先頭の1バイトに書く。MemoryPack の並びは、項目数の1バイトの後ろか先頭にキーが来る。
/// </summary>
public readonly struct KeyedRecord<TKey,TRecord>:IStrategy<TRecord> where TRecord:IRecord<TKey>{
    /// <summary>共通ストアが保存に記録する形式の名前。行全体を書いていた保存を開くと例外になる。</summary>
    internal const string FormatId="keyed-record-v1";
    private const byte Whole=0,KeyFirst=1,KeyAfterHeader=2;
    private const int StackBytes=512;
    public static bool RebuildsFromKey=>true;

    public static ReadOnlySpan<byte> Serialize(ref TRecord value)=>throw new NotSupportedException("A keyed record needs its key to be written.");
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> Serialize(scoped ReadOnlySpan<byte> key,ref TRecord value){
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()){return SerializeManaged(global::MemoryPack.MemoryPackSerializer.Serialize(value),key);}
        var record=Auto<TRecord>.Serialize(ref value);
        if(record.StartsWith(key)){return record[key.Length..];}
        return record;
    }
    /// <summary>省いたキーの跡に先頭の1バイトを書き、作ったばかりの配列をそのまま使う。</summary>
    private static ReadOnlySpan<byte> SerializeManaged(byte[] record,scoped ReadOnlySpan<byte> key){
        var bytes=record.AsSpan();var start=key.Length-1;
        if(!key.IsEmpty&&bytes.StartsWith(key)){
            bytes[start]=KeyFirst;
            return bytes[start..];
        }
        if(!key.IsEmpty&&bytes.Length>key.Length&&bytes[1..].StartsWith(key)){
            var header=bytes[0];
            bytes[start]=KeyAfterHeader;bytes[key.Length]=header;
            return bytes[start..];
        }
        var whole=new byte[1+record.Length];
        whole[0]=Whole;
        record.CopyTo(whole,1);
        return whole;
    }
    public static TRecord Deserialize(ReadOnlySpan<byte> bytes)=>throw new NotSupportedException("A keyed record needs its key to be rebuilt.");
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TRecord Deserialize(ReadOnlySpan<byte> key,ReadOnlySpan<byte> bytes){
        if(RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()){return DeserializeManaged(key,bytes);}
        var size=Unsafe.SizeOf<TRecord>();
        if(bytes.Length==size){return Auto<TRecord>.Deserialize(bytes);}
        if(key.Length+bytes.Length!=size){throw new InvalidDataException("The saved key and value do not add up to one record.");}
        Unsafe.SkipInit(out TRecord record);
        var destination=System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref Unsafe.As<TRecord,byte>(ref record),size);
        key.CopyTo(destination);
        bytes.CopyTo(destination[key.Length..]);
        return record;
    }
    private static TRecord DeserializeManaged(ReadOnlySpan<byte> key,ReadOnlySpan<byte> bytes){
        if(bytes.IsEmpty){throw new InvalidDataException("The saved record is empty.");}
        var position=bytes[0];var rest=bytes[1..];
        if(position==Whole){return MemoryPack<TRecord>.Deserialize(rest);}
        if(position>KeyAfterHeader||rest.Length<position-KeyFirst){throw new InvalidDataException("The saved record has an unknown layout.");}
        var offset=position-KeyFirst;var length=key.Length+rest.Length;
        byte[]? rented=null;
        Span<byte> buffer=stackalloc byte[StackBytes];
        if(length>StackBytes){rented=ArrayPool<byte>.Shared.Rent(length);buffer=rented;}
        try{
            var record=buffer[..length];
            rest[..offset].CopyTo(record);
            key.CopyTo(record[offset..]);
            rest[offset..].CopyTo(record[(offset+key.Length)..]);
            return MemoryPack<TRecord>.Deserialize(record);
        }finally{
            if(rented is not null){ArrayPool<byte>.Shared.Return(rented);}
        }
    }
}
