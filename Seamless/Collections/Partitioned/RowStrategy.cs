using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections.Serializers;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 行の型ごとの読み書き。型から決まることはすべて静的に決め、要らない側の処理を機械語に残さない。
/// <see cref="Size"/> が0でない型は、どの行も同じ長さで、行の長さを1件ごとに記録しない。0の型は、キーと残りの部分をバイトの列で渡す。
/// </summary>
internal interface IRowStrategy<TKey,TRow,TItem>{
    static abstract int Size{get;}
    /// <summary>キーのほかに返すものがあるか。ない型では、まとめて引くときに有無だけを答える。</summary>
    static abstract bool HasRow{get;}
    /// <summary>行の中で、値の部分が始まる場所。固定長の行だけで使う。</summary>
    static abstract int RowAt{get;}
    /// <summary>値の列の並び。列だけの更新ができない型では null。</summary>
    static abstract RowLayout<TRow>? Layout{get;}
    static abstract bool Matches(ref byte row,ref TKey key);
    static abstract ulong Hash(ref byte row);
    static abstract void Write(ref byte to,ref TKey key,ref TRow row);
    static abstract TRow Read(ref byte row);
    static abstract TItem ReadItem(ref byte row);
    /// <summary>固定長の行のキー。</summary>
    static abstract TKey ReadKey(ref byte row);
    static abstract ReadOnlySpan<byte> EncodeKey(ref TKey key);
    static abstract ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref TRow row);
    static abstract TRow Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest);
    static abstract TItem DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest);
}
/// <summary>行の全体がキー。<see cref="HashSet{T}"/> が使う。</summary>
internal readonly struct WholeKeyRow<T>:IRowStrategy<T,T,T>{
    public static int RowAt=>0;
    public static RowLayout<T>? Layout=>null;
    public static bool HasRow=>false;
    public static int Size{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get{
            if(RuntimeHelpers.IsReferenceOrContainsReferences<T>()){
                return 0;
            }else{
                return Unsafe.SizeOf<T>();
            }
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static bool Matches(ref byte row,ref T key)=>RowBytes.Same(ref row,ref Unsafe.As<T,byte>(ref key),Unsafe.SizeOf<T>());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong Hash(ref byte row)=>RowBytes.Hash(ref row,Unsafe.SizeOf<T>());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Write(ref byte to,ref T key,ref T row)=>Unsafe.WriteUnaligned(ref to,key);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static T Read(ref byte row)=>Unsafe.ReadUnaligned<T>(ref row);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static T ReadItem(ref byte row)=>Unsafe.ReadUnaligned<T>(ref row);
    public static T ReadKey(ref byte row)=>Unsafe.ReadUnaligned<T>(ref row);
    public static ReadOnlySpan<byte> EncodeKey(ref T key)=>Auto<T>.Serialize(ref key);
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref T row)=>default;
    public static T Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>Auto<T>.Deserialize(key);
    public static T DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>Auto<T>.Deserialize(key);
}
/// <summary>キーを含む行。キーは行の中に1回だけ置く。<see cref="Set{TKey,TRecord}"/> が使う。</summary>
internal readonly struct RecordRow<TKey,TRecord>:IRowStrategy<TKey,TRecord,TRecord> where TRecord:IRecord<TKey>{
    public static int RowAt=>0;
    public static RowLayout<TRecord>? Layout=>RecordKey<TKey,TRecord>.Layout;
    public static bool HasRow=>true;
    public static int Size{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get{
            if(RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()||RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()){
                return 0;
            }else{
                return Unsafe.SizeOf<TRecord>();
            }
        }
    }
    /// <summary>行からキーを作る。列がそろっていても、計算したキーはそろっていないことがある。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static TKey ReadKey(ref byte row)=>StoredValue<TKey>.Normalize(Unsafe.As<byte,TRecord>(ref row).Key);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static bool Matches(ref byte row,ref TKey key){
        var own=ReadKey(ref row);
        return RowBytes.Same(ref Unsafe.As<TKey,byte>(ref own),ref Unsafe.As<TKey,byte>(ref key),Unsafe.SizeOf<TKey>());
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong Hash(ref byte row){
        var own=ReadKey(ref row);
        return RowBytes.Hash(ref Unsafe.As<TKey,byte>(ref own),Unsafe.SizeOf<TKey>());
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Write(ref byte to,ref TKey key,ref TRecord row)=>Unsafe.WriteUnaligned(ref to,row);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static TRecord Read(ref byte row)=>Unsafe.ReadUnaligned<TRecord>(ref row);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static TRecord ReadItem(ref byte row)=>Unsafe.ReadUnaligned<TRecord>(ref row);
    public static ReadOnlySpan<byte> EncodeKey(ref TKey key)=>Auto<TKey>.Serialize(ref key);
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref TRecord row){
        if(Layout is null){
            return KeyedRecord<TKey,TRecord>.Serialize(key,ref row);
        }else{
            return Layout.Encode(ref row);
        }
    }
    public static TRecord Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest){
        if(Layout is null){
            return KeyedRecord<TKey,TRecord>.Deserialize(key,rest);
        }else{
            var row=default(TRecord)!;
            var own=Auto<TKey>.Deserialize(key);
            RecordKey<TKey,TRecord>.Restore(ref own,ref row);
            Layout.Decode(rest,ref row);
            return row;
        }
    }
    public static TRecord DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>Decode(key,rest);
}
/// <summary>キーの後ろに値を続けた行。<see cref="Dictionary{TKey,TValue}"/> が使う。</summary>
internal readonly struct PairRow<TKey,TValue>:IRowStrategy<TKey,TValue,KeyValuePair<TKey,TValue>>{
    private static readonly RowLayout<TValue>? Columns=RowLayout<TValue>.Create(static _=>false);
    public static int RowAt=>Unsafe.SizeOf<TKey>();
    public static RowLayout<TValue>? Layout=>Columns;
    public static bool HasRow=>true;
    public static int Size{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get{
            if(RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()||RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()){
                return 0;
            }else{
                return Unsafe.SizeOf<TKey>()+Unsafe.SizeOf<TValue>();
            }
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static bool Matches(ref byte row,ref TKey key)=>RowBytes.Same(ref row,ref Unsafe.As<TKey,byte>(ref key),Unsafe.SizeOf<TKey>());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong Hash(ref byte row)=>RowBytes.Hash(ref row,Unsafe.SizeOf<TKey>());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Write(ref byte to,ref TKey key,ref TValue row){
        Unsafe.WriteUnaligned(ref to,key);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref to,Unsafe.SizeOf<TKey>()),row);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static TValue Read(ref byte row)=>Unsafe.ReadUnaligned<TValue>(ref Unsafe.Add(ref row,Unsafe.SizeOf<TKey>()));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static KeyValuePair<TKey,TValue> ReadItem(ref byte row)=>new(Unsafe.ReadUnaligned<TKey>(ref row),Read(ref row));
    public static TKey ReadKey(ref byte row)=>Unsafe.ReadUnaligned<TKey>(ref row);
    public static ReadOnlySpan<byte> EncodeKey(ref TKey key)=>Auto<TKey>.Serialize(ref key);
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref TValue row){
        if(Layout is null||!RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()){
            return Auto<TValue>.Serialize(ref row);
        }else{
            return Layout.Encode(ref row);
        }
    }
    public static TValue Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest){
        if(Layout is null||!RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()){
            return Auto<TValue>.Deserialize(rest);
        }else{
            var row=default(TValue)!;
            Layout.Decode(rest,ref row);
            return row;
        }
    }
    public static KeyValuePair<TKey,TValue> DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>new(Auto<TKey>.Deserialize(key),Decode(key,rest));
}
/// <summary>キーのバイトの比較と、混ぜた数。長さが定数なら、短い命令になる。</summary>
internal static class RowBytes{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static bool Same(ref byte a,ref byte b,int size){
        if(size==4){
            return Unsafe.ReadUnaligned<uint>(ref a)==Unsafe.ReadUnaligned<uint>(ref b);
        }else if(size==8){
            return Unsafe.ReadUnaligned<ulong>(ref a)==Unsafe.ReadUnaligned<ulong>(ref b);
        }else{
            return MemoryMarshal.CreateReadOnlySpan(ref a,size).SequenceEqual(MemoryMarshal.CreateReadOnlySpan(ref b,size));
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static ulong Hash(ref byte bytes,int size){
        if(size==4){
            return Mix(Unsafe.ReadUnaligned<uint>(ref bytes));
        }else if(size==8){
            return Mix(Unsafe.ReadUnaligned<ulong>(ref bytes));
        }else{
            return HashLong(ref bytes,size);
        }
    }
    internal static ulong Hash(ReadOnlySpan<byte> bytes)=>HashLong(ref MemoryMarshal.GetReference(bytes),bytes.Length);
    private static ulong HashLong(ref byte bytes,int size){
        var hash=(ulong)size*0x9E3779B97F4A7C15UL;
        var at=0;
        for(;at+8<=size;at+=8){
            hash=Fold(hash^Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bytes,at)));
        }
        ulong rest=0;
        for(var shift=0;at<size;at++,shift+=8){
            rest|=(ulong)Unsafe.Add(ref bytes,at)<<shift;
        }
        return Mix(hash^rest);
    }
    private static ulong Fold(ulong value){
        var high=Math.BigMul(value^0xA0761D6478BD642FUL,0xE7037ED1A0B428DBUL,out var low);
        return high^low^BitOperations.RotateLeft(value,29);
    }
    private static ulong Mix(ulong value){
        value=(value^(value>>33))*0xFF51AFD7ED558CCDUL;
        value=(value^(value>>33))*0xC4CEB9FE1A85EC53UL;
        return value^(value>>33);
    }
}
