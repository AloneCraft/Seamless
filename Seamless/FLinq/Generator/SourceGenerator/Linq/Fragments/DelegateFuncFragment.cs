using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal sealed class DelegateFuncFragment(
    string delegateTypeName,
    string delegateFieldName,
    string delegateConstructorArg)
    :FuncFragment {

    internal string? PipelineStageLambda{get;set;}
    internal string[] PipelineStageCaptures{get;set;}=[];

    public override bool CanInvokeAsDelegate => true;
    public override string? DelegateTypeName => delegateTypeName;
    public override string? DelegateFieldName => delegateFieldName;
    public override string? DelegateConstructorArg => delegateConstructorArg;
    /// <summary>元のデリゲートを1回だけ評価し、戻り値だけを <paramref name="step"/> でそろえるデリゲートに替える。</summary>
    internal void NormalizeResult(KeyStep.Whole step)=>
        delegateConstructorArg=$"global::Seamless.Linq.GeneratedCodeHelpers.MapDelegateResult(({delegateTypeName})({delegateConstructorArg}),static __key=>{step.Wrap("__key")})";
}
