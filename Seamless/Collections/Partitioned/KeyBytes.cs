using System;
using System.Runtime.CompilerServices;
namespace Seamless.Collections.Partitioned;
/// <summary>
/// 書き出した形のキー。元からバイトの列で持っているキーを、値に戻さずに引くために使う。
/// ほかの表から読んだ行のキーは、<see cref="StoredRow{TKey,TItem}.Key"/> でそのまま受け取れる。
/// </summary>
public readonly ref struct KeyBytes<TKey>{
    internal KeyBytes(ReadOnlySpan<byte> bytes)=>this.Bytes=bytes;
    public ReadOnlySpan<byte> Bytes{get;}
    /// <summary>
    /// <see cref="Serializers.Auto{T}"/> で書き出したバイトの列を、キーとして使う。
    /// そろえたキーを渡す。長さの決まっている型では引くときにそろえるが、参照を含む型ではバイトの列をそのまま使う。ほかの書き方のバイトは渡せない。同じキーでもバイトの列が違えば、違うキーになる。長さの決まっている型では長さだけを確かめる。
    /// </summary>
    internal static KeyBytes<TKey> FromSerialized(ReadOnlySpan<byte> bytes){
        Check(bytes);
        return new(bytes);
    }
    /// <summary>空のキー（作っていない値）と、長さの違うキーを断る。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]internal static void Check(ReadOnlySpan<byte> bytes){
        if(bytes.IsEmpty||!RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()&&bytes.Length!=Unsafe.SizeOf<TKey>()){
            Refuse();
        }else{
        }
    }
    private static void Refuse()=>throw new ArgumentException($"The bytes are not a serialized key of the type {typeof(TKey)}.");
}
