using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.FLinq.Generator;

/// <summary>列挙元として残った式のうち、束縛済みのライブラリ演算とその入力を記録する。</summary>
internal sealed record EnumeratedSourcePlan(string Label,string? OutputType,string Expression,string? Method,
    (string Role,EnumeratedSourcePlan Source)[] Inputs,Dictionary<string,string> Arguments,ExpressionSyntax Syntax){
    internal bool MarkedInnerWhere { get; init; }
    internal static string Marker(int fragment)=>FormattableString.Invariant($"/*flinq-plan-source:{fragment}*/");
    internal const string InnerWhereMarkerPrefix="/*flinq-inner-where:";
    internal string InnerWhereMarker()=>FormattableString.Invariant(
        $"{InnerWhereMarkerPrefix}{this.Syntax.SpanStart}:{this.Syntax.Span.Length}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(this.Syntax.SyntaxTree.FilePath))}*/");

    internal static IEnumerable<(string Marker,InvocationExpressionSyntax Call,LambdaExpressionSyntax Predicate)> InnerWhereCalls(SyntaxNode node){
        foreach(var wrapper in node.DescendantNodes().OfType<ParenthesizedExpressionSyntax>()){
            if(wrapper.Expression is not InvocationExpressionSyntax call||InnerWherePredicate(call) is not {} predicate){continue;}
            foreach(var trivia in wrapper.OpenParenToken.TrailingTrivia.Concat(call.GetLeadingTrivia())){
                if(!trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)){continue;}
                var marker=trivia.ToString();
                if(marker.StartsWith(InnerWhereMarkerPrefix,StringComparison.Ordinal)){yield return (marker,call,predicate);}
            }
        }
    }

    internal static LambdaExpressionSyntax? InnerWherePredicate(InvocationExpressionSyntax call)=>
        call.Expression is MemberAccessExpressionSyntax{ Name.Identifier.ValueText:"Where" }
        &&call.ArgumentList.Arguments.Count==1
        &&call.ArgumentList.Arguments[0].Expression is LambdaExpressionSyntax{ExpressionBody:not null,Modifiers.Count:0} lambda
        &&CarrierAnalysis.GetLambdaParameterNames(lambda).Count==1?lambda:null;

    internal static EnumeratedSourcePlan? MarkInnerWhere(ExpressionSyntax selector,FuncFragment function,SemanticModel model){
        if(function is not LambdaFunc{CanInlineAssign:true,CanInvokeAsDelegate:false,RequiresStatementInlining:false}
            ||selector is not LambdaExpressionSyntax{ExpressionBody:InvocationExpressionSyntax call}
            ||InnerWherePredicate(call) is null
            ||SyntaxFactory.ParseExpression(function.InlineBody) is not InvocationExpressionSyntax emitted
            ||Capture(call,model) is not {} captured){return null;}
        var markers=new Dictionary<InvocationExpressionSyntax,string>();
        var marked=MarkChain(captured,emitted);
        if(!marked.MarkedInnerWhere){return null;}
        function.InlineBody=((ExpressionSyntax)emitted).ReplaceNodes(markers.Keys,(original,current)=>
            SyntaxFactory.ParenthesizedExpression(
                SyntaxFactory.Token(SyntaxKind.OpenParenToken).WithTrailingTrivia(SyntaxFactory.Comment(markers[original])),
                current,SyntaxFactory.Token(SyntaxKind.CloseParenToken))).ToFullString();
        return marked;

        EnumeratedSourcePlan MarkChain(EnumeratedSourcePlan plan,InvocationExpressionSyntax rendered){
            if(plan.Syntax is not InvocationExpressionSyntax source||InnerWherePredicate(source) is null
                ||model.GetSymbolInfo(source).Symbol is not IMethodSymbol{ReducedFrom:{} method}
                ||method.ContainingType.ToDisplayString()!="System.Linq.Enumerable"
                ||InnerWherePredicate(rendered) is null||plan.Inputs.Length!=1){return plan;}
            markers.Add(rendered,plan.InnerWhereMarker());
            var inputs=plan.Inputs;
            var receiver=((MemberAccessExpressionSyntax)rendered.Expression).Expression;
            while(receiver is ParenthesizedExpressionSyntax parenthesized){receiver=parenthesized.Expression;}
            if(receiver is InvocationExpressionSyntax previous){
                inputs=new[]{(inputs[0].Role,MarkChain(inputs[0].Source,previous))};
            }
            return plan with{MarkedInnerWhere=true,Inputs=inputs};
        }
    }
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
