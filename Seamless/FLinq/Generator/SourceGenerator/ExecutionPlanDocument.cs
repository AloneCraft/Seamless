using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.FLinq.Generator;

internal sealed record ExecutionPlanNode(string Id,string Kind,string Label,string[] Inputs,string? QueryId,string? SourcePath,int Start,int Length,Dictionary<string,string> Properties){
    public string Layer{get;init;}="Unknown";
    public string? OutputType{get;init;}
    public string Nullability{get;init;}="Unknown";
    public string Measurement{get;init;}="NotCollected";
    public ExecutionPlanHoist[]? Hoists{get;init;}
}
internal sealed record ExecutionPlanHoist(string Marker,string Expression,string Local,bool Deferred,string? SourceFile,int? SourceLine,int? SourceColumn){
    internal const string MarkerPrefix="flinq-hoist:";
    internal const string SourceAnnotationKind="SeamlessHoistSourceRange";
    public bool GeneratedSpanLength{get;init;}
}
internal sealed record ExecutionPlanEdge(string From,string To,string Kind,string? InputRole=null);
internal sealed record ExecutionPlanCallSite(string Path,int Start,int Length,string Caller);
internal sealed record ExecutionPlanDocument(int SchemaVersion,string MethodKey,string GeneratorVersion,string SourceHash,string GeneratedBodyHash,ExecutionPlanNode[] Nodes,OptimizationTraceDocument Trace,string GeneratorBuild){
    public ExecutionPlanCallSite? CallSite{get;init;}
    public bool StandaloneView{get;init;}
    public GeneratedExecutionCode? GeneratedCode{get;init;}
    public GeneratedExecutionCode? ProfiledGeneratedCode{get;init;}
    public string? StageCodeJson{get;init;}
    public ExecutionPlanEdge[] Edges{get;init;}=Array.Empty<ExecutionPlanEdge>();
    public bool MetadataComplete{get;init;}=true;
    public int OmittedNodeCount{get;init;}
    public string[] Diagnostics{get;init;}=Array.Empty<string>();
}
internal sealed record ExecutionPlanOrigin(string QueryId,string Path,int Start,int Length,string Level,string Expression);

/// <summary>採用されたFragmentからのみスナップショットを作る。生成候補や説明コメントを逆解析しない。</summary>
internal static class ExecutionPlanWriter{
    internal static string ConditionMarker(string path,int start,int length)=>
        FormattableString.Invariant($"/*flinq-condition:{start}:{length}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(path))}*/");
    internal static void Append(StringBuilder builder,FLinqIncrementalGenerator.Linq傍受対象型 target,GenerationState state,string body,
        string markedBody,string helpers,List<ExecutionPlanDraft> drafts,out ExecutionProfileBinding? profile){
        profile=null;
        var nodes=new List<ExecutionPlanNode>();
        var sourceLinks=new List<(string Id,PlanSourceLocation Location)>();
        var profileStages=new Dictionary<string,(string Id,string Label)>(StringComparer.Ordinal);
        var executionNotes=new List<string>();
        // 名前付きの問い合わせは段階メソッドの代わりに、DB の読取セッションから段階を公開する。
        var includeStageLocations=state.Configuration.EmitOptimizationStages||target.StandaloneView is not null;
        var supportsSelectValues=includeStageLocations&&(QueryProfileSource.SupportsInlineOperatorValues(target.SemanticModel.Compilation)
            ||markedBody.IndexOf(QueryProbeMarkers.DirectSpanTopK,StringComparison.Ordinal)>=0
                &&QueryProfileSource.SupportsOperatorValues(target.SemanticModel.Compilation));
        var planMethod=target.StandaloneView??target.Method;
        var source=planMethod.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        if(source is not null){
            var semanticModel=target.SemanticModel.Compilation.GetSemanticModel(source.SyntaxTree);
            foreach(var invocation in source.DescendantNodes().OfType<InvocationExpressionSyntax>()){
                if(semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol symbol||!IsOriginalOperator(symbol)){continue;}
                var inputs=new List<string>();var candidates=new List<ExpressionSyntax>();if(invocation.Expression is MemberAccessExpressionSyntax access){candidates.Add(access.Expression);}candidates.AddRange(invocation.ArgumentList.Arguments.Select(argument=>argument.Expression));foreach(var candidate in candidates.OfType<InvocationExpressionSyntax>()){if(IsOriginalOperator(semanticModel.GetSymbolInfo(candidate).Symbol)){inputs.Add("source"+candidate.SpanStart+"_"+candidate.Span.Length);}}
                if(target.StandaloneView is not null&&symbol.ReducedFrom is not null&&invocation.Expression is MemberAccessExpressionSyntax{Expression:var receiver}&&
                    semanticModel.GetSymbolInfo(receiver).Symbol is IPropertySymbol){
                    var input="input"+receiver.SpanStart+"_"+receiver.Span.Length;
                    inputs.Add(input);
                    nodes.Add(new(input,"SourceInput",receiver.ToString(),[],"method",source.SyntaxTree.FilePath,receiver.SpanStart,receiver.Span.Length,
                        new(){{"OutputType",semanticModel.GetTypeInfo(receiver).Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)??""}}));
                }
                nodes.Add(new("source"+invocation.SpanStart+"_"+invocation.Span.Length,"SourceOperator",symbol.Name,inputs.Distinct().ToArray(),"method",source.SyntaxTree.FilePath,invocation.SpanStart,invocation.Span.Length,new(){{"Expression",invocation.ToString()},{"Role","Original source; not a selected physical algorithm"}}));
            }
        }
        var seen=new Dictionary<(Fragment Fragment,string? ScanMarker),string>();
        string AddJoinScan(string input,string outputType,(string Marker,string Label) scan){
            var scanId="scan"+nodes.Count;
            nodes.Add(new(scanId,"Fragment",scan.Label,[input],null,null,0,0,
                new(){{"GeneratedScanReceiverMarker",scan.Marker},{"InputRole.0","source"},{"OutputType",outputType}}));
            return scanId;
        }
        string VisitEnumeratedSource(EnumeratedSourcePlan source){
            var inputs=source.Inputs.Select(input=>VisitEnumeratedSource(input.Source)).ToArray();
            var id="enumerated"+nodes.Count;
            var properties=new Dictionary<string,string>{{"Expression",source.Expression},{"OutputType",source.OutputType??""}};
            for(var index=0;index<source.Inputs.Length;index++){
                properties["InputRole."+index]=source.Inputs[index].Role;
            }
            foreach(var argument in source.Arguments){properties["Argument."+argument.Key]=argument.Value;}
            if(source.Method is not null){properties["Implementation"]=source.Method;}
            if(source.MarkedInnerWhere){properties["GeneratedInnerWhereMarker"]=source.InnerWhereMarker();}
            if(source.Syntax.HasAnnotations(SetCallLowering.AddedDistinctAnnotation)){properties["RewriteReason"]="PreserveSetUniqueness";}
            var locations=PlanSourceLocation.Read(source.Syntax).ToList();
            if(locations.Count==0&&source.Syntax.SyntaxTree==planMethod.DeclaringSyntaxReferences.FirstOrDefault()?.SyntaxTree){
                locations.Add(new(source.Syntax.SyntaxTree.FilePath,source.Syntax.SpanStart,source.Syntax.Span.Length));
            }
            foreach(var location in locations.Distinct()){sourceLinks.Add((id,location));}
            var first=locations.FirstOrDefault();
            nodes.Add(new(id,source.Method is null?"EnumeratedInput":"LibraryOperator",source.Label,inputs,null,first.Path,first.Start,first.Length,properties));
            return id;
        }
        string Visit(Fragment fragment,ExecutionPlanOrigin? origin,(string Marker,string Label)? joinScan=null){
            var visitKey=(fragment,joinScan?.Marker);
            if(seen.TryGetValue(visitKey,out var existing)){return existing;}
            var id="fragment"+seen.Count;seen.Add(visitKey,id);var inputs=new List<string>();var properties=new Dictionary<string,string>();
            List<FuncFragment>? fragmentFunctions=null;
            if(fragment is Join loweredJoin){
                var hash=PlanSourceLocation.JoinLookupLocal(markedBody,loweredJoin.TransactionNumber,JoinPlanMethod.Hash);
                var pointOrHash=PlanSourceLocation.JoinLookupLocal(markedBody,loweredJoin.TransactionNumber,JoinPlanMethod.PointOrHash);
                if((hash is null)!=(pointOrHash is null)){
                    var lookupLocal=(hash??pointOrHash)!;
                    properties["PhysicalJoin.Method"]=(hash is not null?JoinPlanMethod.Hash:JoinPlanMethod.PointOrHash).ToString();
                    properties["PhysicalJoin.LookupLocal"]=state.ProfileBodyRenames.TryGetValue(lookupLocal,out var renamed)?renamed:lookupLocal;
                }
                if(loweredJoin.判断する演算箇所 is{} decisionSite){
                    properties["OptimizationDecision.Version"]="1";
                    properties["OptimizationDecision.Site"]=decisionSite;
                    if(loweredJoin.判断対象の演算ID is{} operatorId){
                        properties["OptimizationDecision.OperatorId"]=operatorId.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
                    }
                    if(loweredJoin.校正判定型 is{} selector){properties["OptimizationDecision.Selector"]=selector;}
                    properties["OptimizationDecision.Kind"]="JoinLookup";
                    properties["OptimizationDecision.Candidates"]="Hash,PrimaryKey";
                    properties["OptimizationDecision.Proof"]="ImportedIntegralPrimaryKey";
                    properties["OptimizationDecision.Calibration"]=loweredJoin.費用校正を使用できるか?"ReadSnapshot":"NotUsed";
                    if(loweredJoin.方式を比較できるか){properties["OptimizationDecision.Comparison"]="ScopedImportedJoin";}
                    if(loweredJoin.方式を固定できるか){properties["OptimizationDecision.Pinning"]="ReadSnapshot";}
                    if(loweredJoin.予約付きハッシュを使えるか){properties["OptimizationDecision.ReservedHash"]="ReadSnapshot";}
                    if(loweredJoin.型付き複合キーの校正を使えるか){properties["OptimizationDecision.TypedCompositeCalibration"]="ReadSnapshot";}
                    if(loweredJoin.整数キーの予約付きハッシュを使えるか){properties["OptimizationDecision.ReservedHashInt32"]="ReadSnapshot";}
                    if(loweredJoin.常駐モデルを使えるか){properties["OptimizationDecision.ResidentModel"]="ResidentInt32";}
                    if(loweredJoin.常駐モデルで整数キーのハッシュを選べるか){properties["OptimizationDecision.ResidentReservedHashInt32"]="ReadSnapshot";}
                }
            }
            if(fragment is SourceRootBase{EnumeratedPlan:{} enumerated}){
                inputs.Add(VisitEnumeratedSource(enumerated));
                properties["InputRole.0"]="source";
                properties["GeneratedSourceMarker"]=EnumeratedSourcePlan.Marker(fragment.FragmentIndex);
            }
            for(var type=fragment.GetType();type is not null&&typeof(Fragment).IsAssignableFrom(type);type=type.BaseType){
                foreach(var field in type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)){
                    var value=field.GetValue(fragment);var key=field.Name;if(key.StartsWith("<",StringComparison.Ordinal)&&key.IndexOf('>')>1){key=key.Substring(1,key.IndexOf('>')-1);}
                    if(value is FuncFragment function){
                        if(function.ExecutionNote is not null){executionNotes.Add(function.ExecutionNote);}
                        if(includeStageLocations&&function.HoistedLocals.Length!=0){(fragmentFunctions??=[]).Add(function);}
                    }
                    if(value is bool||value is Enum||value is string){properties["GeneratorState."+key]=value.ToString()??"";}
                    if(value is JoinConsumptionPlan||value is GroupByConsumptionPlan){properties["SelectedPlan."+key]=value.ToString()??"";}
                    if(value is JoinConsumptionPlan{Lookup:JoinLookupKind.Empty or JoinLookupKind.Singleton} fixedJoin){
                        properties["Calibration.JoinLookup.Requirement"]="None";
                        properties["Calibration.JoinLookup.SelectionStage"]="Generation";
                        properties["Calibration.JoinLookup.Route"]=fixedJoin.Lookup.ToString();
                    }
                    if(fragment is not PipelineEnumerable&&typeof(Fragment).IsAssignableFrom(field.FieldType)&&value is Fragment child){
                        string input;
                        if(fragment is JoinBase join&&child is Enumerable joinSource&&key is ("outerSource" or "innerSource")){
                            var outer=key=="outerSource";
                            var marker=PlanSourceLocation.JoinScanReceiverMarker(join.TransactionNumber,outer);
                            if(body.IndexOf(marker,StringComparison.Ordinal)>=0){
                                key=outer?"outer":"inner";
                                var scan=(marker,outer?"Join 左入力":"Join 右入力");
                                // 走査は入力の Where などに生の行を渡す。同じ入力式を両側で使っても走査は別に記録する。
                                input=joinSource is PipelineEnumerable?Visit(joinSource,origin,scan)
                                    :AddJoinScan(Visit(joinSource,origin),joinSource.ElementType,scan);
                            }else{input=Visit(child,origin);}
                            if(fragment is Join&&properties.ContainsKey("PhysicalJoin.Method")){
                                properties[outer?"PhysicalJoin.OuterInput":"PhysicalJoin.InnerInput"]=input;
                            }
                        }else{input=Visit(child,origin);}
                        if(!inputs.Contains(input)){properties["InputRole."+inputs.Count]=key;inputs.Add(input);}
                    }
                }
            }
            if(fragment is SelectManyBase{InnerWhere:{} retainedWhere}){
                properties["InputRole."+inputs.Count]="collectionSelector";
                inputs.Add(VisitEnumeratedSource(retainedWhere));
            }
            if(fragment is ProviderIterateTerminal){
                var marker=PlanSourceLocation.ScanReceiverMarker(fragment.FragmentIndex);
                if(body.IndexOf(marker,StringComparison.Ordinal)>=0){properties["GeneratedScanReceiverMarker"]=marker;}
            }
            if(includeStageLocations&&fragment is (PipelineTerminal or Count or Count_predicate)){
                var marker=PlanSourceLocation.PipelineTerminalMarker(fragment.FragmentIndex);
                if(body.IndexOf("/*"+marker+":begin*/",StringComparison.Ordinal)>=0){properties["GeneratedPipelineStageMarker"]=marker;}
            }
            if(includeStageLocations&&fragment is Count){
                var marker=QueryProbeMarkers.DirectCountInput(fragment.FragmentIndex);
                if(markedBody.IndexOf(QueryProbeMarkers.Comment(marker),StringComparison.Ordinal)>=0){properties["GeneratedCountInputMarker"]=marker;}
            }
            if(includeStageLocations&&fragment is Count_predicate&&QueryProfileSource.SupportsPredicateCount(target.SemanticModel.Compilation)){
                var marker=QueryProbeMarkers.PredicateCountInput(fragment.FragmentIndex);
                if(markedBody.IndexOf(QueryProbeMarkers.Comment(marker),StringComparison.Ordinal)>=0){
                    properties["GeneratedCountInputMarker"]=marker;
                    properties["GeneratedOperatorValueFlow"]="True";
                }
            }
            if(fragment is PipelineEnumerable pipeline){
                bool HasProjectionCode(string marker){
                    var start="/*"+marker+":begin*/";
                    return body.IndexOf(start,StringComparison.Ordinal)>=0||helpers.IndexOf(start,StringComparison.Ordinal)>=0;
                }
                var preceding=Visit(pipeline.Source,origin);
                if(joinScan is {} scan){preceding=AddJoinScan(preceding,pipeline.Source.ElementType,scan);}
                var ordinal=0;
                foreach(var stage in pipeline.Stages){
                    var stageInputs=new List<string>{preceding};
                    if(stage.SecondSource is not null){stageInputs.Add(Visit(stage.SecondSource,origin));}
                    if(stage.InnerWhere is {} innerWhere){stageInputs.Add(VisitEnumeratedSource(innerWhere));}
                    var stageId="stage"+nodes.Count;
                    foreach(var callback in new[]{stage.Func,stage.SecondFunc,stage.ThirdFunc}){
                        if(callback?.ExecutionNote is not null){executionNotes.Add(callback.ExecutionNote);}
                    }
                    var stageSource=stage.Func?.PlanSource;
                    var stageProperties=new Dictionary<string,string>{{"InputType",stage.InputType},{"OutputType",stage.OutputType},{"Implementation","Selected pipeline stage"},{"InnerIsArray",stage.InnerIsArray.ToString()},{"InnerIsList",stage.InnerIsList.ToString()},{"UsesIndex",stage.UsesIndex.ToString()},{"Descending",stage.Descending.ToString()},{"AggregatePlan",stage.AggregatePlan?.ToString()??"Unknown / not fused"},{"InputRole.0","source"}};
                    if(stageInputs.Count>1){stageProperties["InputRole.1"]=stage.InnerWhere is null?"second":"collectionSelector";}
                    if(stage.Kind==PipelineStageKind.Where&&stageSource is {} predicate){
                        stageProperties["GeneratedPredicateMarker"]=ConditionMarker(predicate.Path,predicate.Start,predicate.Length);
                    }
                    if(includeStageLocations&&stage.Kind is (PipelineStageKind.OrderBy or PipelineStageKind.OrderByDescending
                        or PipelineStageKind.ThenBy or PipelineStageKind.ThenByDescending or PipelineStageKind.Take or PipelineStageKind.Select)){
                        var marker=PlanSourceLocation.PipelineStageMarker(fragment.FragmentIndex,ordinal);
                        if(stage.Kind!=PipelineStageKind.Select||body.IndexOf("/*"+marker+":begin*/",StringComparison.Ordinal)>=0){
                            stageProperties["GeneratedPipelineStageMarker"]=marker;
                            if(stage.Kind==PipelineStageKind.Select&&supportsSelectValues){
                                stageProperties["GeneratedOperatorValueFlow"]="True";
                            }
                        }
                    }
                    if(stage.Func?.FusedPlanSources is {Length:>1} sources){
                        stageProperties["GeneratedFusedMarker"]=PlanSourceLocation.FusedMarker(sources);
                        foreach(var location in sources){sourceLinks.Add((stageId,location));}
                    }
                    if(includeStageLocations&&stage.Kind==PipelineStageKind.Select
                        &&stage.Func is InlinedScalarFunc{AnyBranches:{} branches} projection
                        &&HasProjectionCode(projection.AnyMarker("condition"))
                        &&HasProjectionCode(projection.AnyMarker("true"))
                        &&HasProjectionCode(projection.AnyMarker("false"))){
                        var inputProbe=QueryProbeMarkers.ProjectionAnyInput(projection.ScalarFragment.FragmentIndex);
                        var inputComment=QueryProbeMarkers.Comment(inputProbe);
                        var hasInputProbe=QueryProfileSource.SupportsPredicateCount(target.SemanticModel.Compilation)
                            &&(markedBody.IndexOf(inputComment,StringComparison.Ordinal)>=0||helpers.IndexOf(inputComment,StringComparison.Ordinal)>=0);
                        var whenTrue=AddProjectionNode("Any","PipelineStage",branches.WhenTrue,"true",ProjectionInputs());
                        var whenFalse=AddProjectionNode("Any","PipelineStage",branches.WhenFalse,"false",ProjectionInputs());
                        var condition=AddProjectionNode("条件分岐","Conditional",branches.Condition,"condition",[whenTrue,whenFalse]);
                        stageProperties["GeneratedProjectionInput"]=condition;
                        stageProperties["InputRole."+stageInputs.Count]="projection";
                        stageInputs.Add(condition);

                        string[] ProjectionInputs(){
                            if(!hasInputProbe){return [];}
                            var inputId="projection"+nodes.Count;
                            nodes.Add(new(inputId,"EnumeratedInput","投影の値",[],origin?.QueryId,null,0,0,new()));
                            return [inputId];
                        }
                        string AddProjectionNode(string label,string kind,PlanSourceLocation location,string part,string[] branchInputs){
                            var projectionId="projection"+nodes.Count;
                            var projectionProperties=new Dictionary<string,string>{{"GeneratedPipelineStageMarker",projection.AnyMarker(part)}};
                            if(part!="condition"){
                                projectionProperties["GeneratedProjectionBranch"]=part=="true"?"True":"False";
                                if(hasInputProbe){
                                    projectionProperties["GeneratedOperatorValueFlow"]="True";
                                    if(part=="true"){projectionProperties["GeneratedProjectionAnyInputMarker"]=inputProbe;}
                                }
                            }
                            else{
                                projectionProperties["InputRole.0"]="whenTrue";
                                projectionProperties["InputRole.1"]="whenFalse";
                            }
                            sourceLinks.Add((projectionId,location));
                            nodes.Add(new(projectionId,kind,label,branchInputs,origin?.QueryId,location.Path,location.Start,location.Length,projectionProperties));
                            return projectionId;
                        }
                    }
                    var functions=new[]{stage.Func,stage.SecondFunc,stage.ThirdFunc}.OfType<FuncFragment>();
                    if(stage.AggregatePlan is{} aggregate){functions=functions.Concat(aggregate.Items.Select(item=>item.InnerFunc).OfType<FuncFragment>());}
                    nodes.Add(new(stageId,"PipelineStage",stage.Kind.ToString(),stageInputs.ToArray(),origin?.QueryId,stageSource?.Path??origin?.Path,stageSource?.Start??origin?.Start??0,stageSource?.Length??origin?.Length??0,stageProperties){
                        Hoists=AppliedHoists(functions)
                    });
                    var probe=QueryProbeMarkers.Stage(fragment.FragmentIndex,ordinal++);
                    if(!profileStages.ContainsKey(probe)){profileStages.Add(probe,(stageId,stage.Kind.ToString()));}
                    preceding=stageId;
                }
                inputs.Add(preceding);
            }
            var label=fragment.GetType().Name;var arity=label.IndexOf('`');if(arity>=0){label=label.Substring(0,arity);}
            if(fragment is Count_predicate&&properties.ContainsKey("GeneratedCountInputMarker")){
                label=fragment is LongCount_predicate?"LongCount":"Count";
            }
            properties["Implementation"]=fragment.GetType().FullName??label;properties["AlgorithmDetails"]="Only explicitly recorded decisions are known";properties["SourceMapping"]=origin?.Level??"Unknown";properties["LoweredExpression"]=origin?.Expression??"";
            var generatedHoist=includeStageLocations&&fragment is PipelineTerminal terminal?terminal.DirectOrderLengthHoist:null;
            nodes.Add(new(id,"Fragment",label,inputs.Distinct().ToArray(),origin?.QueryId,origin?.Path,origin?.Start??0,origin?.Length??0,properties){
                Hoists=AppliedHoists(fragmentFunctions,generatedHoist)
            });
            return id;
        }
        ExecutionPlanHoist[]? AppliedHoists(IEnumerable<FuncFragment>? functions,ExecutionPlanHoist? generated=null){
            if(!includeStageLocations||functions is null&&generated is null){return null;}
            IEnumerable<ExecutionPlanHoist> candidates=(functions??[]).SelectMany(function=>function.HoistedLocals).Select(local=>local.Trace).OfType<ExecutionPlanHoist>();
            if(generated is not null){candidates=candidates.Append(generated);}
            var applied=candidates
                .Where(trace=>body.IndexOf("/*"+trace.Marker+":begin*/",StringComparison.Ordinal)>=0
                    ||helpers.IndexOf("/*"+trace.Marker+":begin*/",StringComparison.Ordinal)>=0)
                .Distinct().ToArray();
            return applied.Length>0?applied:null;
        }
        foreach(var fragment in state.GeneratedFragments){state.PlanOrigins.TryGetValue(fragment,out var origin);Visit(fragment,origin);}
        foreach(var note in executionNotes.Distinct(StringComparer.Ordinal)){
            builder.AppendLine("    // "+GeneratedExecutionAnnotations.Clean(note));
        }
        foreach(var decision in state.Trace?.CreateDocument().Events ?? Array.Empty<OptimizationTraceEvent>()){
            if(decision.Layer!=OptimizationLayer.Pipeline||!decision.RuleId.EndsWith("Plan",StringComparison.Ordinal)){continue;}
            nodes.Add(new("decision"+nodes.Count,"LoweringDecision",decision.RuleId,[],null,null,0,0,new(){{"Before",decision.Before},{"After",decision.After},{"NodePath",decision.NodePath}}));
        }
        // 生成本文の制御構造は実際の条件を添えるための補助情報。LINQ/物理方式の復元には使わない。
        var bodyTree=CSharpSyntaxTree.ParseText("class C{void M(){"+body+"}}",new CSharpParseOptions(LanguageVersion.Preview));
        foreach(var condition in bodyTree.GetRoot().DescendantNodes().OfType<IfStatementSyntax>()){
            nodes.Add(new("branch"+nodes.Count,"RuntimeCondition",condition.Condition.ToString(),[],"method",null,0,0,new(){{"Role","Generated runtime branch; selected branch is not measured"}}));
        }
        var semantics=new SemanticCapture(nodes,sourceLinks);
        if(source is not null){semantics.ReadExpressions(source,target.SemanticModel.Compilation.GetSemanticModel(source.SyntaxTree));}
        var caller=target.SemanticModel.GetEnclosingSymbol(target.Invocation.SpanStart);
        while(caller is IMethodSymbol{MethodKind:MethodKind.AnonymousFunction}){caller=caller.ContainingSymbol;}
        var document=new ExecutionPlanDocument(2,planMethod.ToDisplayString(),GeneratedExecutionAnnotations.ToolVersion,Hash(source?.ToFullString()??""),Hash(body),Array.Empty<ExecutionPlanNode>(),semantics.LimitTrace((state.Trace??new OptimizationTraceCollector(planMethod.ToDisplayString())).CreateDocument()),GeneratedExecutionAnnotations.ToolBuild){
            StandaloneView=target.StandaloneView is not null,
            // 名前付きクエリでは、DB 生成器が出した実行入口の呼出箇所を計測の識別子にする。
            CallSite=new(target.SourcePath,target.Invocation.SpanStart,target.Invocation.Span.Length,caller?.ToDisplayString()??target.ContainingMethodName)
        };
        var json=semantics.Serialize(document,out var captured);
        if(json is null){builder.AppendLine("    // Execution plan omitted: essential metadata exceeds the 2 MiB budget.");return;}
        drafts.Add(new(json,captured!){EntryId=(planMethod.AssociatedSymbol??planMethod).GetDocumentationCommentId()});
        if(state.GeneratedFragments.Count==1&&seen.TryGetValue((state.GeneratedFragments[0],null),out var rootId)&&captured!.Nodes.Any(node=>node.Id==rootId)){profile=new(captured,rootId,profileStages);}
        var literal=Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(json,true);
        builder.AppendLine("    [global::Seamless.FLinq.ExecutionPlanAttribute(2,"+literal+")]");
    }
    private static bool IsOriginalOperator(ISymbol? symbol)=>symbol is IMethodSymbol method&&
        (method.ReducedFrom??method).ContainingType.ToDisplayString() is "System.Linq.Enumerable" or "Seamless.Linq.Set" or "Seamless.Linq.Enumerable";
    private sealed class SemanticCapture{
        private const int NodeLimit=2048;
        private const int EdgeLimit=8192;
        private const int ExpressionLimit=256;
        private const int DepthLimit=24;
        private const int TextLimit=2048;
        private const int ByteLimit=2*1024*1024;
        private readonly List<ExecutionPlanNode> nodes=new();
        private readonly List<ExecutionPlanEdge> edges=new();
        private readonly HashSet<ExecutionPlanEdge> uniqueEdges=new();
        private readonly HashSet<string> diagnostics=new(StringComparer.Ordinal);
        private readonly Dictionary<(int Start,int Length),string> expressions=new();
        private int omitted;

        internal SemanticCapture(List<ExecutionPlanNode> original,List<(string Id,PlanSourceLocation Location)> sourceLinks){
            this.omitted=Math.Max(0,original.Count-NodeLimit);
            if(this.omitted>0){this.diagnostics.Add("Metadata.NodeLimit=2048");}
            foreach(var node in original.Take(NodeLimit)){
                var layer="Unknown";var edgeKind="Unknown";
                switch(node.Kind){
                    case "SourceOperator":case "SourceInput":layer="Original";edgeKind="OriginalDataFlow";break;
                    case "Fragment":case "PipelineStage":case "LibraryOperator":case "EnumeratedInput":layer="Selected";edgeKind="SelectedReference";break;
                    case "LoweringDecision":layer="Optimization";break;
                    case "RuntimeCondition":layer="GeneratedControl";break;
                }
                node.Properties.TryGetValue("OutputType",out var outputType);
                this.nodes.Add(this.LimitNode(node with{Layer=layer,OutputType=outputType}));
                for(var index=0;index<node.Inputs.Length;index++){
                    this.Edge(node.Inputs[index],node.Id,edgeKind,node.Properties.TryGetValue("InputRole."+index,out var role)?role:null);
                }
            }
            var sourceNodes=this.nodes.Where(node=>node.Kind=="SourceOperator"||node.Kind=="SourceInput").ToLookup(node=>(node.SourcePath,node.Start,node.Length));
            foreach(var node in this.nodes.Where(node=>node.Layer=="Selected")){
                foreach(var source in sourceNodes[(node.SourcePath,node.Start,node.Length)]){this.Edge(source.Id,node.Id,"SourceMapping","Lowered from");}
            }
            foreach(var link in sourceLinks){
                foreach(var source in sourceNodes[(link.Location.Path,link.Location.Start,link.Location.Length)]){
                    this.Edge(source.Id,link.Id,"SourceMapping","Lowered from");
                }
            }
        }

        private void Edge(string from,string to,string kind,string? role=null){
            var edge=new ExecutionPlanEdge(from,to,kind,role);
            if(this.uniqueEdges.Contains(edge)){return;}
            if(this.edges.Count>=EdgeLimit){this.diagnostics.Add("Metadata.EdgeLimit=8192");return;}
            this.uniqueEdges.Add(edge);this.edges.Add(edge);
        }

        private string Text(string value){
            if(value.Length<=TextLimit){return value;}
            this.diagnostics.Add("Metadata.TextLimit=2048");
            return value.Substring(0,WholeCharacterLength(value,0,TextLimit-1))+"…";
        }

        private ExecutionPlanNode LimitNode(ExecutionPlanNode node){
            var path=node.SourcePath;var outputType=node.OutputType;
            if(path is{Length:>TextLimit}){path=null;this.diagnostics.Add("Metadata.SourcePathOmittedByLimit");}
            if(outputType is{Length:>TextLimit}){outputType=null;this.diagnostics.Add("Metadata.OutputTypeOmittedByLimit");}
            return node with{Label=this.Text(node.Label),SourcePath=path,OutputType=outputType,Properties=node.Properties.ToDictionary(pair=>pair.Key,pair=>this.Text(pair.Value),StringComparer.Ordinal)};
        }

        internal void ReadExpressions(SyntaxNode source,SemanticModel model){
            var operators=this.nodes.Where(node=>node.Kind=="SourceOperator").ToDictionary(node=>(node.SourcePath,node.Start,node.Length),node=>node.Id);
            foreach(var invocation in source.DescendantNodes().OfType<InvocationExpressionSyntax>()){
                if(!operators.TryGetValue((source.SyntaxTree.FilePath,invocation.SpanStart,invocation.Span.Length),out var sourceId)){continue;}
                if(model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method){
                    if(method.ReducedFrom is{} extension&&invocation.Expression is MemberAccessExpressionSyntax receiver){
                        this.InputRole(receiver.Expression,extension.Parameters[0].Name,sourceId);
                    }
                    foreach(var argument in invocation.ArgumentList.Arguments){
                        if(model.GetOperation(argument) is IArgumentOperation{Parameter:{} parameter}){this.InputRole(argument.Expression,parameter.Name,sourceId);}
                    }
                }
                foreach(var argument in invocation.ArgumentList.Arguments){
                    if(argument.Expression is LambdaExpressionSyntax lambda){
                        if(lambda.Body is ExpressionSyntax expression){
                            var id=this.Expression(expression,model,0);
                            if(id is not null){this.Edge(id,sourceId,"SourceMapping","Lambda body");}
                        }else if(lambda.Body is BlockSyntax block){
                            this.diagnostics.Add("Metadata.StatementLambdaPartiallyExpanded");
                            foreach(var returned in block.DescendantNodes().OfType<ReturnStatementSyntax>()){
                                if(returned.Expression is null){continue;}
                                var id=this.Expression(returned.Expression,model,0);
                                if(id is not null){this.Edge(id,sourceId,"SourceMapping","Lambda return");}
                            }
                        }
                    }else if(model.GetTypeInfo(argument.Expression).ConvertedType?.TypeKind==TypeKind.Delegate){
                        var id=this.Expression(argument.Expression,model,0);
                        if(id is not null){this.Edge(id,sourceId,"SourceMapping","Delegate argument; body not expanded");}
                    }
                }
                var nodeIndex=this.nodes.FindIndex(node=>node.Id==sourceId);
                this.nodes[nodeIndex]=this.LimitNode(this.nodes[nodeIndex] with{OutputType=model.GetTypeInfo(invocation).Type?.ToDisplayString()});
            }
        }

        private void InputRole(ExpressionSyntax expression,string role,string target){
            if(expression is not InvocationExpressionSyntax){return;}
            var id="source"+expression.SpanStart+"_"+expression.Span.Length;
            var index=this.edges.FindIndex(edge=>edge.From==id&&edge.To==target&&edge.Kind=="OriginalDataFlow");
            if(index<0){return;}
            var previous=this.edges[index];var current=previous with{InputRole=role};
            this.uniqueEdges.Remove(previous);this.uniqueEdges.Add(current);this.edges[index]=current;
        }

        private string? Expression(ExpressionSyntax expression,SemanticModel model,int depth){
            var key=(expression.SpanStart,expression.Span.Length);
            if(this.expressions.TryGetValue(key,out var existing)){return existing;}
            if(depth>DepthLimit||this.expressions.Count>=ExpressionLimit||this.nodes.Count>=NodeLimit){
                this.omitted++;this.diagnostics.Add("Metadata.ExpressionLimit=256;Depth=24;Nodes=2048");return null;
            }
            var id="expression"+expression.SpanStart+"_"+expression.Span.Length;this.expressions.Add(key,id);
            var inputs=new List<string>();
            var properties=new Dictionary<string,string>{{"Expression",expression.ToString()},{"Language","C#"},{"Evaluation","Original expression; not an independent runtime measurement"}};
            var operation=model.GetOperation(expression);var label=operation?.Kind.ToString()??expression.Kind().ToString();
            void Input(ExpressionSyntax child,string role){var childId=this.Expression(child,model,depth+1);if(childId is not null){inputs.Add(childId);this.Edge(childId,id,"ExpressionDependency",role);}}
            switch(expression){
                case BinaryExpressionSyntax binary:
                    label=BinaryLabel(binary,operation as IBinaryOperation);Input(binary.Left,"Left");Input(binary.Right,"Right");
                    if(operation is IBinaryOperation binaryOperation){
                        properties["OperatorKind"]=binaryOperation.OperatorKind.ToString();properties["Checked"]=binaryOperation.IsChecked.ToString();properties["Lifted"]=binaryOperation.IsLifted.ToString();
                        if(binaryOperation.OperatorMethod is{} operatorMethod){properties["OperatorMethod"]=operatorMethod.ToDisplayString();}
                    }
                    if(binary.IsKind(SyntaxKind.LogicalAndExpression)||binary.IsKind(SyntaxKind.LogicalOrExpression)||binary.IsKind(SyntaxKind.CoalesceExpression)){properties["Evaluation"]="ShortCircuit";}
                    break;
                case PrefixUnaryExpressionSyntax unary:
                    Input(unary.Operand,"Operand");break;
                case ParenthesizedExpressionSyntax parentheses:
                    label="Parentheses";Input(parentheses.Expression,"Value");break;
                case CastExpressionSyntax cast:
                    label="Convert";Input(cast.Expression,"Value");break;
                case ConditionalExpressionSyntax conditional:
                    label="Conditional";properties["Evaluation"]="Conditional";Input(conditional.Condition,"Condition");Input(conditional.WhenTrue,"When true");Input(conditional.WhenFalse,"When false");break;
                case MemberAccessExpressionSyntax member:
                    label=member.Name.Identifier.ValueText;Input(member.Expression,"Receiver");break;
                case ElementAccessExpressionSyntax element:
                    label="ElementAccess";Input(element.Expression,"Receiver");foreach(var argument in element.ArgumentList.Arguments){Input(argument.Expression,"Index");}break;
                case InvocationExpressionSyntax invocation:
                    label="Call";
                    if(model.GetSymbolInfo(invocation).Symbol is IMethodSymbol calledMethod){properties["Method"]=calledMethod.ToDisplayString();if(calledMethod.MethodKind==MethodKind.DelegateInvoke){label="DelegateCall";}}
                    if(invocation.Expression is MemberAccessExpressionSyntax receiver&&model.GetSymbolInfo(receiver.Expression).Symbol is not INamedTypeSymbol){Input(receiver.Expression,"Receiver");}
                    foreach(var argument in invocation.ArgumentList.Arguments){Input(argument.Expression,"Argument");}break;
                case IdentifierNameSyntax identifier:
                    label=identifier.Identifier.ValueText;break;
                case LiteralExpressionSyntax literal:
                    label=literal.Token.ValueText;break;
                case AnonymousObjectCreationExpressionSyntax anonymous:
                    label="AnonymousObject";foreach(var initializer in anonymous.Initializers){Input(initializer.Expression,initializer.NameEquals?.Name.Identifier.ValueText??"Member");}break;
                case ObjectCreationExpressionSyntax creation:
                    label="New";if(creation.ArgumentList is not null){foreach(var argument in creation.ArgumentList.Arguments){Input(argument.Expression,"Argument");}}
                    if(creation.Initializer is not null){foreach(var value in creation.Initializer.Expressions){Input(value,"Initializer");}}break;
                case ImplicitObjectCreationExpressionSyntax implicitCreation:
                    label="New";foreach(var argument in implicitCreation.ArgumentList.Arguments){Input(argument.Expression,"Argument");}
                    if(implicitCreation.Initializer is not null){foreach(var value in implicitCreation.Initializer.Expressions){Input(value,"Initializer");}}break;
                case TupleExpressionSyntax tuple:
                    label="Tuple";foreach(var argument in tuple.Arguments){Input(argument.Expression,argument.NameColon?.Name.Identifier.ValueText??"Element");}break;
                case ConditionalAccessExpressionSyntax access:
                    label="ConditionalAccess";properties["Evaluation"]="NullConditional";Input(access.Expression,"Receiver");Input(access.WhenNotNull,"When not null");break;
                case ThisExpressionSyntax:
                    label="this";break;
                default:
                    properties["Expansion"]="Not expanded";this.diagnostics.Add("Metadata.ExpressionKindNotExpanded="+expression.Kind());break;
            }
            var typeInfo=model.GetTypeInfo(expression);var type=typeInfo.Type??typeInfo.ConvertedType;var nullability="Unknown";
            if(type is not null){
                if(type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T||type.NullableAnnotation==NullableAnnotation.Annotated){nullability="Nullable";}
                else if(type.IsValueType||type.NullableAnnotation==NullableAnnotation.NotAnnotated){nullability="NotNullable";}
                properties["NullableAnnotation"]=type.NullableAnnotation.ToString();
            }
            if(expression.IsKind(SyntaxKind.NullLiteralExpression)){nullability="Nullable";}
            if(this.nodes.Count>=NodeLimit){this.omitted++;this.diagnostics.Add("Metadata.NodeLimit=2048");return null;}
            this.nodes.Add(this.LimitNode(new(id,"Expression",label,inputs.ToArray(),"method",expression.SyntaxTree.FilePath,expression.SpanStart,expression.Span.Length,properties){Layer="OriginalExpression",OutputType=type?.ToDisplayString(),Nullability=nullability,Measurement="NotIndependentlyMeasured"}));
            return id;
        }

        private static string BinaryLabel(BinaryExpressionSyntax syntax,IBinaryOperation? operation){
            if(syntax.IsKind(SyntaxKind.EqualsExpression)){return "Equal";}
            if(syntax.IsKind(SyntaxKind.NotEqualsExpression)){return "NotEqual";}
            return operation?.OperatorKind.ToString()??syntax.Kind().ToString();
        }

        internal OptimizationTraceDocument LimitTrace(OptimizationTraceDocument trace){
            if(trace.Events.Length>256||trace.LayerTerminations.Length>256||trace.Summary.AppliedRuleNames.Length>256){this.diagnostics.Add("Metadata.OptimizationTraceLimit=256");}
            return trace with{
                Events=trace.Events.Take(256).Select(item=>item with{Before=this.Text(item.Before),After=this.Text(item.After),Phase=this.Text(item.Phase),RuleId=this.Text(item.RuleId),NodeId=this.Text(item.NodeId),NodePath=this.Text(item.NodePath),ParentKind=this.Text(item.ParentKind)}).ToArray(),
                LayerTerminations=trace.LayerTerminations.Take(256).ToArray(),
                Summary=trace.Summary with{AppliedRuleNames=trace.Summary.AppliedRuleNames.Take(256).Select(this.Text).ToArray()}
            };
        }

        internal string? Serialize(ExecutionPlanDocument document,out ExecutionPlanDocument? captured){
            captured=null;
            var traceCleared=false;
            while(true){
                var ids=new HashSet<string>(this.nodes.Select(node=>node.Id),StringComparer.Ordinal);
                var outputNodes=this.nodes.Select(node=>node with{Inputs=node.Inputs.Where(ids.Contains).ToArray()}).ToArray();
                var outputEdges=this.edges.Where(edge=>ids.Contains(edge.From)&&ids.Contains(edge.To)).ToArray();
                var output=document with{Nodes=outputNodes,Edges=outputEdges,MetadataComplete=this.diagnostics.Count==0,OmittedNodeCount=this.omitted,Diagnostics=this.diagnostics.OrderBy(item=>item,StringComparer.Ordinal).ToArray()};
                var json=NetStandardJson.Serialize(output);
                if(Encoding.UTF8.GetByteCount(json)<=ByteLimit){captured=output;return json;}
                this.diagnostics.Add("Metadata.ByteLimit=2097152");
                if(this.nodes.Count>0){var remove=Math.Max(1,this.nodes.Count/4);this.nodes.RemoveRange(this.nodes.Count-remove,remove);this.omitted+=remove;continue;}
                if(traceCleared){return null;}
                document=document with{Trace=document.Trace with{Events=Array.Empty<OptimizationTraceEvent>(),LayerTerminations=Array.Empty<OptimizationLayerTermination>(),Summary=document.Trace.Summary with{AppliedRuleNames=Array.Empty<string>()}}};
                traceCleared=true;
            }
        }
    }

    // 表示の省略と UTF-8 への分割変換では、サロゲートペアの途中で切らない。
    private static int WholeCharacterLength(string value,int start,int limit){
        var count=Math.Min(limit,value.Length-start);
        return start+count<value.Length&&char.IsSurrogatePair(value,start+count-1)?count-1:count;
    }

    internal static string Hash(string value){
        const int chunk=4096;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(Math.Min(chunk,value.Length)));
        try{
            for(var start=0;start<value.Length;){
                var count=WholeCharacterLength(value,start,chunk);
                var bytes=Encoding.UTF8.GetBytes(value,start,count,buffer,0);
                hash.AppendData(buffer,0,bytes);
                start+=count;
            }
        }finally{ArrayPool<byte>.Shared.Return(buffer,clearArray:true);}
        return BitConverter.ToString(hash.GetHashAndReset()).Replace("-","");
    }
}
