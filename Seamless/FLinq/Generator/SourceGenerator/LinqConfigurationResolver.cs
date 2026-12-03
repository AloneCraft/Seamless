using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal static class LinqConfigurationResolver {
    public static LinqGenerationConfiguration Resolve(IMethodSymbol method,Compilation compilation) {
        var optimizations=FLinqIncrementalGenerator.LinqOptimizations判定(method,compilation);
        var optimizeEvaluationByDefault=optimizations!=LinqOptimizations.None;
        return new LinqGenerationConfiguration(
            optimizations,
            FLinqIncrementalGenerator.LinqConvergenceMode判定(method,compilation),
            FLinqIncrementalGenerator.EmitOptimizationTrace判定(method,compilation),
            FLinqIncrementalGenerator.ResolveEvaluationOption(method,compilation,"Reuse",optimizeEvaluationByDefault),
            FLinqIncrementalGenerator.ResolveEvaluationOption(method,compilation,"Hoist",optimizeEvaluationByDefault),
            FLinqIncrementalGenerator.ResolveEvaluationOption(method,compilation,"EmitOptimizationStages",false));
    }
}

internal static class LinqTargetDiscoveryService {
    public static FLinqIncrementalGenerator.Linq傍受探索結果? Discover(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        CancellationToken cancellationToken){
        return FLinqIncrementalGenerator.Linq傍受対象生成(semanticModel,invocation,cancellationToken);
    }

    public static FLinqIncrementalGenerator.Linq傍受探索結果? Discover(
        GeneratorSyntaxContext context,
        CancellationToken cancellationToken) {
        return FLinqIncrementalGenerator.Linq傍受対象生成(context,cancellationToken);
    }
}
