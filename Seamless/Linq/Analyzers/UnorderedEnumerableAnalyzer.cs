using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.Linq.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnorderedEnumerableAnalyzer:DiagnosticAnalyzer {
    private const string AttributeName="Seamless.Linq.UnorderedEnumerableAttribute";

    private static readonly DiagnosticDescriptor OrderDependentRule=new(
        "SEAMLINQ001",
        "順序なし列に順序依存演算は使用できません",
        "順序なし列に順序依存演算 '{0}' は使用できません。AsEnumerable() または IEnumerable<T> への明示的castで順序を受け入れてください",
        "Correctness",
        DiagnosticSeverity.Error,
        true,
        customTags:[WellKnownDiagnosticTags.NotConfigurable]);

    private static readonly DiagnosticDescriptor LostOriginRule=new(
        "SEAMLINQ002",
        "順序なし列の由来が失われます",
        "順序なし列を未注釈の境界 '{0}' へ渡すと由来が失われます。[UnorderedEnumerable] を付けるか明示的に AsEnumerable() を使用してください",
        "Correctness",
        DiagnosticSeverity.Error,
        true,
        customTags:[WellKnownDiagnosticTags.NotConfigurable]);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics=>[OrderDependentRule,LostOriginRule];

    public override void Initialize(AnalysisContext context){
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeInvocation,OperationKind.Invocation);
        context.RegisterOperationAction(AnalyzeReturn,OperationKind.Return);
        context.RegisterOperationAction(AnalyzeAssignment,OperationKind.SimpleAssignment);
    }

    internal static bool ShouldAnalyze(OperationAnalysisContext context)=>ShouldAnalyze(context.Options,context.Operation.Syntax.SyntaxTree);
    internal static bool ShouldAnalyze(AnalyzerOptions analyzerOptions,SyntaxTree tree){
        var options=analyzerOptions.AnalyzerConfigOptionsProvider;
        if(options.GetOptions(tree).TryGetValue("build_metadata.Compile.SeamlessLinqAnalysis",out var local)&&!string.IsNullOrWhiteSpace(local)){
            return !string.Equals(local,"false",StringComparison.OrdinalIgnoreCase);
        }
        if(options.GlobalOptions.TryGetValue("build_property.SeamlessLinqAnalysis",out var global)){
            return !string.Equals(global,"false",StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context){
        if(!ShouldAnalyze(context)){return;}
        var invocation=(IInvocationOperation)context.Operation;
        if(IsOrderDependent(invocation.TargetMethod)&&GetSource(invocation) is { } source&&IsUnordered(source)&&
            !(IsConcat(invocation.TargetMethod)&&IsReturnedDatabaseRows(invocation,context.ContainingSymbol))){
            context.ReportDiagnostic(Diagnostic.Create(OrderDependentRule,invocation.Syntax.GetLocation(),invocation.TargetMethod.Name));
        }

        if(IsTrustedSequenceOperator(invocation.TargetMethod)){
            return;
        }
        foreach(var argument in invocation.Arguments){
            if(argument.Parameter is null||HasAttribute(argument.Parameter)||IsKnownUnorderedType(argument.Parameter.Type)||!IsUnordered(argument.Value)){
                continue;
            }
            context.ReportDiagnostic(Diagnostic.Create(LostOriginRule,argument.Syntax.GetLocation(),argument.Parameter.Name));
        }
    }

    private static void AnalyzeReturn(OperationAnalysisContext context){
        if(!ShouldAnalyze(context)){return;}
        var operation=(IReturnOperation)context.Operation;
        if(operation.ReturnedValue is null||!IsUnordered(operation.ReturnedValue)){
            return;
        }
        var (method,receiver)=FindReturnContract(operation,context.ContainingSymbol);
        if(receiver is not null&&HasAttribute(receiver)){return;}
        if(method is not null&&!HasReturnAttribute(method)&&!IsKnownUnorderedType(method.ReturnType)&&!IsDatabaseRowsMember(method)){
            context.ReportDiagnostic(Diagnostic.Create(LostOriginRule,operation.Syntax.GetLocation(),method.Name));
        }
    }

    // Operation callbacks may be reported for the method containing an inline lambda.
    // Use the innermost return contract, including the receiving parameter for a direct callback.
    private static (IMethodSymbol? Method,IParameterSymbol? Receiver) FindReturnContract(IReturnOperation operation,ISymbol containing){
        for(var scope=operation.Parent;scope is not null;scope=scope.Parent){
            if(scope is IAnonymousFunctionOperation lambda){
                return (lambda.Symbol,(lambda.Parent as IDelegateCreationOperation)?.Parent is IArgumentOperation argument?argument.Parameter:null);
            }
            if(scope is ILocalFunctionOperation local){return (local.Symbol,null);}
        }
        return (containing as IMethodSymbol,null);
    }

    // 重なりうる行を返す DB のビュー・表を返す関数か。戻り値の IEnumerable<行> は行の集まりで、並び順を約束しない。
    private static bool IsDatabaseRowsMember(ISymbol member){
        // 本体の中のラムダとローカル関数は、所属する型がメンバーと同じでも、メンバーではない。
        if(member is IMethodSymbol{MethodKind:MethodKind.AnonymousFunction or MethodKind.LocalFunction}){return false;}
        if(member is IMethodSymbol{AssociatedSymbol:IPropertySymbol accessorOwner}){member=accessorOwner;}
        var type=member switch{IPropertySymbol property=>property.Type,IMethodSymbol method=>method.ReturnType,_=>null};
        return type is not null&&global::Shared.Database.Generation.DatabaseRowCollections.Read(type) is{AllowsDuplicates:true}&&
            global::Seamless.FLinq.Generator.MemberBodyInlining.IsDatabaseQueryMember(member);
    }

    // DB のビュー・表を返す関数が、そのまま返す並びを作っているか。戻り値までの間には、順序に依存しない列の演算の元の列と、Concat の入力だけを許す。
    // 変数へ入れたもの、述語・射影の中のもの、順序依存演算へ渡すものは含めない。
    private static bool IsReturnedDatabaseRows(IOperation operation,ISymbol containing){
        while(operation.Parent is { } parent){
            switch(parent){
                case IConversionOperation{IsImplicit:true}:
                case ICoalesceOperation:
                    break;
                case IConditionalOperation conditional when conditional.Condition!=operation:
                    break;
                case IArgumentOperation{Parameter:{} parameter,Parent:IInvocationOperation call}
                    when IsTrustedSequenceOperator(call.TargetMethod)&&IsSequenceType(call.Type)&&
                        (IsConcat(call.TargetMethod)||parameter.Ordinal==0&&!IsOrderDependent(call.TargetMethod)):
                    parent=call;
                    break;
                case IReturnOperation returned:
                    return FindReturnContract(returned,containing).Method is { } method&&IsDatabaseRowsMember(method);
                default:
                    return false;
            }
            operation=parent;
        }
        return false;
    }

    private static void AnalyzeAssignment(OperationAnalysisContext context){
        if(!ShouldAnalyze(context)){return;}
        var assignment=(ISimpleAssignmentOperation)context.Operation;
        if(assignment.Syntax.FirstAncestorOrSelf<AnonymousObjectMemberDeclaratorSyntax>() is {Parent:AnonymousObjectCreationExpressionSyntax{Parent:LambdaExpressionSyntax{Parent:ArgumentSyntax{Parent:ArgumentListSyntax{Parent:InvocationExpressionSyntax call}}}}}&&
            assignment.SemanticModel is{} model&&global::Seamless.FLinq.Generator.RelationalAssignmentLowering.IsAssignRelations(call,model)){return;}
        if(UnwrapImplicit(assignment.Target) is not IMemberReferenceOperation target||target.Member is not (IFieldSymbol or IPropertySymbol)){
            return;
        }
        if(!HasAttribute(target.Member)&&!IsKnownUnorderedType(target.Type)&&IsUnordered(assignment.Value)){
            context.ReportDiagnostic(Diagnostic.Create(LostOriginRule,assignment.Syntax.GetLocation(),target.Member.Name));
        }
    }

    private static bool IsUnordered(IOperation operation,HashSet<ISymbol>? visiting=null){
        operation=UnwrapImplicit(operation);
        if(IsExplicitOptIn(operation)){
            return false;
        }
        if(IsKnownUnorderedType(operation.Type)){
            return true;
        }
        switch(operation){
            case IParameterReferenceOperation parameter:
                return parameter.Parameter.Type.TypeKind!=TypeKind.Delegate&&HasAttribute(parameter.Parameter);
            case IFieldReferenceOperation field:
                return HasAttribute(field.Field);
            case IPropertyReferenceOperation property:
                return HasAttribute(property.Property)||IsDatabaseRowsMember(property.Property);
            case ILocalReferenceOperation local:
                return IsUnorderedLocal(local,visiting??new HashSet<ISymbol>(SymbolEqualityComparer.Default));
            case IInvocationOperation invocation:
                if(HasReturnAttribute(invocation.TargetMethod)||IsDatabaseRowsMember(invocation.TargetMethod)){
                    return true;
                }
                if(IsConcat(invocation.TargetMethod)){
                    return invocation.Arguments.Any(argument=>IsUnordered(argument.Value,visiting));
                }
                if(IsSequenceType(invocation.Type)&&IsTrustedSequenceOperator(invocation.TargetMethod)&&GetSource(invocation) is { } source){
                    return IsUnordered(source,visiting);
                }
                return false;
            case IConditionalOperation conditional:
                return IsUnordered(conditional.WhenTrue,visiting)||conditional.WhenFalse is { } whenFalse&&IsUnordered(whenFalse,visiting);
            case ICoalesceOperation coalesce:
                return IsUnordered(coalesce.Value,visiting)||IsUnordered(coalesce.WhenNull,visiting);
            default:
                return false;
        }
    }

    private static bool IsUnorderedLocal(ILocalReferenceOperation reference,HashSet<ISymbol> visiting){
        if(!visiting.Add(reference.Local)){
            return false;
        }
        try{
            var model=reference.SemanticModel;
            if(model is null){
                return false;
            }
            foreach(var syntaxReference in reference.Local.DeclaringSyntaxReferences){
                var syntax=syntaxReference.GetSyntax();
                var operation=model.GetOperation(syntax);
                if(operation is IVariableDeclaratorOperation declarator&&declarator.Initializer is { } initializer&&IsUnordered(initializer.Value,visiting)){
                    return true;
                }
            }
            var scope=reference.Syntax.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>()??reference.Syntax.SyntaxTree.GetRoot();
            foreach(var syntax in scope.DescendantNodes()){
                if(syntax.SpanStart>=reference.Syntax.SpanStart){
                    break;
                }
                if(syntax is AssignmentExpressionSyntax&&model.GetOperation(syntax) is ISimpleAssignmentOperation{Target:ILocalReferenceOperation target} assignment&&SymbolEqualityComparer.Default.Equals(target.Local,reference.Local)&&IsUnordered(assignment.Value,visiting)){
                    return true;
                }
            }
            return false;
        }finally{
            visiting.Remove(reference.Local);
        }
    }

    private static IOperation? GetSource(IInvocationOperation invocation){
        if(invocation.Instance is not null){
            return invocation.Instance;
        }
        foreach(var argument in invocation.Arguments){
            if(argument.Parameter?.Ordinal==0){return argument.Value;}
        }
        return null;
    }

    private static IOperation UnwrapImplicit(IOperation operation){
        while(operation is IConversionOperation { IsImplicit:true } conversion){
            operation=conversion.Operand;
        }
        return operation;
    }

    private static bool IsExplicitOptIn(IOperation operation){
        if(operation is IConversionOperation { IsImplicit:false } conversion&&IsIEnumerable(conversion.Type)){
            return true;
        }
        if(operation is IInvocationOperation invocation&&invocation.TargetMethod.Name=="AsEnumerable"){
            return true;
        }
        return false;
    }

    private static bool IsOrderDependent(IMethodSymbol method){
        var name=method.Name;
        if(name=="Append"&&!method.IsStatic&&method.ReturnsVoid){
            return false;
        }
        if(name.StartsWith("Order",StringComparison.Ordinal)||name.StartsWith("ThenBy",StringComparison.Ordinal)||name.StartsWith("First",StringComparison.Ordinal)||name.StartsWith("Last",StringComparison.Ordinal)||name.StartsWith("ElementAt",StringComparison.Ordinal)||name.StartsWith("Skip",StringComparison.Ordinal)||name.StartsWith("Take",StringComparison.Ordinal)){
            return true;
        }
        if(name is "Reverse" or "Shuffle" or "Index" or "Zip" or "SequenceEqual" or "Chunk" or "Append" or "Prepend" or "Concat"){
            return true;
        }
        return name is "Where" or "Select" or "SelectMany"&&HasIndexedDelegate(method);
    }

    private static bool IsConcat(IMethodSymbol method)=>method.Name=="Concat"&&IsTrustedSequenceOperator(method);

    private static bool HasIndexedDelegate(IMethodSymbol method){
        foreach(var parameter in method.Parameters){
            if(parameter.Type is INamedTypeSymbol { DelegateInvokeMethod:{ } invoke }&&invoke.Parameters.Length>=2&&invoke.Parameters[1].Type.SpecialType==SpecialType.System_Int32){
                return true;
            }
        }
        return false;
    }

    private static bool IsTrustedSequenceOperator(IMethodSymbol method){
        var type=method.ContainingType?.ToDisplayString();
        return type is "System.Linq.Enumerable" or "Seamless.Linq.Enumerable" or "Seamless.Linq.Set"||type?.StartsWith("ZLinq.",StringComparison.Ordinal)==true;
    }

    private static bool IsKnownUnorderedType(ITypeSymbol? type){
        if(type is null){
            return false;
        }
        // 行全体をキーとする StoredTable<T> は ISet<T>。公開する Table<T> でも順序を保証しない。
        if(type is INamedTypeSymbol {MetadataName:"Table`1"} table&&table.ContainingNamespace.ToDisplayString()=="Seamless.Database"){
            return true;
        }
        if(type is INamedTypeSymbol {ContainingType:null} named){
            if(IsRelation(named)){return true;}
            if(named.MetadataName=="Set`1"&&named.ContainingNamespace.ToDisplayString()=="Seamless.Collections.Persisted"){return true;}
            if(named.MetadataName is "HashSet`1" or "HashSet`2" or "Set`1" or "Set`2" or "Set`3"&&named.ContainingNamespace.ToDisplayString()=="Seamless.Collections.Partitioned"){return true;}
        }
        foreach(var interfaceType in type.AllInterfaces){
            if(IsRelation(interfaceType)){return true;}
        }
        return false;
    }

    private static bool IsRelation(INamedTypeSymbol type)=>
        type.MetadataName is "ISet`1" or "IUnorderedEnumerable`1"&&type.ContainingType is null&&type.ContainingNamespace.ToDisplayString()=="Seamless.Collections";

    private static bool IsSequenceType(ITypeSymbol? type){
        if(type is null){
            return false;
        }
        if(IsIEnumerable(type)||type.AllInterfaces.Any(IsIEnumerable)){
            return true;
        }
        var name=(type as INamedTypeSymbol)?.OriginalDefinition.ToDisplayString()??type.ToDisplayString();
        return name.StartsWith("Seamless.Linq.ValueEnumerable<",StringComparison.Ordinal)||name.StartsWith("ZLinq.ValueEnumerable<",StringComparison.Ordinal);
    }

    private static bool IsIEnumerable(ITypeSymbol? type)=>
        type is INamedTypeSymbol named&&named.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T;

    private static bool HasReturnAttribute(IMethodSymbol method)=>
        method.GetReturnTypeAttributes().Any(IsAttribute);

    private static bool HasAttribute(ISymbol symbol)=>symbol.GetAttributes().Any(IsAttribute);

    private static bool IsAttribute(AttributeData attribute)=>attribute.AttributeClass?.ToDisplayString()==AttributeName;
}
