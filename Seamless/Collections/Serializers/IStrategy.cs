using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Seamless.Collections.Serializers;

public interface IStrategy<T> {
    static abstract ReadOnlySpan<byte> Serialize(ref T value);
    static abstract T Deserialize(ReadOnlySpan<byte> bytes);
    /// <summary>値だけでは戻せず、保存先のキーを要るか。true の実装は、キーを受け取る Serialize と Deserialize を使う。</summary>
    static virtual bool RebuildsFromKey=>false;
    static virtual ReadOnlySpan<byte> Serialize(scoped ReadOnlySpan<byte> key,ref T value)=>throw new NotSupportedException();
    static virtual T Deserialize(ReadOnlySpan<byte> key,ReadOnlySpan<byte> bytes)=>throw new NotSupportedException();
}

public interface IStrategy{
    static abstract bool UsesMemoryPackSerializer{get;}
}
