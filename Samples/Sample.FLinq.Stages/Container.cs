using System.Linq;
using Seamless.FLinq;

namespace Sample;

internal sealed class Container{
    [LinqIntercept(true,Optimizations=LinqOptimizations.All,EmitOptimizationStages=true)]
    private static int[] Query(int[] source)=>source
        .Where(value=>value>0)
        .Where(value=>value<10)
        .ToArray();

    internal int[] Run(int[] source)=>Query(source);
}
