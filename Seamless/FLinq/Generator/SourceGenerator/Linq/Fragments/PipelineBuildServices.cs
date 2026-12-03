using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal delegate bool PipelineEnumerableBuilder(ExpressionSyntax expression,ref int uniqueNumber,out Enumerable fragment,out string staticMethods);
internal delegate bool PipelineFuncBuilder(ExpressionSyntax expression,ITypeSymbol delegateType,ref int uniqueNumber,out FuncFragment func);
internal delegate bool PipelineElementTypeGetter(ITypeSymbol type,out ITypeSymbol elementType);
internal sealed record ImportedJoinPrimaryKey(string CollectionType,string KeyType,bool Lifted,bool SupportsKnownRowPresence,string? DecisionOrigin,bool SupportsComparison,bool SupportsPinning,bool SupportsCalibration,bool SupportsOperatorIdentity,bool SupportsReservedHash=false,bool SupportsResidentModel=false,bool SupportsLookupBuildObservation=false,string? Int32KeyColumn=null,bool SupportsResidentInt32HashChoice=false,bool SupportsLookupWorkspaceObservation=false,ImportedJoinKeyPart[]? KeyParts=null,bool SupportsTypedCompositeProbe=false,bool SupportsCalibratedTypedComposite=false);
internal readonly record struct ImportedJoinKeyPart(int Ordinal,string Type,string? ProbeColumn,bool ProbeNullable);

internal sealed class PipelineBuildServices(
    SymbolDisplayFormat fullyQualifiedFormat,
    PipelineEnumerableBuilder buildEnumerable,
    PipelineFuncBuilder buildFunc,
    Func<FuncFragment,bool> canUseFunc,
    Func<ExpressionSyntax,string> renderExpression,
    PipelineElementTypeGetter tryGetEnumerableElementType,
    Func<ITypeSymbol,bool> containsAnonymousType,
    Func<string,string,string> joinStaticMethods,
    string[] outerTypeParameters,
    LinqGenerationConfiguration configuration,
    OptimizationTraceCollector? trace,
    bool counterInstrumentationEnabled=false,
    Func<InvocationExpressionSyntax,ImportedJoinPrimaryKey?>? proveImportedJoinPrimaryKey=null) {
    public SymbolDisplayFormat FullyQualifiedFormat { get; } = fullyQualifiedFormat;
    public PipelineEnumerableBuilder BuildEnumerable { get; } = buildEnumerable;
    public PipelineFuncBuilder BuildFunc { get; } = buildFunc;
    public Func<FuncFragment,bool> CanUseFunc { get; } = canUseFunc;
    public Func<ExpressionSyntax,string> RenderExpression { get; } = renderExpression;
    public PipelineElementTypeGetter TryGetEnumerableElementType { get; } = tryGetEnumerableElementType;
    public Func<ITypeSymbol,bool> ContainsAnonymousType { get; } = containsAnonymousType;
    public Func<string,string,string> JoinStaticMethods { get; } = joinStaticMethods;
    public string[] OuterTypeParameters { get; } = outerTypeParameters;
    public LinqGenerationConfiguration Configuration { get; } = configuration;
    public OptimizationTraceCollector? Trace { get; } = trace;
    internal ImportedJoinPrimaryKey? ProveImportedJoinPrimaryKey(InvocationExpressionSyntax join)=>proveImportedJoinPrimaryKey?.Invoke(join);
    internal FragmentRenderContext RenderContext =>
        FragmentRenderContext.ForOuterTypeParameters(this.OuterTypeParameters).WithCounterInstrumentation(counterInstrumentationEnabled);

    internal void ApplyRenderContext(Fragment fragment) {
        fragment.ApplyRenderContext(this.RenderContext);
    }
}
