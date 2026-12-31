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

public struct PersistedSetEnumerator<T>(global::Seamless.Collections.Persisted.Set<T> source):IValueEnumerator<T> {
    private global::Seamless.Collections.Persisted.Set<T>? source=source;
    private global::Seamless.Collections.RandomAccessList<T>.Enumerator enumerator;
    private bool initialized;

    // O(1) の membership lookup は Contains.cs の型特殊化オーバーロードから使う。
    // interface メンバにすると値型が constrained. callvirt で box されるため置かない。
    [return: UnorderedEnumerable]
    internal global::Seamless.Collections.Persisted.Set<T> GetSource() => this.source!;

    public bool TryGetNonEnumeratedCount(out int count) {
        if(!this.initialized) {
            count=this.source!.Count;
            return true;
        }
        count=0;
        return false;
    }
    public bool TryGetSpan(out global::System.ReadOnlySpan<T> span) {
        span=default;
        return false;
    }
    public bool TryCopyTo(scoped global::System.Span<T> destination,global::System.Index offset) => false;
    public bool TryGetNext(out T current) {
        if(!this.initialized) {
            this.enumerator=this.source!.GetEnumerator();
            this.initialized=true;
        }
        if(this.enumerator.MoveNext()) {
            current=this.enumerator.Current;
            return true;
        }
        global::System.Runtime.CompilerServices.Unsafe.SkipInit(out current);
        return false;
    }
    public void Dispose() {
        if(this.initialized) this.enumerator.Dispose();
        this.source=null;
    }
}

public struct PartitionedHashSetEnumerator<T,TLock>(global::Seamless.Collections.Partitioned.HashSet<T,TLock> source):IValueEnumerator<T>
    where TLock : struct, global::Seamless.Collections.Partitioned.ILockStrategy {
    private global::Seamless.Collections.Partitioned.HashSet<T,TLock>? source=source;
    private global::System.Collections.Generic.IEnumerator<T>? enumerator;

    // O(1) の membership lookup は Contains.cs の型特殊化オーバーロードから使う。
    // interface メンバにすると値型が constrained. callvirt で box されるため置かない。
    [return: UnorderedEnumerable]
    internal global::Seamless.Collections.Partitioned.HashSet<T,TLock> GetSource() => this.source!;

    public bool TryGetNonEnumeratedCount(out int count) {
        if(this.enumerator is null) {
            count=this.source!.Count;
            return true;
        }
        count=0;
        return false;
    }
    public bool TryGetSpan(out global::System.ReadOnlySpan<T> span) {
        span=default;
        return false;
    }
    public bool TryCopyTo(scoped global::System.Span<T> destination,global::System.Index offset) => false;
    public bool TryGetNext(out T current) {
        this.enumerator??=this.source!.GetEnumerator();
        if(this.enumerator.MoveNext()) {
            current=this.enumerator.Current;
            return true;
        }
        global::System.Runtime.CompilerServices.Unsafe.SkipInit(out current);
        return false;
    }
    public void Dispose() {
        this.enumerator?.Dispose();
        this.source=null;
    }
}

public struct PartitionedSetEnumerator<TKey,TRecord,TLock>(global::Seamless.Collections.Partitioned.Set<TKey,TRecord,TLock> source):IValueEnumerator<TRecord>
    where TRecord : global::Seamless.Collections.IRecord<TKey> where TLock : struct, global::Seamless.Collections.Partitioned.ILockStrategy {
    private global::Seamless.Collections.Partitioned.Set<TKey,TRecord,TLock>? source=source;
    private global::System.Collections.Generic.IEnumerator<TRecord>? enumerator;

    // O(1) の membership lookup は Contains.cs の型特殊化オーバーロードから使う。
    // interface メンバにすると値型が constrained. callvirt で box されるため置かない。
    [return: UnorderedEnumerable]
    internal global::Seamless.Collections.Partitioned.Set<TKey,TRecord,TLock> GetSource() => this.source!;

    public bool TryGetNonEnumeratedCount(out int count) {
        if(this.enumerator is null) {
            count=this.source!.Count;
            return true;
        }
        count=0;
        return false;
    }
    public bool TryGetSpan(out global::System.ReadOnlySpan<TRecord> span) {
        span=default;
        return false;
    }
    public bool TryCopyTo(scoped global::System.Span<TRecord> destination,global::System.Index offset) => false;
    public bool TryGetNext(out TRecord current) {
        this.enumerator??=this.source!.GetEnumerator();
        if(this.enumerator.MoveNext()) {
            current=this.enumerator.Current;
            return true;
        }
        global::System.Runtime.CompilerServices.Unsafe.SkipInit(out current);
        return false;
    }
    public void Dispose() {
        this.enumerator?.Dispose();
        this.source=null;
    }
}
