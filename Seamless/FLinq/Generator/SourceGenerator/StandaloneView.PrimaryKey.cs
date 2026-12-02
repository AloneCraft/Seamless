using System.Globalization;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator{
    private const string SqlComparisonType="Seamless.Database.SqlServer.Functions.SqlCompare";
    private const string SqlProjectionType="Seamless.Database.SqlServer.Functions.SqlProjection";

    private static ImportedJoinPrimaryKey? ProveImportedJoinPrimaryKey(InvocationExpressionSyntax join,SemanticModel model){
        if(join.ArgumentList.Arguments is not {Count:4} arguments||
            model.GetSymbolInfo(join).Symbol is not IMethodSymbol{Name:"Join",TypeArguments.Length:4} method||
            (method.ReducedFrom??method).ContainingType.ToDisplayString()!="System.Linq.Enumerable"||
            model.GetSymbolInfo(WithoutParentheses(arguments[0].Expression)).Symbol is not IPropertySymbol{
                ContainingType.TypeKind:TypeKind.Interface,
                Type:INamedTypeSymbol{TypeArguments.Length:1} set}||
            set.OriginalDefinition.ToDisplayString()!="Seamless.Collections.ISet<T>"||
            set.TypeArguments[0] is not INamedTypeSymbol row||
            WithoutParentheses(arguments[2].Expression) is not SimpleLambdaExpressionSyntax{Body:ExpressionSyntax body} selector||
            model.GetDeclaredSymbol(selector.Parameter) is not IParameterSymbol parameter||
            StripWidening(model.GetOperation(body)) is not IPropertyReferenceOperation{Instance:IParameterReferenceOperation instance} access||
            !SymbolEqualityComparer.Default.Equals(instance.Parameter,parameter)){
            return null;
        }
        var joinType=method.TypeArguments[2];
        var lifted=joinType is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T};
        var valueType=lifted?((INamedTypeSymbol)joinType).TypeArguments[0]:joinType;
        var column=access.Property;
        // Nullable への持ち上げは等値性を保つ。幅の異なる整数から格納キーへ戻す場合は範囲検査も必要になる。
        if(IntegralWidth(valueType)==0||!SymbolEqualityComparer.Default.Equals(valueType,column.Type)||
            !TryProveImportedKey(row,new(StringComparer.Ordinal){{column.Name,(column,0)}},model.Compilation,default,out var key,out _)||
            model.Compilation.GetTypeByMetadataName("Seamless.Transactions.Collections.ReadOnlyTransactionCollection`2") is not {} collection||
            collection.GetMembers("SupportsCanonicalPrimaryKeyLookup").Length==0){
            return null;
        }
        string? decisionOrigin=null;
        if(model.Compilation.GetTypeByMetadataName("Seamless.Execution.QueryProfiler")?.GetMembers("RecordImportedJoinDecision").Length is >0){
            using var sha=global::System.Security.Cryptography.SHA256.Create();
            var origin=FormattableString.Invariant($"{model.SyntaxTree.FilePath}\n{join.SpanStart}\n{join.Span.Length}");
            decisionOrigin=Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(origin)));
        }
        return new(collection.Construct(key,row).ToDisplayString(完全修飾形式),key.ToDisplayString(完全修飾形式),lifted,
            collection.GetMembers("HasRowsForPrimaryKeyLookup").Length!=0,decisionOrigin);
    }

    private static bool TryUseStandalonePrimaryKey(IMethodSymbol query,IParameterSymbol reader,Compilation compilation,
        string body,CancellationToken cancellation,out string rewritten){
        rewritten=body;
        if(query.AssociatedSymbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellation)
                is not PropertyDeclarationSyntax{ExpressionBody.Expression:InvocationExpressionSyntax projection}||
            projection.ArgumentList.Arguments.Count!=2||
            projection.ArgumentList.Arguments[0].Expression is not InvocationExpressionSyntax{
                Expression:MemberAccessExpressionSyntax{Expression:MemberAccessExpressionSyntax table}} where||
            where.ArgumentList.Arguments.Count!=1||
            where.ArgumentList.Arguments[0].Expression is not SimpleLambdaExpressionSyntax{Body:ExpressionSyntax predicate} lambda||
            projection.FirstAncestorOrSelf<ExtensionBlockDeclarationSyntax>()?.ParameterList?.Parameters is not{Count:1} receiver){
            return false;
        }
        var model=compilation.GetSemanticModel(projection.SyntaxTree);
        if(model.GetSymbolInfo(projection,cancellation).Symbol is not IMethodSymbol projectMethod||!SetCallLowering.IsSqlProjection(projectMethod)||
            model.GetSymbolInfo(where,cancellation).Symbol is not IMethodSymbol{Name:"Where"} whereMethod||
            whereMethod.ContainingType.ToDisplayString()!="Seamless.Linq.Set"||
            model.GetSymbolInfo(table,cancellation).Symbol is not IPropertySymbol{
                ContainingType.TypeKind:TypeKind.Interface,Type:INamedTypeSymbol{TypeArguments.Length:1} tableType} tableMember||
            tableType.OriginalDefinition.ToDisplayString()!="Seamless.Collections.ISet<T>"||
            tableType.TypeArguments[0] is not INamedTypeSymbol row||
            tableMember.ContainingType.ContainingType?.GetTypeMembers("__IReadOnlyQueryReader").FirstOrDefault() is not{} snapshotReader||
            model.GetDeclaredSymbol(lambda.Parameter,cancellation) is not IParameterSymbol rowParameter||
            !TryReadStandaloneKeyAlternatives(model.GetOperation(predicate,cancellation),rowParameter,cancellation,out var alternatives)||
            !TryProveImportedKey(row,alternatives[0],compilation,cancellation,out var key,out var members)){
            return false;
        }
        var lookupType=compilation.GetTypeByMetadataName("Seamless.Transactions.Collections.ReadOnlyTransactionCollection`2");
        if(lookupType?.GetMembers("SupportsCanonicalPrimaryKeyLookup").Length is not >0){return false;}

        // 生成済みの表参照だけを使い、どちらの経路でも表の取得は一度にする。
        ExpressionSyntax root=table;
        while(root is MemberAccessExpressionSyntax member){
            if(model.GetSymbolInfo(member,cancellation).Symbol is not IPropertySymbol{ContainingType.TypeKind:TypeKind.Interface}){
                return false;
            }
            root=member.Expression;
        }
        if(root is not IdentifierNameSyntax name||name.Identifier.ValueText!=receiver[0].Identifier.ValueText){return false;}
        var source=table.ReplaceNode(root,SyntaxFactory.IdentifierName(reader.Name)).WithoutTrivia();
        if(SyntaxFactory.ParseStatement("{\n"+body+"\n}",options:projection.SyntaxTree.Options as CSharpParseOptions)
                is not BlockSyntax{Statements.Count:2} generated||
            generated.Statements[0] is not LocalDeclarationStatementSyntax{Declaration.Variables.Count:1} rows||
            generated.Statements[1] is not ReturnStatementSyntax{Expression:{} output}||
            WithoutParentheses(output) is not InvocationExpressionSyntax{ArgumentList.Arguments.Count:2} call||
            call.Expression.ToString()!="global::"+SqlProjectionType+".ProjectRows"||
            call.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax input||
            input.Identifier.ValueText!=rows.Declaration.Variables[0].Identifier.ValueText){
            return false;
        }
        var sourceTokens=source.DescendantTokens().Select(static token=>token.ValueText).ToArray();
        var tableReads=rows.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Where(member=>member.DescendantTokens().Select(static token=>token.ValueText).SequenceEqual(sourceTokens))
            .Take(2).ToArray();
        if(tableReads.Length!=1){return false;}
        var original=generated.ReplaceNode(tableReads[0],SyntaxFactory.IdentifierName("__primaryKeyRows").WithTriviaFrom(tableReads[0]));
        var lookup=call.ReplaceNode(input,SyntaxFactory.ParseExpression("__LookupPrimaryKey(__keyedRows)"));
        var keyType=key.ToDisplayString(完全修飾形式);
        var rowType=row.ToDisplayString(完全修飾形式);
        var collection=lookupType.Construct(key,row).ToDisplayString(完全修飾形式);
        var constructors=new HashSet<string>(StringComparer.Ordinal);
        var lookups=new StringBuilder();
        foreach(var alternative in alternatives){
            if(alternative.Count!=members.Length||members.Any(member=>
                !alternative.TryGetValue(member,out var binding)||
                !SymbolEqualityComparer.Default.Equals(binding.Column,alternatives[0][member].Column))){
                return false;
            }
            var arguments=string.Join(",",members.Select(member=>{
                var (column,literal)=alternative[member];
                var type=column.Type.ToDisplayString(完全修飾形式);
                return $"({type})({literal.ToString(CultureInfo.InvariantCulture)})";
            }));
            if(constructors.Add(arguments)){
                lookups.AppendLine($"if(source.TryGetValue(new {keyType}({arguments}),out var row{constructors.Count})){{yield return row{constructors.Count};}}");
            }
        }
        rewritten=$$"""
            var __primaryKeyRows={{source}};
            if({{reader.Name}} is {{snapshotReader.ToDisplayString(完全修飾形式)}}{HasReadOnlySnapshot:true}
                &&__primaryKeyRows is {{collection}}{SupportsCanonicalPrimaryKeyLookup:true} __keyedRows){
                return {{lookup}};
            }
            {{string.Concat(original.Statements.Select(static statement=>statement.ToFullString()))}}
            static global::System.Collections.Generic.IEnumerable<{{rowType}}> __LookupPrimaryKey({{collection}} source){
                {{lookups}}
            }
            """;
        return true;
    }

    private static ExpressionSyntax WithoutParentheses(ExpressionSyntax expression){
        while(expression is ParenthesizedExpressionSyntax parentheses){expression=parentheses.Expression;}
        return expression;
    }

    private static bool TryReadStandaloneKeyAlternatives(IOperation? predicate,IParameterSymbol row,CancellationToken cancellation,
        out List<Dictionary<string,(IPropertySymbol Column,long Value)>> alternatives){
        alternatives=[];
        if(StripWidening(predicate) is not IBinaryOperation{OperatorKind:BinaryOperatorKind.Equals,OperatorMethod:null} test||
            StripWidening(test.RightOperand)?.ConstantValue is not{HasValue:true,Value:true}||
            StripWidening(test.LeftOperand) is not{} filter){
            return false;
        }
        // | gives alternatives, and & within one alternative must bind every key component.
        foreach(var alternative in FlattenStandalonePredicate(filter,BinaryOperatorKind.Or)){
            cancellation.ThrowIfCancellationRequested();
            var bindings=new Dictionary<string,(IPropertySymbol Column,long Value)>(StringComparer.Ordinal);
            foreach(var conjunct in FlattenStandalonePredicate(alternative,BinaryOperatorKind.And)){
                if(!TryReadSqlIntegralEquality(conjunct,row,out var column,out var literal)||
                    bindings.ContainsKey(column.Name)){
                    return false;
                }
                bindings.Add(column.Name,(column,literal));
            }
            alternatives.Add(bindings);
        }
        return alternatives.Count>0;
    }

    private static IEnumerable<IOperation> FlattenStandalonePredicate(IOperation expression,BinaryOperatorKind op){
        var pending=new Stack<IOperation>();
        pending.Push(expression);
        while(pending.Count!=0){
            var next=pending.Pop();
            if(StripWidening(next) is IBinaryOperation{OperatorMethod:null} binary&&binary.OperatorKind==op){
                pending.Push(binary.RightOperand);
                pending.Push(binary.LeftOperand);
            }else{
                yield return next;
            }
        }
    }

    private static bool TryProveImportedKey(INamedTypeSymbol row,Dictionary<string,(IPropertySymbol Column,long Value)> bindings,
        Compilation compilation,CancellationToken cancellation,out INamedTypeSymbol key,out string[] members){
        key=null!;
        members=[];
        var record=row.AllInterfaces.FirstOrDefault(static item=>
            item.OriginalDefinition.ToDisplayString()=="Seamless.Collections.IRecord<TKey>");
        if(record?.TypeArguments[0] is not INamedTypeSymbol{TypeKind:TypeKind.Struct} rowKey){return false;}
        var storedKey=row.GetMembers("Key").OfType<IPropertySymbol>().FirstOrDefault(property=>
            SymbolEqualityComparer.Default.Equals(property.Type,rowKey)&&
            GetStandalonePropertyRead(property,compilation,cancellation) is IFieldReferenceOperation{Instance:IInstanceReferenceOperation});
        if(storedKey is null||GetStandalonePropertyRead(storedKey,compilation,cancellation) is not IFieldReferenceOperation storage){return false;}
        foreach(var (column,_) in bindings.Values){
            var attributes=column.GetAttributes();
            if(!attributes.Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.KeyAttribute")||
                !attributes.Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ImportedDatabaseColumnAttribute")||
                attributes.Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ComputedColumnAttribute")||
                GetStandalonePropertyRead(column,compilation,cancellation) is not IPropertyReferenceOperation{
                    Instance:IFieldReferenceOperation{Instance:IInstanceReferenceOperation} keyStorage} keyColumn||
                !SymbolEqualityComparer.Default.Equals(storage.Field,keyStorage.Field)||
                !SymbolEqualityComparer.Default.Equals(keyColumn.Property.ContainingType,rowKey)||
                keyColumn.Property.Name!=column.Name||
                !IsFieldRead(GetStandalonePropertyRead(keyColumn.Property,compilation,cancellation))){
                return false;
            }
        }
        foreach(var constructor in rowKey.InstanceConstructors){
            if(constructor.DeclaredAccessibility!=Accessibility.Public||constructor.Parameters.Length!=bindings.Count){continue;}
            foreach(var attribute in constructor.GetAttributes()){
                if(attribute.AttributeClass?.ToDisplayString()!="Seamless.Database.GeneratedRecordConstructorAttribute"||
                    attribute.ConstructorArguments.Length!=1||
                    attribute.ConstructorArguments[0] is not{Kind:TypedConstantKind.Array} names||names.Values.Length!=bindings.Count){
                    continue;
                }
                var ordered=new List<string>(bindings.Count);
                var seen=new HashSet<string>(StringComparer.Ordinal);
                for(var index=0;index<names.Values.Length;index++){
                    if(names.Values[index].Value is not string member||
                        !bindings.TryGetValue(member,out var binding)||!seen.Add(member)||
                        !SymbolEqualityComparer.Default.Equals(binding.Column.Type,constructor.Parameters[index].Type)){
                        break;
                    }
                    ordered.Add(member);
                }
                if(ordered.Count==bindings.Count){
                    key=rowKey;
                    members=ordered.ToArray();
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryReadSqlIntegralEquality(IOperation? predicate,IParameterSymbol row,out IPropertySymbol column,out long literal){
        column=null!;
        literal=0;
        if(StripWidening(predicate) is not IInvocationOperation equal||
            equal.TargetMethod.Name!="Equal"||equal.TargetMethod.ContainingType.ToDisplayString()!=SqlComparisonType||
            equal.Arguments.Length!=1||StripWidening(equal.Arguments[0].Value) is not IInvocationOperation compare||
            compare.TargetMethod.Name!="Compare"||compare.TargetMethod.ContainingType.ToDisplayString()!=SqlComparisonType||
            compare.TargetMethod.TypeArguments.Length!=1||IntegralWidth(compare.TargetMethod.TypeArguments[0])==0||
            compare.Arguments.Length!=2){
            return false;
        }
        var left=StripWidening(compare.Arguments[0].Value);
        var right=StripWidening(compare.Arguments[1].Value);
        if(left?.ConstantValue.HasValue==true){(left,right)=(right,left);}
        if(left is not IPropertyReferenceOperation{Instance:IParameterReferenceOperation source} property||
            !SymbolEqualityComparer.Default.Equals(row,source.Parameter)||
            IntegralWidth(property.Property.Type)==0||
            property.Property.Type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T}||
            right?.ConstantValue is not{HasValue:true,Value:byte or short or int or long} constant){
            return false;
        }
        literal=Convert.ToInt64(constant.Value,CultureInfo.InvariantCulture);
        if(property.Property.Type.SpecialType switch{
            SpecialType.System_Byte=>literal is <byte.MinValue or >byte.MaxValue,
            SpecialType.System_Int16=>literal is <short.MinValue or >short.MaxValue,
            SpecialType.System_Int32=>literal is <int.MinValue or >int.MaxValue,
            _=>false
        }){return false;}
        column=property.Property;
        return true;
    }

    private static IOperation? StripWidening(IOperation? operation){
        while(true){
            if(operation is IParenthesizedOperation parentheses){operation=parentheses.Operand;continue;}
            if(operation is IConversionOperation{OperatorMethod:null} conversion&&
                (conversion.Conversion.IsIdentity||
                    (IntegralWidth(conversion.Operand.Type) is >0 and var width&&width<=IntegralWidth(conversion.Type))||
                    (conversion.Operand.Type?.SpecialType==SpecialType.System_Boolean&&
                        conversion.Type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable&&
                        nullable.TypeArguments[0].SpecialType==SpecialType.System_Boolean))){
                operation=conversion.Operand;
                continue;
            }
            return operation;
        }
    }

    private static int IntegralWidth(ITypeSymbol? type){
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){type=nullable.TypeArguments[0];}
        return type?.SpecialType switch{
            SpecialType.System_Byte=>1,
            SpecialType.System_Int16=>2,
            SpecialType.System_Int32=>3,
            SpecialType.System_Int64=>4,
            _=>0
        };
    }
}
