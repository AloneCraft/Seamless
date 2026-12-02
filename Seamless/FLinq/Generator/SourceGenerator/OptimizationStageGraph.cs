using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

internal sealed record OptimizationStageGraph(OptimizationStageNode[] Nodes,bool Complete);
internal sealed record OptimizationStageNode(string Id,string Label,string Kind,string[] Inputs,int? Start,int? Length){
    public string? ProjectionInput{get;init;}
    public string? JoinMethod{get;init;}
    public string? JoinOuterInput{get;init;}
    public string? JoinInnerInput{get;init;}
}
internal sealed record OptimizationGraphChange(OptimizationStageGraph Before,OptimizationStageGraph After,OptimizationGraphLink[] Links){
    // null は未確定。空配列は削除後に接続をつなぎ替える必要がなかったことを表す。
    public OptimizationGraphEdge[]? Reconnections{get;init;}
}
internal sealed record OptimizationGraphEdge(string From,string To);
internal sealed record OptimizationGraphLink(string From,string? To,string Kind){
    public string? RuleId{get;init;}
}
internal sealed record OptimizationStageTraceDraft(OptimizationTraceDocument Trace,string? Original,string? Logical,string? Pipeline,
    string Final,ExecutionPlanDocument? Plan,string Json,Dictionary<string,ExecutionPlanDocument>? StageProfiles=null);

internal static class OptimizationStageGraphs{
    private const string MovedFilterAnnotation="SeamlessMovedFilter";
    internal const string RemovedOperatorsAnnotation="SeamlessRemovedOperators";
    private const string FusedOperatorsAnnotation="SeamlessFusedOperators";
    private const int MaximumNodes=96,MaximumCodeLength=65536;
    private static readonly HashSet<string> operators=new(StringComparer.Ordinal){
        "Where","Select","SelectMany","Join","GroupJoin","Distinct","DistinctBy","OrderBy","OrderByDescending",
        "ThenBy","ThenByDescending","GroupBy","Reverse","Take","Skip","TakeWhile","SkipWhile","Concat","Union",
        "Intersect","Except","Zip","ToArray","ToList","ToDictionary","Sum","Count","LongCount","Average","Min","Max",
        "Any","All","First","FirstOrDefault","Single","SingleOrDefault","Last","LastOrDefault","Aggregate",
        "AsEnumerable","TakeLast","SkipLast","Prepend","Append","Cast","OfType","Contains","MinBy","MaxBy","ProjectRows"
    };
    private static readonly HashSet<string> binary=new(StringComparer.Ordinal){"Join","GroupJoin","Concat","Union","Intersect","Except","Zip"};

    internal static OptimizationStageGraph? FromCode(string? code,bool includeProjectionValues=false){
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
        var graph=expression is null?null:FromExpression(expression,includeProjectionValues:includeProjectionValues);
        return graph?.Nodes.Any(node=>node.Kind=="Operator")==true?graph:null;
    }

    internal static OptimizationStageGraph? FromExpression(ExpressionSyntax expression,
        Dictionary<string,List<SyntaxAnnotation>>? removalOrigins=null,bool includeProjectionValues=false){
        var nodes=new List<OptimizationStageNode>();
        var projections=new List<(int Node,ExpressionSyntax Body)>();
        var complete=true;
        if(Visit(expression) is null){return null;}
        var outputIndex=nodes.Count-1;
        // 外側のノード ID は計測側も使う。投影内のノードを別に採番して既存の ID を保つ。
        for(var index=0;index<projections.Count;index++){
            var (node,body)=projections[index];
            if(VisitProjectionValue(body) is {} value){
                nodes[node]=nodes[node] with{Inputs=[..nodes[node].Inputs,value],ProjectionInput=value};
            }
        }
        if(outputIndex<nodes.Count-1){
            var output=nodes[outputIndex];
            nodes.RemoveAt(outputIndex);
            nodes.Add(output);
        }
        return new(nodes.ToArray(),complete);

        string? Visit(ExpressionSyntax syntax,string inputLabel="入力"){
            var id=VisitNode(syntax,inputLabel);
            if(id is not null&&removalOrigins is not null&&syntax.HasAnnotations(RemovedOperatorsAnnotation)){
                if(!removalOrigins.TryGetValue(id,out var marks)){removalOrigins.Add(id,marks=[]);}
                marks.AddRange(syntax.GetAnnotations(RemovedOperatorsAnnotation));
            }
            return id;
        }

        string? VisitNode(ExpressionSyntax syntax,string inputLabel){
            if(nodes.Count==MaximumNodes){complete=false;return null;}
            if(syntax is ParenthesizedExpressionSyntax parenthesized){return Visit(parenthesized.Expression,inputLabel);}
            if(syntax is InvocationExpressionSyntax call&&call.Expression is MemberAccessExpressionSyntax access
                &&operators.Contains(access.Name.Identifier.ValueText)){
                var label=access.Name.Identifier.ValueText;
                var arguments=call.ArgumentList.Arguments;
                var receiver=access.Expression.ToString();
                var isProjection=label=="ProjectRows"&&receiver is
                    ("global::Seamless.Database.SqlServer.Functions.SqlProjection" or "Seamless.Database.SqlServer.Functions.SqlProjection" or "SqlProjection");
                if(label=="ProjectRows"&&!isProjection){return Add(inputLabel,"Input",[],syntax.SpanStart,syntax.Span.Length);}
                var isStatic=isProjection||receiver is "global::System.Linq.Enumerable" or "System.Linq.Enumerable" or "Enumerable"
                    or "global::Seamless.Linq.Set" or "Seamless.Linq.Set" or "Set";
                var firstOperatorArgument=isStatic?1:0;
                var namedTake=label=="Take"&&arguments.Count==firstOperatorArgument+1
                    &&(!isStatic||arguments[0].NameColon is null)
                    &&arguments[firstOperatorArgument].NameColon?.Name.Identifier.ValueText is "count" or "range";
                if((!isStatic||arguments.Count>0)&&(namedTake||arguments.All(argument=>argument.NameColon is null))){
                    var inputs=new List<string>();
                    if(Visit(isStatic?arguments[0].Expression:access.Expression,inputLabel) is {} left){inputs.Add(left);}
                    if(arguments.Count>firstOperatorArgument){
                        var argument=arguments[firstOperatorArgument].Expression;
                        if(label=="SelectMany"&&VisitCollectionSelector(argument) is {} collection){inputs.Add(collection);}
                        else if(binary.Contains(label)&&Visit(argument,inputLabel) is {} right){inputs.Add(right);}
                    }
                    var nodeIndex=nodes.Count;
                    var id=Add(label,"Operator",inputs.ToArray(),access.Name.SpanStart,access.Name.Span.Length);
                    var projectionArgument=label switch{
                        "Select"=>firstOperatorArgument,
                        "SelectMany"=>firstOperatorArgument+1,
                        _=>-1
                    };
                    if(includeProjectionValues&&id is not null&&projectionArgument>=0&&projectionArgument<arguments.Count
                        &&LambdaResult(arguments[projectionArgument].Expression) is {} body&&ContainsProjectionQuery(body)){
                        projections.Add((nodeIndex,body));
                    }
                    return id;
                }
            }
            return Add(inputLabel,"Input",[],syntax.SpanStart,syntax.Span.Length);
        }
        string? VisitCollectionSelector(ExpressionSyntax selector){
            var collection=LambdaResult(selector);
            const string label="内側の入力";
            return collection is null
                ?Add(label,"Input",[],selector.SpanStart,selector.Span.Length)
                :Visit(collection,label);
        }
        string? VisitProjectionValue(ExpressionSyntax value){
            var expression=value;
            while(expression is ParenthesizedExpressionSyntax parenthesized){expression=parenthesized.Expression;}
            if(expression is not ConditionalExpressionSyntax conditional){return Visit(value,"投影の値");}
            var whenTrue=VisitProjectionValue(conditional.WhenTrue);
            var whenFalse=VisitProjectionValue(conditional.WhenFalse);
            return whenTrue is not null&&whenFalse is not null
                ?Add("条件分岐","Conditional",[whenTrue,whenFalse],conditional.Condition.SpanStart,conditional.Condition.Span.Length):null;
        }
        bool ContainsProjectionQuery(ExpressionSyntax value)=>value switch{
            ParenthesizedExpressionSyntax parenthesized=>ContainsProjectionQuery(parenthesized.Expression),
            ConditionalExpressionSyntax conditional=>ContainsProjectionQuery(conditional.WhenTrue)||ContainsProjectionQuery(conditional.WhenFalse),
            InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access}=>operators.Contains(access.Name.Identifier.ValueText)
                ||removalOrigins is not null&&value.HasAnnotations(RemovedOperatorsAnnotation),
            _=>removalOrigins is not null&&value.HasAnnotations(RemovedOperatorsAnnotation)
        };
        string? Add(string label,string kind,string[] inputs,int start,int length){
            if(nodes.Count==MaximumNodes){complete=false;return null;}
            var id="n"+nodes.Count.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
            nodes.Add(new(id,label,kind,inputs,start,length));
            return id;
        }
    }

    private static ExpressionSyntax? LambdaResult(ExpressionSyntax selector){
        while(selector is ParenthesizedExpressionSyntax parenthesized){selector=parenthesized.Expression;}
        return selector is LambdaExpressionSyntax lambda?lambda.Body switch{
            ExpressionSyntax expression=>expression,
            BlockSyntax block=>SingleReturn(block),
            _=>null
        }:null;
    }

    internal static InvocationExpressionSyntax MarkMoved(InvocationExpressionSyntax replacement,InvocationExpressionSyntax original){
        if(original.Expression is not MemberAccessExpressionSyntax access){return replacement;}
        var position=access.Name.SpanStart.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
        return replacement.WithAdditionalAnnotations(new SyntaxAnnotation(MovedFilterAnnotation,position));
    }

    internal static OptimizationGraphChange? MovedFilter(SyntaxNode before,SyntaxNode after,Func<int,int?> mapStart){
        if(before is not ExpressionSyntax oldExpression||after is not ExpressionSyntax newExpression){return null;}
        var marks=newExpression.GetAnnotatedNodes(MovedFilterAnnotation).OfType<InvocationExpressionSyntax>().ToArray();
        if(marks.Length==0||FromExpression(oldExpression,includeProjectionValues:true) is not {} oldGraph
            ||FromExpression(newExpression,includeProjectionValues:true) is not {} newGraph){return null;}
        var previous=new HashSet<SyntaxAnnotation>(oldExpression.GetAnnotatedNodes(MovedFilterAnnotation)
            .SelectMany(node=>node.GetAnnotations(MovedFilterAnnotation)));
        var links=new List<OptimizationGraphLink>();
        foreach(var moved in marks){
            if(moved.Expression is not MemberAccessExpressionSyntax access){continue;}
            foreach(var mark in moved.GetAnnotations(MovedFilterAnnotation)){
                if(previous.Contains(mark)||!int.TryParse(mark.Data,out var position)||mapStart(position) is not int current){continue;}
                var source=oldGraph.Nodes.FirstOrDefault(node=>node.Label=="Where"&&node.Start==current);
                var target=newGraph.Nodes.FirstOrDefault(node=>node.Label=="Where"&&node.Start==access.Name.SpanStart);
                if(source is not null&&target is not null){links.Add(new(source.Id,target.Id,"Moved"));}
            }
        }
        return links.Count==0?null:new(oldGraph,newGraph,links.Distinct().ToArray());
    }

    internal static ExpressionSyntax MarkRemoved(ExpressionSyntax surviving,InvocationExpressionSyntax removed,string ruleId){
        return OperatorMark(RemovedOperatorsAnnotation,removed,ruleId) is {} mark
            ?surviving.WithAdditionalAnnotations(mark):surviving;
    }

    internal static InvocationExpressionSyntax MarkFused(InvocationExpressionSyntax replacement,
        InvocationExpressionSyntax inner,InvocationExpressionSyntax outer,string ruleId){
        var first=OperatorMark(FusedOperatorsAnnotation,inner,ruleId);
        var second=OperatorMark(FusedOperatorsAnnotation,outer,ruleId);
        if(first is null||second is null){return replacement;}
        return replacement.WithAdditionalAnnotations(first,second);
    }

    private static SyntaxAnnotation? OperatorMark(string kind,InvocationExpressionSyntax call,string ruleId){
        if(call.Expression is not MemberAccessExpressionSyntax access){return null;}
        return new(kind,FormattableString.Invariant($"{access.Name.SpanStart}:{ruleId}"));
    }

    internal static OptimizationGraphChange? FusedOperators(SyntaxNode before,SyntaxNode after,Func<int,int?> mapStart,out string? ruleId){
        ruleId=null;
        if(before is not ExpressionSyntax oldExpression||after is not ExpressionSyntax newExpression||!after.ContainsAnnotations){return null;}
        var previous=new HashSet<SyntaxAnnotation>(oldExpression.GetAnnotatedNodes(FusedOperatorsAnnotation)
            .SelectMany(node=>node.GetAnnotations(FusedOperatorsAnnotation)));
        var replacements=newExpression.GetAnnotatedNodes(FusedOperatorsAnnotation).OfType<InvocationExpressionSyntax>()
            .Where(node=>node.GetAnnotations(FusedOperatorsAnnotation).Any(mark=>!previous.Contains(mark))).ToArray();
        if(replacements.Length==0||FromExpression(oldExpression,includeProjectionValues:true) is not {} oldGraph
            ||FromExpression(newExpression,includeProjectionValues:true) is not {} newGraph){return null;}
        var sources=oldGraph.Nodes.Where(node=>node.Kind=="Operator"&&node.Start.HasValue).ToDictionary(node=>node.Start!.Value);
        var targets=newGraph.Nodes.Where(node=>node.Kind=="Operator"&&node.Start.HasValue).ToDictionary(node=>node.Start!.Value);
        var links=new List<OptimizationGraphLink>();
        foreach(var replacement in replacements){
            if(replacement.Expression is not MemberAccessExpressionSyntax access||!targets.TryGetValue(access.Name.SpanStart,out var target)){continue;}
            var start=links.Count;
            foreach(var mark in replacement.GetAnnotations(FusedOperatorsAnnotation)){
                if(!previous.Contains(mark)&&TryReadOperatorChange(mark,out var position,out var rule)
                    &&mapStart(position) is int current&&sources.TryGetValue(current,out var source)){
                    links.Add(new(source.Id,target.Id,"Fused"){RuleId=rule});
                }
            }
            // 両方の融合元を図でたどれる場合にだけ対応を付ける。
            if(links.Count-start!=2){links.RemoveRange(start,links.Count-start);}
        }
        if(links.Count==0){return null;}
        ruleId=CombinedRule(links,"Algebraic.FuseOperators");
        return new(oldGraph,newGraph,links.ToArray());
    }

    internal static OptimizationGraphChange? RemovedOperators(SyntaxNode before,SyntaxNode after,Func<int,int?> mapStart,out string? ruleId){
        ruleId=null;
        if(before is not ExpressionSyntax oldExpression||after is not ExpressionSyntax newExpression||!after.ContainsAnnotations){return null;}
        // 固定点の次の周に残った注釈から、今回の削除を作らない。
        var previous=new HashSet<SyntaxAnnotation>(oldExpression.GetAnnotatedNodes(RemovedOperatorsAnnotation)
            .SelectMany(node=>node.GetAnnotations(RemovedOperatorsAnnotation)));
        var positions=new Dictionary<int,string>();
        foreach(var node in newExpression.GetAnnotatedNodes(RemovedOperatorsAnnotation)){
            foreach(var mark in node.GetAnnotations(RemovedOperatorsAnnotation)){
                if(!previous.Contains(mark)&&TryReadOperatorChange(mark,out var position,out var rule)&&mapStart(position) is int current){positions[current]=rule;}
            }
        }
        var origins=new Dictionary<string,List<SyntaxAnnotation>>(StringComparer.Ordinal);
        if(positions.Count==0||FromExpression(oldExpression,includeProjectionValues:true) is not{} oldGraph
            ||FromExpression(newExpression,origins,includeProjectionValues:true) is not{} newGraph){return null;}
        var removed=oldGraph.Nodes.Where(node=>node.Kind=="Operator"&&node.Start is int start&&positions.ContainsKey(start))
            .ToDictionary(node=>node.Id,node=>node.Start!.Value,StringComparer.Ordinal);
        if(removed.Count==0){return null;}
        var links=oldGraph.Nodes.Where(node=>removed.ContainsKey(node.Id))
            .Select(node=>new OptimizationGraphLink(node.Id,null,"Removed"){RuleId=positions[removed[node.Id]]}).ToArray();
        ruleId=CombinedRule(links,"Algebraic.RemoveOperators");
        var change=new OptimizationGraphChange(oldGraph,newGraph,links);
        if(!oldGraph.Complete||!newGraph.Complete||removed.Count!=positions.Count){return change;}

        var beforeNodes=oldGraph.Nodes.ToDictionary(node=>node.Id,StringComparer.Ordinal);
        var afterNodes=newGraph.Nodes.ToDictionary(node=>node.Id,StringComparer.Ordinal);
        var edges=new List<OptimizationGraphEdge>();
        var bypassed=new HashSet<string>(StringComparer.Ordinal);
        if(!Match(oldGraph.Nodes[oldGraph.Nodes.Length-1].Id,newGraph.Nodes[newGraph.Nodes.Length-1].Id,null)
            ||bypassed.Count!=removed.Count){return change;}
        return change with{Reconnections=edges.ToArray()};

        bool Match(string beforeId,string afterId,string? consumer){
            var beforeNode=beforeNodes[beforeId];
            var afterNode=afterNodes[afterId];
            var reconnect=false;
            while(removed.TryGetValue(beforeNode.Id,out var position)){
                if(beforeNode.Inputs.Length!=1||!bypassed.Add(beforeNode.Id)
                    ||!origins.TryGetValue(afterId,out var marks)
                    ||!marks.Any(mark=>!previous.Contains(mark)&&TryReadOperatorChange(mark,out var start,out _)&&mapStart(start)==position)){return false;}
                beforeNode=beforeNodes[beforeNode.Inputs[0]];
                reconnect=true;
            }
            if(beforeNode.Label!=afterNode.Label||beforeNode.Kind!=afterNode.Kind||beforeNode.Inputs.Length!=afterNode.Inputs.Length){return false;}
            // 入力の順序は Join の左右などを表す。つなぎ替え先は実際の書換後の枝を使う。
            for(var index=0;index<beforeNode.Inputs.Length;index++){
                if(!Match(beforeNode.Inputs[index],afterNode.Inputs[index],afterId)){return false;}
            }
            if(reconnect&&consumer is not null){edges.Add(new(afterId,consumer));}
            return true;
        }
    }

    private static string? CombinedRule(IEnumerable<OptimizationGraphLink> links,string multiple){
        var rules=links.Select(link=>link.RuleId).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return rules.Length==1?rules[0]:multiple;
    }

    private static bool TryReadOperatorChange(SyntaxAnnotation mark,out int position,out string ruleId){
        position=0;
        ruleId=string.Empty;
        var data=mark.Data;
        if(data is null){return false;}
        var separator=data.IndexOf(':');
        if(separator<=0||!int.TryParse(data.Substring(0,separator),out position)){return false;}
        ruleId=data.Substring(separator+1);
        return true;
    }

    internal static OptimizationGraphChange? PipelineChange(List<PipelineStage> before,List<PipelineStage> after,
        int index,int consumed,bool fused){
        if(before.Count>MaximumNodes||after.Count>MaximumNodes){return null;}
        var links=new OptimizationGraphLink[consumed];
        for(var offset=0;offset<consumed;offset++){
            links[offset]=new(Id(index+offset),fused?Id(index):null,fused?"Fused":"Removed");
        }
        var change=new OptimizationGraphChange(Chain(before),Chain(after),links);
        if(fused){return change;}
        return change with{Reconnections=index>0&&index<after.Count?[new(Id(index-1),Id(index))]:[]};

        static OptimizationStageGraph Chain(List<PipelineStage> stages)=>new(stages.Select((stage,index)=>
            new OptimizationStageNode(Id(index),stage.Kind.ToString(),"Operator",index==0?[]:[Id(index-1)],null,null)).ToArray(),true);
        static string Id(int index)=>"n"+index.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static OptimizationStageGraph? FromPlan(ExecutionPlanDocument? plan,string body,GeneratedPlanRange[]? ranges){
        if(plan is null){return null;}
        var physical=plan.Nodes.Where(node=>node.Kind is "Fragment" or "PipelineStage" or "LibraryOperator" or "EnumeratedInput" or "Conditional").ToArray();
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
            var label=node.Label;
            if(label=="PipelineTerminal"&&node.Properties.ContainsKey("GeneratedPipelineStageMarker")
                &&node.Properties.TryGetValue("GeneratorState.terminalKind",out var terminal)){label=terminal;}
            node.Properties.TryGetValue("PhysicalJoin.Method",out var joinMethod);
            node.Properties.TryGetValue("PhysicalJoin.OuterInput",out var joinOuterInput);
            node.Properties.TryGetValue("PhysicalJoin.InnerInput",out var joinInnerInput);
            node.Properties.TryGetValue("GeneratedProjectionInput",out var projectionInput);
            return new OptimizationStageNode(node.Id,label,node.Kind,node.Inputs.Where(ids.Contains).ToArray(),start,length){
                ProjectionInput=projectionInput is not null&&ids.Contains(projectionInput)?projectionInput:null,
                JoinMethod=joinMethod,
                JoinOuterInput=joinOuterInput is not null&&ids.Contains(joinOuterInput)?joinOuterInput:null,
                JoinInnerInput=joinInnerInput is not null&&ids.Contains(joinInnerInput)?joinInnerInput:null
            };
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
