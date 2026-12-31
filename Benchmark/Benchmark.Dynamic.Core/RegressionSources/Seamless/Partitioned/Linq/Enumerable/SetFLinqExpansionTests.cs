using Seamless.FLinq;

using Test.System.Linq.Intercept;

namespace Test.Seamless.Partitioned.Linq.Enumerable;

public sealed class SetFLinqExpansionTests {
    private static global::Seamless.Collections.Partitioned.Set<int,Row>? source;

    [Fact, Trait("Category","Unit")]
    public void PartitionedSetRoot_ExpandsWithoutSeamlessEnumerableFallback() {
        using var owner = global::Seamless.Execution.Store.CreateMemory();
        using var store = owner.CreatePartitionedSet<int,Row>();
        using var set = store.Create();
        set.Add(new(1,10));
        set.Add(new(2,20));
        set.Add(new(3,30));

        source=set;
        try {
            Assert.Equal(55,WhereSelectSumImpl());

            var generated = GeneratedInterceptorAssert.SourceFor<SetFLinqExpansionTests>(nameof(WhereSelectSumImpl));
            Assert.DoesNotContain("Seamless.Linq.Enumerable",generated);
            Assert.DoesNotContain("System.Linq.Enumerable.Where",generated);
            Assert.DoesNotContain("System.Linq.Enumerable.Select",generated);
            Assert.DoesNotContain("System.Linq.Enumerable.Sum",generated);
            Assert.DoesNotContain("ScanCursor",generated);
            Assert.Contains("Seamless.Collections.Iteration.IStrategy",generated);
            Assert.Contains(".Iterate(ref ",generated);
        } finally {
            source=null;
        }
    }

    [Fact, Trait("Category","Unit")]
    public void PartitionedSetIterate_ExposesOnlyCurrentRecordsAndReturnsStrategyState() {
        using var owner = global::Seamless.Execution.Store.CreateMemory();
        using var store = owner.CreatePartitionedSet<int,Row>();
        using var set = store.Create();
        set.Add(new(1,10));
        set.Add(new(2,20));
        Assert.True(set.Remove(1,out var removed));
        Assert.Equal(10,removed.Value);
        Assert.True(set.Add(new(1,99)));

        var collect = new CollectStrategy { Items= [] };
        set.Iterate(ref collect);
        Assert.Equal(2,collect.Items!.Count);
        Assert.Contains(new Row(1,99),collect.Items);
        Assert.Contains(new Row(2,20),collect.Items);
        Assert.DoesNotContain(new Row(1,10),collect.Items);

        var stop = new StopAfterOneStrategy();
        set.Iterate(ref stop);
        Assert.Equal(1,stop.Count);

        var throwing = new ThrowingStrategy();
        Assert.Throws<StrategyException>(() => set.Iterate(ref throwing));
        Assert.True(set.ContainsKey(2));
    }

    [LinqIntercept(true,LinqInstrumentation.Counter)]
    private static int WhereSelectSumImpl() =>
        Source()
            .Where(static row => row.Key>=2)
            .Select(static row => row.Key+row.Value)
            .Sum();

    private static global::Seamless.Collections.Partitioned.Set<int,Row> Source() =>
        source??throw new InvalidOperationException("Source was not initialized.");

    public readonly record struct Row(int Key,int Value):global::Seamless.Collections.IRecord<int>;

    private struct CollectStrategy:global::Seamless.Collections.Iteration.IStrategy<CollectStrategy,Row> {
        public List<Row>? Items;
        public static bool Invoke(ref CollectStrategy self,Row item) {
            self.Items!.Add(item);
            return true;
        }
    }

    private struct StopAfterOneStrategy:global::Seamless.Collections.Iteration.IStrategy<StopAfterOneStrategy,Row> {
        public int Count;
        public static bool Invoke(ref StopAfterOneStrategy self,Row item) {
            self.Count++;
            return false;
        }
    }

    private struct ThrowingStrategy:global::Seamless.Collections.Iteration.IStrategy<ThrowingStrategy,Row> {
        public static bool Invoke(ref ThrowingStrategy self,Row item) => throw new StrategyException();
    }

    private sealed class StrategyException:Exception;
}
