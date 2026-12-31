using System;
using System.Buffers;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Seamless.Linq;
namespace Seamless.Linq;

public static partial class Enumerable {
    [return: UnorderedEnumerable]
    public static ValueEnumerable<PersistedSetEnumerator<T>,T> AsValueEnumerable<T>(
        this global::Seamless.Collections.Persisted.Set<T> source) =>
        new(new(source??throw new global::System.ArgumentNullException(nameof(source))));

    [return: UnorderedEnumerable]
    public static ValueEnumerable<PartitionedHashSetEnumerator<T,TLock>,T> AsValueEnumerable<T,TLock>(
        this global::Seamless.Collections.Partitioned.HashSet<T,TLock> source)
        where TLock : struct, global::Seamless.Collections.Partitioned.ILockStrategy =>
        new(new(source??throw new global::System.ArgumentNullException(nameof(source))));

    [return: UnorderedEnumerable]
    public static ValueEnumerable<PartitionedSetEnumerator<TKey,TRecord,TLock>,TRecord> AsValueEnumerable<TKey,TRecord,TLock>(
        this global::Seamless.Collections.Partitioned.Set<TKey,TRecord,TLock> source)
        where TRecord : global::Seamless.Collections.IRecord<TKey> where TLock : struct, global::Seamless.Collections.Partitioned.ILockStrategy =>
        new(new(source??throw new global::System.ArgumentNullException(nameof(source))));
}
