namespace Common;

[Flags]
public enum LinqOptimizations {
    None = 0,
    Rewrite = 1,
    PipelineFusion = 2,
    PredicatePushdown = 4,
    ProjectionMerge = 8,
    All = Rewrite|PipelineFusion|PredicatePushdown|ProjectionMerge,
}

#if PERSISTED || PARTITIONED
[MemoryPack.MemoryPackable]
#endif
public sealed partial class ClassInt32:IEquatable<ClassInt32>, IComparable<ClassInt32>, System.Numerics.IEqualityOperators<ClassInt32,ClassInt32,bool> {
    public int Value { get; init; }
    public bool Equals(ClassInt32? other) => other is not null&&this.Value==other.Value;
    public int CompareTo(ClassInt32? other) => other is null ? 1 : this.Value.CompareTo(other.Value);
    public override bool Equals(object? obj) => obj is ClassInt32 value&&this.Equals(value);
    public override int GetHashCode() => this.Value;
    public override string ToString() => this.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public static bool operator ==(ClassInt32? left,ClassInt32? right) => left?.Equals(right)??right is null;
    public static bool operator !=(ClassInt32? left,ClassInt32? right) => !(left==right);
}

[AttributeUsage(AttributeTargets.Method,AllowMultiple = false)]
public sealed class LinqInterceptAttribute(bool optimizeLinq):Attribute {
    public bool OptimizeLinq { get; } = optimizeLinq;
    public LinqOptimizations Optimizations { get; set; } = LinqOptimizations.All;
}

[AttributeUsage(AttributeTargets.Class)]
public sealed class BenchmarkTestIterationsAttribute(int count):Attribute {
    public int Count { get; } = count;
}

[Flags]
public enum BenchmarkSourceUsage {
    None = 0,
    Src = 1,
    Src2 = 2,
    SrcOne = 4,
    Nested = 8,
    SourceShape = 16,
    All = Src|Src2|SrcOne|Nested|SourceShape,
}

[AttributeUsage(AttributeTargets.Method,AllowMultiple = false)]
public sealed class BenchmarkSourceUsageAttribute(BenchmarkSourceUsage usage):Attribute {
    public BenchmarkSourceUsage Usage { get; } = usage;
}

public static class BenchmarkExecutionMode {
    private const string TestModeKey = "Common.TestMode";
    private const string ElementScaleKey = "SEAMLESS_BENCHMARK_ELEMENT_SCALE";
    private const string ElementCountKey = "SEAMLESS_BENCHMARK_ELEMENT_COUNT";
    private const string PreparedElementCountsKey = "SEAMLESS_BENCHMARK_PREPARED_ELEMENT_COUNTS";
    private const string RandomSourceSeedKey = "SEAMLESS_BENCHMARK_RANDOM_SOURCE_SEED";
    private const string RequiredAffinityCpuKey = "SEAMLESS_BENCHMARK_REQUIRED_AFFINITY_CPU";
    private static readonly AsyncLocal<int?> ComparisonElementLimit = new();
    private static readonly AsyncLocal<int?> ElementCountOverride = new();
    private static readonly AsyncLocal<double?> ElementScaleOverride = new();
    private static readonly AsyncLocal<int?> RandomSourceSeedOverride = new();

    public static bool IsTestMode =>
#if BENCH_AS_TEST
        true
#else
        AppContext.GetData(TestModeKey) is true
        ||Environment.GetEnvironmentVariable("SEAMLESS_BENCHMARK_TEST_MODE")=="1"
#endif
        ;

    public static bool IsComparisonMode => ComparisonElementLimit.Value is >0;

    public static bool IsElementCountScoped =>
        ElementCountOverride.Value is >0
        ||ReadElementCount() is >0;

    public static void EnableTestMode() => AppContext.SetData(TestModeKey,true);

    public static void EnableComparisonMode(int maxElementCount) {
        if(maxElementCount<=0) {
            throw new ArgumentOutOfRangeException(nameof(maxElementCount));
        }

        ComparisonElementLimit.Value=maxElementCount;
    }

    public static void DisableComparisonMode() => ComparisonElementLimit.Value=null;

    internal static void ValidateRequiredAffinity() {
        var text=Environment.GetEnvironmentVariable(RequiredAffinityCpuKey);
        if(string.IsNullOrWhiteSpace(text)) {
            return;
        }
        if(!OperatingSystem.IsWindows()) {
            throw new PlatformNotSupportedException("Required benchmark affinity is supported only on Windows.");
        }
        if(!int.TryParse(text,System.Globalization.NumberStyles.Integer,System.Globalization.CultureInfo.InvariantCulture,out var logicalCpu)
            ||logicalCpu<0
            ||logicalCpu>=IntPtr.Size*8) {
            throw new InvalidDataException("Invalid required benchmark affinity CPU: "+text);
        }
        using var process=System.Diagnostics.Process.GetCurrentProcess();
        var actual=unchecked((ulong)process.ProcessorAffinity.ToInt64());
        var expected=1UL<<logicalCpu;
        if(actual!=expected) {
            throw new InvalidOperationException(
                "Benchmark process affinity mismatch. expected="+expected.ToString("X",System.Globalization.CultureInfo.InvariantCulture)
                +" actual="+actual.ToString("X",System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    public static IDisposable UseElementCount(int elementCount,string? elementScale) {
        var previousCount = ElementCountOverride.Value;
        var previousScale = ElementScaleOverride.Value;
        ElementCountOverride.Value=elementCount>0 ? elementCount : null;
        ElementScaleOverride.Value=ReadElementScale(elementScale);
        return new ElementCountScope(previousCount,previousScale);
    }

    public static IDisposable UseRandomSourceSeed(int seed) {
        var previousSeed = RandomSourceSeedOverride.Value;
        RandomSourceSeedOverride.Value=seed;
        return new RandomSourceSeedScope(previousSeed);
    }

    internal static int? ReadRandomSourceSeed() {
        if(RandomSourceSeedOverride.Value is { } scopedSeed) {
            return scopedSeed;
        }

        var text = Environment.GetEnvironmentVariable(RandomSourceSeedKey);
        return int.TryParse(text,System.Globalization.NumberStyles.Integer,System.Globalization.CultureInfo.InvariantCulture,out var seed)
            ? seed
            : null;
    }

    internal static int LimitForComparison(int elementCount) =>
        ComparisonElementLimit.Value is >0 and var limit
            ? Math.Min(elementCount,limit)
            : elementCount;

    internal static int ScaleElementCount(int elementCount) {
        if(elementCount<=0) {
            return elementCount;
        }
        if(ElementCountOverride.Value is { } scopedCount) {
            return scopedCount;
        }
        if(ReadElementCount() is { } absoluteCount) {
            return absoluteCount;
        }

        var scaled = elementCount*(ElementScaleOverride.Value??ReadElementScale());
        if(!double.IsFinite(scaled)||scaled<=1) {
            return 1;
        }

        return scaled>=int.MaxValue
            ? int.MaxValue
            : Math.Max(1,(int)Math.Round(scaled,MidpointRounding.AwayFromZero));
    }

    internal static IReadOnlyList<int> ReadPreparedElementCounts() {
        var text = Environment.GetEnvironmentVariable(PreparedElementCountsKey);
        if(string.IsNullOrWhiteSpace(text)) {
            return [];
        }

        return text
            .Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Select(static value => int.TryParse(value,System.Globalization.NumberStyles.Integer,System.Globalization.CultureInfo.InvariantCulture,out var count) ? count : 0)
            .Where(static count => count>0)
            .Distinct()
            .Order()
            .ToArray();
    }

    private static double ReadElementScale() =>
        ReadElementScale(Environment.GetEnvironmentVariable(ElementScaleKey));

    private static double ReadElementScale(string? text) {
        return double.TryParse(text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var scale)
            &&double.IsFinite(scale)
            &&scale>0
            ? scale
            : 1;
    }

    private static int? ReadElementCount() {
        var text = Environment.GetEnvironmentVariable(ElementCountKey);
        return int.TryParse(text,System.Globalization.NumberStyles.Integer,System.Globalization.CultureInfo.InvariantCulture,out var count)
            &&count>0
            ? count
            : null;
    }

    private sealed class ElementCountScope(int? previousCount,double? previousScale):IDisposable {
        public void Dispose() {
            ElementCountOverride.Value=previousCount;
            ElementScaleOverride.Value=previousScale;
        }
    }

    private sealed class RandomSourceSeedScope(int? previousSeed):IDisposable {
        public void Dispose() {
            RandomSourceSeedOverride.Value=previousSeed;
        }
    }
}

public sealed class Consumer {
    private const int DigestSampleCount = 8;
    private readonly global::BenchmarkDotNet.Engines.Consumer inner = new();
    private readonly List<object?> captured = [];
    private bool captureEnabled;
    private DigestCapture? digestCapture;

    public void Consume<T>(T value) {
        if(this.captureEnabled) {
            this.captured.Add(value);
        }

        this.digestCapture?.Add(value);
        this.inner.Consume(value);
    }

    internal void BeginCapture() {
        this.captured.Clear();
        this.captureEnabled=true;
    }

    internal object?[] EndCapture() {
        this.captureEnabled=false;
        return this.captured.ToArray();
    }

    internal void BeginDigestCapture(Func<object?,string> normalize) {
        if(this.digestCapture is not null) {
            throw new InvalidOperationException("Digest capture is already active.");
        }

        this.digestCapture=new DigestCapture(normalize);
    }

    internal string EndDigestCapture() {
        var capture = this.digestCapture??throw new InvalidOperationException("Digest capture is not active.");
        this.digestCapture=null;
        return capture.End();
    }

    internal static string CreateSingleDigest(string normalized) {
        var capture = new DigestCapture(static value => value?.ToString()??string.Empty);
        capture.Add(normalized);
        return capture.End();
    }

    private sealed class DigestCapture(Func<object?,string> normalize) {
        private readonly System.Security.Cryptography.IncrementalHash hash =
            System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        private readonly List<string> first = [];
        private readonly Queue<string> last = [];
        private long count;

        public void Add(object? value) {
            var normalized = normalize(value);
            this.count++;
            if(this.first.Count<DigestSampleCount) {
                this.first.Add(normalized);
            }
            if(this.last.Count==DigestSampleCount) {
                this.last.Dequeue();
            }
            this.last.Enqueue(normalized);

            var bytes = System.Text.Encoding.UTF8.GetBytes(normalized);
            var lengthBytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lengthBytes,bytes.Length);
            this.hash.AppendData(lengthBytes);
            this.hash.AppendData(bytes);
        }

        public string End() {
            var hashText = Convert.ToHexString(this.hash.GetHashAndReset());
            this.hash.Dispose();
            return "count="+this.count
                +";sha256="+hashText
                +";first="+Format(this.first)
                +";last="+Format(this.last);
        }

        private static string Format(IEnumerable<string> values) =>
            "["+string.Join(",",values)+"]";
    }
}

public enum SourceKind {
    Src,
    SrcCount,
    Src2,
    Src2Count,
    SrcOne
}

public readonly record struct SourceCacheKey(SourceKind Kind,int Length,int? RandomSeed);

public class Base:Base<int> {
    protected Base(int count = -1) : base(count) {
    }
}

public class Base<T> where T : notnull {
    private const int BenchmarkDefaultCount = 10_000_000;
    private const int TestDefaultCount = 80_000;
    private static readonly object MissingResult = new();
    private static readonly Lock SourceCacheSync = new();
    // Any()/Contains_value() 等は「1回が速すぎて測れない」ため IterationCount 回のループの内側で
    // srcCount() を呼び直す(ベンチ対象はそのまま、周辺コストだけ足したい)。そのためこのキャッシュは
    // ループ本体から毎回引かれる。lock+Dictionary だと毎回モニターの取得/解放コストが乗るため、
    // 既存キー読み取りをロックフリーにできる ConcurrentDictionary へ変更した(FLinq/ZLinq双方が
    // 同じ Shared ソースを使うので測定精度に等しく効く。生成元(factory)は副作用なしなので
    // GetOrAdd が稀に複数回走っても安全)。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<SourceCacheKey,T[]> SourceCache = new();
    private static readonly System.Collections.Generic.Dictionary<SourceCacheKey,List<T>> ListSourceCache = [];

    protected internal readonly Consumer consumer = new();
    internal object? Result;
    private protected readonly int count;

    protected Base(int count = -1) =>
        this.count=count>=0 ? count : (BenchmarkExecutionMode.IsTestMode ? TestDefaultCount : BenchmarkDefaultCount);

    [GlobalSetup]
    public void PrepareBenchmarkSources() {
        BenchmarkExecutionMode.ValidateRequiredAffinity();
#if SYSTEM_IENUMERABLE
        return;
#else
        var preparedElementCounts = BenchmarkExecutionMode.ReadPreparedElementCounts();
        foreach(var elementCount in preparedElementCounts) {
            _=this.srcCount(elementCount);
            _=this.src2Count(elementCount);
        }
        _=this.srcOne(1);
#endif
    }

    private protected int CountForTestTiming(int benchmarkCount) =>
        BenchmarkExecutionMode.ScaleElementCount(BenchmarkExecutionMode.IsTestMode ? this.count : benchmarkCount);

    private protected int CountForComparison(int elementCount) =>
        BenchmarkExecutionMode.LimitForComparison(elementCount);

    protected internal int EffectiveSourceCount(int elementCount) =>
        this.CountForComparison(this.CountForTestTiming(elementCount));

    public string CaptureBenchmarkMethodResult(string methodName,bool invokeImpl) {
        return this.CaptureBenchmarkMethodResult(methodName,invokeImpl,[]);
    }

    public string CaptureBenchmarkMethodResult(string methodName,bool invokeImpl,object?[] arguments) {
        if(string.IsNullOrWhiteSpace(methodName)) {
            throw new ArgumentException("Method name is required.",nameof(methodName));
        }

        var method = invokeImpl
            ? FindInstanceMethodInHierarchy(this.GetType(),methodName+"_Impl",nonPublic: true)
            : FindBenchmarkMethod(this.GetType(),methodName);

        this.Result=MissingResult;
        this.consumer.BeginDigestCapture(Normalize);
        object? returnValue = null;
        Exception? invocationError = null;
        var consumed = string.Empty;
        try {
            returnValue=method.Invoke(this,arguments);
        } catch(System.Reflection.TargetInvocationException ex) when(ex.InnerException is not null) {
            invocationError=ex.InnerException;
        } finally {
            consumed=this.consumer.EndDigestCapture();
        }

        if(invocationError is not null) {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(invocationError).Throw();
            throw new InvalidOperationException("Unreachable.");
        }

        if(!ReferenceEquals(MissingResult,this.Result)) {
            return Consumer.CreateSingleDigest(Normalize(this.Result));
        }
        if(method.ReturnType!=typeof(void)) {
            return Consumer.CreateSingleDigest(Normalize(returnValue));
        }
        return consumed;
    }

    protected void AssertResults(Action linq,Action FLinq,Action noOptimized,Action zlinq) {
        var expected = this.CaptureResult(linq);
#if PARTITIONED_LINQ_COUNTER
        using var optimizedScope = global::Seamless.Linq.LinqCounterScope.Start();
#endif
        var flinqResult = this.CaptureResult(FLinq);
#if PARTITIONED_LINQ_COUNTER
        using var noOptimizedScope = global::Seamless.Linq.LinqCounterScope.Start();
#endif
        var noOptimizedResult = this.CaptureResult(noOptimized);
        var zlinqResult = this.CaptureResult(zlinq);

        AssertEqual(expected,flinqResult,"FLinq result differs from LINQ.");
        AssertEqual(expected,noOptimizedResult,"Non-optimized FLinq result differs from LINQ.");
        AssertEqual(expected,zlinqResult,"ZLinq result differs from LINQ.");
#if PARTITIONED_LINQ_COUNTER
        AssertTrue(optimizedScope.Counter.PhysicalDelegate<=noOptimizedScope.Counter.PhysicalDelegate,
            "Optimized FLinq should not use more physical delegates than the non-optimized path.");
        AssertEqual(noOptimizedScope.Counter.LogicalDelegate,noOptimizedScope.Counter.PhysicalDelegate,
            "Non-optimized FLinq logical and physical delegate counts should match.");
#endif
    }

    protected void AssertResults(Action linq,Action FLinq,Action noOptimized) {
        var expected = this.CaptureResult(linq);
#if PARTITIONED_LINQ_COUNTER
        using var optimizedScope = global::Seamless.Linq.LinqCounterScope.Start();
#endif
        var flinqResult = this.CaptureResult(FLinq);
#if PARTITIONED_LINQ_COUNTER
        using var noOptimizedScope = global::Seamless.Linq.LinqCounterScope.Start();
#endif
        var noOptimizedResult = this.CaptureResult(noOptimized);

        AssertEqual(expected,flinqResult,"FLinq result differs from LINQ.");
        AssertEqual(expected,noOptimizedResult,"Non-optimized FLinq result differs from LINQ.");
#if PARTITIONED_LINQ_COUNTER
        AssertTrue(optimizedScope.Counter.PhysicalDelegate<=noOptimizedScope.Counter.PhysicalDelegate,
            "Optimized FLinq should not use more physical delegates than the non-optimized path.");
        AssertEqual(noOptimizedScope.Counter.LogicalDelegate,noOptimizedScope.Counter.PhysicalDelegate,
            "Non-optimized FLinq logical and physical delegate counts should match.");
#endif
    }

    private string CaptureResult(Action action) {
        this.Result=MissingResult;
        this.consumer.BeginCapture();
        action();
        var consumed = this.consumer.EndCapture();
        return !ReferenceEquals(MissingResult,this.Result)
            ? Normalize(this.Result)
            : Normalize(consumed);
    }

    private static void AssertEqual<TValue>(TValue expected,TValue actual,string message) {
        if(EqualityComparer<TValue>.Default.Equals(expected,actual)) {
            return;
        }

        throw new InvalidOperationException($"{message}{Environment.NewLine}Expected: {expected}{Environment.NewLine}Actual: {actual}");
    }

    private static void AssertTrue(bool condition,string message) {
        if(!condition) {
            throw new InvalidOperationException(message);
        }
    }

    private static string Normalize(object? value) {
        if(value is null) {
            return "<null>";
        }
        if(value is string text) {
            return text;
        }
        if(TryGetKey(value,out var key)&&value is System.Collections.IEnumerable keyedEnumerable) {
            return "{"+Normalize(key)+":"+NormalizeEnumerable(keyedEnumerable)+"}";
        }
        if(value is System.Collections.IDictionary dictionary) {
            return NormalizeDictionary(dictionary);
        }
        if(value is System.Collections.IEnumerable enumerable) {
            return NormalizeEnumerable(enumerable);
        }
        if(value is IFormattable formattable) {
            return formattable.ToString(null,System.Globalization.CultureInfo.InvariantCulture);
        }
        return value.ToString()??string.Empty;
    }

    private static string NormalizeEnumerable(System.Collections.IEnumerable enumerable) {
        var values = new List<string>();
        foreach(var item in enumerable) {
            values.Add(Normalize(item));
        }
        return "["+string.Join(",",values)+"]";
    }

    private static string NormalizeDictionary(System.Collections.IDictionary dictionary) {
        var values = new List<string>();
        foreach(System.Collections.DictionaryEntry entry in dictionary) {
            values.Add(Normalize(entry.Key)+"="+Normalize(entry.Value));
        }
        values.Sort(StringComparer.Ordinal);
        return "["+string.Join(",",values)+"]";
    }

    private static bool TryGetKey(object instance,out object? key) {
        var property = instance.GetType().GetProperty("Key");
        if(property is null) {
            key=null;
            return false;
        }
        key=property.GetValue(instance);
        return true;
    }

    private static System.Reflection.MethodInfo FindBenchmarkMethod(Type type,string methodName) {
        var method = FindInstanceMethodInHierarchy(type,methodName,nonPublic: false);
        if(!HasAttribute(method,"BenchmarkAttribute")) {
            throw new MissingMethodException(type.FullName,methodName+" [Benchmark]");
        }
        return method;
    }

    private static System.Reflection.MethodInfo FindInstanceMethodInHierarchy(Type type,string methodName,bool nonPublic) {
        var flags = System.Reflection.BindingFlags.Instance
            |System.Reflection.BindingFlags.DeclaredOnly
            |(nonPublic ? System.Reflection.BindingFlags.NonPublic : System.Reflection.BindingFlags.Public);
        for(var current = type;current is not null;current=current.BaseType!) {
            var method = current.GetMethod(methodName,flags);
            if(method is null) {
                continue;
            }
            return method;
        }

        throw new MissingMethodException(type.FullName,methodName);
    }

    private static bool HasAttribute(System.Reflection.MemberInfo member,string attributeName) {
        foreach(var attribute in member.CustomAttributes) {
            if(attribute.AttributeType.Name==attributeName) {
                return true;
            }
        }
        return false;
    }

    protected IEnumerable<T> srcMinusPlus(int scale) {
        var length = this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(this.count*scale));
        for(var a = 0;a<length;a+=2) {
            yield return FromInt(-a);
            yield return FromInt(+a);
        }
    }

    protected internal IEnumerable<T> srcMinusPlusCount(int elementCount) {
        var length = this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(elementCount));
        for(var a = 0;a<length;a+=2) {
            yield return FromInt(-a);
            yield return FromInt(+a);
        }
    }

#if SYSTEM_IENUMERABLE
    [LinqIntercept(false)]
    protected internal IEnumerable<T> src(int scale) =>
        CreateSourceEnumerable(1,this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(this.count*scale)),SourceKind.Src);

    [LinqIntercept(false)]
    protected internal IEnumerable<T> srcCount(int elementCount) =>
        CreateSourceEnumerable(1,this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(elementCount)),SourceKind.SrcCount);

    [LinqIntercept(false)]
    protected internal IEnumerable<T> src2(int scale) {
        var length = this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(this.count*scale));
        return CreateSourceEnumerable(length/2+1,length/2,SourceKind.Src2);
    }

    [LinqIntercept(false)]
    protected internal IEnumerable<T> src2Count(int elementCount) {
        var length = this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(elementCount));
        return CreateSourceEnumerable(length/2+1,length/2,SourceKind.Src2Count);
    }

    [LinqIntercept(false)]
    protected internal IEnumerable<T> srcOne(int scale) => [FromInt(0)];
#elif SYSTEM_LIST
    [LinqIntercept(false)]
    protected internal List<T> src(int scale) => this.GetOrCreateList(scale,SourceKind.Src,CreateSourceList);

    [LinqIntercept(false)]
    protected internal List<T> srcCount(int elementCount) => this.GetOrCreateListByLength(elementCount,SourceKind.SrcCount,CreateSourceList);

    [LinqIntercept(false)]
    protected internal List<T> src2(int scale) => this.GetOrCreateList(scale,SourceKind.Src2,CreateSecondSourceList);

    [LinqIntercept(false)]
    protected internal List<T> src2Count(int elementCount) => this.GetOrCreateListByLength(elementCount,SourceKind.Src2Count,CreateSecondSourceList);

    [LinqIntercept(false)]
    protected internal List<T> srcOne(int scale) =>
        this.GetOrCreateListByLength(1,SourceKind.SrcOne,static _ => [FromInt(0)]);
#else
    [LinqIntercept(false)]
    protected internal T[] src(int scale) => this.GetOrCreate(scale,SourceKind.Src,CreateSourceArray);

    [LinqIntercept(false)]
    protected internal T[] srcCount(int elementCount) => this.GetOrCreateByLength(elementCount,SourceKind.SrcCount,CreateSourceArray);

    [LinqIntercept(false)]
    protected internal T[] src2(int scale) => this.GetOrCreate(scale,SourceKind.Src2,CreateSecondSourceArray);

    [LinqIntercept(false)]
    protected internal T[] src2Count(int elementCount) => this.GetOrCreateByLength(elementCount,SourceKind.Src2Count,CreateSecondSourceArray);

    [LinqIntercept(false)]
    protected internal T[] srcOne(int scale) => GetOrCreate(
        new SourceCacheKey(SourceKind.SrcOne,1,BenchmarkExecutionMode.ReadRandomSourceSeed()),
        static _ => [FromInt(0)]);
#endif

    private T[] GetOrCreate(int scale,SourceKind kind,Func<int,T[]> factory) {
        var length = this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(this.count*scale));
        return GetOrCreate(new SourceCacheKey(kind,length,BenchmarkExecutionMode.ReadRandomSourceSeed()),factory);
    }

    private T[] GetOrCreateByLength(int elementCount,SourceKind kind,Func<int,T[]> factory) {
        var effectiveLength = this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(elementCount));
        return GetOrCreate(new SourceCacheKey(kind,effectiveLength,BenchmarkExecutionMode.ReadRandomSourceSeed()),factory);
    }

    private static T[] GetOrCreate(SourceCacheKey key,Func<int,T[]> factory) =>
        SourceCache.GetOrAdd(key,static (k,f) => f(k.Length),factory);

    private List<T> GetOrCreateList(int scale,SourceKind kind,Func<int,List<T>> factory) {
        var length = this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(this.count*scale));
        return GetOrCreateList(new SourceCacheKey(kind,length,BenchmarkExecutionMode.ReadRandomSourceSeed()),factory);
    }

    private List<T> GetOrCreateListByLength(int elementCount,SourceKind kind,Func<int,List<T>> factory) {
        var effectiveLength = this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(elementCount));
        return GetOrCreateList(new SourceCacheKey(kind,effectiveLength,BenchmarkExecutionMode.ReadRandomSourceSeed()),factory);
    }

    private static List<T> GetOrCreateList(SourceCacheKey key,Func<int,List<T>> factory) {
        lock(SourceCacheSync) {
            if(ListSourceCache.TryGetValue(key,out var values)) {
                return values;
            }

            values=factory(key.Length);
            ListSourceCache.Add(key,values);
            return values;
        }
    }

    private static T[] CreateSourceArray(int length) =>
        CreateRange(1,length,SourceKind.Src);

    private static T[] CreateSecondSourceArray(int length) =>
        CreateRange(length/2+1,length/2,SourceKind.Src2);

    private static List<T> CreateSourceList(int length) =>
        CreateSourceArray(length).ToList();

    private static List<T> CreateSecondSourceList(int length) =>
        CreateSecondSourceArray(length).ToList();

    private static T[] CreateRange(int start,int length,SourceKind kind) {
        var values = new T[length];
        for(var i = 0;i<values.Length;i++) {
            values[i]=FromInt(start+i);
        }
        if(BenchmarkExecutionMode.ReadRandomSourceSeed() is { } seed&&values.Length>1) {
            Shuffle(values,CreateRandomSeed(seed,kind,start,length));
        }
        return values;
    }

    private static int CreateRandomSeed(int seed,SourceKind kind,int start,int length) {
        unchecked {
            var value = seed;
            value=(value*397)^(int)kind;
            value=(value*397)^start;
            value=(value*397)^length;
            return value;
        }
    }

    private static IEnumerable<T> CreateSourceEnumerable(int start,int length,SourceKind kind) {
        var key = new SourceCacheKey(kind,length,BenchmarkExecutionMode.ReadRandomSourceSeed());
        var values = GetOrCreate(key,_ => CreateRange(start,length,kind));
        foreach(var value in values) {
            yield return value;
        }
    }

    private static void Shuffle(T[] values,int seed) {
        var random = new Random(seed);
        for(var i = values.Length-1;i>0;i--) {
            var j = random.Next(i+1);
            (values[i],values[j])=(values[j],values[i]);
        }
    }

    protected internal static T FromInt(int value) {
        if(typeof(T)==typeof(int)) {
            return (T)(object)value;
        }
        if(typeof(T)==typeof(string)) {
            return (T)(object)FormatStringValue(value);
        }
        if(typeof(T)==typeof(ClassInt32)) {
            return (T)(object)new ClassInt32 { Value=value };
        }

        throw new NotSupportedException(typeof(T).FullName);
    }

    protected internal static int ToInt(T value) {
        if(value is int number) {
            return number;
        }
        if(value is string text) {
            if(text.Length is 9) {
                var total = 0;
                for(var i = 0;i<9;i++) {
                    var digit = text[i]-'0';
                    if((uint)digit>9) {
                        return int.Parse(text,System.Globalization.CultureInfo.InvariantCulture);
                    }
                    total=(total*10)+digit;
                }
                return total;
            }
            if(text.Length is 10&&text[0]=='-') {
                var total = 0;
                for(var i = 1;i<10;i++) {
                    var digit = text[i]-'0';
                    if((uint)digit>9) {
                        return int.Parse(text,System.Globalization.CultureInfo.InvariantCulture);
                    }
                    total=(total*10)+digit;
                }
                return -total;
            }

            return int.Parse(text,System.Globalization.CultureInfo.InvariantCulture);
        }
        if(value is ClassInt32 reference) {
            return reference.Value;
        }

        throw new NotSupportedException(typeof(T).FullName);
    }

    private static string FormatStringValue(int value) {
        if(value==int.MinValue) {
            return "-2147483648";
        }
        if(value>=0) {
            if(value>999_999_999) {
                return value.ToString("D9",System.Globalization.CultureInfo.InvariantCulture);
            }
            var buffer = new char[9];
            for(var index = 8;index>=0;index--) {
                buffer[index]=(char)('0'+(value%10));
                value/=10;
            }
            return new string(buffer);
        }
        if(value<-999_999_999) {
            return value.ToString("D9",System.Globalization.CultureInfo.InvariantCulture);
        }

        value=-value;
        var negativeBuffer = new char[10];
        negativeBuffer[0]='-';
        for(var index = 9;index>=1;index--) {
            negativeBuffer[index]=(char)('0'+(value%10));
            value/=10;
        }
        return new string(negativeBuffer);
    }

    [LinqIntercept(false)]
    protected IEnumerable<IEnumerable<int>> srcNested(int scale) {
        var side = (int)Math.Sqrt(this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(this.count*scale)));
        return System.Linq.Enumerable.Range(1,side).Select(_ => System.Linq.Enumerable.Range(1,side));
    }

    [LinqIntercept(false)]
    protected internal IEnumerable<IEnumerable<int>> srcNestedCount(int elementCount) {
        var side = (int)Math.Sqrt(this.CountForComparison(BenchmarkExecutionMode.ScaleElementCount(elementCount)));
        return System.Linq.Enumerable.Range(1,side).Select(_ => System.Linq.Enumerable.Range(1,side));
    }
}

