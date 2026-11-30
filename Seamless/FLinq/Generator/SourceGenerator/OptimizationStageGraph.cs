using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

internal sealed record OptimizationStageGraph(OptimizationStageNode[] Nodes,bool Complete);
internal sealed record OptimizationStageNode(string Id,string Label,string Kind,string[] Inputs,int? Start,int? Length);
internal sealed record OptimizationGraphChange(OptimizationStageGraph Before,OptimizationStageGraph After,OptimizationGraphLink[] Links);
internal sealed record OptimizationGraphLink(string From,string? To,string Kind);
internal sealed record OptimizationStageTraceDraft(OptimizationTraceDocument Trace,string? Original,string? Logical,string? Pipeline,
    string Final,ExecutionPlanDocument? Plan,string Json);

internal static class OptimizationStageGraphs{
    internal const string MovedFilterAnnotation="SeamlessMovedFilter";
    internal const string RemovedOperatorsAnnotation="SeamlessRemovedOperators";
    private const int MaximumNodes=96,MaximumCodeLength=65536;
    private static readonly HashSet<string> operators=new(StringComparer.Ordinal){
        "Where","Select","SelectMany","Join","GroupJoin","Distinct","DistinctBy","OrderBy","OrderByDescending",
        "ThenBy","ThenByDescending","GroupBy","Reverse","Take","Skip","TakeWhile","SkipWhile","Concat","Union",
        "Intersect","Except","Zip","ToArray","ToList","ToDictionary","Sum","Count","LongCount","Average","Min","Max",
        "Any","All","First","FirstOrDefault","Single","SingleOrDefault","Last","LastOrDefault","Aggregate"
    };
    private static readonly HashSet<string> binary=new(StringComparer.Ordinal){"Join","GroupJoin","Concat","Union","Intersect","Except","Zip"};

    internal static OptimizationStageGraph? FromCode(string? code){
        if(string.IsNullOrWhiteSpace(code)||code!.Length>MaximumCodeLength){return null;}
        var returns=SyntaxFactory.ParseStatement(code) as ReturnStatementSyntax;
        var expression=returns?.Expression;
        if(expression is null){
            expression=SyntaxFactory.ParseMemberDeclaration(code) switch{
                MethodDeclarationSyntax method=>method.ExpressionBody?.Expression??SingleReturn(method.Body),
                PropertyDeclarationSyntax property=>property.ExpressionBody?.Expression??GetterExpression(property),
                _=>null
            };
        }
        var graph=expression is null?null:FromExpression(expression);
        return graph?.Nodes.Any(node=>node.Kind=="Operator")==true?graph:null;
    }

    private static OptimizationStageGraph? FromExpression(ExpressionSyntax expression){
        var nodes=new List<OptimizationStageNode>();
        var complete=true;
        if(Visit(expression) is null){return null;}
        return new(nodes.ToArray(),complete);

        string? Visit(ExpressionSyntax syntax){
            if(nodes.Count==MaximumNodes){complete=false;return null;}
            if(syntax is ParenthesizedExpressionSyntax parenthesized){return Visit(parenthesized.Expression);}
            if(syntax is InvocationExpressionSyntax call&&call.Expression is MemberAccessExpressionSyntax access
                &&operators.Contains(access.Name.Identifier.ValueText)){
                var label=access.Name.Identifier.ValueText;
                var arguments=call.ArgumentList.Arguments;
                var isStatic=access.Expression.ToString() is "global::System.Linq.Enumerable" or "System.Linq.Enumerable" or "Enumerable"
                    or "global::Seamless.Linq.Set" or "Seamless.Linq.Set" or "Set";
                if((!isStatic||arguments.Count>0)&&arguments.All(argument=>argument.NameColon is null)){
                    var inputs=new List<string>();
                    if(Visit(isStatic?arguments[0].Expression:access.Expression) is {} left){inputs.Add(left);}
                    var second=isStatic?1:0;
                    if(binary.Contains(label)&&arguments.Count>second&&Visit(arguments[second].Expression) is {} right){inputs.Add(right);}
                    return Add(label,"Operator",inputs.ToArray(),access.Name.SpanStart,access.Name.Span.Length);
                }
            }
            return Add("入力","Input",[],syntax.SpanStart,syntax.Span.Length);
        }
        string? Add(string label,string kind,string[] inputs,int start,int length){
            if(nodes.Count==MaximumNodes){complete=false;return null;}
            var id="n"+nodes.Count.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
            nodes.Add(new(id,label,kind,inputs,start,length));
            return id;
        }
    }

    internal static OptimizationGraphChange? MovedFilter(Microsoft.CodeAnalysis.SyntaxNode before,Microsoft.CodeAnalysis.SyntaxNode after){
        if(before is not ExpressionSyntax oldExpression||after is not ExpressionSyntax newExpression){return null;}
        var marks=newExpression.GetAnnotatedNodes(MovedFilterAnnotation).OfType<InvocationExpressionSyntax>().ToArray();
        if(marks.Length==0||FromExpression(oldExpression) is not {} oldGraph||FromExpression(newExpression) is not {} newGraph){return null;}
        var links=new List<OptimizationGraphLink>();
        foreach(var moved in marks){
            if(moved.Expression is not MemberAccessExpressionSyntax access){continue;}
            foreach(var mark in moved.GetAnnotations(MovedFilterAnnotation)){
                if(!int.TryParse(mark.Data,out var position)){continue;}
                var source=oldGraph.Nodes.FirstOrDefault(node=>node.Label=="Where"&&node.Start==position);
                var target=newGraph.Nodes.FirstOrDefault(node=>node.Label=="Where"&&node.Start==access.Name.SpanStart);
                if(source is not null&&target is not null){links.Add(new(source.Id,target.Id,"Moved"));}
            }
        }
        return links.Count==0?null:new(oldGraph,newGraph,links.Distinct().ToArray());
    }

    internal static OptimizationGraphChange? RemovedOperators(Microsoft.CodeAnalysis.SyntaxNode before,Microsoft.CodeAnalysis.SyntaxNode after){
        if(before is not ExpressionSyntax oldExpression||after is not ExpressionSyntax newExpression){return null;}
        var positions=new HashSet<int>();
        foreach(var mark in newExpression.DescendantNodesAndSelf().SelectMany(node=>node.GetAnnotations(RemovedOperatorsAnnotation))){
            if(int.TryParse(mark.Data,out var position)){positions.Add(position);}
        }
        if(positions.Count==0||FromExpression(oldExpression) is not {} oldGraph||FromExpression(newExpression) is not {} newGraph){return null;}
        var links=oldGraph.Nodes.Where(node=>node.Label=="Reverse"&&node.Start is int start&&positions.Contains(start))
            .Select(node=>new OptimizationGraphLink(node.Id,null,"Removed")).ToArray();
        return links.Length==0?null:new(oldGraph,newGraph,links);
    }

    internal static OptimizationGraphChange? PipelineChange(List<PipelineStage> before,List<PipelineStage> after,
        Dictionary<PipelineStage,List<PipelineStage>>? fused,List<PipelineStage>? removed){
        if(before.Count>MaximumNodes||after.Count>MaximumNodes){return null;}
        var links=new List<OptimizationGraphLink>();
        for(var i=0;i<before.Count;i++){
            var stage=before[i];
            if(removed?.Contains(stage)==true){links.Add(new(Id(i),null,"Removed"));continue;}
            for(var j=0;j<after.Count;j++){
                if(fused?.TryGetValue(after[j],out var sources)==true&&sources.Contains(stage)){links.Add(new(Id(i),Id(j),"Fused"));}
            }
        }
        return links.Count==0?null:new(Chain(before),Chain(after),links.ToArray());

        static OptimizationStageGraph Chain(List<PipelineStage> stages)=>new(stages.Select((stage,index)=>
            new OptimizationStageNode(Id(index),stage.Kind.ToString(),"Operator",index==0?[]:[Id(index-1)],null,null)).ToArray(),true);
        static string Id(int index)=>"n"+index.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static OptimizationStageGraph? FromPlan(ExecutionPlanDocument? plan,string body,GeneratedPlanRange[]? ranges){
        if(plan is null){return null;}
        var physical=plan.Nodes.Where(node=>node.Kind is "Fragment" or "PipelineStage" or "LibraryOperator" or "EnumeratedInput").ToArray();
        if(physical.Length==0){return null;}
        var ids=new HashSet<string>(physical.Take(MaximumNodes).Select(node=>node.Id),StringComparer.Ordinal);
        var nodes=physical.Take(MaximumNodes).Select(node=>{
            int? start=null,length=null;
            var recorded=ranges?.FirstOrDefault(range=>range.NodeId==node.Id);
            if(recorded is not null){start=recorded.Start;length=recorded.Length;}
            else if(node.Properties.TryGetValue("GeneratedFusedMarker",out var marker)){
                var begin="/*"+marker+":begin*/";
                var end="/*"+marker+":end*/";
                var position=body.IndexOf(begin,StringComparison.Ordinal);
                if(position>=0){
                    position+=begin.Length;
                    var finish=body.IndexOf(end,position,StringComparison.Ordinal);
                    if(finish>position){start=position;length=finish-position;}
                }
            }
            return new OptimizationStageNode(node.Id,node.Label,node.Kind,node.Inputs.Where(ids.Contains).ToArray(),start,length);
        }).ToArray();
        return new(nodes,plan.MetadataComplete&&physical.Length<=MaximumNodes);
    }

    private static ExpressionSyntax? SingleReturn(BlockSyntax? body)=>
        body is {Statements.Count:1}&&body.Statements[0] is ReturnStatementSyntax returned?returned.Expression:null;

    private static ExpressionSyntax? GetterExpression(PropertyDeclarationSyntax property){
        var getter=property.AccessorList?.Accessors.FirstOrDefault(item=>item.IsKind(SyntaxKind.GetAccessorDeclaration));
        return getter?.ExpressionBody?.Expression??SingleReturn(getter?.Body);
    }
}
