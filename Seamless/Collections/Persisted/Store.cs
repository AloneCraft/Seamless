using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Collections;
namespace Seamless.Collections.Persisted;

public static class Store {
    public static RandomAccessList<T> CreateRandomAccessList<T>(
        string Path,
        long InitialCapacity = 16,
        long InitialDataCapacity = 4096,
        StorageTuning? StorageTuning = null) {
        // リフレクションで作ると、断る理由が別の例外に包まれるので、先に調べる
        StoredValue<T>.ThrowIfRefused();
        if(RuntimeHelpers.IsReferenceOrContainsReferences<T>()) {
            return new SerializedList<T,global::Seamless.Collections.Serializers.MemoryPack<T>>(Path,InitialCapacity,InitialDataCapacity,StorageTuning);
        } else {
            return CreateBlittableList<T>(Path,InitialCapacity,StorageTuning);
        }
    }

    public static Set<T> CreateSet<T>(
        string Path,
        long InitialCapacity = 16,
        long InitialDataCapacity = 4096,
        StorageTuning? StorageTuning = null) =>
        new(Path,InitialCapacity,InitialDataCapacity,StorageTuning);

    public static HashDictionary<TKey,TValue> CreateDictionary<TKey, TValue>(
        string Path,
        long InitialCapacity = 16,
        long InitialDataCapacity = 4096,
        StorageTuning? StorageTuning = null)
        where TKey : notnull =>
        new(Path,InitialCapacity,InitialDataCapacity,StorageTuning);

    public static SequentialList<T> CreateSequentialList<T>(
        string Path,
        long InitialDataCapacity = 4096,
        StorageTuning? StorageTuning = null) =>
        new(Path,InitialDataCapacity,StorageTuning);

    public static RandomAccessList<T> CreateTempRandomAccessList<T>(
        long InitialCapacity = 16,
        long InitialDataCapacity = 4096,
        StorageTuning? StorageTuning = null,
        string? TemporaryRoot = null) {
        var path = CreateTemporaryPath(TemporaryRoot);
        var list = CreateRandomAccessList<T>(path,InitialCapacity,InitialDataCapacity,StorageTuning);
        list.SetDisposeAction(() => DeleteTemporaryDirectory(path));
        return list;
    }

    public static Set<T> CreateTempSet<T>(
        long InitialCapacity = 16,
        long InitialDataCapacity = 4096,
        StorageTuning? StorageTuning = null,
        string? TemporaryRoot = null) {
        var path = CreateTemporaryPath(TemporaryRoot);
        var set = CreateSet<T>(path,InitialCapacity,InitialDataCapacity,StorageTuning);
        set.SetDisposeAction(() => DeleteTemporaryDirectory(path));
        return set;
    }

    public static HashDictionary<TKey,TValue> CreateTempDictionary<TKey, TValue>(
        long InitialCapacity = 16,
        long InitialDataCapacity = 4096,
        StorageTuning? StorageTuning = null,
        string? TemporaryRoot = null)
        where TKey : notnull {
        var path = CreateTemporaryPath(TemporaryRoot);
        var dictionary = CreateDictionary<TKey,TValue>(path,InitialCapacity,InitialDataCapacity,StorageTuning);
        dictionary.SetDisposeAction(() => DeleteTemporaryDirectory(path));
        return dictionary;
    }

    public static SequentialList<T> CreateTempSequentialList<T>(
        long InitialDataCapacity = 4096,
        StorageTuning? StorageTuning = null,
        string? TemporaryRoot = null) {
        var path = CreateTemporaryPath(TemporaryRoot);
        var list = CreateSequentialList<T>(path,InitialDataCapacity,StorageTuning);
        list.SetDisposeAction(() => DeleteTemporaryDirectory(path));
        return list;
    }

    private static RandomAccessList<T> CreateBlittableList<T>(string path,long initialCapacity,StorageTuning? tuning) =>
        (RandomAccessList<T>)Activator.CreateInstance(
            typeof(BlittableList<>).MakeGenericType(typeof(T)),
            path,
            initialCapacity,
            tuning)!;

    private static string CreateTemporaryPath(string? temporaryRoot) {
        var root = string.IsNullOrWhiteSpace(temporaryRoot)
            ? Path.Combine(Path.GetTempPath(),"Seamless","Persisted")
            : temporaryRoot!;
        var directory = Path.Combine(root,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory,"items.dat");
    }

    private static void DeleteTemporaryDirectory(string path) {
        var directory = Path.GetDirectoryName(path);
        if(string.IsNullOrWhiteSpace(directory)) {
            return;
        }
        try {
            Directory.Delete(directory,recursive: true);
        } catch(IOException) {
        } catch(UnauthorizedAccessException) {
        }
    }
}
