using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Seamless.Management.Server;

namespace Seamless.Management.Components;

internal sealed class VisualQueryGraph{
    internal sealed record Node(int Id,int Depth,string Label,string Code,string? Type,TextSpan Span,int? Scope,bool IsScope,bool Editable,string? Method);
    internal sealed record Edge(int From,int To,string Port,TextSpan? Target);
    internal sealed record Edit(int Start,int Length,string Text);
    internal sealed record Column(string Name,string Type);
    internal sealed record Table(string Path,string RowType,Column[] Keys);

    internal List<Node> Nodes{get;}=[];
    internal List<Edge> Edges{get;}=[];
    internal IReadOnlyList<Table> Tables{get;}=[];
    private readonly Dictionary<int,ExpressionSyntax> expressions=[];
    private readonly Dictionary<ISymbol,Node> bindings=new(SymbolEqualityComparer.Default);
    private readonly Dictionary<(int? Scope,string Code),List<Node>> calls=[];
    private readonly SemanticModel model;
    private readonly int offset;

    internal VisualQueryGraph(コード補完範囲 range,string body){
        this.offset=range.開始;
        var snapshot=new SourceEditor().Apply(range.ソース,new(range.ソース.Hash(),range.パス,range.開始,range.長さ,body));
        var compilation=new RuntimeCompiler().CompileSchemaForEditing(snapshot);
        var tree=compilation.SyntaxTrees.Single(tree=>tree.FilePath==range.パス);
        this.model=compilation.GetSemanticModel(tree);
        var reader=tree.GetRoot().DescendantNodes().OfType<ParameterSyntax>()
            .FirstOrDefault(parameter=>parameter.Identifier.ValueText=="q"&&parameter.Span.End<=this.offset);
        if(reader is not null&&this.model.GetDeclaredSymbol(reader) is IParameterSymbol symbol){
            this.Tables=ReadTables(symbol.Type,"q",new(SymbolEqualityComparer.Default)).OrderBy(table=>table.Path,StringComparer.Ordinal).ToArray();
        }
        this.Visit(tree.GetRoot(),null,0,null,new(this.offset,body.Length));
    }

    internal VisualQueryGraph(SemanticModel model,TextSpan body){
        this.model=model;
        this.offset=body.Start;
        this.Visit(model.SyntaxTree.GetRoot(),null,0,null,body);
    }

    private void Visit(SyntaxNode syntax,Node? consumer,int depth,int? scope,TextSpan body){
        if(!syntax.FullSpan.IntersectsWith(body)){return;}
        if(!body.Contains(syntax.Span)){
            foreach(var child in syntax.ChildNodes()){this.Visit(child,consumer,depth,scope,body);}
            return;
        }
        if(syntax is VariableDeclaratorSyntax variable&&variable.Initializer is{} initializer){
            var binding=this.Add(depth,"一時変数 "+variable.Identifier.Text,variable.Identifier.Text,null,variable.Span,scope,false,false);
            if(this.model.GetDeclaredSymbol(variable) is{} symbol){this.bindings[symbol]=binding;}
            this.Visit(initializer.Value,binding,depth+1,scope,body);
            return;
        }
        if(syntax is ReturnStatementSyntax{Expression:{} result}&&consumer is null){
            var output=this.Add(depth,"結果","return",this.Type(result),result.Span,scope,false,false);
            this.Visit(result,output,depth+1,scope,body);
            return;
        }
        if(syntax is IdentifierNameSyntax identifier&&this.model.GetSymbolInfo(identifier).Symbol is{} reference&&this.bindings.TryGetValue(reference,out var declared)){
            var use=consumer??this.Add(depth,"結果",identifier.ToString(),this.Type(identifier),identifier.Span,scope,false,false);
            this.Edges.Add(new(declared.Id,use.Id,this.Port(syntax),this.Relative(syntax.Span)));
            this.expressions.TryAdd(declared.Id,identifier);
            return;
        }
        if(syntax is ExpressionSyntax expression){
            var isScope=expression is LambdaExpressionSyntax or QueryExpressionSyntax;
            var editable=expression is not LambdaExpressionSyntax;
            var existing=expression is InvocationExpressionSyntax call?this.SharedCall(call,scope):null;
            var method=expression is InvocationExpressionSyntax?this.model.GetSymbolInfo(expression).Symbol as IMethodSymbol:null;
            var node=existing??this.Add(depth,this.Label(expression),expression.ToString(),this.Type(expression),expression.Span,scope,isScope,editable,
                (method?.ReducedFrom??method)?.ToDisplayString());
            if(consumer is not null){this.Edges.Add(new(node.Id,consumer.Id,this.Port(syntax),editable?this.Relative(syntax.Span):null));}
            if(existing is not null){return;}
            this.expressions.Add(node.Id,expression);
            if(expression is InvocationExpressionSyntax){
                var key=(scope,node.Code);
                if(!this.calls.TryGetValue(key,out var list)){this.calls.Add(key,list=[]);}
                list.Add(node);
            }
            if(isScope){scope=node.Id;}
            if(expression is LambdaExpressionSyntax lambda){
                IEnumerable<ParameterSyntax> parameters=lambda switch{
                    SimpleLambdaExpressionSyntax simple=>[simple.Parameter],
                    ParenthesizedLambdaExpressionSyntax parenthesized=>parenthesized.ParameterList.Parameters,
                    _=>[]
                };
                foreach(var parameter in parameters){
                    var symbol=this.model.GetDeclaredSymbol(parameter);
                    if(symbol is null){continue;}
                    this.bindings[symbol]=this.Add(depth+2,"引数 "+parameter.Identifier.Text,parameter.Identifier.Text,
                        symbol.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),parameter.Span,scope,false,false);
                }
                this.Visit(lambda.Body,node,depth+1,scope,body);
                return;
            }
            if(expression is MemberAccessExpressionSyntax access){
                if(this.model.GetSymbolInfo(access.Expression).Symbol is not (INamespaceOrTypeSymbol or IAliasSymbol)){
                    this.Visit(access.Expression,node,depth+1,scope,body);
                }
                return;
            }
            if(expression is InvocationExpressionSyntax invocation){
                if(invocation.Expression is MemberAccessExpressionSyntax member&&
                    this.model.GetSymbolInfo(member.Expression).Symbol is not (INamespaceOrTypeSymbol or IAliasSymbol)){
                    this.Visit(member.Expression,node,depth+1,scope,body);
                }
                foreach(var argument in invocation.ArgumentList.Arguments){this.Visit(argument.Expression,node,depth+1,scope,body);}
                return;
            }
            consumer=node;
            depth++;
        }else if(syntax is QueryClauseSyntax or SelectOrGroupClauseSyntax or QueryContinuationSyntax){
            var node=this.Add(depth,syntax.GetFirstToken().Text,syntax.ToString(),null,syntax.Span,scope,false,false);
            if(consumer is not null){this.Edges.Add(new(node.Id,consumer.Id,this.Port(syntax),null));}
            consumer=node;
            depth++;
        }
        foreach(var child in syntax.ChildNodes()){this.Visit(child,consumer,depth,scope,body);}
    }

    private static IEnumerable<Table> ReadTables(ITypeSymbol type,string prefix,HashSet<ITypeSymbol> ancestors){
        if(!ancestors.Add(type)){yield break;}
        foreach(var property in type.GetMembers().OfType<IPropertySymbol>().Where(property=>!property.IsStatic&&!property.IsIndexer&&property.DeclaredAccessibility==Accessibility.Public)){
            var path=prefix+".@"+property.Name;
            var sequence=property.Type.AllInterfaces.FirstOrDefault(item=>item.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T);
            if(sequence?.TypeArguments[0] is{} row){
                var keys=row.GetMembers().OfType<IPropertySymbol>()
                    .Where(key=>!key.IsStatic&&!key.IsIndexer&&key.DeclaredAccessibility==Accessibility.Public)
                    .Select(key=>new Column(key.Name,key.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))).ToArray();
                yield return new(path,row.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),keys);
            }else if(property.Type.TypeKind==TypeKind.Interface&&SymbolEqualityComparer.Default.Equals(type.ContainingType,property.Type.ContainingType)){
                foreach(var table in ReadTables(property.Type,path,ancestors)){yield return table;}
            }
        }
        ancestors.Remove(type);
    }

    private Node? SharedCall(InvocationExpressionSyntax call,int? scope){
        if(!this.calls.TryGetValue((scope,call.ToString()),out var candidates)||call.DescendantNodes().Any(node=>node is LambdaExpressionSyntax)){return null;}
        var parts=call.DescendantNodesAndSelf().OfType<ExpressionSyntax>().ToArray();
        return candidates.FirstOrDefault(node=>this.expressions[node.Id].DescendantNodesAndSelf().OfType<ExpressionSyntax>()
            .Zip(parts).All(pair=>SymbolEqualityComparer.Default.Equals(this.model.GetSymbolInfo(pair.First).Symbol,this.model.GetSymbolInfo(pair.Second).Symbol)));
    }

    internal Edit? Rewire(int source,TextSpan target){
        if(!this.expressions.TryGetValue(source,out var expression)){return null;}
        var span=new TextSpan(target.Start+this.offset,target.Length);
        if(this.model.SyntaxTree.GetRoot().FindNode(span,getInnermostNodeForTie:true) is not ExpressionSyntax destination||
            destination.Span!=span||span.OverlapsWith(expression.Span)){return null;}
        if(expression.DescendantNodes().Any(node=>node is LambdaExpressionSyntax or QueryExpressionSyntax)||
            destination.DescendantTrivia().Any(trivia=>trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)||trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))){return null;}
        foreach(var name in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()){
            var symbol=this.model.GetSymbolInfo(name).Symbol;
            if(symbol is (ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or IMethodSymbol{MethodKind:MethodKind.LocalFunction})&&
                !this.model.LookupSymbols(span.Start,name:name.Identifier.ValueText).Any(visible=>SymbolEqualityComparer.Default.Equals(visible,symbol))){return null;}
        }
        if(this.model.GetSymbolInfo(expression).Symbol is{} original&&
            !SymbolEqualityComparer.Default.Equals(original,this.model.GetSpeculativeSymbolInfo(span.Start,expression,SpeculativeBindingOption.BindAsExpression).Symbol)){
            return null;
        }
        var replacement=expression is IdentifierNameSyntax or LiteralExpressionSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax
            ?expression.ToString():"("+expression+")";
        return new(target.Start,target.Length,replacement);
    }
    internal bool CanConnect(int node)=>this.expressions.ContainsKey(node);

    private Node Add(int depth,string label,string code,string? type,TextSpan span,int? scope,bool isScope,bool editable,string? method=null){
        var node=new Node(this.Nodes.Count,depth,label,code,type,this.Relative(span),scope,isScope,editable,method);
        this.Nodes.Add(node);
        return node;
    }
    private TextSpan Relative(TextSpan span)=>new(span.Start-this.offset,span.Length);
    private string? Type(ExpressionSyntax expression)=>this.model.GetTypeInfo(expression).Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
    private string Label(ExpressionSyntax expression)=>expression switch{
        InvocationExpressionSyntax call when this.model.GetSymbolInfo(call).Symbol is IMethodSymbol method=>method.Name,
        BinaryExpressionSyntax binary=>binary.OperatorToken.Text,
        PrefixUnaryExpressionSyntax unary=>unary.OperatorToken.Text,
        LambdaExpressionSyntax=>"ラムダ",
        QueryExpressionSyntax=>"クエリ式",
        LiteralExpressionSyntax=>"定数",
        MemberAccessExpressionSyntax member=>member.Name.Identifier.Text,
        IdentifierNameSyntax identifier=>identifier.Identifier.Text,
        _=>expression.Kind().ToString()
    };
    private string Port(SyntaxNode syntax)=>syntax.Parent switch{
        ArgumentSyntax argument=>this.ArgumentPort(argument),
        BinaryExpressionSyntax binary when binary.Right==syntax&&binary.IsKind(SyntaxKind.LogicalAndExpression)=>"右（左が真の場合）",
        BinaryExpressionSyntax binary when binary.Right==syntax&&binary.IsKind(SyntaxKind.LogicalOrExpression)=>"右（左が偽の場合）",
        BinaryExpressionSyntax binary=>binary.Left==syntax?"左":"右",
        MemberAccessExpressionSyntax=>"入力",
        JoinClauseSyntax join when join.LeftExpression==syntax=>"左キー",
        JoinClauseSyntax join when join.RightExpression==syntax=>"右キー",
        _=>"入力"
    };
    private string ArgumentPort(ArgumentSyntax argument){
        var parameter=(this.model.GetOperation(argument) as IArgumentOperation)?.Parameter;
        return parameter?.Name switch{
            "inner"=>"右入力",
            "outerKeySelector"=>"左キー",
            "innerKeySelector"=>"右キー",
            "resultSelector"=>"結果",
            "second"=>"右入力",
            _=>parameter?.Name??argument.NameColon?.Name.Identifier.Text??$"引数 {((BaseArgumentListSyntax)argument.Parent!).Arguments.IndexOf(argument)+1}"
        };
    }
}
