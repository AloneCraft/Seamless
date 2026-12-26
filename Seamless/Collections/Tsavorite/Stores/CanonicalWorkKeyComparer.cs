using System;
using System.IO;
using Seamless.Execution;
using Tsavorite.core;

namespace Seamless.Collections.Tsavorite;

/// <summary>Canonical のスカラーキーを共有の比較規則へ渡す。一時ストア専用。</summary>
internal readonly struct CanonicalWorkKeyComparer<T>:IKeyComparer{
    private readonly byte[] header;
    private readonly SerializedWorkKeyKind kind;

    public CanonicalWorkKeyComparer(){
        this.kind=typeof(T)==typeof(int)?SerializedWorkKeyKind.Int32:
            typeof(T)==typeof(string)?SerializedWorkKeyKind.OrdinalString:
            throw new NotSupportedException("The key type has no serialized comparison.");
        this.header=Convert.FromHexString(new CodecRegistry().Get<T>().FormatId[(CodecRegistry.CanonicalFormat.Length+1)..]);
    }

    public long GetHashCode64<TKey>(TKey key) where TKey:IKey,allows ref struct{
        if(!this.TryRead(key.KeyBytes,out var value)||!value.TryHash(out var hash)){
            throw new InvalidDataException("Invalid Canonical V1 scalar key.");
        }
        // 既定の型付きハッシュから、索引が参照する上位ビットにも値を分散させる。
        return unchecked((long)(0x9e3779b97f4a7c15UL*hash));
    }

    public bool Equals<TLeft,TRight>(TLeft left,TRight right)
        where TLeft:IKey,allows ref struct where TRight:IKey,allows ref struct{
        if(!this.TryRead(left.KeyBytes,out var a)||!this.TryRead(right.KeyBytes,out var b)||!a.TryCompare(b,out var result)){
            throw new InvalidDataException("Invalid Canonical V1 scalar key.");
        }
        return result==0;
    }

    private bool TryRead(ReadOnlySpan<byte> bytes,out SerializedWorkKey key)=>SerializedWorkKey.TryReadCanonical(bytes,this.header,this.kind,out key);
}
