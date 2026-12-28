using Seamless.Collections.Tsavorite;
using Tsavorite.core;
using Seamless.Execution;

namespace Seamless.Database;

/// <summary>メモリ内と退避後で同じ canonical バイト列をキーの同一性に使う。等しい値はそろえてから比べる。</summary>
internal sealed class CanonicalKeyComparer<TKey>(ExecutionScope resources):IEqualityComparer<TKey> where TKey:struct{
    public bool Equals(TKey first,TKey second){first=global::Seamless.Collections.StoredValue<TKey>.Normalize(first);second=global::Seamless.Collections.StoredValue<TKey>.Normalize(second);using var left=resources.Encode(first);using var right=resources.Encode(second);return left.Memory.Span.SequenceEqual(right.Memory.Span);}
    public int GetHashCode(TKey value){value=global::Seamless.Collections.StoredValue<TKey>.Normalize(value);using var bytes=resources.Encode(value);var hash=new HashCode();hash.AddBytes(bytes.Memory.Span);return hash.ToHashCode();}
}
