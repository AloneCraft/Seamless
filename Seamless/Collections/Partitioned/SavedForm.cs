using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections.Serializers;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 値1つを、独自の保存先に置く形。キーと、列に分けない行に使う。型から決まることは、すべて静的に決める。
/// 参照を含まない型は <see cref="SavedLayout"/> の形、参照を含む型は <see cref="ContentLayout"/> の形で書く。形を決められない型は MemoryPack のまま書く。
/// 参照を含む型でも長さ0にはならず、null と空は違うバイトになる。
/// </summary>
internal static class SavedForm<T>{
    /// <summary>断る理由。使える型では null。</summary>
    private static readonly string? Refusal;
    /// <summary>参照を含まない型のうち、メモリのバイトをそのまま置く型か。渡す値は、すき間を0にそろえてあること。</summary>
    internal static readonly bool IsMemory;
    /// <summary>参照を含まない型のうち、バイトを写すだけで読める型か。書きかけの行を読んでも、例外にならない。</summary>
    internal static readonly bool IsCopied;
    /// <summary>書き出した長さ。参照を含む型では0。</summary>
    internal static readonly int Length;
    /// <summary>形の記録に書く、書き方の名前。</summary>
    internal static readonly string Encoding;
    private static readonly ContentLayout? Content;
    static SavedForm(){
        Refusal=SavedForm.Refusal(typeof(T));
        var isDecided=SavedForm.IsDecided(typeof(T));
        if(RuntimeHelpers.IsReferenceOrContainsReferences<T>()){
            if(isDecided){
                Encoding=SavedForm.ContentEncoding;
                Content=ContentLayout.OfValue(typeof(T));
            }else{
                Encoding=SavedForm.PackedEncoding;
            }
        }else if(isDecided){
            Encoding=SavedLayout.Encoding;
            IsMemory=SavedLayout<T,DetectedCopies>.IsPlain;
            IsCopied=SavedLayout<T,DetectedCopies>.IsCopied;
            Length=SavedLayout<T,DetectedCopies>.Length;
        }else{
            // MemoryPack は、参照を含まない型をメモリのまま書く
            Encoding=SavedForm.PackedEncoding;
            IsMemory=true;
            IsCopied=true;
            Length=Unsafe.SizeOf<T>();
        }
    }
    /// <summary>保存できない型なら例外にする。保存先を作るときに呼ぶ。</summary>
    internal static void ThrowIfRefused(){
        if(Refusal is not null){
            throw new NotSupportedException(Refusal);
        }else{
        }
    }
    // ---- 参照を含まない型 ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static void Write(ref byte to,ref T value){
        if(IsMemory){
            Unsafe.WriteUnaligned(ref to,value);
        }else{
            SavedLayout<T,DetectedCopies>.Write(ref value,ref to);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static T Read(ref byte from){
        if(IsMemory){
            return Unsafe.ReadUnaligned<T>(ref from);
        }else{
            return SavedLayout<T,DetectedCopies>.Read(ref from);
        }
    }
    /// <summary>受け取る場所へ直接読む。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static void Read(ref byte from,ref T to){
        if(IsMemory){
            to=Unsafe.ReadUnaligned<T>(ref from);
        }else{
            SavedLayout<T,DetectedCopies>.Read(ref from,ref to);
        }
    }
    /// <summary>行に置いたキーが、<paramref name="key"/> と同じか。読み戻した値のすき間は決まっていないので、書き出した形で比べる。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static bool Same(ref byte saved,ref T key){
        if(IsMemory){
            return RowBytes.Same(ref saved,ref Unsafe.As<T,byte>(ref key),Unsafe.SizeOf<T>());
        }else{
            return SameSaved(ref saved,ref key);
        }
    }
    [SkipLocalsInit]private static bool SameSaved(ref byte saved,ref T key){
        Span<byte> bytes=stackalloc byte[Length];
        Write(ref bytes[0],ref key);
        return MemoryMarshal.CreateReadOnlySpan(ref saved,Length).SequenceEqual(bytes);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static ulong Hash(ref T key){
        if(IsMemory){
            return RowBytes.Hash(ref Unsafe.As<T,byte>(ref key),Unsafe.SizeOf<T>());
        }else{
            return HashSaved(ref key);
        }
    }
    [SkipLocalsInit]private static ulong HashSaved(ref T key){
        Span<byte> bytes=stackalloc byte[Length];
        Write(ref bytes[0],ref key);
        return RowBytes.Hash(ref bytes[0],Length);
    }
    // ---- どの型も ----
    /// <summary>キーを書き出す。返した場所は、同じスレッドで次にキーを書き出すまで使える。</summary>
    internal static ReadOnlySpan<byte> EncodeKey(ref T value)=>Encode(ref value,ref RowBuffer.Key);
    /// <summary>行を書き出す。返した場所は、同じスレッドで次に行を書き出すまで使える。</summary>
    internal static ReadOnlySpan<byte> EncodeRow(ref T value)=>Encode(ref value,ref RowBuffer.Row);
    private static ReadOnlySpan<byte> Encode(ref T value,ref byte[]? kept){
        if(IsMemory){
            return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T,byte>(ref value),Unsafe.SizeOf<T>());
        }else if(Length!=0){
            var bytes=RowBuffer.Take(ref kept,Length);
            SavedLayout<T,DetectedCopies>.Write(ref value,ref bytes[0]);
            return bytes.AsSpan(0,Length);
        }else if(Content is null){
            using var apart=new RowBuffer.Apart();
            return Auto<T>.Serialize(ref value);
        }else{
            var bytes=RowBuffer.Take(ref kept,0);
            var end=Content.Write(ref Unsafe.As<T,byte>(ref value),ref bytes,0);
            RowBuffer.Keep(ref kept,bytes);
            return bytes.AsSpan(0,end);
        }
    }
    internal static T Decode(ReadOnlySpan<byte> bytes){
        if(!RuntimeHelpers.IsReferenceOrContainsReferences<T>()){
            if(bytes.Length!=Length){
                throw new InvalidDataException($"{typeof(T)} の保存した形は {Length} バイトですが、{bytes.Length} バイトが渡されました。");
            }else{
                return Read(ref MemoryMarshal.GetReference(bytes));
            }
        }else if(Content is null){
            return Auto<T>.Deserialize(bytes);
        }else{
            T value=default!;
            Content.Read(bytes,ref Unsafe.As<T,byte>(ref value));
            return value;
        }
    }
}
internal static class SavedForm{
    /// <summary>参照を含む型を、列ごとに決めた形で書く書き方の名前。</summary>
    internal const string ContentEncoding="SavedRow";
    internal const string PackedEncoding="MemoryPack";
    /// <summary>
    /// Seamless が形を決められる型か。参照を含む型は、文字列、1次元の配列、組、<see cref="Nullable{T}"/> と、
    /// MemoryPack が全部の列をそのまま書く利用者の構造体と sealed なクラス。中に1つでも決められない型があれば、全体を決められない型とみなす。
    /// </summary>
    internal static bool IsDecided(Type type)=>IsDecided(type,[]);
    private static bool IsDecided(Type type,Type[] outer){
        if(type.IsPointer||type.IsFunctionPointer||!BitConverter.IsLittleEndian){
            return false;
        }else if(!Padding.ContainsReferences(type)){
            return SavedLayout.Refusal(type,true) is null;
        }else if(type==typeof(string)){
            return true;
        }else if(type.IsSZArray){
            return IsDecided(type.GetElementType()!,outer);
        }else if(Nullable.GetUnderlyingType(type) is {} underlying){
            return IsDecided(underlying,outer);
        }else if(outer.Contains(type)||!IsOpened(type)){
            return false;
        }else{
            return (FieldTypes.IsSystem(type)||KeyOrigin.RestoresEveryColumn(type))&&RowSamples.Fields(type).All(field=>IsDecided(field.FieldType,[..outer,type]));
        }
    }
    /// <summary>中の列を1つずつ書ける、参照を含む型か。継承したクラスは、継承元の列の戻し方を確かめられないので開かない。</summary>
    private static bool IsOpened(Type type){
        if(FieldTypes.IsSystem(type)){
            return RowSamples.IsTuple(type);
        }else if(type.IsDefined(typeof(InlineArrayAttribute),false)||!MemoryPackShape.IsPacked(type)){
            return false;
        }else{
            return type.IsValueType||type.IsSealed&&type.BaseType==typeof(object);
        }
    }
    /// <summary>断る理由。形を決められない型は MemoryPack で書くので、断るのは列の重なりだけ。</summary>
    internal static string? Refusal(Type type){
        if(!BitConverter.IsLittleEndian){
            return SavedLayout.Refusal(type,false);
        }else{
            return FindOverlap(type,[]);
        }
    }
    private static string? FindOverlap(Type type,Type[] outer){
        if(type.IsPointer||type.IsFunctionPointer||type.IsPrimitive||type.IsEnum||type==typeof(string)||outer.Contains(type)){
            return null;
        }else if(type.IsSZArray){
            return FindOverlap(type.GetElementType()!,outer);
        }else if(Nullable.GetUnderlyingType(type) is {} underlying){
            return FindOverlap(underlying,outer);
        }else if(FieldTypes.IsSystem(type)&&!RowSamples.IsTuple(type)||!type.IsValueType&&!IsOpened(type)){
            // 中の列は .NET か MemoryPack が決める
            return null;
        }else{
        }
        foreach(var field in RowSamples.Fields(type)){
            if(FindOverlap(field.FieldType,[..outer,type]) is {} found){
                return found;
            }else{
            }
        }
        if(type.IsExplicitLayout&&SavedLayout.HasOverlap(type)){
            return $"{type} は列が重なっているので、決めた形で保存できません。";
        }else{
            return null;
        }
    }
}
