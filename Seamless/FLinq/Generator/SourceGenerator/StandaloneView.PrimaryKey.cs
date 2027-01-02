using System.Collections.Immutable;
using System.Globalization;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.FLinq.Generator;

public sealed partial class FLinqIncrementalGenerator{
    private const string SQL比較器の型名="Seamless.Database.SqlServer.Functions.SqlCompare";
    private const string SQL投影の型名="Seamless.Database.SqlServer.Functions.SqlProjection";
    private const string SQL結合キーの型名="Seamless.Database.SqlServer.Functions.SqlJoinKey";

    private static 取り込み表の主キー探索の証明? 取り込み表の主キー探索を証明する(InvocationExpressionSyntax 結合の呼び出し,SemanticModel 意味モデル){
        if(結合の呼び出し.ArgumentList.Arguments is not {Count:4} arguments||
            意味モデル.GetSymbolInfo(結合の呼び出し).Symbol is not IMethodSymbol{Name:"Join",TypeArguments.Length:4} method||
            (method.ReducedFrom??method).ContainingType.ToDisplayString()!="System.Linq.Enumerable"||
            意味モデル.GetSymbolInfo(WithoutParentheses(arguments[0].Expression)).Symbol is not IPropertySymbol{
                ContainingType.TypeKind:TypeKind.Interface,
                Type:INamedTypeSymbol{TypeArguments.Length:1} set}||
            set.OriginalDefinition.ToDisplayString()!="Seamless.Collections.ISet<T>"||
            set.TypeArguments[0] is not INamedTypeSymbol row||
            WithoutParentheses(arguments[2].Expression) is not SimpleLambdaExpressionSyntax{Body:ExpressionSyntax body} selector||
            意味モデル.GetDeclaredSymbol(selector.Parameter) is not IParameterSymbol parameter||
            意味モデル.Compilation.GetTypeByMetadataName("Seamless.Transactions.Collections.ReadOnlyTransactionCollection`2") is not {} collection||
            collection.GetMembers("SupportsCanonicalPrimaryKeyLookup").Length==0){
            return null;
        }
        var joinType=method.TypeArguments[2];
        var lifted=joinType is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T};
        var valueType=lifted?((INamedTypeSymbol)joinType).TypeArguments[0]:joinType;
        var inner=意味モデル.GetOperation(body);
        string key;
        IPropertySymbol? singleColumn=null;
        取り込み表の結合キー成分[]? keyParts=null;
        if(値を保つ型変換を除く(inner) is IPropertyReferenceOperation{Instance:IParameterReferenceOperation instance} access&&
            SymbolEqualityComparer.Default.Equals(instance.Parameter,parameter)){
            // Nullable への持ち上げは等値性を保つ。整数幅が違う場合は復元に範囲検査が必要になる。
            singleColumn=access.Property;
            if(整数型の幅を取得する(valueType)==0||!SymbolEqualityComparer.Default.Equals(valueType,singleColumn.Type)||
                !取り込み表のキーを証明する(row,new(StringComparer.Ordinal){{singleColumn.Name,(singleColumn,0)}},意味モデル.Compilation,default,out key,out _,out _)){
                return null;
            }
        }else if(!複合結合の主キー探索を証明する(row,parameter,inner,joinType,意味モデル,arguments[1].Expression,out key,out keyParts)){
            return null;
        }
        string? 判断の起点=null;
        var 記録器=意味モデル.Compilation.GetTypeByMetadataName("Seamless.Execution.QueryProfiler");
        if(記録器?.GetMembers("RecordImportedJoinDecision").Length is >0){
            using var SHA256指紋=global::System.Security.Cryptography.SHA256.Create();
            var 参照元=FormattableString.Invariant($"{意味モデル.SyntaxTree.FilePath}\n{結合の呼び出し.SpanStart}\n{結合の呼び出し.Span.Length}");
            判断の起点=Convert.ToBase64String(SHA256指紋.ComputeHash(Encoding.UTF8.GetBytes(参照元)));
        }
        var 方式比較=意味モデル.Compilation.GetTypeByMetadataName("Seamless.Execution.ImportedJoinComparison");
        var 演算IDの契約=記録器?.GetMembers("RecordImportedJoinDecision").OfType<IMethodSymbol>()
            .Any(メソッド=>メソッド.Parameters.Length==3&&メソッド.Parameters[2].Type.SpecialType==SpecialType.System_Int32)==true
            &&collection.GetMembers("RecordImportedJoinRoute").OfType<IMethodSymbol>()
                .Any(メソッド=>メソッド.Parameters.Length==4&&メソッド.Parameters[3].Type.SpecialType==SpecialType.System_Int32);
        var 保存列一覧=row.GetMembers().OfType<IPropertySymbol>().Where(メンバー=>
            宣言した表の保存列か(メンバー,意味モデル.Compilation)).ToArray();
        var 常駐モデル=valueType.SpecialType==SpecialType.System_Int32&&保存列一覧.Length==2
            &&保存列一覧.All(メンバー=>メンバー.Type.SpecialType==SpecialType.System_Int32&&メンバー.GetAttributes().All(static 属性=>
                属性.AttributeClass?.ToDisplayString()!="Seamless.Database.ComputedColumnAttribute"))
            &&方式比較?.GetMembers("IsResidentModelRequested").Length is >0
            &&collection.GetMembers("SelectResidentModelHash").OfType<IMethodSymbol>()
                .Any(メソッド=>メソッド.Parameters.Length==4&&メソッド.Parameters[2].Type.SpecialType==SpecialType.System_Boolean);
        string? 整数キー列=null;
        if(singleColumn is not null&&valueType.SpecialType==SpecialType.System_Int32&&row.IsValueType
            &&方式比較?.GetMembers("IsReservedInt32HashRequested").Length is >0&&collection.GetMembers("TryReserveImportedInt32Hash").Length!=0){
            整数キー列=singleColumn.Name;
        }
        return new(主キー探索の集合型名(collection,key,row),key,lifted,
            collection.GetMembers("HasRowsForPrimaryKeyLookup").Length!=0,判断の起点,
            方式比較?.GetMembers("IsPrimaryKeyEnabled").Length is >0,
            方式比較?.GetMembers("SelectRoute").Length is >0&&collection.GetMembers("ImportedJoinPin")
                .OfType<IMethodSymbol>().Any(メソッド=>メソッド.Parameters.Length==2),
            collection.GetMembers("SelectImportedJoinRoute").Length!=0,演算IDの契約,
            方式比較?.GetMembers("IsReservedHashRequested").Length is >0&&collection.GetMembers("TryReserveImportedHash").Length!=0,
            常駐モデル,方式比較?.GetMembers("RecordLookupBuildComplete").Length is >0,整数キー列,
            collection.GetMembers("SelectResidentModelHash").OfType<IMethodSymbol>().Any(メソッド=>メソッド.Parameters.Length==6),
            方式比較?.GetMembers("RecordLookupBuildComplete").OfType<IMethodSymbol>()
                .Any(メソッド=>メソッド.Parameters.Length==2&&メソッド.Parameters[1].RefKind==RefKind.In)==true,
            keyParts,方式比較?.GetMembers("TrySelectTypedCompositeProbe").Length is >0,
            collection.GetMembers("TryReserveCalibratedTypedHash").Length!=0&&collection.GetMembers("SelectImportedJoinRoute").OfType<IMethodSymbol>()
                .Any(候補メソッド=>候補メソッド.Parameters.Length==4&&候補メソッド.Parameters[3].Type.SpecialType==SpecialType.System_Boolean)){
            組からキーを読む=keyParts is not null&&joinType.SpecialType!=SpecialType.System_Object
        };
    }

    private static bool 複合結合の主キー探索を証明する(INamedTypeSymbol 行の型,IParameterSymbol 行の仮引数,IOperation? 内側入力,ITypeSymbol 結合型,SemanticModel 意味モデル,
        ExpressionSyntax 外側のキー選択子,out string キー,out 取り込み表の結合キー成分[]? キー成分){
        キー=null!;
        キー成分=null;
        var sql=結合型.SpecialType==SpecialType.System_Object;
        if(!行の型.IsUnmanagedType||
            WithoutParentheses(外側のキー選択子) is not SimpleLambdaExpressionSyntax{Body:ExpressionSyntax outerBody} outerLambda||
            意味モデル.GetDeclaredSymbol(outerLambda.Parameter) is not IParameterSymbol outerParameter||
            !結合キーの成分を読み取る(内側入力,結合型,out var buildParts)||
            !結合キーの成分を読み取る(意味モデル.GetOperation(outerBody),結合型,out var probeParts)||
            buildParts.Length!=probeParts.Length){
            return false;
        }
        var bindings=new Dictionary<string,(IPropertySymbol Column,long Value)>(StringComparer.Ordinal);
        var probeColumns=new IPropertySymbol?[probeParts.Length];
        for(var index=0;index<buildParts.Length;index++){
            var build=sql?SQL結合キーのボックス化を除く(buildParts[index]):buildParts[index];
            var probe=sql?SQL結合キーのボックス化を除く(probeParts[index]):probeParts[index];
            if(!sql&&(build is not IPropertyReferenceOperation||probe is not IPropertyReferenceOperation||
                !SymbolEqualityComparer.Default.Equals(build.Type,probe.Type))){return false;}
            if(値を保つ型変換を除く(build) is not IPropertyReferenceOperation{Instance:IParameterReferenceOperation instance} access||
                !SymbolEqualityComparer.Default.Equals(instance.Parameter,行の仮引数)||
                整数型の幅を取得する(access.Property.Type)==0||
                !SymbolEqualityComparer.Default.Equals(NULL許容を除いた整数型を取得する(build.Type),access.Property.Type)||
                !SymbolEqualityComparer.Default.Equals(NULL許容を除いた整数型を取得する(probe.Type),access.Property.Type)||
                bindings.ContainsKey(access.Property.Name)){
                return false;
            }
            bindings.Add(access.Property.Name,(access.Property,index));
            if(値を保つ型変換を除く(probe) is IPropertyReferenceOperation{Instance:IParameterReferenceOperation probeInstance} probeAccess&&
                SymbolEqualityComparer.Default.Equals(probeInstance.Parameter,outerParameter)&&
                SymbolEqualityComparer.Default.Equals(NULL許容を除いた整数型を取得する(probeAccess.Property.Type),access.Property.Type)&&
                IsStoredImportedColumn(probeAccess.Property,意味モデル.Compilation,default)){
                probeColumns[index]=probeAccess.Property;
            }else if(!sql){return false;}
        }
        if(!取り込み表のキーを証明する(行の型,bindings,意味モデル.Compilation,default,out キー,out var キーが非管理型か,out var members)||!キーが非管理型か){
            return false;
        }
        // 条件式の列順から、生成された主キーコンストラクターの宣言順に戻す。
        キー成分=new 取り込み表の結合キー成分[members.Length];
        for(var index=0;index<members.Length;index++){
            var (column,partIndex)=bindings[members[index]];
            var probeColumn=probeColumns[(int)partIndex];
            キー成分[index]=new((int)partIndex,column.Type.ToDisplayString(完全修飾形式),probeColumn?.Name,
                probeColumn?.Type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T});
        }
        return true;
    }

    private static bool 結合キーの成分を読み取る(IOperation? 式,ITypeSymbol 結合型,out ImmutableArray<IOperation> 成分一覧){
        // 匿名型も生成時はタプルになる。要素の変換や式全体の型変換を含む場合は対象にしない。
        if(結合型.SpecialType!=SpecialType.System_Object){
            成分一覧=[];
            if(式 is ITupleOperation tuple&&結合型 is INamedTypeSymbol{IsTupleType:true} type){
                // タプルの要素名は等値性に関係しない。暗黙の数値変換も認めない。
                if(type.TupleElements.Length!=tuple.Elements.Length){return false;}
                for(var i=0;i<tuple.Elements.Length;i++){
                    if(!SymbolEqualityComparer.Default.Equals(type.TupleElements[i].Type,tuple.Elements[i].Type)){return false;}
                }
                成分一覧=tuple.Elements;
            }else if(式 is IAnonymousObjectCreationOperation anonymous&&SymbolEqualityComparer.Default.Equals(anonymous.Type,結合型)&&
                anonymous.Initializers.All(static item=>item is ISimpleAssignmentOperation)){
                成分一覧=anonymous.Initializers.Select(static item=>((ISimpleAssignmentOperation)item).Value).ToImmutableArray();
            }
            return 成分一覧.Length>1;
        }
        if(値を保つ型変換を除く(式) is IInvocationOperation call&&call.TargetMethod.Name=="Of"&&
            call.TargetMethod.ContainingType.ToDisplayString()==SQL結合キーの型名&&
            call.TargetMethod.ContainingType.GetMembers("ReadPart").Length!=0&&
            call.Arguments.Length==1&&call.Arguments[0].Value is IArrayCreationOperation{Initializer:{ElementValues:var values}}&&values.Length>1){
            成分一覧=values;
            return true;
        }
        成分一覧=[];
        return false;
    }

    private static IOperation SQL結合キーのボックス化を除く(IOperation 値)=>
        値 is IConversionOperation{IsImplicit:true,OperatorMethod:null,Type.SpecialType:SpecialType.System_Object} boxing?boxing.Operand:値;

    private static ITypeSymbol? NULL許容を除いた整数型を取得する(ITypeSymbol? 型)=>
        型 is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable?nullable.TypeArguments[0]:型;

    private static bool 単独クエリの主キー探索を書き出す(IMethodSymbol 対象クエリ,IParameterSymbol 読取元,Compilation コンパイル,
        string 本文,string? 論理段階の式,CancellationToken 取消トークン,out string 書き換えた本文){
        書き換えた本文=本文;
        if(対象クエリ.AssociatedSymbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(取消トークン)
                is not PropertyDeclarationSyntax{ExpressionBody.Expression:InvocationExpressionSyntax projection}||
            projection.ArgumentList.Arguments.Count!=2||
            projection.ArgumentList.Arguments[0].Expression is not InvocationExpressionSyntax{
                Expression:MemberAccessExpressionSyntax{Expression:MemberAccessExpressionSyntax table}} where||
            where.ArgumentList.Arguments.Count!=1||
            where.ArgumentList.Arguments[0].Expression is not SimpleLambdaExpressionSyntax{Body:ExpressionSyntax predicate} lambda||
            projection.FirstAncestorOrSelf<ExtensionBlockDeclarationSyntax>()?.ParameterList?.Parameters is not{Count:1} receiver){
            return false;
        }
        var model=コンパイル.GetSemanticModel(projection.SyntaxTree);
        if(model.GetSymbolInfo(projection,取消トークン).Symbol is not IMethodSymbol projectMethod||
            !SetCallLowering.IsSqlProjection(projectMethod)&&!行を残す射影か(projectMethod)||
            model.GetSymbolInfo(where,取消トークン).Symbol is not IMethodSymbol{Name:"Where"} whereMethod||
            whereMethod.ContainingType.ToDisplayString()!="Seamless.Linq.Set"||
            model.GetSymbolInfo(table,取消トークン).Symbol is not IPropertySymbol{
                ContainingType.TypeKind:TypeKind.Interface,Type:INamedTypeSymbol{TypeArguments.Length:1} tableType} tableMember||
            tableType.OriginalDefinition.ToDisplayString()!="Seamless.Collections.ISet<T>"||
            tableType.TypeArguments[0] is not INamedTypeSymbol row||
            tableMember.ContainingType.GetMembers("Database").OfType<IPropertySymbol>().FirstOrDefault()?.Type.ContainingType?
                .GetTypeMembers("__IReadOnlyQueryReader").FirstOrDefault() is not{} snapshotReader||
            model.GetDeclaredSymbol(lambda.Parameter,取消トークン) is not IParameterSymbol rowParameter||
            !単独クエリのキー候補を読み取る(model.GetOperation(predicate,取消トークン),rowParameter,取消トークン,out var alternatives)||
            !取り込み表のキーを証明する(row,alternatives[0],コンパイル,取消トークン,out var keyType,out _,out var members)){
            return false;
        }
        var lookupType=コンパイル.GetTypeByMetadataName("Seamless.Transactions.Collections.ReadOnlyTransactionCollection`2");
        if(lookupType?.GetMembers("SupportsCanonicalPrimaryKeyLookup").Length is not >0){return false;}

        // 生成済みの表参照だけを使い、どちらの経路でも表の取得は一度にする。
        ExpressionSyntax root=table;
        while(root is MemberAccessExpressionSyntax member){
            if(model.GetSymbolInfo(member,取消トークン).Symbol is not IPropertySymbol{ContainingType.TypeKind:TypeKind.Interface}){
                return false;
            }
            root=member.Expression;
        }
        if(root is not IdentifierNameSyntax name||name.Identifier.ValueText!=receiver[0].Identifier.ValueText){return false;}
        var source=table.ReplaceNode(root,SyntaxFactory.IdentifierName(読取元.Name)).WithoutTrivia();
        if(SyntaxFactory.ParseStatement("{\n"+本文+"\n}",options:projection.SyntaxTree.Options as CSharpParseOptions)
                is not BlockSyntax{Statements.Count:2} generated||
            generated.Statements[0] is not LocalDeclarationStatementSyntax{Declaration.Variables.Count:1} rows||
            generated.Statements[1] is not ReturnStatementSyntax{Expression:{} output}){
            return false;
        }
        InvocationExpressionSyntax? call;
        ExpressionSyntax input;
        if(行を残す射影か(projectMethod)){
            // Enumerable.Select の射影は展開した列挙子の中へ溶けるので、型を完全な名前で書いた論理段階の式から射影を取り出す。
            if(WithoutParentheses(output) is not IdentifierNameSyntax result||result.Identifier.ValueText!=rows.Declaration.Variables[0].Identifier.ValueText||
                論理段階の式 is null||
                WithoutParentheses(SyntaxFactory.ParseExpression(論理段階の式,options:projection.SyntaxTree.Options)) is not InvocationExpressionSyntax{
                    Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Select",Expression:var filteredRows},ArgumentList.Arguments:{Count:1} selector}||
                WithoutParentheses(filteredRows) is not InvocationExpressionSyntax{
                    Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Where"},ArgumentList.Arguments.Count:1}){
                return false;
            }
            var types=string.Join(",",projectMethod.TypeArguments.Select(static type=>type.ToDisplayString(完全修飾形式)));
            call=(InvocationExpressionSyntax)SyntaxFactory.ParseExpression($"global::System.Linq.Enumerable.Select<{types}>(rows,{selector[0]})",options:projection.SyntaxTree.Options);
            input=call.ArgumentList.Arguments[0].Expression;
        }else{
            call=WithoutParentheses(output) as InvocationExpressionSyntax;
            if(call is not{ArgumentList.Arguments.Count:2}||call.Expression.ToString()!="global::"+SQL投影の型名+".ProjectRows"||
                call.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax projected||
                projected.Identifier.ValueText!=rows.Declaration.Variables[0].Identifier.ValueText){
                return false;
            }
            input=projected;
        }
        var sourceTokens=source.DescendantTokens().Select(static token=>token.ValueText).ToArray();
        var tableReads=rows.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Where(member=>member.DescendantTokens().Select(static token=>token.ValueText).SequenceEqual(sourceTokens))
            .Take(2).ToArray();
        if(tableReads.Length!=1){return false;}
        var original=generated.ReplaceNode(tableReads[0],SyntaxFactory.IdentifierName("__primaryKeyRows").WithTriviaFrom(tableReads[0]));
        var lookup=call.ReplaceNode(input,SyntaxFactory.ParseExpression("__LookupPrimaryKey(__keyedRows)"));
        var rowType=row.ToDisplayString(完全修飾形式);
        var collection=主キー探索の集合型名(lookupType,keyType,row);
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
        書き換えた本文=$$"""
            var __primaryKeyRows={{source}};
            if({{読取元.Name}} is {{snapshotReader.ToDisplayString(完全修飾形式)}}{HasReadOnlySnapshot:true}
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

    // System.Linq.Enumerable.Select のうち、行だけを受け取る形(行番号を受け取る形は主キーで引くと番号が変わる)。
    private static bool 行を残す射影か(IMethodSymbol 射影)=>
        (射影.ReducedFrom??射影) is{Name:"Select",TypeParameters.Length:2,Parameters:{Length:2} parameters} definition&&
        definition.ContainingType.ToDisplayString()=="System.Linq.Enumerable"&&
        parameters[1].Type is INamedTypeSymbol{TypeArguments.Length:2};

    private static ExpressionSyntax WithoutParentheses(ExpressionSyntax expression){
        while(expression is ParenthesizedExpressionSyntax parentheses){expression=parentheses.Expression;}
        return expression;
    }

    private static bool 単独クエリのキー候補を読み取る(IOperation? 述語,IParameterSymbol 行の型,CancellationToken 取消トークン,
        out List<Dictionary<string,(IPropertySymbol Column,long Value)>> 選択肢一覧){
        選択肢一覧=[];
        // 普通の C# の条件と、前に取り込んだビューの「(NULL を含む条件)==true」のどちらも読む。
        var filter=値を保つ型変換を除く(述語);
        if(filter is IBinaryOperation{OperatorKind:BinaryOperatorKind.Equals,OperatorMethod:null} test&&
            値を保つ型変換を除く(test.RightOperand)?.ConstantValue is{HasValue:true,Value:true}){
            filter=値を保つ型変換を除く(test.LeftOperand);
        }
        if(filter is null){return false;}
        // または(|、||)は候補を分け、かつ(&、&&)は1つの候補の中で主キーの列をすべて決める。
        foreach(var alternative in 単独クエリの述語を展開する(filter,BinaryOperatorKind.Or,BinaryOperatorKind.ConditionalOr)){
            取消トークン.ThrowIfCancellationRequested();
            var bindings=new Dictionary<string,(IPropertySymbol Column,long Value)>(StringComparer.Ordinal);
            foreach(var conjunct in 単独クエリの述語を展開する(alternative,BinaryOperatorKind.And,BinaryOperatorKind.ConditionalAnd)){
                if(!SQL整数の等値比較を読み取る(conjunct,行の型,out var column,out var literal)||
                    bindings.ContainsKey(column.Name)){
                    return false;
                }
                bindings.Add(column.Name,(column,literal));
            }
            選択肢一覧.Add(bindings);
        }
        return 選択肢一覧.Count>0;
    }

    private static IEnumerable<IOperation> 単独クエリの述語を展開する(IOperation 式,BinaryOperatorKind 二項演算子,BinaryOperatorKind 短絡する演算子){
        var pending=new Stack<IOperation>();
        pending.Push(式);
        while(pending.Count!=0){
            var next=pending.Pop();
            if(値を保つ型変換を除く(next) is IBinaryOperation{OperatorMethod:null} binary&&(binary.OperatorKind==二項演算子||binary.OperatorKind==短絡する演算子)){
                pending.Push(binary.RightOperand);
                pending.Push(binary.LeftOperand);
            }else{
                yield return next;
            }
        }
    }

    // 主キーで引く読み取り集合の型名。キーの型は DB の生成器があとで作ることがあるので、名前の文字列で組み立てる。
    private static string 主キー探索の集合型名(INamedTypeSymbol 集合の型,string キーの型名,INamedTypeSymbol 行の型)=>
        "global::"+集合の型.ContainingNamespace.ToDisplayString()+"."+集合の型.Name+"<"+キーの型名+", "+行の型.ToDisplayString(完全修飾形式)+">";

    private static bool 取り込み表のキーを証明する(INamedTypeSymbol 行の型,Dictionary<string,(IPropertySymbol Column,long Value)> 列の束縛,
        Compilation コンパイル,CancellationToken 取消トークン,out string キーの型名,out bool キーが非管理型か,out string[] メンバー一覧){
        if(宣言した表のキーを証明する(行の型,列の束縛,コンパイル,out キーの型名,out キーが非管理型か,out メンバー一覧)){return true;}
        キーの型名=null!;
        キーが非管理型か=false;
        if(!生成済みのキーを証明する(行の型,列の束縛,コンパイル,取消トークン,out var キー,out メンバー一覧)){return false;}
        キーの型名=キー.ToDisplayString(完全修飾形式);
        キーが非管理型か=キー.IsUnmanagedType;
        return true;
    }

    // [主キー/宣言の形] <根>.Tables(または Relations)[.<スキーマ>] の partial struct に [Key] を付けた表。
    // キーの型 <根>.Keys[.<スキーマ>].@<行型名> とその構築子(引数は [Key] を書いた順)は DB の生成器が作る。
    // 生成物に頼らず宣言から主キー探索の形を決める。
    private static bool 宣言した表のキーを証明する(INamedTypeSymbol 行の型,Dictionary<string,(IPropertySymbol Column,long Value)> 列の束縛,
        Compilation コンパイル,out string キーの型名,out bool キーが非管理型か,out string[] メンバー一覧){
        キーの型名=null!;
        キーが非管理型か=false;
        メンバー一覧=[];
        if(!宣言した表の根を探す(行の型,コンパイル,out var root,out var schema)){return false;}
        var keys=行の型.GetMembers().OfType<IPropertySymbol>().Where(static property=>!property.IsStatic&&
            property.GetAttributes().Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.KeyAttribute")).ToArray();
        if(keys.Length==0||keys.Length!=列の束縛.Count||keys.Any(key=>!key.IsPartialDefinition||
            key.GetAttributes().Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ComputedColumnAttribute")||
            !列の束縛.TryGetValue(key.Name,out var binding)||!SymbolEqualityComparer.Default.Equals(binding.Column,key))){
            return false;
        }
        キーの型名="global::"+(root.Length==0?"":root+".")+"Keys"+schema+".@"+行の型.Name;
        キーが非管理型か=keys.All(static key=>key.Type.IsUnmanagedType);
        メンバー一覧=keys.Select(static key=>key.Name).ToArray();
        return true;
    }

    // 行型が <根>.Tables(または Relations)[.<スキーマ>] の partial struct で、<根> に DatabaseGenerator の目印があれば、その根とスキーマの道筋を返す。
    private static bool 宣言した表の根を探す(INamedTypeSymbol 行の型,Compilation コンパイル,out string 根,out string スキーマ){
        根=string.Empty;
        スキーマ=string.Empty;
        if(行の型.TypeKind!=TypeKind.Struct||行の型.ContainingType is not null||行の型.Arity!=0||
            !行の型.DeclaringSyntaxReferences.Any(static reference=>reference.GetSyntax() is StructDeclarationSyntax declaration&&
                declaration.Modifiers.Any(static modifier=>modifier.IsKind(SyntaxKind.PartialKeyword)))){
            return false;
        }
        var parts=(行の型.ContainingNamespace.IsGlobalNamespace?"":行の型.ContainingNamespace.ToDisplayString()).Split('.');
        for(var index=0;index<parts.Length;index++){
            if(parts[index] is not("Tables" or "Relations")){continue;}
            var candidate=string.Join(".",parts.Take(index));
            if(コンパイル.GetTypeByMetadataName((candidate.Length==0?"":candidate+".")+"DatabaseGenerator") is null){continue;}
            根=candidate;
            スキーマ=string.Concat(parts.Skip(index+1).Select(static part=>"."+part));
            return true;
        }
        return false;
    }

    // [列/宣言の形] 宣言した表の partial のデータ列。読み出しは DB の生成器が作る保存領域の読み出しだけなので、保存された列として扱う。
    // 生成された実装が見えるかどうかは、この生成器が DB の生成器の出力を含めて解析しているかで変わるので、どちらでも認める。
    private static bool 宣言した表の保存列か(IPropertySymbol 列,Compilation コンパイル)=>
        !列.IsStatic&&(列.IsPartialDefinition||列.PartialDefinitionPart is not null)&&列.ContainingType is{} 行の型&&宣言した表の根を探す(行の型,コンパイル,out _,out _)&&
        !列.GetAttributes().Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ComputedColumnAttribute");

    private static bool 生成済みのキーを証明する(INamedTypeSymbol 行の型,Dictionary<string,(IPropertySymbol Column,long Value)> 列の束縛,
        Compilation コンパイル,CancellationToken 取消トークン,out INamedTypeSymbol キー,out string[] メンバー一覧){
        キー=null!;
        メンバー一覧=[];
        var record=行の型.AllInterfaces.FirstOrDefault(static item=>
            item.OriginalDefinition.ToDisplayString()=="Seamless.Collections.IRecord<TKey>");
        if(record?.TypeArguments[0] is not INamedTypeSymbol{TypeKind:TypeKind.Struct} rowKey){return false;}
        var storedKey=行の型.GetMembers("Key").OfType<IPropertySymbol>().FirstOrDefault(property=>
            SymbolEqualityComparer.Default.Equals(property.Type,rowKey)&&
            GetStandalonePropertyRead(property,コンパイル,取消トークン) is IFieldReferenceOperation{Instance:IInstanceReferenceOperation});
        if(storedKey is null||GetStandalonePropertyRead(storedKey,コンパイル,取消トークン) is not IFieldReferenceOperation storage){return false;}
        foreach(var (column,_) in 列の束縛.Values){
            var attributes=column.GetAttributes();
            if(!attributes.Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.KeyAttribute")||
                attributes.Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ComputedColumnAttribute")||
                GetStandalonePropertyRead(column,コンパイル,取消トークン) is not IPropertyReferenceOperation{
                    Instance:IFieldReferenceOperation{Instance:IInstanceReferenceOperation} keyStorage} keyColumn||
                !SymbolEqualityComparer.Default.Equals(storage.Field,keyStorage.Field)||
                !SymbolEqualityComparer.Default.Equals(keyColumn.Property.ContainingType,rowKey)||
                keyColumn.Property.Name!=column.Name||
                !IsFieldRead(GetStandalonePropertyRead(keyColumn.Property,コンパイル,取消トークン))){
                return false;
            }
        }
        foreach(var constructor in rowKey.InstanceConstructors){
            if(constructor.DeclaredAccessibility!=Accessibility.Public||constructor.Parameters.Length!=列の束縛.Count){continue;}
            foreach(var attribute in constructor.GetAttributes()){
                if(attribute.AttributeClass?.ToDisplayString()!="Seamless.Database.GeneratedRecordConstructorAttribute"||
                    attribute.ConstructorArguments.Length!=1||
                    attribute.ConstructorArguments[0] is not{Kind:TypedConstantKind.Array} names||names.Values.Length!=列の束縛.Count){
                    continue;
                }
                var ordered=new List<string>(列の束縛.Count);
                var seen=new HashSet<string>(StringComparer.Ordinal);
                for(var index=0;index<names.Values.Length;index++){
                    if(names.Values[index].Value is not string member||
                        !列の束縛.TryGetValue(member,out var binding)||!seen.Add(member)||
                        !SymbolEqualityComparer.Default.Equals(binding.Column.Type,constructor.Parameters[index].Type)){
                        break;
                    }
                    ordered.Add(member);
                }
                if(ordered.Count==列の束縛.Count){
                    キー=rowKey;
                    メンバー一覧=ordered.ToArray();
                    return true;
                }
            }
        }
        return false;
    }

    private static bool SQL整数の等値比較を読み取る(IOperation? 述語,IParameterSymbol 行の型,out IPropertySymbol 列,out long リテラル){
        列=null!;
        リテラル=0;
        IOperation? left;
        IOperation? right;
        if(値を保つ型変換を除く(述語) is IBinaryOperation{OperatorKind:BinaryOperatorKind.Equals,OperatorMethod:null} plain){
            left=値を保つ型変換を除く(plain.LeftOperand);
            right=値を保つ型変換を除く(plain.RightOperand);
        }else if(値を保つ型変換を除く(述語) is IInvocationOperation{TargetMethod.Name:"Equal",Arguments.Length:1} equal&&
            equal.TargetMethod.ContainingType.ToDisplayString()==SQL比較器の型名&&
            値を保つ型変換を除く(equal.Arguments[0].Value) is IInvocationOperation{
                TargetMethod:{Name:"Compare",TypeArguments.Length:1},Arguments.Length:2} compare&&
            compare.TargetMethod.ContainingType.ToDisplayString()==SQL比較器の型名&&
            整数型の幅を取得する(compare.TargetMethod.TypeArguments[0])!=0){
            left=値を保つ型変換を除く(compare.Arguments[0].Value);
            right=値を保つ型変換を除く(compare.Arguments[1].Value);
        }else{
            return false;
        }
        if(left?.ConstantValue.HasValue==true){(left,right)=(right,left);}
        if(left is not IPropertyReferenceOperation{Instance:IParameterReferenceOperation source} property||
            !SymbolEqualityComparer.Default.Equals(行の型,source.Parameter)||
            整数型の幅を取得する(property.Property.Type)==0||
            property.Property.Type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T}||
            right?.ConstantValue is not{HasValue:true,Value:byte or short or int or long} constant){
            return false;
        }
        リテラル=Convert.ToInt64(constant.Value,CultureInfo.InvariantCulture);
        if(property.Property.Type.SpecialType switch{
            SpecialType.System_Byte=>リテラル is <byte.MinValue or >byte.MaxValue,
            SpecialType.System_Int16=>リテラル is <short.MinValue or >short.MaxValue,
            SpecialType.System_Int32=>リテラル is <int.MinValue or >int.MaxValue,
            _=>false
        }){return false;}
        列=property.Property;
        return true;
    }

    private static IOperation? 値を保つ型変換を除く(IOperation? 演算){
        while(true){
            if(演算 is IParenthesizedOperation parentheses){演算=parentheses.Operand;continue;}
            if(演算 is IConversionOperation{OperatorMethod:null} conversion&&
                (conversion.Conversion.IsIdentity||
                    (整数型の幅を取得する(conversion.Operand.Type) is >0 and var width&&width<=整数型の幅を取得する(conversion.Type))||
                    (conversion.Operand.Type?.SpecialType==SpecialType.System_Boolean&&
                        conversion.Type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable&&
                        nullable.TypeArguments[0].SpecialType==SpecialType.System_Boolean))){
                演算=conversion.Operand;
                continue;
            }
            return 演算;
        }
    }

    private static int 整数型の幅を取得する(ITypeSymbol? type){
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
