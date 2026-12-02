using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp;

namespace Seamless.FLinq.Generator;

internal enum OptimizationLayer{
    Syntax,
    Pipeline,
}

internal sealed record OptimizationTraceEvent(
    int Sequence,
    int RunId,
    OptimizationLayer Layer,
    string Phase,
    string RuleId,
    int Round,
    int Pass,
    int VisitNumber,
    string NodeId,
    string NodePath,
    int? Depth,
    int? StageIndex,
    string ParentKind,
    bool Left,
    bool Right,
    bool Inner,
    string Before,
    string After,
    bool Changed,
    bool Revisited){
    public OptimizationGraphChange? GraphChange{get;init;}
}

internal sealed record OptimizationLayerTermination(
    int RunId,
    OptimizationLayer Layer,
    int RoundCount,
    OptimizationTermination Termination);

internal sealed record OptimizationTraceSummary(
    int RewriteCount,
    int MaxRewriteDepth,
    int OptimizationPassCount,
    bool ReachedFixedPoint,
    string[] AppliedRuleNames,
    bool RevisitedAfterRewrite,
    bool LeftSubtreeOptimized,
    bool RightSubtreeOptimized);

internal sealed record OptimizationTraceDocument(
    int SchemaVersion,
    string MethodKey,
    OptimizationTraceEvent[] Events,
    OptimizationLayerTermination[] LayerTerminations,
    OptimizationTraceSummary Summary);

internal sealed class OptimizationTraceCollector{
    private const int SchemaVersion=1;
    private readonly string methodKey;
    private readonly List<OptimizationTraceEvent> events =new();
    private readonly List<OptimizationLayerTermination> terminations =new();
    private readonly HashSet<string> visitedNodePaths=new(StringComparer.Ordinal);
    private int nextRunId;
    private int passCount;

    public OptimizationTraceCollector(string methodKey){
        this.methodKey=methodKey;
    }

    public int BeginRun(OptimizationLayer layer){
        _=layer;
        return ++this.nextRunId;
    }

    public int Checkpoint=>this.events.Count;

    public void MarkPass(){
        this.passCount++;
    }

    public void Rollback(int checkpoint){
        if(checkpoint<0||checkpoint>this.events.Count){
            throw new ArgumentOutOfRangeException(nameof(checkpoint));
        }
        if(checkpoint==this.events.Count){
            return;
        }

        this.events.RemoveRange(checkpoint,this.events.Count-checkpoint);
        this.visitedNodePaths.Clear();
        foreach(var traceEvent in this.events){
            this.visitedNodePaths.Add($"{traceEvent.RunId}:{traceEvent.NodePath}");
        }
    }

    public void RecordSyntax(
        int runId,
        string phase,
        string ruleId,
        int round,
        int pass,
        int visitNumber,
        SyntaxNode root,
        SyntaxNode node,
        SyntaxNode rewritten,OptimizationGraphChange? graphChange=null,SyntaxNode? displayBefore=null,SyntaxNode? displayAfter=null){
        var nodePath=GetNodePath(root,node,out var depth);
        var nodeKey=$"{runId}:{nodePath}";
        var revisited=!this.visitedNodePaths.Add(nodeKey);
        GetNodeRelations(root,node,out var left,out var right,out var inner);
        this.events.Add(new(
            this.events.Count+1,
            runId,
            OptimizationLayer.Syntax,
            phase,
            ruleId,
            round,
            pass,
            visitNumber,
            $"S{runId}:{nodePath}",
            nodePath,
            depth,
            null,
            node.Parent?.Kind().ToString()??string.Empty,
            left,
            right,
            inner,
            OptimizationTraceText.Syntax(displayBefore??node),
            OptimizationTraceText.Syntax(displayAfter??rewritten),
            true,
            revisited){GraphChange=graphChange});
    }

    public void RecordSyntaxChanges(int runId,string phase,string defaultRule,int round,int pass,SyntaxNode original,
        IReadOnlyList<(SyntaxNode Before,SyntaxNode After)> edits){
        if(edits.Count==0){return;}
        var operators=original.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Where(call=>call.Expression is MemberAccessExpressionSyntax)
            .ToDictionary(call=>((MemberAccessExpressionSyntax)call.Expression).Name.SpanStart);
        var root=original.TrackNodes(operators.Values.Cast<SyntaxNode>().Concat(edits.Select(edit=>edit.Before)).Distinct());
        var visit=0;
        foreach(var edit in edits){
            if(SyntaxFactory.AreEquivalent(edit.Before,edit.After)){continue;}
            var rule=phase=="AlgebraicRewriter"&&edit.Before is BinaryExpressionSyntax?"Algebraic.CountComparisonToAny":defaultRule;
            var current=root.GetCurrentNode(edit.Before);
            if(current is null){
                this.RecordSyntax(runId,phase,rule,round,pass,++visit,original,edit.Before,edit.After);
                continue;
            }
            OptimizationGraphChange? graph=null;
            SyntaxNode? displayBefore=null,displayAfter=null;
            if(edit.After.ContainsAnnotations){
                // 同じクエリの外側まで含め、途中で消える枝の接続先も図に残す。
                foreach(var scope in current.AncestorsAndSelf().TakeWhile(node=>node is ExpressionSyntax
                            or ArgumentSyntax or ArgumentListSyntax or ReturnStatementSyntax or BlockSyntax)
                            .OfType<ExpressionSyntax>().Where(node=>node is not LambdaExpressionSyntax).Reverse()){
                    var changed=ReferenceEquals(scope,current)?edit.After:scope.ReplaceNode(current,edit.After);
                    graph=OptimizationStageGraphs.FusedOperators(scope,changed,MapStart,out var appliedRule)
                        ??OptimizationStageGraphs.RemovedOperators(scope,changed,MapStart,out appliedRule)
                        ??OptimizationStageGraphs.MovedFilter(scope,changed,MapStart);
                    if(graph is null){continue;}
                    rule=appliedRule??rule;
                    displayBefore=scope;
                    displayAfter=changed;
                    break;
                }
            }
            this.RecordSyntax(runId,phase,rule,round,pass,++visit,root,current,edit.After,graph,displayBefore,displayAfter);
            root=root.ReplaceNode(current,edit.After);
        }

        // 目印はパス開始時の位置を持つ。手前を削除済みなら現在の位置へ引き直す。
        int? MapStart(int originalStart)=>operators.TryGetValue(originalStart,out var call)
            &&root.GetCurrentNode(call)?.Expression is MemberAccessExpressionSyntax access?access.Name.SpanStart:null;
    }

    public void RecordPipeline(
        int runId,
        string phase,
        string ruleId,
        int round,
        int pass,
        int visitNumber,
        int stageIndex,
        string before,
        string after,OptimizationGraphChange? graphChange=null){
        var nodePath=$"/stage[{stageIndex}]";
        var nodeKey=$"{runId}:{nodePath}";
        var revisited=!this.visitedNodePaths.Add(nodeKey);
        this.events.Add(new(
            this.events.Count+1,
            runId,
            OptimizationLayer.Pipeline,
            phase,
            ruleId,
            round,
            pass,
            visitNumber,
            $"P{runId}:{nodePath}",
            nodePath,
            null,
            stageIndex,
            "Pipeline",
            false,
            false,
            false,
            before,
            after,
            true,
            revisited){GraphChange=graphChange});
    }

    public void EndRun(int runId,OptimizationLayer layer,int roundCount,OptimizationTermination termination){
        this.terminations.Add(new(runId,layer,roundCount,termination));
    }

    public OptimizationTraceDocument CreateDocument(){
        var appliedRuleNames=this.events
            .Select(static traceEvent => traceEvent.RuleId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var summary=new OptimizationTraceSummary(
            this.events.Count,
            this.events.Where(static traceEvent => traceEvent.Depth.HasValue)
                .Select(static traceEvent => traceEvent.Depth!.Value)
                .DefaultIfEmpty(0)
                .Max(),
            this.passCount,
            this.terminations.Count>0&&this.terminations.All(static termination => termination.Termination==OptimizationTermination.FixedPoint),
            appliedRuleNames,
            this.events.Any(static traceEvent => traceEvent.Revisited),
            this.events.Any(static traceEvent => traceEvent.Left),
            this.events.Any(static traceEvent => traceEvent.Right));
        return new(
            SchemaVersion,
            this.methodKey,
            this.events.ToArray(),
            this.terminations.ToArray(),
            summary);
    }

    public static string RenderSource(IEnumerable<OptimizationTraceDocument> documents){
        var builder=new StringBuilder();
        builder.AppendLine("// <auto-generated/>");
        foreach(var document in documents){
            var json=NetStandardJson.Serialize(document);
            var encoded=Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            builder.Append("// FLinqOptimizationTrace:").AppendLine(encoded);
        }
        return builder.ToString();
    }

    private static string GetNodePath(SyntaxNode root,SyntaxNode node,out int depth){
        if(ReferenceEquals(root,node)){
            depth=0;
            return "/";
        }

        var segments=new List<int>();
        var current=node;
        while(current.Parent is { } parent){
            var index=0;
            foreach(var child in parent.ChildNodes()){
                if(ReferenceEquals(child,current)){
                    break;
                }
                index++;
            }
            segments.Add(index);
            current=parent;
            if(ReferenceEquals(current,root)){
                segments.Reverse();
                depth=segments.Count;
                return "/"+string.Join("/",segments.Select(static segment => $"node[{segment}]"));
            }
        }

        depth=node.Ancestors().Count();
        return "/detached";
    }

    private static void GetNodeRelations(
        SyntaxNode root,
        SyntaxNode node,
        out bool left,
        out bool right,
        out bool inner){
        left=false;
        right=false;
        inner=!ReferenceEquals(root,node);
        var current=node;
        while(current.Parent is { } parent){
            if(parent is BinaryExpressionSyntax binary){
                if(ReferenceEquals(binary.Left,current)){
                    left=true;
                }
                if(ReferenceEquals(binary.Right,current)){
                    right=true;
                }
            }
            current=parent;
            if(ReferenceEquals(current,root)){
                return;
            }
        }
    }
}

internal static class OptimizationTraceText{
    public static string Syntax(SyntaxNode node)=>
        node.NormalizeWhitespace(elasticTrivia:false).ToFullString();

    public static string Pipeline(IReadOnlyList<PipelineStage> stages){
        var snapshots=stages.Select(static stage => CreateStageSnapshot(stage)).ToArray();
        return NetStandardJson.Serialize(snapshots);
    }

    private static PipelineStageSnapshot CreateStageSnapshot(PipelineStage stage)=>
        new(
            stage.Kind.ToString(),
            CreateFuncSnapshot(stage.Func),
            CreateFuncSnapshot(stage.SecondFunc),
            CreateFuncSnapshot(stage.ThirdFunc),
            stage.Value,
            stage.InputType,
            stage.OutputType,
            stage.SecondSource?.GetType().FullName,
            stage.SecondSource?.ElementType,
            stage.InnerElementType,
            stage.KeyType,
            stage.UsesIndex,
            stage.Descending,
            stage.InnerIsArray,
            stage.ContainsNoHoist);

    private static FuncSnapshot? CreateFuncSnapshot(FuncFragment? func){
        if(func is null){
            return null;
        }
        return new(
            func.GetType().FullName??func.GetType().Name,
            func.ReturnTypeName,
            func.ParameterTypeNames,
            func.ParameterNames,
            func.CanGenerateMethod,
            func.CanInlineAssign,
            func.InlineBody,
            func.CapturedLocals.Select(static local => $"{local.Name}:{local.TypeName}").ToArray(),
            func.HoistedLocals.Select(static local => $"{local.Name}:{local.TypeName}:{local.ExpressionText}").ToArray(),
            func.BodyUnsafeAccessorCodes,
            func.SupportingMemberSources,
            func.RequiresStatementInlining,
            func.ContainsNoHoist,
            func.DelegateTypeName,
            func.DelegateFieldName,
            func.DelegateInvokeExpr,
            func.DelegateConstructorArg,
            func is BlockFunc block ? block.BlockBody : null);
    }

    private sealed record PipelineStageSnapshot(
        string Kind,
        FuncSnapshot? Func,
        FuncSnapshot? SecondFunc,
        FuncSnapshot? ThirdFunc,
        string? Value,
        string InputType,
        string OutputType,
        string? SecondSourceType,
        string? SecondSourceElementType,
        string? InnerElementType,
        string? KeyType,
        bool UsesIndex,
        bool Descending,
        bool InnerIsArray,
        bool ContainsNoHoist);

    private sealed record FuncSnapshot(
        string Type,
        string ReturnTypeName,
        string[] ParameterTypeNames,
        string[] ParameterNames,
        bool CanGenerateMethod,
        bool CanInlineAssign,
        string InlineBody,
        string[] CapturedLocals,
        string[] HoistedLocals,
        string[] BodyUnsafeAccessorCodes,
        string SupportingMemberSources,
        bool RequiresStatementInlining,
        bool ContainsNoHoist,
        string? DelegateTypeName,
        string? DelegateFieldName,
        string? DelegateInvokeExpr,
        string? DelegateConstructorArg,
        string? BlockBody);
}
