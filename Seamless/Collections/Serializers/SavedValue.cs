using System;
using System.Runtime.CompilerServices;
namespace Seamless.Collections.Serializers;
/// <summary>
/// 参照を含まない値を、<see cref="SavedLayout"/> の決めた形で書く。形は .NET の版や CPU で変わらない。
/// 今のメモリの並びが決めた形と同じ型では、メモリをそのまま渡す。違う型では、呼ぶたびに新しい配列へ書く。
/// </summary>
internal readonly struct SavedValue<T>:IStrategy<T>{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static ReadOnlySpan<byte> Serialize(ref T value)=>SavedLayout<T,DetectedCopies>.Serialize(ref value);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]public static T Deserialize(ReadOnlySpan<byte> bytes)=>SavedLayout<T,DetectedCopies>.Deserialize(bytes);
}
