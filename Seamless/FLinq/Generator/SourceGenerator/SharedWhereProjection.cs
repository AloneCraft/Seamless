using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.FLinq.Generator;

internal static class SharedWhereProjection{
    internal static bool TryRender(StatementSyntax first,StatementSyntax second,SemanticModel model,GeneratedNames names,out string code){
        code=string.Empty;
        var enumerable=model.Compilation.GetTypeByMetadataName("System.Linq.Enumerable");
        var left=ReadBranch(first,model,enumerable);
        var right=ReadBranch(second,model,enumerable);
        if(left is null||right is null||!SymbolEqualityComparer.Default.Equals(left.Source,right.Source)
            ||left.SetSourceType!=right.SetSourceType||!SyntaxFactory.AreEquivalent(left.Predicate,right.Predicate)){
            return false;
        }

        var item=names.AllocateLocal("sharedElement");
        var leftRows=names.AllocateLocal("firstRows");
        var rightRows=names.AllocateLocal("secondRows");
        var predicate=UseElement(left.Predicate,item);
        var leftProjection=UseElement(left.Projection,item);
        var rightProjection=UseElement(right.Projection,item);
        var input=left.SourceSyntax.ToString();
        var set=left.SetSourceType is not null;
        var source=set?$"(global::System.Collections.Generic.IEnumerable<{left.InputType}>){input}":input;
        var leftKeys=set?names.AllocateLocal("firstKeys"):null;
        var rightKeys=set?names.AllocateLocal("secondKeys"):null;
        var builder=new StringBuilder();
        builder.AppendLine($"if({input} is null) throw new global::System.ArgumentNullException(\"source\");");
        builder.AppendLine($"{left.OutputType}[] {left.ResultName};");
        builder.AppendLine($"{right.OutputType}[] {right.ResultName};");
        if(set){builder.AppendLine($"if({input}.GetType()==typeof({left.SetSourceType})){{");}
        builder.AppendLine($"var {leftRows}=new global::System.Collections.Generic.List<{left.OutputType}>();");
        AddKeySet(left.OutputType,leftKeys);
        if(left.Total&&right.Total){
            builder.AppendLine("// 共通 Where の入力を一度読み、同じ要素から両方の出力を作る。");
            builder.AppendLine($"var {rightRows}=new global::System.Collections.Generic.List<{right.OutputType}>();");
            AddKeySet(right.OutputType,rightKeys);
            builder.AppendLine($"foreach(var {item} in {source}){{");
            builder.AppendLine($"    if({predicate}){{");
            AddProjection(leftRows,leftKeys,leftProjection);
            AddProjection(rightRows,rightKeys,rightProjection);
            builder.AppendLine("    }");
            builder.AppendLine("}");
            builder.AppendLine($"{left.ResultName}={leftRows}.ToArray();");
        }else{
            var filtered=names.AllocateLocal("filteredRows");
            builder.AppendLine("// 共通 Where を保存し、先の射影を終えてから次の射影を行う。");
            if(set){
                var store=names.AllocateLocal("filteredStore");
                var shape=Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(
                    string.Join("|",UseElement(left.Predicate,"x"),UseElement(left.Projection,"x"),UseElement(right.Projection,"x")),true);
                builder.AppendLine($"using var {store}=global::Seamless.Execution.Store.CreateTemporaryForSharedWhere({source},{shape});");
                builder.AppendLine($"var {filtered}=global::Seamless.Collections.Persisted.StoreExtensions.CreatePersistedSet<{left.InputType}>({store},\"filtered\");");
            }else{
                builder.AppendLine($"var {filtered}=new global::System.Collections.Generic.List<{left.InputType}>();");
            }
            builder.AppendLine($"foreach(var {item} in {source}){{");
            builder.AppendLine($"    if({predicate}){{");
            AddProjection(leftRows,leftKeys,leftProjection);
            var appendMethod=set?"Append":"Add";
            builder.AppendLine($"        {filtered}.{appendMethod}({item});");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            builder.AppendLine($"{left.ResultName}={leftRows}.ToArray();");
            builder.AppendLine($"var {rightRows}=new global::System.Collections.Generic.List<{right.OutputType}>();");
            AddKeySet(right.OutputType,rightKeys);
            builder.AppendLine($"foreach(var {item} in {filtered}){{");
            AddProjection(rightRows,rightKeys,rightProjection);
            builder.AppendLine("}");
        }
        builder.AppendLine($"{right.ResultName}={rightRows}.ToArray();");
        if(set){
            builder.AppendLine("}else{");
            AddIndependent(left.ResultName,leftProjection);
            AddIndependent(right.ResultName,rightProjection);
            builder.AppendLine("}");
        }
        code=builder.ToString();
        return true;

        void AddKeySet(string type,string? keys){
            if(keys is not null){builder.AppendLine($"var {keys}=new global::System.Collections.Generic.HashSet<{type}>();");}
        }
        void AddProjection(string rows,string? keys,string projection){
            if(keys is null){builder.AppendLine($"{rows}.Add({projection});");return;}
            var value=names.AllocateLocal("projection");
            builder.AppendLine($"var {value}={projection};");
            builder.AppendLine($"if({keys}.Add({value})){{{rows}.Add({value});}}");
        }
        void AddIndependent(string result,string projection){
            const string linq="global::System.Linq.Enumerable";
            builder.AppendLine($"{result}={linq}.ToArray({linq}.Distinct({linq}.Select({linq}.Where({source},{item}=>{predicate}),{item}=>{projection})));");
        }
    }

    private static Branch? ReadBranch(StatementSyntax statement,SemanticModel model,INamedTypeSymbol? enumerable){
        if(statement is not LocalDeclarationStatementSyntax local||local.Modifiers.Count!=0
            ||!local.UsingKeyword.IsKind(SyntaxKind.None)||!local.AwaitKeyword.IsKind(SyntaxKind.None)
            ||local.Declaration.Variables.Count!=1
            ||local.Declaration.Variables[0] is not{Initializer.Value:InvocationExpressionSyntax terminal} variable
            ||model.GetDeclaredSymbol(variable) is not ILocalSymbol{Type:IArrayTypeSymbol output}
            ||!IsInteger(output.ElementType)&&output.ElementType.SpecialType!=SpecialType.System_Boolean
            ||!TryReadCall(terminal,"ToArray",0,model,enumerable,out var project)){
            return null;
        }
        var set=project is InvocationExpressionSyntax distinct&&distinct.HasAnnotations(SetCallLowering.AddedDistinctAnnotation);
        if(set&&!TryReadCall((InvocationExpressionSyntax)project!,"Distinct",0,model,enumerable,out project)){return null;}
        if(project is not InvocationExpressionSyntax select||!TryReadCall(select,"Select",1,model,enumerable,out var filter)
            ||filter is not InvocationExpressionSyntax where||!TryReadCall(where,"Where",1,model,enumerable,out var input)){
            return null;
        }
        if(set){
            if(Unwrap(input) is not CastExpressionSyntax cast){return null;}
            input=Unwrap(cast.Expression);
        }
        if(input is not IdentifierNameSyntax sourceSyntax
            ||model.GetSymbolInfo(sourceSyntax).Symbol is not{} source||source is not (IParameterSymbol or ILocalSymbol)
            ||!TryReadLambda(where.ArgumentList.Arguments[0].Expression,model,out var predicate,out var predicateSafety)
            ||predicateSafety!=Safety.Total
            ||!TryReadLambda(select.ArgumentList.Arguments[0].Expression,model,out var selector,out var selectorSafety)){
            return null;
        }
        if(!SymbolEqualityComparer.Default.Equals(output,model.GetTypeInfo(terminal).Type)){return null;}
        var sourceType=model.GetTypeInfo(input).Type;
        var element=sourceType switch{
            IArrayTypeSymbol {Rank:1} array when !set=>array.ElementType,
            INamedTypeSymbol named when set&&named.ContainingNamespace.ToDisplayString()=="Seamless.Collections.Partitioned"
                &&named.MetadataName is "HashSet`1" or "Set`1" or "Set`2"=>named.TypeArguments[named.TypeArguments.Length-1],
            _=>null,
        };
        if(!IsInteger(element)){return null;}
        return new(source,sourceSyntax,variable.Identifier.Text,element!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            output.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),predicate,selector,selectorSafety==Safety.Total,
            set?sourceType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat):null);
    }

    private static ExpressionSyntax? Unwrap(ExpressionSyntax? expression){
        while(expression is ParenthesizedExpressionSyntax parentheses){expression=parentheses.Expression;}
        return expression;
    }

    private static bool TryReadCall(InvocationExpressionSyntax call,string name,int argumentCount,SemanticModel model,INamedTypeSymbol? enumerable,out ExpressionSyntax? receiver){
        receiver=null;
        if(call.Expression is not MemberAccessExpressionSyntax access||call.ArgumentList.Arguments.Count!=argumentCount
            ||model.GetSymbolInfo(call).Symbol is not IMethodSymbol{ReducedFrom:{} method}
            ||method.Name!=name||!SymbolEqualityComparer.Default.Equals(method.ContainingType,enumerable)){
            return false;
        }
        receiver=access.Expression;
        return true;
    }

    private static bool TryReadLambda(ExpressionSyntax expression,SemanticModel model,out ExpressionSyntax body,out Safety safety){
        body=null!;safety=Safety.Unsafe;
        if(model.GetOperation(expression) is not IAnonymousFunctionOperation operation
            ||operation.Symbol.Parameters.Length!=1
            ||expression is not LambdaExpressionSyntax{Body:ExpressionSyntax value}){
            return false;
        }
        var parameter=operation.Symbol.Parameters[0];
        var returned=operation.Body.Operations.OfType<IReturnOperation>().SingleOrDefault()?.ReturnedValue;
        safety=Classify(returned,parameter);
        if(safety==Safety.Unsafe){return false;}
        var references=value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Where(node=>SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(node).Symbol,parameter));
        body=value.ReplaceNodes(references,static (_,_)=>SyntaxFactory.IdentifierName(Placeholder));
        return true;
    }

    private const string Placeholder="__flinqSharedWhereElement";

    private static string UseElement(ExpressionSyntax expression,string item)=>
        expression.ReplaceNodes(expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Where(static node=>node.Identifier.ValueText==Placeholder),(_,_)=>SyntaxFactory.IdentifierName(item)).NormalizeWhitespace().ToString();

    private static bool IsInteger(ITypeSymbol? type)=>type?.SpecialType is SpecialType.System_SByte or SpecialType.System_Byte
        or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
        or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Char;

    private static Safety Classify(IOperation? node,IParameterSymbol parameter){
        if(node is IParenthesizedOperation parentheses){return Classify(parentheses.Operand,parameter);}
        if(node?.Type is not{} type||!IsInteger(type)&&type.SpecialType!=SpecialType.System_Boolean){return Safety.Unsafe;}
        switch(node){
            case IParameterReferenceOperation reference when SymbolEqualityComparer.Default.Equals(reference.Parameter,parameter):
            case ILiteralOperation:
                return Safety.Total;
            case IUnaryOperation {OperatorMethod:null,IsLifted:false} unary:
                return Combine(Classify(unary.Operand,parameter),unary.IsChecked?Safety.MayThrow:Safety.Total);
            case IBinaryOperation {OperatorMethod:null,IsLifted:false} binary:
                var operation=binary.IsChecked||binary.OperatorKind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder?Safety.MayThrow:Safety.Total;
                return Combine(Combine(Classify(binary.LeftOperand,parameter),Classify(binary.RightOperand,parameter)),operation);
            case IConversionOperation {Conversion:{IsUserDefined:false,IsNumeric:true}} conversion
                when conversion.IsImplicit||conversion.Syntax is CastExpressionSyntax{Type:PredefinedTypeSyntax}:
                return Combine(Classify(conversion.Operand,parameter),conversion.IsChecked?Safety.MayThrow:Safety.Total);
            default:
                return Safety.Unsafe;
        }
    }

    private static Safety Combine(Safety left,Safety right)=>(Safety)Math.Max((int)left,(int)right);

    private enum Safety{Total,MayThrow,Unsafe}

    private sealed record Branch(ISymbol Source,IdentifierNameSyntax SourceSyntax,string ResultName,string InputType,string OutputType,
        ExpressionSyntax Predicate,ExpressionSyntax Projection,bool Total,string? SetSourceType);
}
