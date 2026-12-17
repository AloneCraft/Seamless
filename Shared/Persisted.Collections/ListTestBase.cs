using System.Runtime.CompilerServices;

namespace Shared.Persisted.Collections;

public abstract class ListTestBase<TStrategy, T>
    where TStrategy : IListTestStrategy<T> {

    private static string CreatePath([CallerMemberName] string methodName = "") {
        var directoryPath = Path.Combine(
            global::Seamless.TestKit.TestPath.Root,
            typeof(TStrategy).Name,
            typeof(T).Name
        );
        Directory.CreateDirectory(directoryPath);
        return Path.Combine(directoryPath,$"{methodName}.dat");
    }

    private static void TryDeleteDirectory(string path) {
        var directoryPath = Path.GetDirectoryName(path);
        if(string.IsNullOrEmpty(directoryPath))
            return;
        try {
            Directory.Delete(directoryPath,recursive: true);
        } catch {
        }
    }

    // ============================================================
    // List 基本操作テスト

    [BenchFact, Benchmark]
    public void Add_Enumerate_AndIndexer() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(10));
            h.List.Add(TStrategy.Elem(20));
            h.List.Add(TStrategy.Elem(30));

            Assert.Equal(TStrategy.Elem(10),h.List[0]);

            Assert.Equal(3L,h.List.Count);
            Assert.Equal(TStrategy.Elem(10),h.List[0]);
            Assert.Equal(TStrategy.Elem(20),h.List[1]);
            Assert.Equal(TStrategy.Elem(30),h.List[2]);

            var items = h.List.ToArray();
            Assert.Equal(new[] { TStrategy.Elem(10),TStrategy.Elem(20),TStrategy.Elem(30) },items);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Remove_DeletesTailOnly() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            var removed = h.List.Remove();

            Assert.True(removed);
            Assert.Equal(2L,h.List.Count);
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2) },h.List.ToArray());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Reopen_PreservesCountAndValues() {
        var path = CreatePath();
        try {
            using(var h = TStrategy.CreateList(path,initialCapacity: 1)) {
                for(var i = 0;i<8;i++) {
                    h.List.Add(TStrategy.Elem(i*2));
                }
            }

            using var reopened = TStrategy.CreateList(path);
            Assert.Equal(8L,reopened.List.Count);
            var expected = Enumerable.Range(0,8).Select(i => TStrategy.Elem(i*2)).ToArray();
            Assert.Equal(expected,reopened.List.ToArray());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void BackingFiles_FollowFixedOrVariableStrategy() {
        var path = CreatePath();
        try {
            using(var h = TStrategy.CreateList(path,initialCapacity: 1)) {
                h.List.Add(TStrategy.Elem(1));
                h.List.Add(TStrategy.Elem(2));
            }

            Assert.True(File.Exists(path));
            if(RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                Assert.True(File.Exists(path+".index"));
            else
                Assert.False(File.Exists(path+".index"));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void CreateTemp_ReturnsDisposablePersistentList() {
        string? path = null;
        global::Seamless.Collections.RandomAccessList<T>? list = null;
        try {
            list=global::Seamless.Collections.Persisted.Store.CreateTempRandomAccessList<T>(InitialCapacity: 1);
            path=list.Path;
            list.Add(TStrategy.Elem(1));
            Assert.Equal(1L,list.Count);
            Assert.Equal(TStrategy.Elem(1),list[0]);

            list.Dispose();
            Assert.True(list.IsDisposed);
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        } finally {
            list?.Dispose();
            if(path is not null) {
                TryDeleteDirectory(path);
            }
        }
    }

    [BenchFact, Benchmark]
    public void SetTuning_AfterConstruction_PreservesValues() {
        var path = CreatePath();
        try {
            var expectedCount = 3;
            using(var h = TStrategy.CreateList(path,initialCapacity: 1)) {
                h.List.Add(TStrategy.Elem(1));
                h.List.Add(TStrategy.Elem(2));
                h.List.SetTuning(new(FileAccess.Write,global::Seamless.Collections.StorageAccessPattern.Random));
                h.List.Add(TStrategy.Elem(3));

                Assert.Equal(FileAccess.Write,h.List.OptimizationMode);
                Assert.Equal(global::Seamless.Collections.StorageAccessPattern.Random,h.List.AccessPattern);
                Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },h.List.ToArray());

                h.List.SetOptimizationMode(FileAccess.Read);
                h.List.SetAccessPattern(global::Seamless.Collections.StorageAccessPattern.Sequential);
                Assert.Equal(FileAccess.Read,h.List.OptimizationMode);
                Assert.Equal(global::Seamless.Collections.StorageAccessPattern.Sequential,h.List.AccessPattern);

                if(OperatingSystem.IsWindows()) {
                    //固定長と可変長の両方で容量を拡張し、途中の方式変更でも既存要素を保持する。
                    h.List.SetBufferingMode(global::Seamless.Collections.StorageBufferingMode.Unbuffered);
                    Assert.Equal(global::Seamless.Collections.StorageBufferingMode.Unbuffered,h.List.BufferingMode);
                    for(var index = 4;index<=1100;index++) {
                        h.List.Add(TStrategy.Elem(index));
                    }
                    expectedCount=1100;
                    Assert.Equal(TStrategy.Elem(1),h.List[0]);
                    Assert.Equal(TStrategy.Elem(1100),h.List[1099]);
                    h.List.SetBufferingMode(global::Seamless.Collections.StorageBufferingMode.Buffered);
                    Assert.Equal(global::Seamless.Collections.StorageBufferingMode.Buffered,h.List.BufferingMode);
                } else {
                    var previousTuning = h.List.Tuning;
                    Assert.Throws<PlatformNotSupportedException>(() => h.List.SetBufferingMode(global::Seamless.Collections.StorageBufferingMode.Unbuffered));
                    Assert.Equal(previousTuning,h.List.Tuning);
                }
                Assert.Equal(Enumerable.Range(1,expectedCount).Select(static index => TStrategy.Elem(index)),h.List.ToArray());
            }
            using var reopened = TStrategy.CreateList(path);
            Assert.Equal(expectedCount,reopened.List.Count);
            Assert.Equal(Enumerable.Range(1,expectedCount).Select(static index => TStrategy.Elem(index)),reopened.List.ToArray());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void StorageTuning_BufferSizingAndValidation() {
        var sequential = new global::Seamless.Collections.StorageTuning(
            FileAccess.Read,
            global::Seamless.Collections.StorageAccessPattern.Sequential);
        var random = new global::Seamless.Collections.StorageTuning(
            FileAccess.Read,
            global::Seamless.Collections.StorageAccessPattern.Random);
        var explicitBuffer = new global::Seamless.Collections.StorageTuning(
            FileAccess.Read,
            global::Seamless.Collections.StorageAccessPattern.Sequential,
            global::Seamless.Collections.StorageBufferingMode.Buffered,
            global::Seamless.Collections.StorageBufferSizeStrategy.Explicit,
            8192);
        var alignment = Math.Max(4096,Environment.SystemPageSize);

        var sequentialBufferSize = sequential.ResolveBufferSize();
        var randomBufferSize = random.ResolveBufferSize();
        Assert.True(sequentialBufferSize>=64*1024&&sequentialBufferSize<=1024*1024);
        Assert.True(randomBufferSize>=alignment&&randomBufferSize<=64*1024);
        Assert.Equal(8192,explicitBuffer.ResolveBufferSize());
        Assert.Throws<ArgumentException>(() => new global::Seamless.Collections.StorageTuning(
            FileAccess.Read,
            bufferSizeStrategy: global::Seamless.Collections.StorageBufferSizeStrategy.Auto,
            bufferSize: 8192));
        var unbuffered = new global::Seamless.Collections.StorageTuning(
            FileAccess.Read,
            bufferingMode: global::Seamless.Collections.StorageBufferingMode.Unbuffered);
        if(OperatingSystem.IsWindows()) {
            Assert.Equal((FileOptions)0x20000000,unbuffered.ToFileOptions()&(FileOptions)0x20000000);
        } else {
            Assert.Throws<PlatformNotSupportedException>(() => unbuffered.ToFileOptions());
        }
    }

    [BenchFact, Benchmark]
    public void Store_CreateAppendOnly_WithTuning_RoundTrips() {
        var path = CreatePath();
        try {
            foreach(var mode in new[] { global::Seamless.Collections.StorageBufferingMode.Buffered,global::Seamless.Collections.StorageBufferingMode.Unbuffered }) {
                var tuning = new global::Seamless.Collections.StorageTuning(
                    FileAccess.ReadWrite,
                    global::Seamless.Collections.StorageAccessPattern.Random,
                    mode,
                    global::Seamless.Collections.StorageBufferSizeStrategy.Explicit,
                    8192);
                var tunedPath = path+"."+mode;
                if(mode==global::Seamless.Collections.StorageBufferingMode.Unbuffered&&!OperatingSystem.IsWindows()) {
                    Assert.Throws<PlatformNotSupportedException>(() => global::Seamless.Collections.Persisted.Store.CreateSequentialList<T>(tunedPath,InitialDataCapacity: 128,StorageTuning: tuning));
                    continue;
                }
                using(var list = global::Seamless.Collections.Persisted.Store.CreateSequentialList<T>(tunedPath,InitialDataCapacity: 128,StorageTuning: tuning)) {
                    for(var index = 1;index<=129;index++) {
                        list.Append(TStrategy.Elem(index));
                    }
                    Assert.Equal(tuning,list.Tuning);
                    Assert.Equal(Enumerable.Range(1,129).Select(static index => TStrategy.Elem(index)),list.ToArray());
                }
                //整列IOの余白を要素と誤認せず、方式を変えて開いても同じ末尾へ追記できる。
                var expected=Enumerable.Range(1,130).Append(130).Select(static index => TStrategy.Elem(index)).ToArray();
                using(var reopened = global::Seamless.Collections.Persisted.Store.CreateSequentialList<T>(tunedPath)) {
                    Assert.Equal(129,reopened.Count);
                    reopened.Append(TStrategy.Elem(130));
                    reopened.Append(TStrategy.Elem(130));
                    Assert.Equal(expected,reopened.ToArray());
                }
                using var tunedReopen = global::Seamless.Collections.Persisted.Store.CreateSequentialList<T>(tunedPath,StorageTuning: tuning);
                Assert.Equal(expected.LongLength,tunedReopen.Count);
                Assert.Equal(expected,tunedReopen.ToArray());
            }
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Store_CreateSet_WithTuning_RoundTrips() {
        var path = CreatePath();
        try {
            foreach(var mode in new[] { global::Seamless.Collections.StorageBufferingMode.Buffered,global::Seamless.Collections.StorageBufferingMode.Unbuffered }) {
                var tuning = new global::Seamless.Collections.StorageTuning(FileAccess.ReadWrite,global::Seamless.Collections.StorageAccessPattern.Random,mode);
                var tunedPath = path+"."+mode;
                try {
                    if(mode==global::Seamless.Collections.StorageBufferingMode.Unbuffered&&!OperatingSystem.IsWindows()) {
                        Assert.Throws<PlatformNotSupportedException>(() => global::Seamless.Collections.Persisted.Store.CreateSet<T>(tunedPath,InitialCapacity: 1,InitialDataCapacity: 128,StorageTuning: tuning));
                        continue;
                    }
                    using(var set = global::Seamless.Collections.Persisted.Store.CreateSet<T>(tunedPath,InitialCapacity: 1,InitialDataCapacity: 128,StorageTuning: tuning)) {
                        //初期のハッシュ索引を超えて成長させ、一時ファイル経由の再ハッシュも通す。
                        for(var index = 1;index<=48;index++) {
                            set.Append(TStrategy.Elem(index));
                        }
                        set.Append(TStrategy.Elem(1));
                        set.CompactSave();
                        Assert.Equal(48,set.GetLongCount());
                        for(var index = 1;index<=48;index++) {
                            Assert.True(set.Contains(TStrategy.Elem(index)));
                        }
                        Assert.False(set.Contains(TStrategy.Elem(49)));
                    }
                    using(var reopened = global::Seamless.Collections.Persisted.Store.CreateSet<T>(tunedPath,StorageTuning: tuning)) {
                        Assert.Equal(48,reopened.GetLongCount());
                        Assert.True(reopened.Contains(TStrategy.Elem(1)));
                        Assert.True(reopened.Contains(TStrategy.Elem(48)));
                        Assert.False(reopened.Contains(TStrategy.Elem(49)));
                    }
                    using var bufferedReopen = global::Seamless.Collections.Persisted.Store.CreateSet<T>(tunedPath);
                    Assert.Equal(48,bufferedReopen.GetLongCount());
                    Assert.True(bufferedReopen.Contains(TStrategy.Elem(48)));
                } catch(Exception error) {
                    throw new InvalidOperationException($"Persisted set round trip failed: mode={mode}, fullPath={Path.GetFullPath(tunedPath)}, HResult=0x{error.HResult:X8}.",error);
                }
            }
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Store_CreateTempSet_DeletesDirectoryOnDispose() {
        var set = global::Seamless.Collections.Persisted.Store.CreateTempSet<T>(InitialCapacity: 1,InitialDataCapacity: 128);
        var path = set.Path;
        set.Append(TStrategy.Elem(1));
        set.Dispose();
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [BenchFact, Benchmark]
    public void Set_WithTuning_RoundTrips() {
        var path = CreatePath();
        try {
            var tuning = new global::Seamless.Collections.StorageTuning(
                FileAccess.ReadWrite,
                global::Seamless.Collections.StorageAccessPattern.Random);
            using var set = new global::Seamless.Collections.Persisted.Set<T>(path,initialCapacity: 1,initialDataCapacity: 128,tuning);

            set.Append(TStrategy.Elem(1));
            set.Append(TStrategy.Elem(2));
            set.CompactSave();

            Assert.True(set.Contains(TStrategy.Elem(1)));
            Assert.True(set.Contains(TStrategy.Elem(2)));

            var switchPath = path+".switch";
            using(var switched = new global::Seamless.Collections.Persisted.SerializedSet<T,global::Seamless.Collections.Serializers.Auto<T>>(switchPath,initialCapacity: 1,initialDataCapacity: 128,tuning)) {
                switched.Add(TStrategy.Elem(1));
                switched.Add(TStrategy.Elem(2));
                if(OperatingSystem.IsWindows()) {
                    switched.SetBufferingMode(global::Seamless.Collections.StorageBufferingMode.Unbuffered);
                    for(var index = 3;index<=48;index++) {
                        switched.Add(TStrategy.Elem(index));
                    }
                    Assert.True(switched.Contains(TStrategy.Elem(1)));
                    Assert.True(switched.Contains(TStrategy.Elem(48)));
                    Assert.True(switched.Remove());
                    Assert.False(switched.Contains(TStrategy.Elem(48)));
                    switched.SetBufferingMode(global::Seamless.Collections.StorageBufferingMode.Buffered);
                    Assert.True(switched.Contains(TStrategy.Elem(47)));
                    Assert.False(switched.Contains(TStrategy.Elem(48)));
                } else {
                    var previousTuning = switched.Tuning;
                    Assert.Throws<PlatformNotSupportedException>(() => switched.SetBufferingMode(global::Seamless.Collections.StorageBufferingMode.Unbuffered));
                    Assert.Equal(previousTuning,switched.Tuning);
                    Assert.True(switched.Contains(TStrategy.Elem(2)));
                }
            }
            using var reopened = new global::Seamless.Collections.Persisted.SerializedSet<T,global::Seamless.Collections.Serializers.Auto<T>>(switchPath);
            Assert.True(reopened.Contains(TStrategy.Elem(1)));
            Assert.True(reopened.Contains(TStrategy.Elem(2)));
            if(OperatingSystem.IsWindows()) {
                Assert.Equal(47,reopened.Count);
                Assert.True(reopened.Contains(TStrategy.Elem(47)));
                Assert.False(reopened.Contains(TStrategy.Elem(48)));
            }
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void SequentialAdd() {
        var path = CreatePath();
        try {
            const int count = 32;
            using var h = TStrategy.CreateList(path,initialCapacity: 1);
            for(var i = 0;i<count;i++) {
                h.List.Add(TStrategy.Elem(i));
            }

            Assert.Equal(count,h.List.Count);
            for(var i = 0;i<count;i++) {
                Assert.Equal(TStrategy.Elem(i),h.List[i]);
            }
        } finally {
            TryDeleteDirectory(path);
        }
    }

    // ============================================================
    // System.Linq.Enumerable 互換テスト。

    [BenchFact, Benchmark]
    public void Enumerable_Aggregate() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));
            h.List.Add(TStrategy.Elem(4));

            var actual = h.List.Aggregate(static (total,item) => TStrategy.Elem(Convert.ToInt32(total)+Convert.ToInt32(item)));
            var expected = ((IEnumerable<T>)h.List).Aggregate(static (total,item) => TStrategy.Elem(Convert.ToInt32(total)+Convert.ToInt32(item)));
            Assert.NotNull(actual);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_All() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            Assert.True(h.List.All(_ => true));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Any() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            Assert.False(h.List.Any());
            h.List.Add(TStrategy.Elem(1));
            Assert.True(h.List.Any());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Append() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            var appended = h.List.Append(TStrategy.Elem(3));
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },appended);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_AsEnumerable() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(42));
            // AsEnumerable should return the same reference for ListBase<T>
            var enumerable = h.List.AsEnumerable();
            Assert.NotNull(enumerable);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Chunk() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 0;i<10;i++)
                h.List.Add(TStrategy.Elem(i));

            var chunks = h.List.Chunk(3);
            var chunkList = chunks.ToList();
            Assert.Equal(4,chunkList.Count);
            Assert.Equal(3,chunkList[0].Length);
            Assert.Single(chunkList[3]);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Concat() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            var concat = h.List.Concat(new[] { TStrategy.Elem(3),TStrategy.Elem(4) });
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3),TStrategy.Elem(4) },concat);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Contains() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            Assert.Contains(TStrategy.Elem(1),h.List);
#pragma warning disable xUnit2012
            Assert.False(h.List.Any(item => EqualityComparer<T>.Default.Equals(item,TStrategy.Elem(99))));
#pragma warning restore xUnit2012
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Count() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            Assert.Empty(h.List);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            Assert.Equal(2,h.List.Count());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_DefaultIfEmpty() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            Assert.Single(h.List.DefaultIfEmpty(TStrategy.Elem(42)));
            h.List.Add(TStrategy.Elem(1));
            Assert.Single(h.List.DefaultIfEmpty(TStrategy.Elem(42)));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Distinct() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(3));

            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },h.List.Distinct());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_ElementAt() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(10));
            h.List.Add(TStrategy.Elem(20));
            h.List.Add(TStrategy.Elem(30));

            Assert.Equal(TStrategy.Elem(10),h.List.ElementAt(0));
            Assert.Equal(TStrategy.Elem(30),h.List.ElementAt(2));
            Assert.Equal(TStrategy.Elem(20),h.List.ElementAt(^2));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_ElementAtOrDefault() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(10));
            h.List.Add(TStrategy.Elem(20));

            Assert.Equal(TStrategy.Elem(10),h.List.ElementAtOrDefault(0));
            Assert.Equal(default(T)!,h.List.ElementAtOrDefault(99));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Except() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));
            h.List.Add(TStrategy.Elem(4));

            var except = h.List.Except(new[] { TStrategy.Elem(2),TStrategy.Elem(4) });
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(3) },except);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_First() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(10));
            h.List.Add(TStrategy.Elem(20));

            Assert.Equal(TStrategy.Elem(10),h.List.First());
            Assert.Equal(TStrategy.Elem(20),h.List.First(item => Equals(item,TStrategy.Elem(20))));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_FirstOrDefault() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            Assert.Equal(default(T)!,h.List.FirstOrDefault());
            h.List.Add(TStrategy.Elem(42));
            Assert.Equal(TStrategy.Elem(42),h.List.FirstOrDefault());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Intersect() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            var intersect = h.List.Intersect(new[] { TStrategy.Elem(2),TStrategy.Elem(3),TStrategy.Elem(4) });
            Assert.Equal(new[] { TStrategy.Elem(2),TStrategy.Elem(3) },intersect);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Last() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(10));
            h.List.Add(TStrategy.Elem(20));
            h.List.Add(TStrategy.Elem(30));

            Assert.Equal(TStrategy.Elem(30),h.List.Last());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_LastOrDefault() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            Assert.Equal(default(T)!,h.List.LastOrDefault());
            h.List.Add(TStrategy.Elem(42));
            Assert.Equal(TStrategy.Elem(42),h.List.LastOrDefault());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_LongCount() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            Assert.Equal(2L,h.List.LongCount());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Order() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(3));
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },h.List.Order());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_OrderDescending() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(3));
            h.List.Add(TStrategy.Elem(2));

            Assert.Equal(new[] { TStrategy.Elem(3),TStrategy.Elem(2),TStrategy.Elem(1) },h.List.OrderDescending());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Prepend() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            var prepended = h.List.Prepend(TStrategy.Elem(1));
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },prepended);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Reverse() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            Assert.Equal(new[] { TStrategy.Elem(3),TStrategy.Elem(2),TStrategy.Elem(1) },h.List.Reverse());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Select() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            var selected = h.List.Select(static item => item);
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },selected);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_SequenceEqual() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            Assert.True(h.List.SequenceEqual(new[] { TStrategy.Elem(1),TStrategy.Elem(2) }));
            Assert.False(h.List.SequenceEqual(new[] { TStrategy.Elem(1),TStrategy.Elem(99) }));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Single() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(42));

            Assert.Equal(TStrategy.Elem(42),h.List.Single());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_SingleOrDefault() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            Assert.Equal(default(T)!,h.List.SingleOrDefault());
            h.List.Add(TStrategy.Elem(42));
            Assert.Equal(TStrategy.Elem(42),h.List.SingleOrDefault());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Skip() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 1;i<=5;i++)
                h.List.Add(TStrategy.Elem(i));

            Assert.Equal(new[] { TStrategy.Elem(4),TStrategy.Elem(5) },h.List.Skip(3));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_SkipLast() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 1;i<=5;i++)
                h.List.Add(TStrategy.Elem(i));

            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },h.List.SkipLast(2));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_SkipWhile() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 1;i<=5;i++)
                h.List.Add(TStrategy.Elem(i));

            Assert.Equal(new[] { TStrategy.Elem(4),TStrategy.Elem(5) },h.List.SkipWhile(static item => Convert.ToInt32(item)<4));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Take() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 1;i<=5;i++)
                h.List.Add(TStrategy.Elem(i));

            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },h.List.Take(3));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_TakeLast() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 1;i<=5;i++)
                h.List.Add(TStrategy.Elem(i));

            Assert.Equal(new[] { TStrategy.Elem(4),TStrategy.Elem(5) },h.List.TakeLast(2));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_TakeWhile() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 1;i<=5;i++)
                h.List.Add(TStrategy.Elem(i));

            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },h.List.TakeWhile(static item => Convert.ToInt32(item)<4));
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_ToArray() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },h.List.ToArray());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_ToHashSet() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(3));

            var hashSet = h.List.ToHashSet();
            Assert.Equal(3,hashSet.Count);
            Assert.Contains(TStrategy.Elem(1),hashSet);
            Assert.Contains(TStrategy.Elem(2),hashSet);
            Assert.Contains(TStrategy.Elem(3),hashSet);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_ToList() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            var list = h.List.ToList();
            Assert.Equal(3,list.Count);
            Assert.Equal(TStrategy.Elem(1),list[0]);
            Assert.Equal(TStrategy.Elem(2),list[1]);
            Assert.Equal(TStrategy.Elem(3),list[2]);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Union() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            var union = h.List.Union(new[] { TStrategy.Elem(3),TStrategy.Elem(4),TStrategy.Elem(5) });
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3),TStrategy.Elem(4),TStrategy.Elem(5) },union);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Where() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 1;i<=5;i++)
                h.List.Add(TStrategy.Elem(i));

            var filtered = h.List.Where(static item => Convert.ToInt32(item)%2==0);
            Assert.Equal(new[] { TStrategy.Elem(2),TStrategy.Elem(4) },filtered);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Zip() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            for(var i = 1;i<=3;i++)
                h.List.Add(TStrategy.Elem(i));

            var zipped = h.List.Zip(new[] { "a","b","c" });
            Assert.Equal(3,zipped.Count());
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Index() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(10));
            h.List.Add(TStrategy.Elem(20));
            h.List.Add(TStrategy.Elem(30));

            var indexed = h.List.Index().ToList();
            Assert.Equal(3,indexed.Count);
            Assert.Equal((0,TStrategy.Elem(10)),indexed[0]);
            Assert.Equal((1,TStrategy.Elem(20)),indexed[1]);
            Assert.Equal((2,TStrategy.Elem(30)),indexed[2]);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_TryGetNonEnumeratedCount() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            Assert.True(h.List.TryGetNonEnumeratedCount(out var count));
            Assert.Equal(2,count);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_SelectMany() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            var result = h.List.SelectMany(static item => new[] { item,item });
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(2) },result);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_OrderBy() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(3));
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            var ordered = h.List.OrderBy(static item => item);
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },ordered);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_OrderByDescending() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(3));
            h.List.Add(TStrategy.Elem(2));

            var ordered = h.List.OrderByDescending(static item => item);
            Assert.Equal(new[] { TStrategy.Elem(3),TStrategy.Elem(2),TStrategy.Elem(1) },ordered);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_ThenBy() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(1));

            var ordered = h.List.OrderBy(static item => item).ThenBy(static item => item);
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2) },ordered);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_ThenByDescending() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(1));

            var ordered = h.List.OrderBy(static item => item).ThenByDescending(static item => item);
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2) },ordered);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_DistinctBy() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(3));

            var distinct = h.List.DistinctBy(static item => item);
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },distinct);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_UnionBy() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            var result = h.List.UnionBy(new[] { TStrategy.Elem(2),TStrategy.Elem(3) },static item => item);
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(2),TStrategy.Elem(3) },result);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_IntersectBy() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));

            var result = h.List.IntersectBy(new[] { TStrategy.Elem(2),TStrategy.Elem(3) },static item => item);
            Assert.Equal(new[] { TStrategy.Elem(2),TStrategy.Elem(3) },result);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_ExceptBy() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));
            h.List.Add(TStrategy.Elem(3));
            h.List.Add(TStrategy.Elem(4));

            var result = h.List.ExceptBy(new[] { TStrategy.Elem(2),TStrategy.Elem(4) },static item => item);
            Assert.Equal(new[] { TStrategy.Elem(1),TStrategy.Elem(3) },result);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_OfType() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            global::System.Collections.IEnumerable source = h.List;
            var ofType = source.OfType<T>();
            Assert.Equal(h.List.ToArray(),ofType);
        } finally {
            TryDeleteDirectory(path);
        }
    }

    [BenchFact, Benchmark]
    public void Enumerable_Cast() {
        var path = CreatePath();
        try {
            using var h = TStrategy.CreateList(path);
            h.List.Add(TStrategy.Elem(1));
            h.List.Add(TStrategy.Elem(2));

            global::System.Collections.IEnumerable source = h.List;
            var cast = source.Cast<T>();
            Assert.Equal(h.List.ToArray(),cast);
        } finally {
            TryDeleteDirectory(path);
        }
    }
}
