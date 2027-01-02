using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal delegate bool PipelineEnumerableBuilder(ExpressionSyntax expression,ref int uniqueNumber,out Enumerable fragment,out string staticMethods);
internal delegate bool PipelineFuncBuilder(ExpressionSyntax expression,ITypeSymbol delegateType,ref int uniqueNumber,out FuncFragment func);
internal delegate bool PipelineElementTypeGetter(ITypeSymbol type,out ITypeSymbol elementType);
internal sealed record 取り込み表の主キー探索の証明(string コレクションの型,string キーの型,bool NULL許容に変換したか,bool 行の有無を取得できるか,string? 演算箇所の識別子,bool 固定方式を比較できるか,bool 固定方式を使えるか,bool 費用校正を使えるか,bool 演算IDを渡せるか,bool 予約付きハッシュを使えるか=false,bool 常駐モデルを使えるか=false,bool 探索表の構築を計測できるか=false,string? 整数キーの列=null,bool 常駐モデルで整数キーのハッシュを選べるか=false,bool 探索表の領域を計測できるか=false,取り込み表の結合キー成分[]? 複合キーの成分=null,bool 型付き複合キーで探索できるか=false,bool 型付き複合キーの校正を使えるか=false){
    internal string? 校正判定型{get;init;}
    internal bool 組からキーを読む{get;init;}
}
internal readonly record struct 取り込み表の結合キー成分(int 成分番号,string 成分の型,string? 探索側の列,bool 探索側の列がNULLを許容するか);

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
    Func<InvocationExpressionSyntax,取り込み表の主キー探索の証明?>? 主キー探索の証明を取得する=null) {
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
    internal 取り込み表の主キー探索の証明? 取り込み表の主キー探索を証明する(InvocationExpressionSyntax 結合の呼び出し)=>主キー探索の証明を取得する?.Invoke(結合の呼び出し);
    internal FragmentRenderContext RenderContext =>
        FragmentRenderContext.ForOuterTypeParameters(this.OuterTypeParameters).WithCounterInstrumentation(counterInstrumentationEnabled);

    internal void ApplyRenderContext(Fragment fragment) {
        fragment.ApplyRenderContext(this.RenderContext);
    }
}
