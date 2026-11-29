using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;

namespace Seamless.FLinq.Generator;

/// <summary>Relation への代入で、右辺の集合に影響しない並べ替えや重複除去を省く。</summary>
internal static class RelationalAssignmentLowering{
    private const string SystemEnumerableTypeName="System.Linq.Enumerable";
    internal static readonly DiagnosticDescriptor InvalidBatch=new("FLINQ008","関係一括代入を展開できません",
        "{0}","Seamless.FLinq",DiagnosticSeverity.Error,true);

    /// <summary>メソッドの本体に展開が必要な関係代入があるか。</summary>
    internal static bool ContainsLowerableAssignment(SyntaxNode body,SemanticModel model)=>
        body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(assignment=>
            assignment.Parent is ExpressionStatementSyntax&&IsRelationAssignment(assignment,model)&&LowerRelation(assignment,model) is not null)||
        ContainsBatch(body,model);

    internal static bool ContainsBatch(SyntaxNode body,SemanticModel model)=>
        body.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(invocation=>IsAssignRelations(invocation,model));

    internal static bool TryLower(MethodDeclarationSyntax method,SemanticModel model,out MethodDeclarationSyntax lowered,out SemanticModel loweredModel,out int count){
        lowered=method;loweredModel=model;count=0;
        var targets=method.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Where(assignment=>assignment.Parent is ExpressionStatementSyntax&&IsRelationAssignment(assignment,model)).ToArray();
        var replacements=new Dictionary<SyntaxNode,SyntaxNode>();
        foreach(var assignment in targets){
            if(LowerRelation(assignment,model) is{} loweredAssignment){replacements[assignment]=loweredAssignment.WithTriviaFrom(assignment);}
        }
        foreach(var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>()){
            if(LowerBatch(invocation,model) is{} batch){replacements[invocation]=batch.WithTriviaFrom(invocation);}
        }
        if(replacements.Count==0){return false;}
        var rewritten=method.ReplaceNodes(replacements.Keys,(original,_)=>replacements[original]);
        var annotation=new SyntaxAnnotation("SeamlessRelationalAssignment");
        var root=method.SyntaxTree.GetRoot();
        var newRoot=root.ReplaceNode(method,rewritten.WithAdditionalAnnotations(annotation));
        var newTree=method.SyntaxTree.WithRootAndOptions(newRoot,method.SyntaxTree.Options);
        var compilation=model.Compilation.ReplaceSyntaxTree(method.SyntaxTree,newTree);
        var newModel=compilation.GetSemanticModel(newTree);
        if(newTree.GetRoot().GetAnnotatedNodes(annotation).OfType<MethodDeclarationSyntax>().SingleOrDefault() is not{} annotated){return false;}
        // 書き換えた結果が型の誤りになるなら書き換えない(Relation の setter が実行時に同じ差分を求める)。
        if(newModel.GetDiagnostics(annotated.Span).Any(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error)){return false;}
        lowered=annotated;loweredModel=newModel;count=replacements.Count;
        return true;
    }

    // 左辺が書き込み可能な表のプロパティ。
    private static bool IsRelationAssignment(AssignmentExpressionSyntax assignment,SemanticModel model)=>
        assignment.Kind() is SyntaxKind.SimpleAssignmentExpression or SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression or SyntaxKind.AndAssignmentExpression
        &&model.GetSymbolInfo(assignment.Left).Symbol is IPropertySymbol{SetMethod:not null} property
        &&IsRelationType(property.Type);

    private static bool IsRelationType(ITypeSymbol? type)=>type is INamedTypeSymbol named
        &&named.OriginalDefinition.ContainingNamespace.ToDisplayString()=="Seamless.Database"
        &&named.OriginalDefinition.MetadataName is "Relation`2" or "Relation`1";

    internal static bool IsAssignRelations(InvocationExpressionSyntax invocation,SemanticModel model)=>
        BatchOwner(invocation,model) is not null;

    internal static bool IsAssignRelations(IMethodSymbol? method)=>BatchOwner(method) is not null;

    private static INamedTypeSymbol? BatchOwner(InvocationExpressionSyntax invocation,SemanticModel model){
        var name=invocation.Expression switch{
            MemberAccessExpressionSyntax access=>access.Name,
            MemberBindingExpressionSyntax binding=>binding.Name,
            SimpleNameSyntax simple=>simple,
            _=>null
        };
        if(name?.Identifier.ValueText!="AssignRelations"){return null;}
        return BatchOwner(model.GetSymbolInfo(invocation).Symbol as IMethodSymbol);
    }

    private static INamedTypeSymbol? BatchOwner(IMethodSymbol? method){
        if(method is not {Name:"AssignRelations",Parameters.Length:1}||
            method.Parameters[0].Type is not INamedTypeSymbol{TypeArguments.Length:2} selector||
            selector.TypeArguments[0] is not INamedTypeSymbol{ContainingType:not null,TypeKind:TypeKind.Interface} reader||
            !reader.Name.EndsWith("Reader",StringComparison.Ordinal)||
            !method.ContainingType.GetMembers("__ApplyPreparedRelations").OfType<IMethodSymbol>().Any()){return null;}
        return method.ContainingType;
    }

    internal static bool HasConditionalReceiver(InvocationExpressionSyntax invocation){
        var expression=invocation.Expression;
        while(true){
            switch(expression){
                case MemberBindingExpressionSyntax or ElementBindingExpressionSyntax:
                    return true;
                case MemberAccessExpressionSyntax access:
                    expression=access.Expression;
                    break;
                case ElementAccessExpressionSyntax element:
                    expression=element.Expression;
                    break;
                case InvocationExpressionSyntax receiverCall:
                    expression=receiverCall.Expression;
                    break;
                default:
                    return false;
            }
        }
    }

    internal static ExpressionSyntax? LowerBatch(InvocationExpressionSyntax invocation,SemanticModel model){
        if(BatchOwner(invocation,model) is not{} owner||invocation.ArgumentList.Arguments.Count!=1||
            HasConditionalReceiver(invocation)||
            invocation.ArgumentList.Arguments[0].Expression is not LambdaExpressionSyntax{AsyncKeyword.RawKind:0} lambda||
            lambda.Body is not AnonymousObjectCreationExpressionSyntax{Initializers.Count:>0} selection){return null;}
        var parameter=lambda switch{
            SimpleLambdaExpressionSyntax single=>single.Parameter,
            ParenthesizedLambdaExpressionSyntax{ParameterList.Parameters.Count:1} grouped=>grouped.ParameterList.Parameters[0],
            _=>null
        };
        if(parameter is null){return null;}
        var sourceNames=new HashSet<string>(invocation.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.DescendantTokens()
            .Where(static token=>token.IsKind(SyntaxKind.IdentifierToken)).Select(static token=>token.ValueText)??[],StringComparer.Ordinal);
        var plan=Unique("__relationPlan");
        var statements=new System.Text.StringBuilder();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in selection.Initializers){
            if(item.NameEquals is not{} named||!seen.Add(named.Name.Identifier.ValueText)||
                owner.GetMembers(named.Name.Identifier.ValueText).OfType<IPropertySymbol>().SingleOrDefault() is not {SetMethod:not null,Type:INamedTypeSymbol type}||
                !IsRelationType(type)||model.Compilation.GetTypeByMetadataName("System.Collections.Generic.IEnumerable`1") is not{} enumerable||
                model.GetConstantValue(item.Expression) is{HasValue:true,Value:null}||
                !model.ClassifyConversion(item.Expression,enumerable.Construct(type.TypeArguments.Last())).IsImplicit){return null;}
            statements.Append(plan).Append(".Prepare_").Append(named.Name.Identifier.ValueText).Append('(')
                .Append(StripOrderAndDuplicates(item.Expression,model)).Append(");");
        }
        var receiver=invocation.Expression is MemberAccessExpressionSyntax access?"("+access.Expression+")":"this";
        return SyntaxFactory.ParseExpression($"{receiver}.__ApplyPreparedRelations(({parameter.Identifier.Text},{plan})=>{{{statements}}})");

        string Unique(string name){while(!sourceNames.Add(name)){name+="_";}return name;}
    }

    // Relation の書き込み入口はプロパティの setter。右辺の並べ替えや重複除去だけを省き、代入の評価順序を維持する。
    private static AssignmentExpressionSyntax? LowerRelation(AssignmentExpressionSyntax assignment,SemanticModel model){
        var value=Unparenthesize(assignment.Right);
        var arguments=new List<ExpressionSyntax>();
        if(!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)){
            arguments.Add(value);
        }else if(value is BaseObjectCreationExpressionSyntax{ArgumentList.Arguments.Count:1,Initializer:null} creation){
            arguments.Add(creation.ArgumentList!.Arguments[0].Expression);
        }else if(value is CollectionExpressionSyntax collection){
            foreach(var spread in collection.Elements.OfType<SpreadElementSyntax>()){arguments.Add(spread.Expression);}
        }else{
            while(value is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access,ArgumentList.Arguments.Count:1} invocation&&
                model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method&&IsRelationType(method.ContainingType)){
                if(method.Name is "Union" or "Except" or "Intersect"){arguments.Add(invocation.ArgumentList.Arguments[0].Expression);}
                value=Unparenthesize(access.Expression);
            }
        }
        var replacements=new Dictionary<ExpressionSyntax,ExpressionSyntax>();
        foreach(var argument in arguments){
            var stripped=StripOrderAndDuplicates(argument,model);
            if(stripped!=argument){replacements.Add(argument,stripped.WithTriviaFrom(argument));}
        }
        if(replacements.Count==0){return null;}
        return assignment.WithRight(assignment.Right.ReplaceNodes(replacements.Keys,(original,_)=>replacements[original]));
    }

    // 代入先は集合なので、行の集まりの末尾の並べ替え・重複除去・AsEnumerable は結果に影響しない。
    private static ExpressionSyntax StripOrderAndDuplicates(ExpressionSyntax expression,SemanticModel model){
        var current=Unparenthesize(expression);
        while(current is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} invocation
            &&model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method
            &&(method.ReducedFrom??method).ContainingType.ToDisplayString()==SystemEnumerableTypeName
            &&method.Name is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" or "Order" or "OrderDescending" or "Distinct" or "AsEnumerable"
            &&(method.Name!="Distinct"||invocation.ArgumentList.Arguments.Count==0)){
            current=Unparenthesize(access.Expression);
        }
        return current;
    }

    private static ExpressionSyntax Unparenthesize(ExpressionSyntax expression){
        while(expression is ParenthesizedExpressionSyntax parenthesized){expression=parenthesized.Expression;}
        return expression;
    }

}
