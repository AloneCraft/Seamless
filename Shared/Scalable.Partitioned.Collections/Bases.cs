using Scalable.Collections;

using Seamless.Collections.Partitioned;
using Seamless.Execution;

namespace Shared.Scalable.Partitioned.Collections;

public abstract class PartitionedSetScalable<TProvider,T>
    :ScalableBenchmarkBase,IDisposable
    where TProvider : IHashSetValueProvider<T>
    where T : IEquatable<T> {
    // 1人用の表なので、スレッドごとに作る。終わったスレッドの分も、破棄するまでこの型が持つ。
    private readonly ThreadLocal<global::System.Collections.Generic.Dictionary<int,PartitionedSetData<T>>> filled = new(
        static () => [],trackAllValues: true);
    private int disposed;

    [Benchmark, BenchTheory]
    [BenchArguments(65536)]
#if !BENCH_AS_TEST
    [BenchArguments(131072)]
    [BenchArguments(262144)]
    [BenchArguments(524288)]
    [BenchArguments(1048576)]
    [BenchArguments(2097152)]
    [BenchArguments(4194304)]
    [BenchArguments(8388608)]
#endif
    public long Add(long Count) {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed)!=0,this);
        var count = checked((int)Count);
        using var data = Fill(count);
        Assert.Equal(count,data.Set.Count);
        return data.Set.Count;
    }

    [Benchmark, BenchTheory]
    [BenchArguments(65536)]
#if !BENCH_AS_TEST
    [BenchArguments(131072)]
    [BenchArguments(262144)]
    [BenchArguments(524288)]
    [BenchArguments(1048576)]
    [BenchArguments(2097152)]
    [BenchArguments(4194304)]
    [BenchArguments(8388608)]
#endif
    public int Contains(long Count) {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed)!=0,this);
        var count = checked((int)Count);
        var cache = this.filled.Value!;
        if(!cache.TryGetValue(count,out var data)) {
            data=Fill(count);
            cache.Add(count,data);
        }
        var found = 0;
        foreach(var value in Values(count)) {
            if(data.Set.Contains(value)) {
                found++;
            }
        }
        Assert.Equal(count,found);
        return found;
    }

    private static T[] Values(int count) =>
        GetSharedValues<PartitionedSetScalable<TProvider,T>,T>(count,static index => TProvider.Create(index));

    private static PartitionedSetData<T> Fill(int count) {
        var data = new PartitionedSetData<T>(count);
        try {
            foreach(var value in Values(count)) {
                data.Set.Add(value);
            }
            return data;
        } catch {
            data.Dispose();
            throw;
        }
    }

    /// <summary>全スレッドの操作が終わった後に呼ぶ。</summary>
    [GlobalCleanup]
    public void Dispose() {
        if(Interlocked.Exchange(ref this.disposed,1)!=0) {
            return;
        }
        foreach(var values in this.filled.Values) {
            foreach(var data in values.Values) {
                data.Dispose();
            }
        }
        this.filled.Dispose();
    }
}

public abstract class PartitionedDictionaryScalable<TStrategy,TKey,TValue>
    :ScalableBenchmarkBase,IDisposable
    where TStrategy : IDictTestStrategy<TKey,TValue>
    where TKey : IEquatable<TKey>
    where TValue : IEquatable<TValue> {
    private readonly ThreadLocal<global::System.Collections.Generic.Dictionary<int,PartitionedDictionaryData<TKey,TValue>>> filled = new(
        static () => [],trackAllValues: true);
    private int disposed;

    [Benchmark, BenchTheory]
    [BenchArguments(65536)]
#if !BENCH_AS_TEST
    [BenchArguments(131072)]
    [BenchArguments(262144)]
    [BenchArguments(524288)]
    [BenchArguments(1048576)]
    [BenchArguments(2097152)]
    [BenchArguments(4194304)]
    [BenchArguments(8388608)]
#endif
    public long Add(long Count) {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed)!=0,this);
        var count = checked((int)Count);
        using var data = Fill(count);
        Assert.Equal(count,data.Dictionary.Count);
        return data.Dictionary.Count;
    }

    [Benchmark, BenchTheory]
    [BenchArguments(65536)]
#if !BENCH_AS_TEST
    [BenchArguments(131072)]
    [BenchArguments(262144)]
    [BenchArguments(524288)]
    [BenchArguments(1048576)]
    [BenchArguments(2097152)]
    [BenchArguments(4194304)]
    [BenchArguments(8388608)]
#endif
    public int TryGetValue(long Count) {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed)!=0,this);
        var count = checked((int)Count);
        var cache = this.filled.Value!;
        if(!cache.TryGetValue(count,out var data)) {
            data=Fill(count);
            cache.Add(count,data);
        }
        var found = 0;
        foreach(var value in Values(count)) {
            if(data.Dictionary.TryGetValue(value.Key,out _)) {
                found++;
            }
        }
        Assert.Equal(count,found);
        return found;
    }

    private static KeyValuePair<TKey,TValue>[] Values(int count) =>
        GetSharedPairs<PartitionedDictionaryScalable<TStrategy,TKey,TValue>,TKey,TValue>(
            count,static index => TStrategy.K(index),static index => TStrategy.V(index));

    private static PartitionedDictionaryData<TKey,TValue> Fill(int count) {
        var data = new PartitionedDictionaryData<TKey,TValue>(count);
        try {
            foreach(var value in Values(count)) {
                data.Dictionary.Add(value.Key,value.Value);
            }
            return data;
        } catch {
            data.Dispose();
            throw;
        }
    }

    /// <summary>全スレッドの操作が終わった後に呼ぶ。</summary>
    [GlobalCleanup]
    public void Dispose() {
        if(Interlocked.Exchange(ref this.disposed,1)!=0) {
            return;
        }
        foreach(var values in this.filled.Values) {
            foreach(var data in values.Values) {
                data.Dispose();
            }
        }
        this.filled.Dispose();
    }
}

internal sealed class PartitionedSetData<T>:IDisposable {
    private readonly Store store = Store.CreateMemory();
    private readonly HashSetStore<T> data;
    public global::Seamless.Collections.Partitioned.HashSet<T> Set { get; }
    public PartitionedSetData(int count) {
        this.data=this.store.CreatePartitionedHashSet<T>("items",count);
        this.Set=this.data.Create();
    }
    public void Dispose() {
        this.Set.Dispose();
        this.data.Dispose();
        this.store.Dispose();
    }
}

internal sealed class PartitionedDictionaryData<TKey,TValue>:IDisposable {
    private readonly Store store = Store.CreateMemory();
    private readonly DictionaryStore<TKey,TValue> data;
    public global::Seamless.Collections.Partitioned.Dictionary<TKey,TValue> Dictionary { get; }
    public PartitionedDictionaryData(int count) {
        this.data=this.store.CreatePartitioned<TKey,TValue>("items",count);
        this.Dictionary=this.data.Create();
    }
    public void Dispose() {
        this.Dictionary.Dispose();
        this.data.Dispose();
        this.store.Dispose();
    }
}
