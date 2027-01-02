using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <summary>コレクションの種類。保存した表を、別の種類として開かないために記録する。</summary>
    static abstract string Kind{get;}
    /// <summary>保存の目録に入れる、行の形の記録。</summary>
    static abstract RowShape Describe();
    /// <summary>固定長で、バイトを写すだけで読める行か。違えば、日時などを変換するので、書きかけの行を読むと例外になることがある。</summary>
    static abstract bool IsCopied{get;}
    /// <summary>キーのほかに返すものがあるか。ない型では、まとめて引くときに有無だけを答える。</summary>
    static abstract bool HasRow{get;}
    /// <summary>行の中で、値の部分が始まる場所。固定長の行だけで使う。</summary>
    static abstract int RowAt{get;}
    /// <summary>値の列の並び。列だけの更新ができない型では null。</summary>
    static abstract RowLayout<TRow>? Layout{get;}
    static abstract bool Matches(ref byte row,ref TKey key);
    static abstract ulong Hash(ref byte row);
    /// <summary>固定長の行のキーを混ぜた数。<see cref="Hash"/> と同じ数になる。</summary>
    static abstract ulong HashKey(ref TKey key);
    static abstract void Write(ref byte to,ref TKey key,ref TRow row);
    static abstract TRow Read(ref byte row);
    /// <summary>受け取る場所へ直接読む。変換の要る行では、返り値で受け取るより速い。</summary>
    static abstract void Read(ref byte row,ref TRow to);
    static abstract void ReadItem(ref byte row,ref TItem to);
    /// <summary>固定長の行のキー。</summary>
    static abstract TKey ReadKey(ref byte row);
    static abstract ReadOnlySpan<byte> EncodeKey(ref TKey key);
    static abstract ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref TRow row);
    static abstract TRow Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest);
    static abstract TItem DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest);
}
/// <summary>行の全体がキー。<see cref="HashSet{T}"/> が使う。</summary>
internal readonly struct WholeKeyRow<T>:IRowStrategy<T,T,T>{
    public static string Kind=>"HashSet";
    public static RowShape Describe()=>StoredShape.OfHashSet<T>();
    public static int RowAt=>0;
    public static RowLayout<T>? Layout=>null;
    public static bool HasRow=>false;
    public static int Size{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get{
            if(RuntimeHelpers.IsReferenceOrContainsReferences<T>()){
                return 0;
            }else{
                return SavedForm<T>.Length;
            }
        }
    }
    public static bool IsCopied{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get=>Size!=0&&SavedForm<T>.IsCopied;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static bool Matches(ref byte row,ref T key)=>SavedForm<T>.Same(ref row,ref key);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong Hash(ref byte row)=>RowBytes.Hash(ref row,SavedForm<T>.Length);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong HashKey(ref T key)=>SavedForm<T>.Hash(ref key);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Write(ref byte to,ref T key,ref T row)=>SavedForm<T>.Write(ref to,ref key);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static T Read(ref byte row)=>SavedForm<T>.Read(ref row);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Read(ref byte row,ref T to)=>SavedForm<T>.Read(ref row,ref to);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void ReadItem(ref byte row,ref T to)=>SavedForm<T>.Read(ref row,ref to);
    public static T ReadKey(ref byte row)=>SavedForm<T>.Read(ref row);
    public static ReadOnlySpan<byte> EncodeKey(ref T key)=>SavedForm<T>.EncodeKey(ref key);
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref T row)=>default;
    public static T Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>SavedForm<T>.Decode(key);
    public static T DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>SavedForm<T>.Decode(key);
}
/// <summary>キーを含む行。キーは行の中に1回だけ置く。<see cref="Set{TKey,TRecord}"/> が使う。</summary>
internal readonly struct RecordRow<TKey,TRecord>:IRowStrategy<TKey,TRecord,TRecord> where TRecord:IRecord<TKey>{
    public static string Kind=>"Set";
    public static RowShape Describe()=>StoredShape.OfSet<TKey,TRecord>();
    public static int RowAt=>0;
    public static RowLayout<TRecord>? Layout=>RecordKey<TKey,TRecord>.Layout;
    public static bool HasRow=>true;
    public static int Size{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get{
            if(RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()||RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()){
                return 0;
            }else{
                return SavedForm<TRecord>.Length;
            }
        }
    }
    public static bool IsCopied{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get=>Size!=0&&SavedForm<TRecord>.IsCopied;
    }
    /// <summary>行からキーを作る。列がそろっていても、計算したキーはそろっていないことがある。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static TKey ReadKey(ref byte row){
        if(SavedForm<TRecord>.IsMemory){
            return StoredValue<TKey>.Normalize(Unsafe.As<byte,TRecord>(ref row).Key);
        }else{
            return ConvertKey(ref row);
        }
    }
    /// <summary>行の全部の列は変換せず、キーの列だけを読む。</summary>
    private static TKey ConvertKey(ref byte row){
        TKey key;
        if(RecordKey<TKey,TRecord>.SavedAt>=0){
            key=SavedForm<TKey>.Read(ref Unsafe.Add(ref row,RecordKey<TKey,TRecord>.SavedAt));
        }else if(RecordKey<TKey,TRecord>.SavedKey is {} plan){
            key=default!;
            plan.Read(ref row,ref Unsafe.As<TKey,byte>(ref key));
        }else{
            key=Read(ref row).Key;
        }
        return StoredValue<TKey>.Normalize(key);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static bool Matches(ref byte row,ref TKey key){
        var own=ReadKey(ref row);
        return RowBytes.Same(ref Unsafe.As<TKey,byte>(ref own),ref Unsafe.As<TKey,byte>(ref key),Unsafe.SizeOf<TKey>());
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong Hash(ref byte row){
        var own=ReadKey(ref row);
        return RowBytes.Hash(ref Unsafe.As<TKey,byte>(ref own),Unsafe.SizeOf<TKey>());
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong HashKey(ref TKey key)=>RowBytes.Hash(ref Unsafe.As<TKey,byte>(ref key),Unsafe.SizeOf<TKey>());
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Write(ref byte to,ref TKey key,ref TRecord row)=>SavedForm<TRecord>.Write(ref to,ref row);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static TRecord Read(ref byte row)=>SavedForm<TRecord>.Read(ref row);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Read(ref byte row,ref TRecord to)=>SavedForm<TRecord>.Read(ref row,ref to);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void ReadItem(ref byte row,ref TRecord to)=>SavedForm<TRecord>.Read(ref row,ref to);
    public static ReadOnlySpan<byte> EncodeKey(ref TKey key)=>SavedForm<TKey>.EncodeKey(ref key);
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref TRecord row){
        if(Layout is null){
            using var apart=new RowBuffer.Apart();
            return KeyedRecord<TKey,TRecord>.Serialize(key,ref row);
        }else if(!RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()){
            return SavedForm<TRecord>.EncodeRow(ref row);
        }else{
            return Layout.Encode(ref row);
        }
    }
    public static TRecord Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest){
        if(Layout is null){
            return KeyedRecord<TKey,TRecord>.Deserialize(key,rest);
        }else if(!RuntimeHelpers.IsReferenceOrContainsReferences<TRecord>()){
            return SavedForm<TRecord>.Decode(rest);
        }else{
            var row=default(TRecord)!;
            var own=SavedForm<TKey>.Decode(key);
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
    /// <summary>組の中の、キーと値の場所。固定長の行だけで使うので、ほかの型では調べない。</summary>
    private static class Places{
        internal static readonly int Key=Find(0);
        internal static readonly int Value=Find(1);
        private static int Find(int number)=>Padding.OffsetOf(typeof(KeyValuePair<TKey,TValue>),RowSamples.Fields(typeof(KeyValuePair<TKey,TValue>)).ElementAt(number));
    }
    public static string Kind=>"Dictionary";
    public static RowShape Describe()=>StoredShape.OfDictionary<TKey,TValue>();
    public static int RowAt=>SavedForm<TKey>.Length;
    public static RowLayout<TValue>? Layout=>Columns;
    public static bool HasRow=>true;
    public static int Size{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get{
            if(RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()||RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()){
                return 0;
            }else{
                return SavedForm<TKey>.Length+SavedForm<TValue>.Length;
            }
        }
    }
    public static bool IsCopied{
        [MethodImpl(MethodImplOptions.AggressiveInlining)]get=>Size!=0&&SavedForm<TKey>.IsCopied&&SavedForm<TValue>.IsCopied;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static bool Matches(ref byte row,ref TKey key)=>SavedForm<TKey>.Same(ref row,ref key);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong Hash(ref byte row)=>RowBytes.Hash(ref row,SavedForm<TKey>.Length);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ulong HashKey(ref TKey key)=>SavedForm<TKey>.Hash(ref key);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Write(ref byte to,ref TKey key,ref TValue row){
        SavedForm<TKey>.Write(ref to,ref key);
        SavedForm<TValue>.Write(ref Unsafe.Add(ref to,SavedForm<TKey>.Length),ref row);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static TValue Read(ref byte row)=>SavedForm<TValue>.Read(ref Unsafe.Add(ref row,SavedForm<TKey>.Length));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void Read(ref byte row,ref TValue to)=>SavedForm<TValue>.Read(ref Unsafe.Add(ref row,SavedForm<TKey>.Length),ref to);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static void ReadItem(ref byte row,ref KeyValuePair<TKey,TValue> to){
        if(SavedForm<TKey>.IsMemory&&SavedForm<TValue>.IsMemory){
            to=new(SavedForm<TKey>.Read(ref row),Read(ref row));
        }else{
            ref var start=ref Unsafe.As<KeyValuePair<TKey,TValue>,byte>(ref to);
            SavedForm<TKey>.Read(ref row,ref Unsafe.As<byte,TKey>(ref Unsafe.Add(ref start,Places.Key)));
            Read(ref row,ref Unsafe.As<byte,TValue>(ref Unsafe.Add(ref start,Places.Value)));
        }
    }
    public static TKey ReadKey(ref byte row)=>SavedForm<TKey>.Read(ref row);
    public static ReadOnlySpan<byte> EncodeKey(ref TKey key)=>SavedForm<TKey>.EncodeKey(ref key);
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref TValue row){
        if(Layout is null||!RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()){
            return SavedForm<TValue>.EncodeRow(ref row);
        }else{
            return Layout.Encode(ref row);
        }
    }
    public static TValue Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest){
        if(Layout is null||!RuntimeHelpers.IsReferenceOrContainsReferences<TValue>()){
            return SavedForm<TValue>.Decode(rest);
        }else{
            var row=default(TValue)!;
            Layout.Decode(rest,ref row);
            return row;
        }
    }
    public static KeyValuePair<TKey,TValue> DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>new(SavedForm<TKey>.Decode(key),Decode(key,rest));
}
/// <summary>
/// キーと値を、利用者が指定した書き方(<typeparamref name="TKeyCodec"/>・<typeparamref name="TValueCodec"/>)で書いた行。DB の表が、決めた直列化の形を保つために使う。
/// どの行も長さの変わる行として扱う。キーの同じ・違いは、書き出したバイトで決める。
/// </summary>
internal readonly struct CodecRow<TKey,TValue,TKeyCodec,TValueCodec>:IRowStrategy<TKey,TValue,KeyValuePair<TKey,TValue>> where TKeyCodec:IStrategy<TKey> where TValueCodec:IStrategy<TValue>{
    public static string Kind=>"CodecDictionary";
    public static RowShape Describe()=>RowShape.With<TKey,TKeyCodec,TValue,TValueCodec>();
    public static int Size=>0;
    public static bool IsCopied=>false;
    public static bool HasRow=>true;
    public static int RowAt=>0;
    public static RowLayout<TValue>? Layout=>null;
    public static bool Matches(ref byte row,ref TKey key)=>throw FixedOnly();
    public static ulong Hash(ref byte row)=>throw FixedOnly();
    public static ulong HashKey(ref TKey key)=>throw FixedOnly();
    public static void Write(ref byte to,ref TKey key,ref TValue row)=>throw FixedOnly();
    public static TValue Read(ref byte row)=>throw FixedOnly();
    public static void Read(ref byte row,ref TValue to)=>throw FixedOnly();
    public static void ReadItem(ref byte row,ref KeyValuePair<TKey,TValue> to)=>throw FixedOnly();
    public static TKey ReadKey(ref byte row)=>throw FixedOnly();
    public static ReadOnlySpan<byte> EncodeKey(ref TKey key)=>TKeyCodec.Serialize(ref key);
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref TValue row)=>TValueCodec.Serialize(ref row);
    public static TValue Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>TValueCodec.Deserialize(rest);
    public static KeyValuePair<TKey,TValue> DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>new(TKeyCodec.Deserialize(key),TValueCodec.Deserialize(rest));
    private static NotSupportedException FixedOnly()=>new("A row written by a codec has no fixed length.");
}
/// <summary>行の全体を、利用者が指定した書き方で書いた行。キーの持たない DB の表が使う。</summary>
internal readonly struct CodecKeyRow<T,TCodec>:IRowStrategy<T,T,T> where TCodec:IStrategy<T>{
    public static string Kind=>"CodecHashSet";
    public static RowShape Describe()=>RowShape.KeyWith<T,TCodec>();
    public static int Size=>0;
    public static bool IsCopied=>false;
    public static bool HasRow=>false;
    public static int RowAt=>0;
    public static RowLayout<T>? Layout=>null;
    public static bool Matches(ref byte row,ref T key)=>throw FixedOnly();
    public static ulong Hash(ref byte row)=>throw FixedOnly();
    public static ulong HashKey(ref T key)=>throw FixedOnly();
    public static void Write(ref byte to,ref T key,ref T row)=>throw FixedOnly();
    public static T Read(ref byte row)=>throw FixedOnly();
    public static void Read(ref byte row,ref T to)=>throw FixedOnly();
    public static void ReadItem(ref byte row,ref T to)=>throw FixedOnly();
    public static T ReadKey(ref byte row)=>throw FixedOnly();
    public static ReadOnlySpan<byte> EncodeKey(ref T key)=>TCodec.Serialize(ref key);
    public static ReadOnlySpan<byte> EncodeRow(scoped ReadOnlySpan<byte> key,ref T row)=>default;
    public static T Decode(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>TCodec.Deserialize(key);
    public static T DecodeItem(ReadOnlySpan<byte> key,ReadOnlySpan<byte> rest)=>TCodec.Deserialize(key);
    private static NotSupportedException FixedOnly()=>new("A row written by a codec has no fixed length.");
}
/// <summary>キーのバイトの比較と、混ぜた数。長さが定数なら、短い命令になる。</summary>
internal static class RowBytes{
    /// <summary>
    /// 混ぜ方の番号。キーから区画と索引の枠を決める計算を変えたら増やす。番号の違う保存は、開くときに1件ずつ入れ直す。
    /// </summary>
    internal const int Mixing=1;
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
        return HashSuffix(ref bytes,size,0,(ulong)size*0x9E3779B97F4A7C15UL);
    }
    internal static ulong FoldHeader(ReadOnlySpan<byte> sample){
        var hash=(ulong)sample.Length*0x9E3779B97F4A7C15UL;
        for(var at=0;at<32;at+=8){
            hash=Fold(hash^MemoryMarshal.Read<ulong>(sample[at..]));
        }
        return hash;
    }
    internal static ulong HashAfterHeader(ReadOnlySpan<byte> bytes,ulong hash)=>
        HashSuffix(ref MemoryMarshal.GetReference(bytes),bytes.Length,32,hash);
    private static ulong HashSuffix(ref byte bytes,int size,int at,ulong hash){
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
