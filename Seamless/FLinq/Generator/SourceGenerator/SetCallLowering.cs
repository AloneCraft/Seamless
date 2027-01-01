using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;

namespace Seamless.FLinq.Generator;

/// <summary>
/// Seamless.Linq.Set の呼び出し(ISet を受けて ISet を返す Where・Select など)を、System.Linq の同じ演算へ下げる。
/// ビュー・関数の本体はこの形で書く(Document/refactoring-designs/20261112-DBアクセスモデル.md の手順3)。
/// <list type="bullet">
/// <item><description>集合の連鎖の先頭に IEnumerable<T> への変換を挟み、以降を System.Linq.Enumerable の演算へ結び付ける。</description></item>
/// <item><description>Set の Select・SelectMany・Join・LeftJoin・RightJoin・GroupJoin と、結果を作る関数を渡す GroupBy は結果の重複を除くので、一意性を証明できないときに下げた後で Distinct() を足す。Where・Union・Intersect・Except・Distinct は System.Linq も同じ結果になる。</description></item>
/// <item><description>ビュー・関数が行の並びを作る System.Linq.Enumerable の静的呼び出し(<see cref="CollectRowCalls"/> の目印)は、同じ演算の拡張呼び出しへ変える。重複は残す。</description></item>
/// <item><description>下げるのは、結果を LINQ の演算が受け取る連鎖だけ。ISet のまま使う箇所(Count プロパティ・ISet の変数へ代入など)は元のまま残す。</description></item>
/// </list>
/// 下げた結果に型の誤りが出たら、何も下げない(呼び出し先の Set のまま動く)。
/// </summary>
internal static class SetCallLowering{
    internal const string AddedDistinctAnnotation="SeamlessPreserveSetUniqueness";
    internal const string RowCallAnnotation="SeamlessViewRowCall";
    private const string SetTypeName="Seamless.Linq.Set";
    private const string SystemEnumerableTypeName="System.Linq.Enumerable";
    private const string SeamlessEnumerableTypeName="Seamless.Linq.Enumerable";
    private const string SqlProjectionTypeName="Seamless.Database.SqlServer.Functions.SqlProjection";

    internal static bool TryLower(MethodDeclarationSyntax method,SemanticModel model,out MethodDeclarationSyntax lowered,out SemanticModel loweredModel){
        lowered=method;loweredModel=model;
        if(!method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(invocation=>IsRowCall(invocation)||IsLowerableSetCall(invocation,model))){return false;}
        var rewritten=(MethodDeclarationSyntax)new Rewriter(model).Visit(method)!;
        if(SyntaxFactory.AreEquivalent(method,rewritten)){return false;}
        var annotation=new SyntaxAnnotation("SeamlessSetLowering");
        var root=method.SyntaxTree.GetRoot();
        var newRoot=root.ReplaceNode(method,rewritten.WithAdditionalAnnotations(annotation));
        var newTree=method.SyntaxTree.WithRootAndOptions(newRoot,method.SyntaxTree.Options);
        var compilation=model.Compilation.ReplaceSyntaxTree(method.SyntaxTree,newTree);
        var newModel=compilation.GetSemanticModel(newTree);
        if(newTree.GetRoot().GetAnnotatedNodes(annotation).OfType<MethodDeclarationSyntax>().SingleOrDefault() is not {} annotated){return false;}
        // 下げた結果が型の誤りになる形(System.Linq が見えない・ISet が要る箇所へ渡る)は下げない。
        if(newModel.GetDiagnostics(annotated.Span).Any(static diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error)){return false;}
        lowered=annotated;loweredModel=newModel;
        return true;
    }

    private static bool IsRowCall(InvocationExpressionSyntax invocation)=>invocation.HasAnnotations(RowCallAnnotation);

    /// <summary>
    /// ビュー・関数の本体で、返す行の並びを作っている System.Linq.Enumerable の静的呼び出しと拡張呼び出しを集める。
    /// 拡張呼び出しも取り込み時に静的な形に固定し、生成先の using で集合演算に変わるのを防ぐ。
    /// 述語・射影の中の集約や副問い合わせは並びの外なので集めない。
    /// </summary>
    internal static void CollectRowCalls(ExpressionSyntax expression,SemanticModel model,HashSet<InvocationExpressionSyntax> calls){
        while(expression is ParenthesizedExpressionSyntax parenthesized){expression=parenthesized.Expression;}
        if(expression is not InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} invocation
            ||model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method){return;}
        var definition=method.ReducedFrom??method;
        var container=definition.ContainingType.ToDisplayString();
        if(container is not (SystemEnumerableTypeName or SetTypeName)||definition.Name is not ("Where" or "Select" or "SelectMany" or "Join" or "LeftJoin"
            or "RightJoin" or "GroupJoin" or "GroupBy" or "Distinct" or "Concat" or "Union" or "Intersect" or "Except" or "JoinPairs")){return;}
        var arguments=invocation.ArgumentList.Arguments;
        if(arguments.Any(static argument=>argument.NameColon is not null)){return;}
        var first=0;
        if(method.ReducedFrom is null&&definition.IsExtensionMethod){
            if(container!=SystemEnumerableTypeName||arguments.Count==0){return;}
            calls.Add(invocation);
            CollectRowCalls(arguments[0].Expression,model,calls);
            first=1;
        }else{
            if(method.ReducedFrom is not null&&container==SystemEnumerableTypeName){calls.Add(invocation);}
            CollectRowCalls(access.Expression,model,calls);
        }
        if(arguments.Count<=first){return;}
        var input=arguments[first].Expression;
        if(definition.Name is "Join" or "LeftJoin" or "RightJoin" or "GroupJoin" or "Concat" or "Union" or "Intersect" or "Except" or "JoinPairs"){
            CollectRowCalls(input,model,calls);
        }else if(definition.Name=="SelectMany"&&input is LambdaExpressionSyntax{ExpressionBody:{} collection}){
            CollectRowCalls(collection,model,calls);
        }
    }

    // 下げた後の入力がもう IEnumerable か。ISet のままなら、拡張呼び出しが Set の演算へ結び付かないように、呼び出し側で IEnumerable への変換を挟む。
    private static bool IsLoweredRows(ExpressionSyntax rows,SemanticModel model){
        while(rows is ParenthesizedExpressionSyntax parenthesized){rows=parenthesized.Expression;}
        return rows is InvocationExpressionSyntax call&&(IsRowCall(call)||IsLowerableSetCall(call,model)||IsNestedSqlProjection(call,model))
            ||model.GetTypeInfo(rows).Type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Collections_Generic_IEnumerable_T};
    }

    private static bool IsSetCall(InvocationExpressionSyntax invocation,SemanticModel model,out IMethodSymbol method){
        method=null!;
        if(model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol symbol||invocation.Expression is not MemberAccessExpressionSyntax){return false;}
        if(symbol.ReducedFrom?.ContainingType.ToDisplayString()!=SetTypeName&&!IsTableCall(symbol)){return false;}
        method=symbol;
        return true;
    }

    // [関係代入] 表の型(Seamless.Database.Table)が自分で持つ Where・Union・Except・Intersect。表へ代入するための演算で、
    // 結果を LINQ が受け取る読み取りの問い合わせでは System.Linq の同じ演算と同じ結果になるので、Set と同じく下げる。
    private static bool IsTableCall(IMethodSymbol method)=>method is{IsStatic:false,ReducedFrom:null,Name:"Where" or "Union" or "Except" or "Intersect"}
        &&method.ContainingType.OriginalDefinition.ContainingNamespace.ToDisplayString()=="Seamless.Database"
        &&method.ContainingType.OriginalDefinition.MetadataName is "Table`2" or "Table`1";

    private static ITypeSymbol ElementType(IMethodSymbol method)=>IsTableCall(method)?method.ContainingType.TypeArguments[method.ContainingType.TypeArguments.Length-1]:method.TypeArguments[0];

    private static bool PreservesLeftJoinPairs(InvocationExpressionSyntax invocation,SemanticModel model)=>
        invocation.Expression is (SimpleNameSyntax{Identifier.ValueText:"LeftJoinPairs"} or
            MemberAccessExpressionSyntax{Name.Identifier.ValueText:"LeftJoinPairs"})
        &&model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method
        &&(method.ReducedFrom??method).ContainingType.ToDisplayString()==SetTypeName;

    internal static bool IsSqlProjection(IMethodSymbol method)=>
        method.Name=="ProjectRows"&&method.ContainingType.ToDisplayString()==SqlProjectionTypeName;

    private static bool IsNestedSqlProjection(InvocationExpressionSyntax node,SemanticModel model){
        if(model.GetSymbolInfo(node).Symbol is not IMethodSymbol projection||!IsSqlProjection(projection)
            ||node.ArgumentList.Arguments.Count!=2
            ||node.ArgumentList.Arguments.Any(static argument=>argument.NameColon is not null)){
            return false;
        }
        SyntaxNode current=node;
        while(current.Parent is ParenthesizedExpressionSyntax wrapper){current=wrapper;}
        return current.Parent is MemberAccessExpressionSyntax consumer&&consumer.Expression==current
            &&consumer.Parent is InvocationExpressionSyntax call&&IsLowerableSetCall(call,model);
    }

    /// <summary>
    /// Set の呼び出しを System.Linq へ下げず、生成コードでも Set の公開メソッドの呼び出しとして残すか(2026-12-06 利用者の決定 A')。
    /// 結果が ISet 型の引数として渡される(例: Set.Recursive の基底・入力)とき、その連鎖の前の段も含めて残す。
    /// System.Linq へ下げると IEnumerable になり、ISet を受け取る引数へ渡せないため。基底・入力は列挙ごとに1回しか読まないので、
    /// FLinq の最適化を受けなくても速さはほとんど変わらない。ラムダの中は残さない(行ごとに集合を計算し直すことになるので、FLINQ007 のまま)。
    /// </summary>
    internal static bool IsKeptAsSetCall(InvocationExpressionSyntax invocation,SemanticModel model){
        if(!IsSetCall(invocation,model,out var method)||IsTableCall(method)){return false;}
        if(invocation.Ancestors().Any(static ancestor=>ancestor is AnonymousFunctionExpressionSyntax)){return false;}
        SyntaxNode current=invocation;
        while(current.Parent is ParenthesizedExpressionSyntax parenthesized){current=parenthesized;}
        // SQL の射影(ProjectRows)は IEnumerable を受け取る形もあり、下の IsLowerableSetCall の決まりで下げて結び付け直すので、残さない。
        if(current.Parent is ArgumentSyntax argument
            &&model.GetOperation(argument) is Microsoft.CodeAnalysis.Operations.IArgumentOperation{Parameter:{Type:INamedTypeSymbol{TypeArguments.Length:1} parameterType,ContainingSymbol:IMethodSymbol callee}}
            &&parameterType.OriginalDefinition.ToDisplayString()=="Seamless.Collections.ISet<T>"
            &&!IsSqlProjection(callee)){
            return true;
        }
        // 連鎖の前の段: 受け取る側の Set の呼び出しを残すなら、こちらも残す。
        return current.Parent is MemberAccessExpressionSyntax access&&access.Expression==current
            &&access.Parent is InvocationExpressionSyntax consumer&&IsKeptAsSetCall(consumer,model);
    }

    // 結果を LINQ の演算(System.Linq・Seamless.Linq.Enumerable・Set)が受け取るか。受け取らない Set の呼び出しは ISet のまま残す。
    private static bool IsLowerableSetCall(InvocationExpressionSyntax invocation,SemanticModel model){
        if(!IsSetCall(invocation,model,out var method)||method.Name is "SelectWindow" or "LeftJoinPairs"){return false;}
        if(IsKeptAsSetCall(invocation,model)){return false;}
        SyntaxNode current=invocation;
        while(current.Parent is ParenthesizedExpressionSyntax parenthesized){current=parenthesized;}
        if(current.Parent is MemberAccessExpressionSyntax access&&access.Expression==current
            &&access.Parent is InvocationExpressionSyntax consumer
            &&model.GetSymbolInfo(consumer).Symbol is IMethodSymbol consumerMethod
            &&(consumerMethod.ReducedFrom??consumerMethod).ContainingType.ToDisplayString() is SystemEnumerableTypeName or SeamlessEnumerableTypeName or SetTypeName){
            // 集合のウィンドウは一意な順位を検証し、射影の後に重複を除く。
            return consumerMethod.Name!="SelectWindow"||consumerMethod.ContainingType.ToDisplayString()!=SetTypeName;
        }
        // 表の型の演算を重ねた連鎖は、外側が下げられるときだけ下げる(表へ代入する連鎖は表の型のまま残す)。
        if(current.Parent is MemberAccessExpressionSyntax tableAccess&&tableAccess.Expression==current
            &&tableAccess.Parent is InvocationExpressionSyntax tableConsumer
            &&model.GetSymbolInfo(tableConsumer).Symbol is IMethodSymbol tableMethod&&IsTableCall(tableMethod)){
            return IsLowerableSetCall(tableConsumer,model);
        }
        // 集合演算や JoinPairs の内側入力は、外側の呼び出しが IEnumerable に下がる場合に連鎖へ含める。
        if(current.Parent is ArgumentSyntax{Parent:ArgumentListSyntax{Parent:InvocationExpressionSyntax setConsumer}} setArgument&&
            IsSetCall(setConsumer,model,out var setMethod)&&
            (setMethod.Name is "Union" or "Intersect" or "Except"||
             setMethod.Name=="JoinPairs"&&(setArgument.NameColon?.Name.Identifier.ValueText=="inner"||
                setArgument.NameColon is null&&setConsumer.ArgumentList.Arguments[0]==setArgument))&&
            IsLowerableSetCall(setConsumer,model)){
            return true;
        }
        // SQL の射影境界は IEnumerable を受け取る過負荷でも、通常読み取りの集合と SQL の多重度を維持する。
        if(current.Parent is ArgumentSyntax projectionArgument
            &&projectionArgument.Parent is ArgumentListSyntax{Parent:InvocationExpressionSyntax projection}
            &&model.GetOperation(projectionArgument) is Microsoft.CodeAnalysis.Operations.IArgumentOperation{Parameter.Ordinal:0}
            &&model.GetSymbolInfo(projection).Symbol is IMethodSymbol{Name:"ProjectRows"} projectionMethod
            &&IsSqlProjection(projectionMethod)){
            return true;
        }
        // IEnumerable<T> として受け取られる(SelectMany の集合を返すラムダの戻り値など)。ISet として使われないので下げてよい。
        return model.GetTypeInfo((ExpressionSyntax)current).ConvertedType is INamedTypeSymbol{TypeArguments.Length:1} converted
            &&converted.OriginalDefinition.ToDisplayString()=="System.Collections.Generic.IEnumerable<T>";
    }

    private sealed class Rewriter(SemanticModel model):CSharpSyntaxRewriter{
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node){
            // 左外部結合は両入力を ISet のまま受け渡し、既存の実装で右入力から列挙する。後段の演算から IEnumerable に下げる。
            if(PreservesLeftJoinPairs(node,model)){return node;}
            var visited=(InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if(!visited.HasAnnotations(PlanSourceLocation.AnnotationKind)){visited=visited.WithAdditionalAnnotations(PlanSourceLocation.Annotation(node));}
            if(IsRowCall(node)&&model.GetSymbolInfo(node).Symbol is IMethodSymbol{ReducedFrom:null} rowMethod&&visited.Expression is MemberAccessExpressionSyntax rowAccess){
                var arguments=visited.ArgumentList.Arguments;
                var input=arguments[0].Expression;
                var source=IsLoweredRows(node.ArgumentList.Arguments[0].Expression,model)?Parenthesize(input):AsEnumerable(input,rowMethod.TypeArguments[0]);
                return visited.WithExpression(rowAccess.WithExpression(source.WithoutTrivia())).WithArgumentList(visited.ArgumentList.WithArguments(arguments.RemoveAt(0)));
            }
            if(IsNestedSqlProjection(node,model)&&model.GetSymbolInfo(node).Symbol is IMethodSymbol projection){
                // 他のビューが集合として読む射影は、射影後の一意性を保ったまま生成パイプラインへ渡す。
                // SQL に行を返す最外層には元の ProjectRows を残し、多重度つきで読めるようにする。
                var rows=visited.ArgumentList.Arguments[0].Expression;
                var selector=visited.ArgumentList.Arguments[1];
                var originalRows=node.ArgumentList.Arguments[0].Expression;
                while(originalRows is ParenthesizedExpressionSyntax parenthesizedRows){originalRows=parenthesizedRows.Expression;}
                var source=originalRows is InvocationExpressionSyntax rowsCall&&IsLowerableSetCall(rowsCall,model)
                    ?Parenthesize(rows):AsEnumerable(rows,projection.TypeArguments[0]);
                var select=SyntaxFactory.InvocationExpression(SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    source,SyntaxFactory.IdentifierName("Select")),SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(selector)));
                return SyntaxFactory.InvocationExpression(SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    select,SyntaxFactory.IdentifierName("Distinct"))).WithAdditionalAnnotations(new SyntaxAnnotation(AddedDistinctAnnotation)).WithTriviaFrom(node);
            }
            if(!IsLowerableSetCall(node,model)||!IsSetCall(node,model,out var method)
                ||visited.Expression is not MemberAccessExpressionSyntax access){
                return visited;
            }
            var originalReceiver=((MemberAccessExpressionSyntax)node.Expression).Expression;
            while(originalReceiver is ParenthesizedExpressionSyntax parenthesized){originalReceiver=parenthesized.Expression;}
            ExpressionSyntax receiver=access.Expression;
            // 受け手が下げた Set の呼び出しなら既に IEnumerable。そうでなければ(表・ビューの集合など)IEnumerable<T> への変換を挟む。
            // AsEnumerable() は式の最適化(AlgebraicRewriter)が冗長として消し、Set の演算へ結び付き直すので使わない。
            if(!(originalReceiver is InvocationExpressionSyntax receiverInvocation
                &&(IsLowerableSetCall(receiverInvocation,model)||IsNestedSqlProjection(receiverInvocation,model)))){
                receiver=AsEnumerable(receiver,ElementType(method));
            }
            ExpressionSyntax lowered=visited.WithExpression(access.WithExpression(receiver));
            if(method.Name=="JoinPairs"){
                // JoinPairs は元の二行の組を返す。元の二集合の一意性により、組に対する Distinct は不要。
                var suffix=node.SpanStart.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
                var left="__pairLeft"+suffix;
                var right="__pairRight"+suffix;
                var pair=SyntaxFactory.ParseExpression($"static ({left},{right})=>({left},{right})");
                lowered=visited.WithExpression(access.WithExpression(receiver).WithName(SyntaxFactory.IdentifierName("Join")))
                    .AddArgumentListArguments(SyntaxFactory.Argument(pair));
            }
            // Set.SelectMany の集合を返すラムダの戻り値なら、外側が結果全体の重複を除くので、内側で除かなくても結果は同じ。
            // 結果を写す演算は重複が出うるので、下げた後に重複を除く。GroupBy は結果を作る関数を渡す形だけ(組そのものはキーで重複しない)。
            var projects=method.Name is "Select" or "SelectMany" or "Join" or "LeftJoin" or "RightJoin" or "GroupJoin"
                ||method.Name=="GroupBy"&&method.Parameters.Any(static parameter=>parameter.Name=="resultSelector");
            if(projects&&!IsCollectionOfSetSelectMany(node,model)&&!PreservesJoinKeys(node,originalReceiver,method,model)){
                lowered=SyntaxFactory.InvocationExpression(SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    lowered,SyntaxFactory.IdentifierName("Distinct"))).WithAdditionalAnnotations(new SyntaxAnnotation(AddedDistinctAnnotation));
            }
            return lowered.WithTriviaFrom(node);
        }

        // .rel の生成した位置指定レコードで、両側の主キーを結果から復元できる場合だけ組の一意性が残る。
        private static bool PreservesJoinKeys(InvocationExpressionSyntax select,ExpressionSyntax source,IMethodSymbol method,SemanticModel model){
            if(method.Name!="Select"||source is not InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Expression:MemberAccessExpressionSyntax left}} join
                ||!IsSetCall(join,model,out var pairs)||pairs.Name!="JoinPairs"
                ||join.ArgumentList.Arguments.Count!=3||join.ArgumentList.Arguments[0].Expression is not MemberAccessExpressionSyntax right
                ||join.ArgumentList.Arguments[1].Expression is not SimpleLambdaExpressionSyntax outer||join.ArgumentList.Arguments[2].Expression is not SimpleLambdaExpressionSyntax inner
                ||select.ArgumentList.Arguments.Count!=1||select.ArgumentList.Arguments[0].Expression is not SimpleLambdaExpressionSyntax{Body:ObjectCreationExpressionSyntax{ArgumentList:{} args} creation} projection
                ||model.GetTypeInfo(creation).Type is not INamedTypeSymbol{IsRecord:true,IsValueType:true,DeclaringSyntaxReferences.Length:1} result
                ||!result.DeclaringSyntaxReferences[0].SyntaxTree.FilePath.EndsWith(".Relational.g.cs",StringComparison.Ordinal)
                ||result.DeclaringSyntaxReferences[0].GetSyntax() is not RecordDeclarationSyntax{ParameterList:{} parameters}||parameters.Parameters.Count!=args.Arguments.Count){return false;}
            var a=new HashSet<string>(StringComparer.Ordinal);
            var b=new HashSet<string>(StringComparer.Ordinal);
            foreach(var argument in args.Arguments){
                if(argument.NameColon is not null||argument.Expression is not MemberAccessExpressionSyntax{Expression:MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax row} side} field
                    ||row.Identifier.ValueText!=projection.Parameter.Identifier.ValueText||!model.GetConversion(field).IsIdentity){return false;}
                var columns=side.Name.Identifier.ValueText switch{"Item1"=>a,"Item2"=>b,_=>null};
                if(columns is null){return false;}
                columns.Add(field.Name.Identifier.ValueText);
            }
            // 等値結合のキーは片方が残れば両側を決定する。変換・演算を含む式には適用しない。
            var x=KeyParts(outer);
            var y=KeyParts(inner);
            if(x.Length!=y.Length){return false;}
            for(var i=0;i<x.Length;i++){
                if(x[i] is not MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax l} lhs||l.Identifier.ValueText!=outer.Parameter.Identifier.ValueText
                    ||y[i] is not MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax r} rhs||r.Identifier.ValueText!=inner.Parameter.Identifier.ValueText
                    ||!model.GetConversion(lhs).IsIdentity||!model.GetConversion(rhs).IsIdentity
                    ||!SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(lhs).Type,model.GetTypeInfo(rhs).Type)){return false;}
                if(a.Contains(lhs.Name.Identifier.ValueText)){b.Add(rhs.Name.Identifier.ValueText);}
                if(b.Contains(rhs.Name.Identifier.ValueText)){a.Add(lhs.Name.Identifier.ValueText);}
            }
            return HasKey(left,a)&&HasKey(right,b);
            static ExpressionSyntax[] KeyParts(SimpleLambdaExpressionSyntax lambda)=>lambda.Body switch{
                TupleExpressionSyntax tuple=>tuple.Arguments.Select(arg=>arg.Expression).ToArray(),
                ExpressionSyntax key=>[key],
                _=>[]
            };
            bool HasKey(MemberAccessExpressionSyntax input,HashSet<string> columns){
                // 任意の ISet は行の識別子が同じでも異なる行を含められる。DB が生成した読取元に限る。
                if(model.GetSymbolInfo(input).Symbol is not IPropertySymbol{ContainingType:{TypeKind:TypeKind.Interface,Name:"IReader"},Type:INamedTypeSymbol{TypeArguments.Length:1} set} property
                    ||property.DeclaringSyntaxReferences.Length!=1||!property.DeclaringSyntaxReferences[0].SyntaxTree.FilePath.EndsWith(".Container.g.cs",StringComparison.Ordinal)
                    ||set.TypeArguments[0] is not INamedTypeSymbol row){return false;}
                var keys=row.GetMembers().OfType<IPropertySymbol>().Where(p=>p.GetAttributes().Any(attr=>attr.AttributeClass?.ToDisplayString()=="Seamless.Database.KeyAttribute")).ToArray();
                return keys.Length>0&&keys.All(key=>columns.Contains(key.Name));
            }
        }
        private static bool IsCollectionOfSetSelectMany(InvocationExpressionSyntax node,SemanticModel model){
            SyntaxNode current=node;
            while(current.Parent is ParenthesizedExpressionSyntax parenthesized){current=parenthesized;}
            return current.Parent is LambdaExpressionSyntax{Body:var body} lambda&&body==current
                &&lambda.Parent is ArgumentSyntax{Parent:ArgumentListSyntax{Parent:InvocationExpressionSyntax outer}}
                &&IsSetCall(outer,model,out var outerMethod)&&outerMethod.Name=="SelectMany";
        }

        private static ExpressionSyntax Parenthesize(ExpressionSyntax expression)=>
            expression is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax or ParenthesizedExpressionSyntax or ThisExpressionSyntax
                ? expression
                : SyntaxFactory.ParenthesizedExpression(expression);

        private static ExpressionSyntax AsEnumerable(ExpressionSyntax receiver,ITypeSymbol element)=>
            SyntaxFactory.ParenthesizedExpression(SyntaxFactory.CastExpression(
                SyntaxFactory.ParseTypeName("global::System.Collections.Generic.IEnumerable<"+element.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)+">"),
                Parenthesize(receiver)));
    }
}
