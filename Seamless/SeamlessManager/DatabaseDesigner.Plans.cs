using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Management;

public static partial class DatabaseDesigner{
    internal const string RelationalCSharpProperty="Relational.GeneratedCSharp";
    internal const string RelationalOptimizedCSharpProperty="Relational.OptimizedCSharp";
    internal const string RelationalOptimizedExpansionProperty="Relational.OptimizedExpansion";
    private static string? ReadRelationalCSharp(QueryMember member){
        if(!member.Member.GetAttributes().Any(attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.RelationalDefinitionAttribute")||
            member.Syntax.Parent is not ExtensionBlockDeclarationSyntax extension){return null;}
        var block=extension.WithMembers(Microsoft.CodeAnalysis.CSharp.SyntaxFactory.SingletonList(member.Syntax));
        var text=block.ReplaceTrivia(block.DescendantTrivia(descendIntoTrivia:true).Where(trivia=>trivia.IsDirective),(_,_)=>default)
            .NormalizeWhitespace(eol:"\n").ToFullString().Trim()+"\n";
        return text.Length<=65536?text:null;
    }
    internal static ExecutionPlanDocument? ReadUnexpandedQueryPlan(Definition definition,string objectId,Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation){
        if(ReadRelationalSourcePlan(definition,objectId) is{} rel){return rel;}
        var query=definition.Kind==DefinitionKind.Database?FindQueryMember(compilation,definition,objectId):null;
        ISymbol? member=query?.Member;
        SyntaxNode? declaration=query?.Syntax;
        if(definition.Kind==DefinitionKind.Query){
            member=RegisteredQueryMember(compilation,definition);
            declaration=member?.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax();
        }
        if(member is null||declaration is null){return null;}
        var body=declaration switch{
            MethodDeclarationSyntax method=>method.Body as SyntaxNode??method.ExpressionBody?.Expression,
            PropertyDeclarationSyntax property=>property.ExpressionBody?.Expression??Getter(property),
            _=>null
        };
        if(body is BlockSyntax{Statements:[ReturnStatementSyntax{Expression:{} expression}]}){body=expression;}
        if(body is null){return null;}
        var model=compilation.GetSemanticModel(declaration.SyntaxTree);
        if(model.GetDiagnostics(body.Span).Any(item=>item.Severity==DiagnosticSeverity.Error)){return null;}
        var nodes=new List<ExecutionPlanNode>();
        var edges=new List<ExecutionPlanEdge>();
        void Add(SyntaxNode source,string label,string kind,string? implementation=null){
            var index=nodes.Count;
            var original="source"+index;
            var previousOriginal=index==0?Array.Empty<string>():["source"+(index-1)];
            var type=source is ExpressionSyntax value?model.GetTypeInfo(value).ConvertedType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat):null;
            var path=source.SyntaxTree.FilePath;
            var properties=new Dictionary<string,string>();if(implementation is not null){properties.Add("Implementation",implementation);}
            properties.Add("Expression",source.ToString());
            var node=new ExecutionPlanNode(original,kind,label,previousOriginal,null,path,source.SpanStart,source.Span.Length,properties){Layer="Original",OutputType=type};
            nodes.Add(node);
            if(index>0){edges.Add(new(previousOriginal[0],original,"OriginalDataFlow"));}
            if(kind=="Constant"){
                var constant="constant"+index;
                nodes.Add(node with{Id=constant,Layer="Selected"});
                edges.Add(new(original,constant,"SourceMapping"));
            }
        }
        var operators=new Stack<(InvocationExpressionSyntax Call,IMethodSymbol Method)>();
        var input=body;
        while(input is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} call&&
            model.GetSymbolInfo(call).Symbol is IMethodSymbol{ReducedFrom:{} method}&&IsPlanOperator(method)){
            if(operators.Count>=64){return null;}
            operators.Push((call,method));
            input=access.Expression;
        }
        if(operators.Count>0){
            Add(input,input.ToString(),"SourceInput");
            foreach(var (call,method) in operators){Add(call,method.Name,"SourceOperator",method.ContainingType.ToDisplayString()+"."+method.Name);}
        }else if(body is ExpressionSyntax value&&(model.GetConstantValue(value).HasValue||value is CollectionExpressionSyntax{Elements.Count:0}||
            value is InvocationExpressionSyntax&&model.GetSymbolInfo(value).Symbol is IMethodSymbol{Name:"Empty",Parameters.Length:0} empty&&
            empty.ContainingType.ToDisplayString()=="Seamless.Linq.Set")){
            Add(body,value is InvocationExpressionSyntax?"空集合":body.ToString(),"Constant");
        }else{
            Add(body,body is ExpressionSyntax single?single.ToString():"C#","SourceBody");
        }
        return new(2,member.ToDisplayString(),"",Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(declaration.ToFullString()))),"",
            nodes.ToArray(),System.Text.Json.JsonSerializer.SerializeToElement(new{})){Edges=edges.ToArray()};

        static SyntaxNode? Getter(PropertyDeclarationSyntax property){
            var getter=property.AccessorList?.Accessors.SingleOrDefault(item=>item.Keyword.ValueText=="get");
            return getter?.Body as SyntaxNode??getter?.ExpressionBody?.Expression;
        }
    }
    internal static ExecutionPlanDocument? ReadRelationalSourcePlan(Definition definition,string objectId){
        if(definition.Kind!=DefinitionKind.Database){return null;}
        var (target,file,declaration)=ReadRelationalDeclarations(definition).FirstOrDefault(item=>item.Object.Id==objectId);
        if(target?.SourceDeclaration is not{} location){return null;}
        var source=declaration.Body.Source.Span;
        var nodes=new List<ExecutionPlanNode>{
            new("rel:0","SourceInput",file.Text.Substring(source.Start,source.Length),[],null,file.Path,source.Start,source.Length,new()){Layer="Original"}
        };
        var edges=new List<ExecutionPlanEdge>();
        foreach(var step in declaration.Body.Steps){
            var id="rel:"+nodes.Count;
            var input=nodes[^1].Id;
            var label=step.GetType().Name["Relational".Length..];
            nodes.Add(new(id,"SourceOperator",label,[input],null,file.Path,step.Span.Start,step.Span.Length,new()){Layer="Original"});
            edges.Add(new(input,id,"OriginalDataFlow"));
        }
        return new(2,target.Id,"",Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.Text.Substring(location.Start,location.Length)))),
            Convert.ToHexString(SHA256.HashData([])),nodes.ToArray(),ManagementJson.Element<object?>(null)){Edges=edges.ToArray()};
    }
    private static bool IsPlanOperator(IMethodSymbol method)=>method.ContainingType.ToDisplayString() is "System.Linq.Enumerable" or "Seamless.Linq.Set" or "Seamless.Linq.Enumerable";

    public static QueryPlanSelection SelectQueryPlans(Definition definition,string objectId,IReadOnlyList<ExecutionPlanDocument> plans)=>
        SelectQueryPlans(definition,objectId,plans,null,null);

    internal static QueryPlanSelection SelectQueryPlans(Definition definition,string objectId,IReadOnlyList<ExecutionPlanDocument> plans,Microsoft.CodeAnalysis.CSharp.CSharpCompilation? generated,ExecutionPlanDocument? relationalSource,ISymbol? exactMember=null){
        var compilation=generated??Compilation(definition);
        IMethodSymbol? method;
        if(definition.Kind==DefinitionKind.Query){
            if(objectId!=definition.Id&&objectId!=definition.EntryMember){throw new ManagementException("NotFound","問い合わせがありません。");}
            var member=RegisteredQueryMember(compilation,definition);
            method=member as IMethodSymbol??(member as IPropertySymbol)?.GetMethod;
        }else{
            if(exactMember is not null){
                method=exactMember as IMethodSymbol??(exactMember as IPropertySymbol)?.GetMethod;
            }else if(FindQueryMember(compilation,definition,objectId) is{} query){
                if(query.Kind is not ("View" or "ScalarFunction" or "TableFunction")){throw new ManagementException("InvalidRequest","実行計画の対象にはビュー・関数・クエリを指定してください。");}
                method=query.Member as IMethodSymbol??(query.Member as IPropertySymbol)?.GetMethod;
                if(relationalSource is not null&&ReadRelationalCSharp(query) is{} code){relationalSource.Nodes[0].Properties.Add(RelationalCSharpProperty,code);}
            }else{
                var item=Objects(definition).SingleOrDefault(item=>item.Id==objectId)??throw new ManagementException("NotFound","問い合わせがありません。");
                if(item.Kind is not ("View" or "ScalarFunction" or "TableFunction" or "StoredProcedure")){throw new ManagementException("InvalidRequest","実行計画の対象にはビュー・関数・クエリを指定してください。");}
                var members=Owner(Container(compilation,definition),item.Schema).GetMembers(item.Name);
                if(members.Length>1){throw new ManagementException("Unsupported","実行計画の対象メンバーが複数あります。オーバーロードを区別できる宣言を指定してください。");}
                var member=members.SingleOrDefault();
                method=member as IMethodSymbol;
                if(member is IPropertySymbol property){method=property.GetMethod;}
            }
        }
        if(method is null){return new(objectId,[],[],"対象メソッドと元ソースの対応を取得できません。");}
        var methods=new Dictionary<string,string>(StringComparer.Ordinal);
        var callSites=new HashSet<(string Method,ExecutionPlanCallSite Site)>();
        var pending=new Queue<IMethodSymbol>();pending.Enqueue(method);
        var visited=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        string? originIssue=null;
        while(pending.TryDequeue(out var current)){
            current=(current.ReducedFrom??current).OriginalDefinition;
            if(!visited.Add(current)){continue;}
            foreach(var reference in current.DeclaringSyntaxReferences){
                var syntax=reference.GetSyntax();
                methods.TryAdd(current.ToDisplayString(),Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(syntax.ToFullString()))));
                var semantic=compilation.GetSemanticModel(syntax.SyntaxTree);
                // 定義されただけのデリゲートやローカル関数を、対象の実参照へ混ぜない。
                var nodes=syntax.DescendantNodesAndSelf(node=>node==syntax||PlanTraversableBody(node,semantic));
                foreach(var node in nodes){
                    if(node is InvocationExpressionSyntax invocation){
                        var info=semantic.GetSymbolInfo(invocation);
                        if(info.Symbol is IMethodSymbol called&&called.DeclaringSyntaxReferences.Length>0){
                            var target=(called.ReducedFrom??called).OriginalDefinition;
                            callSites.Add((target.ToDisplayString(),new(invocation.SyntaxTree.FilePath.Replace('\\','/'),invocation.SpanStart,invocation.Span.Length,current.ToDisplayString())));
                            pending.Enqueue(called);
                        }
                        else if(info.CandidateSymbols.OfType<IMethodSymbol>().Skip(1).Any()){originIssue="呼び出し先のオーバーロードが未確定のため、一部の元ソースとの対応を取得できません。";}
                    }
                    if(node is ExpressionSyntax expression&&semantic.GetOperation(expression) is IPropertyReferenceOperation property){
                        if(property.Parent is INameOfOperation){continue;}
                        if(property.Parent is ISimpleAssignmentOperation assignment&&assignment.Target==property){continue;}
                        if(property.Property.GetMethod is {DeclaringSyntaxReferences.Length:>0} getter){pending.Enqueue(getter);}
                    }
                }
            }
        }
        var selected=plans.Where(plan=>plan.StandaloneView&&plan.MethodKey==method.ToDisplayString()&&
            methods.TryGetValue(plan.MethodKey,out var hash)&&hash==plan.SourceHash).ToList();
        foreach(var group in plans.Where(plan=>!plan.StandaloneView&&methods.TryGetValue(plan.MethodKey,out var hash)&&hash==plan.SourceHash).GroupBy(plan=>(plan.MethodKey,plan.SourceHash))){
            foreach(var plan in group.Where(plan=>plan.CallSite is not null)){
                var site=plan.CallSite!;
                var path=ResolvePlanSourcePath(definition.Source,site.Path);
                if(path is not null&&callSites.Contains((plan.MethodKey,site with{Path=path}))){selected.Add(plan);}
            }
            var legacy=group.Where(plan=>plan.CallSite is null).ToArray();
            if(legacy.Length==0){continue;}
            if(legacy.Length==1&&group.Count()==1){
                selected.Add(legacy[0]);originIssue="呼び出し位置が未収集の計画を含みます。対象への対応はメソッド単位です。";
            }else{originIssue="呼び出し位置が未収集のため、同じメソッドの複数計画を対象へ一意に対応付けできません。";}
        }
        string? reason=originIssue;
        if(selected.Count==0&&reason is null){reason="この対象に対応するFLinq展開計画がありません。定数を返す処理などは生成対象外です。対応するLINQ演算を含む場合は、ソース版とSDKでのビルド・取り込み・明示適用を確認してください。";}
        return new(objectId,methods.Keys.ToArray(),selected.ToArray(),reason);
    }
    private static IMethodSymbol? PlanTargetMethod(IEnumerable<IMethodSymbol> candidates){
        var methods=candidates.Take(2).ToArray();
        if(methods.Length>1){throw new ManagementException("Unsupported","実行計画の対象メソッドが複数あります。オーバーロードを区別できる宣言を指定してください。");}
        return methods.SingleOrDefault();
    }
    private static bool PlanTraversableBody(SyntaxNode node,SemanticModel semantic){
        if(node is LocalFunctionStatementSyntax){return false;}
        if(node is not AnonymousFunctionExpressionSyntax lambda){return true;}
        if(lambda.Parent is not ArgumentSyntax argument||argument.Expression!=lambda||argument.Parent?.Parent is not InvocationExpressionSyntax invocation){return false;}
        if(semantic.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method){
            // ビュー・関数の本体の受け手(生成される IReader)は、生成器を動かさない設計器のコンパイルでは型が決まらない。
            // 受け手の型が決まらない呼び出しは、名前が LINQ の演算ならラムダの中もたどる。
            return invocation.Expression is MemberAccessExpressionSyntax{Name.Identifier.ValueText:var name}
                &&semantic.GetTypeInfo(((MemberAccessExpressionSyntax)invocation.Expression).Expression).Type is null or IErrorTypeSymbol
                &&typeof(System.Linq.Enumerable).GetMethods().Any(item=>item.Name==name);
        }
        method=method.ReducedFrom??method;
        var owner=method.ContainingType.ToDisplayString();
        if(owner is "System.Linq.Enumerable" or "Seamless.Linq.Enumerable" or "Seamless.Linq.Set"){return true;}
        return owner is "Seamless.Database.DatabaseContainer" or "Seamless.Database.DatabaseSchema"
            &&method.Name is "StoredProcedure";
    }
}
