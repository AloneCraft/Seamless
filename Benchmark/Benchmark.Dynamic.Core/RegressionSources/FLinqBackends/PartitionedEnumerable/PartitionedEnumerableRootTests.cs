using LinqInstrumentation=Seamless.FLinq.LinqInstrumentation;
using Seamless.Linq;
using LinqInterceptAttribute=Seamless.FLinq.LinqInterceptAttribute;
using ClassInt32=Seamless.TestKit.ClassInt32;

namespace Test.FLinqBackends.PartitionedEnumerable;

public sealed class PartitionedEnumerableRootTests {
    private static global::Seamless.Collections.Partitioned.HashSet<int>? source;

    [Fact,Trait("Category","Unit")]
    public void PartitionedHashSetRoute_UsesIEnumerableRootWithoutNativeIterateState() {
        using var owner=global::Seamless.Execution.Store.CreateMemory();
        using var store=owner.CreatePartitionedHashSet<int>();
        using var set=store.Create();
        foreach(var value in new[]{1,2,3,4})
            set.Add(value);
        source=set;
        try {
            Assert.Equal(2,CountEvenImpl());
            var generated=GeneratedFor(nameof(CountEvenImpl));
            Assert.DoesNotContain("Seamless.Collections.Iteration.IStrategy",generated);
            Assert.DoesNotContain(".Iterate(ref ",generated);
        } finally {
            source=null;
        }
    }

    [LinqIntercept(true,LinqInstrumentation.Counter)]
    private static int CountEvenImpl()=>Source().AsX().Count(static value=>value%2==0);

    private static global::Seamless.Collections.Partitioned.HashSet<int> Source()=>source??throw new InvalidOperationException("Source was not initialized.");
    private static string GeneratedFor(string methodName)=>Test.System.Linq.Intercept.GeneratedInterceptorAssert.SourceFor<PartitionedEnumerableRootTests>(methodName);
}

internal static class Erasure{
    public static global::System.Collections.Generic.IEnumerable<T> AsX<T>(this global::Seamless.Collections.Partitioned.HashSet<T> source){
        global::System.Collections.Generic.IEnumerable<T> result=source;
        return result;
    }
}
