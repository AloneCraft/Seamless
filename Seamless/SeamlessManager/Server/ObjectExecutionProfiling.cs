using System.Diagnostics;
using System.Text.Json;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal static class ObjectExecutionProfiling{
    // 3つの最大4096文字のmetadataをJSONエスケープする最悪値も含め、1MiB枠に収める。
    internal const int MaximumRegions=8,MaximumResponseBytes=1024*1024;
    internal static QueryProfileSnapshot CaptureReplay(QueryProfiler profiler,ObjectExecutionMeasurement measurement){
        var snapshot=profiler.Complete();
        var flowRegions=snapshot.Regions.Where(region=>region.FlowEvents is{Length:>0})
            .Select(region=>(Region:region,Key:PlanKey(region.Target)));
        var flows=flowRegions.GroupBy(value=>value.Key,StringComparer.Ordinal).SelectMany(plan=>{
            var complete=snapshot.Complete&&plan.All(value=>value.Region.Complete&&!value.Region.FlowTruncated);
            return ProjectFlows(plan.Key,plan.SelectMany(value=>value.Region.FlowEvents!),measurement.StartedTimestamp,
                complete,plan.All(value=>value.Region.InputCountKnown));
        }).ToArray();
        if(flows.Length>0){measurement.OperatorFlows=flows;}
        return snapshot;
    }
    private static QueryExecutionOperatorFlow[] ProjectFlows(string planKey,IEnumerable<QueryProfileFlowEvent> events,long started,bool complete,bool inputCountKnown){
        return events.GroupBy(value=>value.NodeId,StringComparer.Ordinal).Select(node=>{
            var scalar=node.Any(value=>value.Scalar);
            var incoming=node.Where(value=>!value.Output&&value.Upstream is not null).GroupBy(value=>value.Upstream!,StringComparer.Ordinal)
                .Select(edge=>new QueryExecutionEdgeFlow(edge.Key,Times(edge,false))).ToArray();
            return new QueryExecutionOperatorFlow(planKey,node.Key,Times(node,false),Times(node,true),complete&&(!scalar||inputCountKnown)){
                Scalar=scalar,Incoming=incoming.Length==0?null:incoming
            };
        }).ToArray();
        long[] Times(IEnumerable<QueryProfileFlowEvent> source,bool output)=>source.Where(value=>value.Output==output)
            .Select(value=>Stopwatch.GetElapsedTime(started,value.Timestamp).Ticks).Order().ToArray();
    }
    internal static QueryOptimizationReplay AddStageProfile(QueryOptimizationReplay replay,QueryProfileSnapshot snapshot,ExecutionPlanDocument[] plans,long started,long ended){
        var regions=new List<QueryStageWhereRegion>();
        var operatorRegions=new List<QueryStageOperatorRegion>();
        foreach(var region in snapshot.Regions){
            var planKey=PlanKey(region.Target);
            var plan=Array.Find(plans,plan=>QueryVisualizationData.PlanKey(plan)==planKey);
            if(plan is null){continue;}
            var counts=(region.WhereCounts??[]).Where(count=>Array.Exists(plan.Nodes,node=>node.Id==count.NodeId&&IsMeasuredWhere(node)))
                .Select(count=>new ObjectExecutionWhereCount(count.NodeId,count.InputCount,count.OutputCount)).ToArray();
            if(counts.Length>0){regions.Add(new(planKey,region.InstanceId,region.Complete,counts));}
            if(region.FlowEvents is not {Length:>0} events){continue;}
            var nodes=plan.Nodes.Select(node=>(node.Id,Label:FlowLabel(node)))
                .Where(node=>node.Id.Length<=32&&node.Label.Length is >0 and <=64)
                .ToDictionary(node=>node.Id,node=>node.Label,StringComparer.Ordinal);
            var recorded=events.Where(item=>item.Timestamp>=started&&item.Timestamp<=ended&&nodes.ContainsKey(item.NodeId)).ToArray();
            if(recorded.Length==0){continue;}
            var labels=recorded.Select(item=>item.NodeId).Distinct(StringComparer.Ordinal).ToDictionary(id=>id,id=>nodes[id],StringComparer.Ordinal);
            // 再生の接続には、生成計画にも記録された入力辺を使う。
            for(var index=0;index<recorded.Length;index++){
                var item=recorded[index];
                if(item.Upstream is {} source&&(!labels.ContainsKey(source)||!MatchesRecordedTransfer(plan,source,item))){
                    recorded[index]=item with{Upstream=null};
                }
            }
            var complete=snapshot.Complete&&region.Complete&&!region.FlowTruncated&&recorded.Length==events.Length;
            var flows=ProjectFlows(planKey,recorded,started,complete,region.InputCountKnown);
            var replayRegion=new QueryStageOperatorRegion(region.InstanceId,flows,labels);
            Dictionary<string,Dictionary<string,string>>? joinInputRoles=null;
            foreach(var flow in flows.Where(flow=>labels[flow.NodeId]=="Join"&&flow.Incoming is {Length:>0})){
                foreach(var input in flow.Incoming!){
                    var role=Array.Find(plan.Edges,edge=>edge.To==flow.NodeId&&edge.From==input.SourceNodeId
                        &&edge.Kind=="SelectedReference"&&edge.InputRole is "outer" or "inner")?.InputRole;
                    if(role is null){continue;}
                    joinInputRoles??=new(StringComparer.Ordinal);
                    if(!joinInputRoles.TryGetValue(flow.NodeId,out var roles)){joinInputRoles.Add(flow.NodeId,roles=new(StringComparer.Ordinal));}
                    roles.Add(input.SourceNodeId,role);
                }
            }
            if(joinInputRoles is not null){replayRegion=replayRegion with{JoinInputRoles=joinInputRoles};}
            var sampleable=plan.Nodes.Where(node=>labels.ContainsKey(node.Id)&&IsSampleableOperator(node)).Select(node=>node.Id).ToArray();
            if(sampleable.Length>0){replayRegion=replayRegion with{SampleableNodes=sampleable};}
            if(recorded.Length==events.Length&&region.StagePortCounts is{} ports){
                replayRegion=replayRegion with{Totals=flows.ToDictionary(flow=>flow.NodeId,flow=>{
                    Dictionary<string,long>? incoming=null;
                    if(flow.Incoming is{} edges&&region.StageTransferCounts is{} transfers){
                        foreach(var edge in edges){
                            if(transfers.TryGetValue((flow.NodeId,edge.SourceNodeId),out var count)){
                                (incoming??=new(StringComparer.Ordinal)).Add(edge.SourceNodeId,count);
                            }
                        }
                    }
                    return new QueryStageOperatorTotals(ports.GetValueOrDefault((flow.NodeId,false)),ports.GetValueOrDefault((flow.NodeId,true)),incoming);
                },StringComparer.Ordinal)};
            }
            operatorRegions.Add(replayRegion);
        }
        replay=replay with{WhereRegions=regions.Count==0?null:regions.ToArray(),DroppedWhereProfileRegions=snapshot.DroppedRegions};
        if(snapshot.OptimizationDecisions is{} decisions){
            var withDecisions=replay with{OptimizationDecisions=QueryVisualizationData.BindOptimizationDecisions(decisions,plans)};
            if(JsonSerializer.SerializeToUtf8Bytes(withDecisions,ManagementJson.Options).Length<=StageReplayCapture.MaximumResponseBytes-1024){
                replay=withDecisions;
            }else{
                replay=replay with{OptimizationDecisions=decisions with{
                    Decisions=[],DroppedDecisions=decisions.DroppedDecisions+decisions.Decisions.Length
                }};
            }
        }
        if(operatorRegions.Count==0){return replay;}
        // 保存ファイルの実行 ID や成果物ハッシュの分を残す。
        var result=replay with{OperatorRegions=operatorRegions.ToArray()};
        if(JsonSerializer.SerializeToUtf8Bytes(result,ManagementJson.Options).Length<=StageReplayCapture.MaximumResponseBytes-1024){return result;}
        return replay with{OperatorRegionsOmitted=true};
    }
    private static bool MatchesRecordedTransfer(ExecutionPlanDocument plan,string source,QueryProfileFlowEvent target){
        if(SelectedEdge(source,target.NodeId)){return true;}
        if(!Array.Exists(plan.Nodes,node=>node.Id==target.NodeId&&node is {Kind:"Fragment",Label:"PipelineTerminal"}
            &&(target.Scalar?node.Properties.GetValueOrDefault("GeneratorState.terminalKind")=="Sum"
                :node.Properties.GetValueOrDefault("GeneratorState.terminalKind") is "ToArray" or "ToList"))){return false;}
        // 終端の入力イベントは、最後の段を包む PipelineEnumerable を経由する場合がある。
        return Array.Exists(plan.Nodes,node=>node is {Kind:"Fragment",Label:"PipelineEnumerable",Inputs.Length:1}
            &&node.Inputs[0]==source&&SelectedEdge(source,node.Id)&&SelectedEdge(node.Id,target.NodeId));

        bool SelectedEdge(string from,string to)=>Array.Exists(plan.Edges,edge=>edge.Kind=="SelectedReference"&&edge.From==from&&edge.To==to);
    }
    internal static bool IsMeasuredWhere(ExecutionPlanNode node)=>
        node.Label=="Where"&&(node.Kind=="PipelineStage"
            ||node.Kind=="LibraryOperator"&&node.Properties.ContainsKey("GeneratedInnerWhereMarker"));
    internal static bool IsSampleableOperator(ExecutionPlanNode node)=>
        (node is {Kind:"PipelineStage",Label:"Select" or "Count" or "LongCount" or "Any"}
            ||node is {Kind:"Fragment",Label:"Count" or "LongCount"}&&node.Properties.ContainsKey("GeneratedCountInputMarker"))
        &&node.Properties.GetValueOrDefault("GeneratedOperatorValueFlow")=="True";

    private static string FlowLabel(ExecutionPlanNode node){
        if(node.Label=="PipelineTerminal"&&node.Properties.TryGetValue("GeneratorState.terminalKind",out var terminal)){return terminal;}
        if(node.Label=="Any"&&node.Properties.TryGetValue("GeneratedProjectionOperand",out var operand)){
            if(operand=="Left"){return QueryStageOperatorRegion.AnyOnLeft;}
            if(operand=="Right"){return QueryStageOperatorRegion.AnyOnRight;}
        }
        if(node.Label=="Any"&&node.Properties.TryGetValue("GeneratedProjectionBranch",out var branch)){
            return branch=="True"?QueryStageOperatorRegion.AnyWhenTrue:QueryStageOperatorRegion.AnyWhenFalse;
        }
        return node.Label;
    }
    private static string PlanKey(QueryProfileTarget target){
        var site=target.CallSite;
        return QueryVisualizationData.PlanKey(target.MethodKey,target.SourceHash,target.GeneratedBodyHash,new(site.Path,site.Start,site.Length,site.Caller));
    }
    internal static ObjectExecutionProfile Complete(QueryProfiler profiler,ObjectExecutionMeasurement measurement,string definitionId,string objectId,DefinitionVersion version){
        var snapshot=CaptureReplay(profiler,measurement);
        var regions=snapshot.Regions.Select(region=>new ObjectExecutionProfileRegion(region.InstanceId,
            new(region.Target.MethodKey,region.Target.SourceHash,region.Target.GeneratedBodyHash,new(region.Target.CallSite.Path,region.Target.CallSite.Start,region.Target.CallSite.Length,region.Target.CallSite.Caller),region.Target.NodeId),
            region.StartTimestamp,region.EndTimestamp,region.ManagedThreadId,region.InputCount,region.OutputCount,region.InputCountKnown,region.OutputCountKnown,region.Complete,region.Outcome,region.Scope){
            WhereCounts=region.WhereCounts?.Select(filter=>new ObjectExecutionWhereCount(filter.NodeId,filter.InputCount,filter.OutputCount)).ToArray()
        }).ToArray();
        var diagnostics=snapshot.Diagnostics.Select(value=>value.ToString()).Append("NodeProfileNotPersisted").Append("MaximumRegions=8").ToArray();
        var result=new ObjectExecutionProfile(snapshot.ExecutionId,definitionId,objectId,version.Version,version.ArtifactHash,snapshot.StopwatchFrequency,snapshot.StartedAtUtc,snapshot.StartedTimestamp,regions,snapshot.DroppedRegions,snapshot.Complete,diagnostics){
            QueryStartedTimestamp=measurement.StartedTimestamp,OptimizationDecisions=snapshot.OptimizationDecisions
        };
        if(JsonSerializer.SerializeToUtf8Bytes(result,ManagementJson.Options).Length>MaximumResponseBytes){throw new ManagementException("Limit","ノード実測の応答サイズ上限を超えています。");}
        return result;
    }
}

internal sealed class StageWhereSampling{
    private readonly QueryStageWhereSampleRequest request;
    private readonly StageSampleValues captured=new();
    internal QueryProfileWhereSampling Options{get;}

    private StageWhereSampling(QueryStageWhereSampleRequest request,QueryProfileTarget target){
        this.request=request;
        this.Options=new(target,request.InstanceId,request.Port,this.captured.Capture);
    }

    internal static StageWhereSampling? Bind(ExecutionPlanDocument[] plans,QueryStageWhereSampleRequest request){
        var candidates=plans.Where(plan=>QueryVisualizationData.PlanKey(plan)==request.PlanKey
            &&plan.Nodes.Any(node=>node.Id==request.NodeId&&ObjectExecutionProfiling.IsMeasuredWhere(node))).Take(2).ToArray();
        if(candidates is not [var plan]||plan.CallSite is not {} site){return null;}
        return new(request,new(plan.MethodKey,plan.SourceHash,plan.GeneratedBodyHash,new(site.Path,site.Start,site.Length,site.Caller),request.NodeId));
    }

    internal QueryOptimizationReplay Append(QueryOptimizationReplay replay,long started,long ended){
        if(replay.WhereRegions?.Any(region=>region.PlanKey==this.request.PlanKey&&region.InstanceId==this.request.InstanceId
            &&region.Counts.Any(count=>count.NodeId==this.request.NodeId))!=true){return replay;}
        var values=this.captured.Read(started,ended);
        if(values.Length==0){return replay;}
        var result=replay with{WhereSamples=new(this.request.PlanKey,this.request.InstanceId,this.request.NodeId,this.request.Port,values)};
        return JsonSerializer.SerializeToUtf8Bytes(result,ManagementJson.Options).Length<=StageReplayCapture.MaximumResponseBytes-1024?result:replay;
    }
}

internal sealed class StageOperatorSampling{
    private readonly QueryStageOperatorSampleRequest request;
    private readonly StageSampleValues captured=new();
    internal QueryProfileOperatorSampling Options{get;}

    private StageOperatorSampling(QueryStageOperatorSampleRequest request,QueryProfileTarget target){
        this.request=request;
        this.Options=new(target,request.InstanceId,request.Output,this.captured.Capture);
    }

    internal static StageOperatorSampling? Bind(ExecutionPlanDocument[] plans,QueryStageOperatorSampleRequest request){
        var candidates=plans.Where(plan=>QueryVisualizationData.PlanKey(plan)==request.PlanKey
            &&plan.Nodes.Any(node=>node.Id==request.NodeId&&ObjectExecutionProfiling.IsSampleableOperator(node))).Take(2).ToArray();
        if(candidates is not [var plan]||plan.CallSite is not{} site){return null;}
        return new(request,new(plan.MethodKey,plan.SourceHash,plan.GeneratedBodyHash,new(site.Path,site.Start,site.Length,site.Caller),request.NodeId));
    }

    internal QueryOptimizationReplay Append(QueryOptimizationReplay replay,long started,long ended){
        var flow=replay.OperatorRegions?.FirstOrDefault(region=>region.InstanceId==this.request.InstanceId
            &&region.SampleableNodes?.Contains(this.request.NodeId)==true)?.Flows
            .FirstOrDefault(item=>item.PlanKey==this.request.PlanKey&&item.NodeId==this.request.NodeId);
        if(flow is null){return replay;}
        var values=this.captured.Read(started,ended);
        var ticks=this.request.Output?flow.OutputTicks:flow.InputTicks;
        if(values.Length==0||!values.Select(value=>value.Ticks).SequenceEqual(ticks.Take(values.Length))){return replay;}
        var result=replay with{OperatorSamples=new(this.request.PlanKey,this.request.InstanceId,this.request.NodeId,this.request.Output,values)};
        return JsonSerializer.SerializeToUtf8Bytes(result,ManagementJson.Options).Length<=StageReplayCapture.MaximumResponseBytes-1024?result:replay;
    }
}

internal sealed class StageSampleValues{
    private readonly List<(long Timestamp,string? Json)> values=new(3);
    internal void Capture(long timestamp,object? value){
        // 実行中に渡された値を、その場で読み取り済みの形式へ写す。
        var json=RuntimeValueJson.StageSample(value);
        lock(this.values){this.values.Add((timestamp,json));}
    }
    internal QueryStageWhereSampleValue[] Read(long started,long ended){
        (long Timestamp,string? Json)[] snapshot;
        lock(this.values){snapshot=this.values.ToArray();}
        return snapshot.Where(item=>item.Timestamp>=started&&item.Timestamp<=ended).OrderBy(item=>item.Timestamp)
            .Select(item=>new QueryStageWhereSampleValue(Stopwatch.GetElapsedTime(started,item.Timestamp).Ticks,item.Json)).ToArray();
    }
}
