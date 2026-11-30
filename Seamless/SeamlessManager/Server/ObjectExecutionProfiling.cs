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
            var counts=(region.WhereCounts??[]).Where(count=>Array.Exists(plan.Nodes,node=>node.Id==count.NodeId&&node is {Kind:"PipelineStage",Label:"Where"}))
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
            operatorRegions.Add(new(region.InstanceId,ProjectFlows(planKey,recorded,started,complete,region.InputCountKnown),labels));
        }
        replay=replay with{WhereRegions=regions.Count==0?null:regions.ToArray(),DroppedWhereProfileRegions=snapshot.DroppedRegions};
        if(operatorRegions.Count==0){return replay;}
        // 保存ファイルの実行 ID や成果物ハッシュの分を残す。
        var result=replay with{OperatorRegions=operatorRegions.ToArray()};
        if(JsonSerializer.SerializeToUtf8Bytes(result,ManagementJson.Options).Length<=StageReplayCapture.MaximumResponseBytes-1024){return result;}
        return replay with{OperatorRegionsOmitted=true};
    }
    private static bool MatchesRecordedTransfer(ExecutionPlanDocument plan,string source,QueryProfileFlowEvent target){
        if(SelectedEdge(source,target.NodeId)){return true;}
        var terminal=target.Scalar?"Sum":"ToArray";
        if(!Array.Exists(plan.Nodes,node=>node.Id==target.NodeId&&node is {Kind:"Fragment",Label:"PipelineTerminal"}
            &&node.Properties.GetValueOrDefault("GeneratorState.terminalKind")==terminal)){return false;}
        // 終端の入力イベントは、最後の段を包む PipelineEnumerable を経由する場合がある。
        return Array.Exists(plan.Nodes,node=>node is {Kind:"Fragment",Label:"PipelineEnumerable",Inputs.Length:1}
            &&node.Inputs[0]==source&&SelectedEdge(source,node.Id)&&SelectedEdge(node.Id,target.NodeId));

        bool SelectedEdge(string from,string to)=>Array.Exists(plan.Edges,edge=>edge.Kind=="SelectedReference"&&edge.From==from&&edge.To==to);
    }
    private static string FlowLabel(ExecutionPlanNode node){
        if(node.Label=="PipelineTerminal"&&node.Properties.TryGetValue("GeneratorState.terminalKind",out var terminal)){return terminal;}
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
        var result=new ObjectExecutionProfile(snapshot.ExecutionId,definitionId,objectId,version.Version,version.ArtifactHash,snapshot.StopwatchFrequency,snapshot.StartedAtUtc,snapshot.StartedTimestamp,regions,snapshot.DroppedRegions,snapshot.Complete,diagnostics){QueryStartedTimestamp=measurement.StartedTimestamp};
        if(JsonSerializer.SerializeToUtf8Bytes(result,ManagementJson.Options).Length>MaximumResponseBytes){throw new ManagementException("Limit","ノード実測の応答サイズ上限を超えています。");}
        return result;
    }
}
