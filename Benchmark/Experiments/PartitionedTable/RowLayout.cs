using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace PartitionedTable;

/// <summary>行を、固定長の欄の並びと可変長の本体に分ける取り決め。製品にするときは行の型から生成する想定で、試作では手で書く。</summary>
internal interface IRowLayout<TKey,TRow> where TKey:unmanaged{
    static abstract string Identity{get;}
    /// <summary>固定長の欄の幅。並び順は Write が書く順と同じ。</summary>
    static abstract ReadOnlySpan<int> Widths{get;}
    static abstract TKey KeyOf(in TRow row);
    static abstract int VariableLength(in TRow row);
    static abstract void Write(in TRow row,Span<byte> fixedPart,Span<byte> variable);
    static abstract TRow Read(ReadOnlySpan<byte> fixedPart,ReadOnlySpan<byte> variable);
}
internal static class KeyBytes{
    /// <summary>区画の割り当てはファイルに残るので、実行環境で変わりうる GetHashCode を使わず、キーの中身から求める。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Hash<TKey>(in TKey key) where TKey:unmanaged{
        if(Unsafe.SizeOf<TKey>()==8){return Mix(Unsafe.As<TKey,ulong>(ref Unsafe.AsRef(in key)));}
        if(Unsafe.SizeOf<TKey>()==4){return Mix(Unsafe.As<TKey,uint>(ref Unsafe.AsRef(in key)));}
        return Mix(System.IO.Hashing.XxHash3.HashToUInt64(Of(in key)));
    }
    internal static ReadOnlySpan<byte> Of<TKey>(in TKey key) where TKey:unmanaged=>MemoryMarshal.AsBytes(new ReadOnlySpan<TKey>(in key));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong value){
        value=(value^(value>>33))*0xFF51AFD7ED558CCDUL;value=(value^(value>>33))*0xC4CEB9FE1A85EC53UL;return value^(value>>33);
    }
}
