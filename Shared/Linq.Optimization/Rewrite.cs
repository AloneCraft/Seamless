namespace Benchmark.Optimization.Rewrite {
    //public sealed class ArrayInt32:global::Shared.Linq.Optimization.ArrayRewrite<int>;
    //public sealed class ArrayClassInt32:global::Shared.Linq.Optimization.ArrayRewrite<ClassInt32>;
    public class ArrayInt32:global::Shared.Linq.Optimization.Rewrite.Array<int>;
    public class ArrayClassInt32:global::Shared.Linq.Optimization.Rewrite.Array<ClassInt32>;
    public class IEnumerableInt32:global::Shared.Linq.Optimization.Rewrite.IEnumerable<int>;
    public class IEnumerableClassInt32:global::Shared.Linq.Optimization.Rewrite.IEnumerable<ClassInt32>;
    public class ListInt32:global::Shared.Linq.Optimization.Rewrite.List<int>;
    public class ListClassInt32:global::Shared.Linq.Optimization.Rewrite.List<ClassInt32>;
    public class Range_start_count:global::Shared.Linq.Optimization.Rewrite.Range;
    public class PersistedInt32:global::Shared.Linq.Optimization.Rewrite.Persisted<int>;
    public class PersistedClassInt32:global::Shared.Linq.Optimization.Rewrite.Persisted<ClassInt32>;
    public class PartitionedInt32:global::Shared.Linq.Optimization.Rewrite.Partitioned<int>;
    public class PartitionedClassInt32:global::Shared.Linq.Optimization.Rewrite.Partitioned<ClassInt32>;
}
