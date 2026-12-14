using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;
namespace Seamless.Management;
public static partial class DatabaseDesigner{
    internal const string DisplayBody="CSharp.DisplayBody",DisplayInput="CSharp.Input",DisplayGenerated="CSharp.RelationalGeneration";
    internal const string DisplayStart="CSharp.Start",DisplayLength="CSharp.Length";
    // この投影は応答だけに付ける。実行用構文木と記録済みの計画は変更しない。
    internal static QueryPlanSelection ExpandQueryDisplay(Definition database,Definition query,string objectId,
        CSharpCompilation compilation,CSharpCompilation schema,string assembly,ExecutionPlanDocument[] recorded,
        QueryPlanSelection selection,string? input=null){
        var container=Container(schema,database);
        var members=QueryMembers(schema,container,Schemas(database,container));
        var entry=query.Kind==DefinitionKind.Query?RegisteredQueryMember(compilation,query):members.SingleOrDefault(item=>item.Path==objectId)?.Member;
        if(entry?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MemberDeclarationSyntax declaration||
            QueryBody(declaration) is not{} body){return selection;}
        var model=compilation.GetSemanticModel(body.SyntaxTree);
        if(model.GetDiagnostics(body.Span).Any(d=>d.Severity==DiagnosticSeverity.Error)){return selection;}
        var state=new DisplayExpansion(schema,assembly,members,declaration);
        state.Stack.Add(entry);
        var expanded=new DisplayRewriter(state,model).Visit(body)!;
        if(state.Targets.Count==0&&state.Issues==0){return selection;}
        var formatted=state.Mark(declaration.ReplaceNode(body,expanded),body,entry.Name,"SourceBody").WithoutLeadingTrivia().NormalizeWhitespace(eol:"\n");
        var text=formatted.ToFullString();
        var nodes=new List<ExecutionPlanNode>();
        var edges=new List<ExecutionPlanEdge>();
        foreach(var node in formatted.GetAnnotatedNodes(DisplayExpansion.Tag).Reverse()){
            var id=DisplayExpansion.Id(node);
            var (source,label,kind)=state.Nodes[id];
            var inputs=node.DescendantNodes(child=>child==node||!child.HasAnnotations(DisplayExpansion.Tag))
                .Where(child=>child.HasAnnotations(DisplayExpansion.Tag)).Select(DisplayExpansion.Id).ToArray();
            foreach(var child in inputs){edges.Add(new(child,id,"OriginalDataFlow"));}
            var local=source.SyntaxTree==body.SyntaxTree&&declaration.Span.Contains(source.Span);
            nodes.Add(new(id,kind,label,inputs,null,local?source.SyntaxTree.FilePath:null,local?source.SpanStart:0,local?source.Span.Length:0,
                new(){[DisplayStart]=node.SpanStart.ToString(),[DisplayLength]=node.Span.Length.ToString()}){Layer="Original"});
        }
        var properties=nodes[0].Properties;
        properties[DisplayBody]=text;
        if(input is not null){properties[DisplayInput]=input;}
        var generated=state.Targets.Select(ReadRelationalCSharp).OfType<string>().ToArray();
        if(generated.Length>0){properties[DisplayGenerated]=string.Join("\n",generated);}
        var methods=selection.Methods.ToHashSet(StringComparer.Ordinal);
        var plans=selection.Plans.ToList();
        foreach(var target in state.Targets){
            var selected=SelectQueryPlans(database,target.Path,recorded,schema,null,target.Member);
            methods.UnionWith(selected.Methods);
            plans.AddRange(selected.Plans);
        }
        var original=selection.UnexpandedSourcePlan??ReadUnexpandedQueryPlan(query,objectId,compilation);
        if(original is null){return selection;}
        return selection with{Methods=methods.ToArray(),Plans=plans.Distinct().ToArray(),UnavailableReason=null,
            UnexpandedSourcePlan=original with{Nodes=nodes.ToArray(),Edges=edges.ToArray()}};
    }
    private static CSharpSyntaxNode? QueryBody(MemberDeclarationSyntax declaration){
        if(declaration is MethodDeclarationSyntax method){return method.Body as CSharpSyntaxNode??method.ExpressionBody?.Expression;}
        if(declaration is not PropertyDeclarationSyntax property){return null;}
        var getter=property.AccessorList?.Accessors.FirstOrDefault(accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
        return property.ExpressionBody?.Expression as CSharpSyntaxNode??getter?.Body as CSharpSyntaxNode??getter?.ExpressionBody?.Expression;
    }
    private sealed class DisplayExpansion(CSharpCompilation schema,string assembly,QueryMember[] members,MemberDeclarationSyntax root){
        internal const string Tag="QueryDisplay";
        internal readonly CSharpCompilation Schema=schema;
        internal readonly string Assembly=assembly;
        internal readonly ILookup<string,QueryMember> Members=members.ToLookup(item=>item.Member.GetDocumentationCommentId()??"",StringComparer.Ordinal);
        internal readonly HashSet<ISymbol> Stack=new(SymbolEqualityComparer.Default);
        internal readonly HashSet<QueryMember> Targets=[];
        internal readonly Dictionary<string,(SyntaxNode Source,string Label,string Kind)> Nodes=[];
        internal readonly HashSet<string> Names=root.DescendantTokens().Where(t=>t.IsKind(SyntaxKind.IdentifierToken)).Select(t=>t.ValueText).ToHashSet(StringComparer.Ordinal);
        internal int Issues,Size;
        internal static string Id(SyntaxNode node)=>node.GetAnnotations(Tag).Single().Data!;
        internal T Mark<T>(T node,SyntaxNode source,string label,string kind) where T:SyntaxNode{
            var id="expanded:"+this.Nodes.Count;
            this.Nodes.Add(id,(source,label,kind));
            return node.WithAdditionalAnnotations(new SyntaxAnnotation(Tag,id));
        }
    }
    private sealed class DisplayRewriter(DisplayExpansion state,SemanticModel model):CSharpSyntaxRewriter{
        private readonly Dictionary<ISymbol,string> names=new(SymbolEqualityComparer.Default);
        private string Bind(ISymbol symbol){
            var name=symbol.Name;
            for(var i=1;!state.Names.Add(name);i++){name=symbol.Name+"_"+i;}
            if(SyntaxFacts.GetKeywordKind(name)!=SyntaxKind.None){name="@"+name;}
            this.names[symbol]=name;
            return name;
        }
        public override SyntaxToken VisitToken(SyntaxToken token){
            if(!token.IsKind(SyntaxKind.IdentifierToken)||this.names.Count==0||token.Parent is not{} parent){return token;}
            var symbol=parent is IdentifierNameSyntax name?model.GetSymbolInfo(name).Symbol:model.GetDeclaredSymbol(parent);
            return symbol is not null&&this.names.TryGetValue(symbol,out var replacement)
                ?SyntaxFactory.Identifier(token.LeadingTrivia,replacement,token.TrailingTrivia):token;
        }
        public override SyntaxNode? VisitAnonymousObjectMemberDeclarator(AnonymousObjectMemberDeclaratorSyntax node){
            var result=(AnonymousObjectMemberDeclaratorSyntax)base.VisitAnonymousObjectMemberDeclarator(node)!;
            return node.NameEquals is null&&node.Expression is IdentifierNameSyntax name&&result.Expression.ToString()!=name.ToString()
                ?result.WithNameEquals(NameEquals(name)):result;
        }
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node){
            if(model.GetOperation(node) is INameOfOperation name){return this.names.Count==0?node:LiteralExpression(SyntaxKind.StringLiteralExpression,SyntaxFactory.Literal((string)name.ConstantValue.Value!));}
            var result=(InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if(model.GetSymbolInfo(node).Symbol is not IMethodSymbol method){return result;}
            if(IsPlanOperator(method.ReducedFrom??method)){return state.Mark(result,node,method.Name,"SourceOperator");}
            return result.Expression is MemberAccessExpressionSyntax access?
                this.Expand(node,result,method.ReducedFrom??method,access.Expression):result;
        }
        public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node){
            var result=(MemberAccessExpressionSyntax)base.VisitMemberAccessExpression(node)!;
            if(model.GetSymbolInfo(node).Symbol is not IPropertySymbol property){return result;}
            if(property.ContainingType.IsExtension){return this.Expand(node,result,property,result.Expression);}
            return SetElement(property.Type) is null?result:state.Mark(result,node,property.Name,"SourceInput");
        }
        private ExpressionSyntax Expand(ExpressionSyntax source,ExpressionSyntax call,ISymbol symbol,ExpressionSyntax receiver){
            if(!symbol.ContainingType.IsExtension||symbol.ContainingAssembly is not{} owner||
                !SymbolEqualityComparer.Default.Equals(owner,state.Schema.Assembly)&&owner.Name!=state.Assembly){return call;}
            ExpressionSyntax Issue(string reason){
                state.Issues++;
                return state.Mark(call.WithLeadingTrivia(Comment("/* "+reason+" */ ")),source,symbol.Name+"（"+reason+"）","SourceBody");
            }
            if(symbol.OriginalDefinition.GetDocumentationCommentId() is not{} key||state.Members[key].Take(2).ToArray() is not [var target]){
                return Issue("対象の宣言を一意に特定できません");
            }
            if(state.Stack.Contains(target.Member)){return Issue("再帰参照");}
            if(state.Stack.Count>=24||(state.Size+=target.Syntax.Span.Length)>131072){return Issue("表示用の展開上限");}
            if(QueryBody(target.Syntax) is not{} body||target.Member.ContainingType.ExtensionParameter is not{} reader){return Issue("本体の記録なし");}
            var semantic=state.Schema.GetSemanticModel(body.SyntaxTree);
            if(semantic.GetDiagnostics(body.Span).Any(d=>d.Severity==DiagnosticSeverity.Error)){return Issue("本体の型を解決できません");}
            var parameters=new List<IParameterSymbol>{reader};
            var actuals=new List<ArgumentSyntax>{Argument(receiver)};
            if(target.Member is IMethodSymbol method){
                if(source is not InvocationExpressionSyntax original||call is not InvocationExpressionSyntax rewritten||method.IsAsync||
                    method.Parameters.Length!=original.ArgumentList.Arguments.Count||method.Parameters.Length>15||
                    method.Parameters.Any(p=>p.RefKind!=RefKind.None||p.IsParams)){return Issue("引数または戻り値の展開に未対応");}
                for(var i=0;i<method.Parameters.Length;i++){
                    if(model.GetOperation(original.ArgumentList.Arguments[i]) is not IArgumentOperation{Parameter:{} parameter}||
                        method.Parameters.FirstOrDefault(p=>p.Name==parameter.Name) is not{} formal){return Issue("引数の束縛を取得できません");}
                    parameters.Add(formal);
                    actuals.Add(rewritten.ArgumentList.Arguments[i].WithNameColon(null));
                }
            }
            var nested=new DisplayRewriter(state,semantic);
            // 読み取り口を先頭で一回だけ使い、引数と戻り値に変換のないビューは式のまま示せる。
            var single=body switch{
                ExpressionSyntax expression=>expression,
                BlockSyntax{Statements:[ReturnStatementSyntax{Expression:{} expression}]}=>expression,
                _=>null
            };
            var direct=target.Member is IPropertySymbol property&&source is MemberAccessExpressionSyntax{Expression:IdentifierNameSyntax root}&&
                model.GetSymbolInfo(root).Symbol is IParameterSymbol{RefKind:RefKind.None} argument&&
                argument.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)==reader.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)&&
                single is not null&&SymbolEqualityComparer.Default.Equals(semantic.GetTypeInfo(single).Type,property.Type)&&
                single.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Where(name=>name.Identifier.ValueText==reader.Name&&
                    SymbolEqualityComparer.Default.Equals(semantic.GetSymbolInfo(name).Symbol,reader)).Take(2).ToArray() is [var use]&&
                use.SpanStart==single.SpanStart&&use.Parent is MemberAccessExpressionSyntax;
            if(direct){nested.names.Add(reader,receiver.ToString());body=single!;}
            var names=direct?[]:parameters.Select(nested.Bind).ToArray();
            foreach(var node in body.DescendantNodesAndSelf()){
                var declared=semantic.GetDeclaredSymbol(node);
                if(declared is ILocalSymbol or IRangeVariableSymbol or IParameterSymbol or IMethodSymbol{MethodKind:MethodKind.LocalFunction}){
                    nested.Bind(declared);
                }
            }
            state.Targets.Add(target);
            state.Stack.Add(target.Member);
            var rewrittenBody=(CSharpSyntaxNode)nested.Visit(body)!;
            state.Stack.Remove(target.Member);
            if(direct){
                return state.Mark(ParenthesizedExpression((ExpressionSyntax)rewrittenBody).WithTriviaFrom(call),source,target.Path,"SourceBody");
            }
            // 実引数を呼び出し順に一度ずつ評価し、戻り値も宣言型に変換する表示専用のラムダ。
            var returns=target.Member is IMethodSymbol function?function.ReturnType:((IPropertySymbol)target.Member).Type;
            var types=parameters.Select(parameter=>parameter.Type).Append(returns).Select(type=>type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            var signature=ParseTypeName("global::System.Func<"+string.Join(",",types)+">");
            var lambda=ParenthesizedLambdaExpression(ParameterList(SeparatedList(names.Select(name=>SyntaxFactory.Parameter(SyntaxFactory.Identifier(name))))),rewrittenBody);
            var bound=InvocationExpression(ParenthesizedExpression(CastExpression(signature,ParenthesizedExpression(lambda))),ArgumentList(SeparatedList(actuals)));
            return state.Mark(bound.WithTriviaFrom(call),source,target.Path,"SourceBody");
        }
    }
}
