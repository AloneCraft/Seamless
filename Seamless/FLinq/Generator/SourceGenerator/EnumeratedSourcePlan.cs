using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.FLinq.Generator;

/// <summary>列挙元として残った式のうち、束縛済みのライブラリ演算とその入力を記録する。</summary>
internal sealed record EnumeratedSourcePlan(string Label,string? OutputType,string Expression,string? Method,
    (string Role,EnumeratedSourcePlan Source)[] Inputs,Dictionary<string,string> Arguments,ExpressionSyntax Syntax){
    internal static string Marker(int fragment)=>FormattableString.Invariant($"/*flinq-plan-source:{fragment}*/");
    private static readonly SymbolDisplayFormat MethodDisplay=SymbolDisplayFormat.FullyQualifiedFormat
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType|SymbolDisplayMemberOptions.IncludeParameters)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType|SymbolDisplayParameterOptions.IncludeName);

    internal static EnumeratedSourcePlan? Capture(ExpressionSyntax expression,SemanticModel model){
        var remaining=256;
        var plan=Read(expression,model,ref remaining);
        return plan.Method is null?null:plan;
    }

    private static EnumeratedSourcePlan Read(ExpressionSyntax expression,SemanticModel model,ref int remaining){
        while(true){
            switch(expression){
                case ParenthesizedExpressionSyntax parenthesized:
                    expression=parenthesized.Expression;
                    continue;
                case CastExpressionSyntax cast when model.GetOperation(cast) is IConversionOperation{Conversion:{IsUserDefined:false,IsImplicit:true} or {IsReference:true}}:
                    expression=cast.Expression;
                    continue;
            }
            break;
        }
        var type=model.GetTypeInfo(expression).Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var text=expression.ToString();
        if(remaining--<=0||expression is not InvocationExpressionSyntax call||
            model.GetSymbolInfo(call).Symbol is not IMethodSymbol bound||
            (bound.ReducedFrom??bound).ContainingType.ToDisplayString() is not ("System.Linq.Enumerable" or "Seamless.Linq.Enumerable" or "Seamless.Linq.Set")){
            return new(text,type,text,null,[],new(),expression);
        }

        var inputs=new List<(string,EnumeratedSourcePlan)>();
        var arguments=new Dictionary<string,string>(StringComparer.Ordinal);
        if(bound.ReducedFrom is{} original&&call.Expression is MemberAccessExpressionSyntax access){
            inputs.Add((original.Parameters[0].Name,Read(access.Expression,model,ref remaining)));
        }
        foreach(var argument in call.ArgumentList.Arguments){
            if(model.GetOperation(argument) is not IArgumentOperation{Parameter:{} parameter}){continue;}
            if(parameter.OriginalDefinition.Type is INamedTypeSymbol sequence&&
               (sequence.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T||
                sequence.OriginalDefinition.ToDisplayString() is "System.Linq.IOrderedEnumerable<TElement>" or "Seamless.Collections.ISet<T>")){
                inputs.Add((parameter.Name,Read(argument.Expression,model,ref remaining)));
            }else{
                arguments[parameter.Name]=argument.Expression.ToString();
            }
        }
        return new(bound.Name,type,text,(bound.ReducedFrom??bound).ToDisplayString(MethodDisplay),inputs.ToArray(),arguments,expression);
    }
}
