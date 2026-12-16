using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seamless.Management.Components;

public sealed record StageReplayTarget(string Database,string DefinitionId,long PublishedVersion,string? ObjectId=null,
    string? SourceHash=null,string? DraftBundleHash=null){
    internal static string HashSource(string source)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source)));
}

internal static class 再生時刻{
    // 記録は時刻順。同じ時刻の行をすべて含めるため、現在位置を超える最初の添字を求める。
    internal static int 件数(long[] 時刻,long 位置){
        var 左=0;
        var 右=時刻.Length;
        while(左<右){
            var 中央=左+(右-左)/2;
            if(時刻[中央]<=位置){左=中央+1;}
            else{右=中央;}
        }
        return 左;
    }
}

internal sealed record StageReplayArchive(int Format,QueryOptimizationStage Stage,Guid ExecutionId,int Observed,int Returned,
    QueryOptimizationReplay Replay){
    internal const int MaximumBytes=128*1024;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ComparisonId{get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtifactHash{get;init;}
    internal SavedStageSource? Source{get;init;}
    internal bool CanOpenSource{get;init;}=true;

    internal StageReplayArchive WithSource(StageReplayTarget target,QueryOptimizationComparison comparison,string? planKey,IEnumerable<string>? measuredNodes){
        if(ComparisonId!=comparison.ComparisonId||ArtifactHash is null||ArtifactHash!=comparison.ArtifactHash
            ||!comparison.Executions.Any(run=>run.Stage==Stage&&run.ExecutionId==ExecutionId)){
            throw new InvalidDataException("保存する実行と生成コードの識別情報が一致しません。");
        }
        var stage=Stage.ToString();
        if(comparison.Trace is not {ValueKind:JsonValueKind.Object} trace||!trace.TryGetProperty("Stages",out var bodies)
            ||bodies.ValueKind!=JsonValueKind.Object||!bodies.TryGetProperty(stage,out var body)||body.ValueKind!=JsonValueKind.String
            ||string.IsNullOrEmpty(body.GetString())){return this;}
        var graphs=new Dictionary<string,JsonElement>();
        if(trace.TryGetProperty("StageGraphs",out var stages)&&stages.ValueKind==JsonValueKind.Object
            &&stages.TryGetProperty(stage,out var graph)&&graph.ValueKind==JsonValueKind.Object){graphs.Add(stage,graph);}
        var selected=JsonSerializer.SerializeToElement(new{Stages=new Dictionary<string,JsonElement>{{stage,body}},StageGraphs=graphs});
        return this with{Source=new(target,Stage,ExecutionId,comparison.ComparisonId,ArtifactHash,selected,planKey,
            measuredNodes?.Order(StringComparer.Ordinal).ToArray()??[])};
    }

    internal static StageReplayArchive[] FromComparison(QueryOptimizationComparison comparison)=>comparison.Executions
        .Where(execution=>execution is {ExecutionId:not null,ObservedOutputCount:not null,Replay:not null})
        .Select(execution=>new StageReplayArchive(1,execution.Stage,execution.ExecutionId!.Value,execution.ObservedOutputCount!.Value,
            execution.Result is {} result?result.IsSequence?result.Rows.Length:1:0,execution.Replay!){
                ComparisonId=comparison.ComparisonId,ArtifactHash=comparison.ArtifactHash
            }).ToArray();

    internal static StageReplayArchive Read(byte[] bytes){
        if(bytes.Length>MaximumBytes){throw new InvalidDataException("段階実行記録のサイズ上限を超えています。");}
        var archive=JsonSerializer.Deserialize<StageReplayArchive>(bytes,ManagementJson.Options);
        if(archive is not {Format:1,Replay:{} replay}||archive.ExecutionId==Guid.Empty||!Enum.IsDefined(archive.Stage)
            ||archive.ComparisonId==Guid.Empty||archive.ArtifactHash is {} artifact&&(artifact.Length!=64||!artifact.All(Uri.IsHexDigit))
            ||archive.Observed<0||archive.Returned<0||archive.Returned>archive.Observed||replay.DurationTicks<0
            ||replay.DroppedScanEvents<0||replay.OutputTicks is not {Length:<=256}||replay.Scans is not {Length:<=16}
            ||replay.OutputTicks.Length>archive.Observed||replay.OutputComplete&&replay.OutputTicks.Length!=archive.Observed
            ||!Ordered(replay.OutputTicks,replay.DurationTicks)||replay.DroppedJoins<0||replay.DroppedWhereProfileRegions<0
            ||replay.Joins is {} joins&&(joins.Length>global::Seamless.Linq.JoinStageMeasurement.MaximumJoins
                ||joins.Any(join=>join is null||join.Left<0||join.Right<0||join.Output<0))
            ||replay.WhereRegions is {} regions&&!ValidWhereRegions(regions)
            ||replay.WhereSamples is {} samples&&!ValidWhereSamples(samples,replay)
            ||!ValidJoinSamples(replay)
            ||!ValidJoinRoutes(replay,archive.Stage)
            ||replay.OperatorRegions is {} operators&&!ValidOperatorRegions(operators,replay.DurationTicks)
            ||replay.OperatorSamples is {} operatorSamples&&!ValidOperatorSamples(operatorSamples,replay)){
            throw new InvalidDataException("段階実行記録の形式が不正です。");
        }
        var eventCount=0;
        var emissionCount=0;
        foreach(var scan in replay.Scans){
            if(scan?.Events is not {Length:<=512} events||(eventCount+=events.Length)>512||scan.Kind is not (null or "Indexed")){
                throw new InvalidDataException("ページ計測の件数が不正です。");
            }
            if(scan.Worker is int worker&&(worker<=0||scan.Kind!="Indexed")){
                throw new InvalidDataException("走査のワーカー記録が不正です。");
            }
            if((scan.RecordsEmitted is null)!=(scan.EmissionTicks is null)
                ||scan.EmissionTicks is {} emission&&(scan.RecordsEmitted<emission.Length||emission.Length>256
                    ||(emissionCount+=emission.Length)>256||!Ordered(emission,replay.DurationTicks))){
                throw new InvalidDataException("走査の送出記録が不正です。");
            }
            if(scan.Receiver is {} receiver&&(archive.Stage!=QueryOptimizationStage.Final||scan.RecordsEmitted is null
                ||receiver.PlanKey is not {Length:64}||!receiver.PlanKey.All(Uri.IsHexDigit)
                ||receiver.NodeId is not {Length:>0 and <=32}||string.IsNullOrWhiteSpace(receiver.NodeId)
                ||receiver.Label is not {Length:>0 and <=64}||string.IsNullOrWhiteSpace(receiver.Label))){
                throw new InvalidDataException("走査の接続先記録が不正です。");
            }
            var previous=0L;
            foreach(var entry in events){
                if(entry is null||entry.Page<0||entry.Frame<0||entry.Frame>(scan.Kind=="Indexed"?2:1)||entry.Ticks<previous||entry.Ticks>replay.DurationTicks
                    ||entry.EndTicks<entry.Ticks||entry.EndTicks>replay.DurationTicks
                    ||entry.Kind is not ("ReadRequested" or "ReadCompleted" or "ReadFailed" or "ReadIssueFailed" or "ReadCancelled"
                        or "DemandReady" or "DemandPending" or "WaitCompleted" or "WaitFailed" or "WaitCancelled")
                    ||entry.Kind.StartsWith("Wait",StringComparison.Ordinal)!=(entry.EndTicks is not null)){
                    throw new InvalidDataException("ページ計測のイベントが不正です。");
                }
                previous=entry.Ticks;
            }
        }
        return archive;
    }

    private static bool ValidJoinRoutes(QueryOptimizationReplay replay,QueryOptimizationStage stage){
        if(replay.JoinRouteChanges is not {} changes){return true;}
        if(stage!=QueryOptimizationStage.Final||replay.Joins is not {Length:>0} joins||changes.Length==0||changes.Length>2*joins.Length){return false;}
        if(changes.Any(change=>change is null||change.JoinNumber<=0||change.JoinNumber>joins.Length||
            change.Ticks<0||change.Ticks>replay.DurationTicks||!Enum.IsDefined(change.Route))){return false;}
        foreach(var group in changes.GroupBy(change=>change.JoinNumber)){
            var events=group.ToArray();
            if(events[0].PointProbes!=0||events.Length>2){return false;}
            if(events.Length==2&&(events[0].Route!=global::Seamless.Linq.JoinStageMeasurement.LookupRoute.PrimaryKey||
                events[1].Route!=global::Seamless.Linq.JoinStageMeasurement.LookupRoute.Hash||
                events[1].PointProbes<=0||events[1].Ticks<events[0].Ticks)){return false;}
        }
        return true;
    }

    private static bool ValidOperatorRegions(QueryStageOperatorRegion[] regions,long duration){
        const int maximumEvents=192; // 段階詳細の24ポートに先頭8イベントずつ保存する。
        if(regions.Length>8){return false;}
        var instances=new HashSet<long>();
        foreach(var region in regions){
            if(region is null||region.InstanceId<=0||!instances.Add(region.InstanceId)||region.Flows is not {Length:>=1 and <=24}
                ||region.Labels is null||region.Labels.Count!=region.Flows.Length
                ||region.Totals is{} totals&&totals.Count!=region.Flows.Length){return false;}
            var planKey=region.Flows[0]?.PlanKey;
            if(planKey is not {Length:64}||!planKey.All(Uri.IsHexDigit)){return false;}
            var nodes=new HashSet<string>(StringComparer.Ordinal);
            var total=0;
            foreach(var flow in region.Flows){
                if(flow is null||flow.PlanKey!=planKey||string.IsNullOrWhiteSpace(flow.NodeId)||flow.NodeId.Length>32||!nodes.Add(flow.NodeId)
                    ||!region.Labels.TryGetValue(flow.NodeId,out var label)||label is not {Length:>0 and <=64}
                    ||flow.InputTicks is not {Length:<=24} inputs||flow.OutputTicks is not {Length:<=24} outputs
                    ||(total+=inputs.Length+outputs.Length)>maximumEvents||!Ordered(inputs,duration)||!Ordered(outputs,duration)){return false;}
                QueryStageOperatorTotals? nodeTotal=null;
                if(region.Totals is{} counts&&(!counts.TryGetValue(flow.NodeId,out nodeTotal)||nodeTotal is null
                    ||nodeTotal.Input<inputs.Length||nodeTotal.Output<outputs.Length)){return false;}
                if(flow.Incoming is not {} incoming){
                    if(nodeTotal?.Incoming is {Count:>0}){return false;}
                    continue;
                }
                if(incoming.Length>inputs.Length){return false;}
                var sources=new HashSet<string>(StringComparer.Ordinal);
                var remaining=inputs.GroupBy(tick=>tick).ToDictionary(group=>group.Key,group=>group.Count());
                var remainingTotal=nodeTotal?.Input??inputs.Length;
                var countedEdges=0;
                foreach(var edge in incoming){
                    if(edge is null||edge.SourceNodeId is null||!region.Labels.ContainsKey(edge.SourceNodeId)||!sources.Add(edge.SourceNodeId)
                        ||edge.Ticks is not {Length:>=1 and <=24} ticks||!Ordered(ticks,duration)){return false;}
                    long edgeTotal=ticks.Length;
                    if(nodeTotal?.Incoming?.TryGetValue(edge.SourceNodeId,out var countForEdge)==true){
                        edgeTotal=countForEdge;
                        countedEdges++;
                    }
                    if(edgeTotal<ticks.Length||edgeTotal>remainingTotal){return false;}
                    remainingTotal-=edgeTotal;
                    foreach(var tick in ticks){
                        if(!remaining.TryGetValue(tick,out var count)||count==0){return false;}
                        remaining[tick]=count-1;
                    }
                }
                if(nodeTotal?.Incoming is{} edgeTotals&&countedEdges!=edgeTotals.Count){return false;}
            }
            if(region.SampleableNodes is{} sampleable&&(sampleable.Length is <1 or >24
                ||sampleable.Distinct(StringComparer.Ordinal).Count()!=sampleable.Length
                ||sampleable.Any(id=>id is null||!nodes.Contains(id)||region.Labels[id] is not("Select" or "Count" or "LongCount"
                    or "Any" or QueryStageOperatorRegion.AnyWhenTrue or QueryStageOperatorRegion.AnyWhenFalse
                    or QueryStageOperatorRegion.AnyOnLeft or QueryStageOperatorRegion.AnyOnRight)))){return false;}
            if(region.JoinInputRoles is{} roles){
                if(roles.Count is <1 or >24){return false;}
                foreach(var (node,inputs) in roles){
                    if(region.Labels.GetValueOrDefault(node)!="Join"||inputs is not {Count:>=1 and <=2}
                        ||inputs.Values.Distinct(StringComparer.Ordinal).Count()!=inputs.Count
                        ||Array.Find(region.Flows,flow=>flow.NodeId==node)?.Incoming is not{} incoming
                        ||inputs.Any(input=>input.Value is not("outer" or "inner")||!incoming.Any(edge=>edge.SourceNodeId==input.Key))){
                        return false;
                    }
                }
            }
        }
        return true;
    }

    private static bool ValidWhereRegions(QueryStageWhereRegion[] regions){
        if(regions.Length>8){return false;}
        var instances=new HashSet<long>();
        foreach(var region in regions){
            if(region is null||region.PlanKey is not {Length:64}||!region.PlanKey.All(Uri.IsHexDigit)
                ||region.InstanceId<=0||!instances.Add(region.InstanceId)||region.Counts is not {Length:>=1 and <=4}){return false;}
            var nodes=new HashSet<string>(StringComparer.Ordinal);
            foreach(var count in region.Counts){
                if(count is null||string.IsNullOrWhiteSpace(count.NodeId)||count.NodeId.Length>32||!nodes.Add(count.NodeId)
                    ||count.InputCount<0||count.OutputCount<0||count.OutputCount>count.InputCount){return false;}
            }
        }
        return true;
    }

    private static bool ValidOperatorSamples(QueryStageOperatorSamples sample,QueryOptimizationReplay replay){
        if(replay.WhereSamples is not null||replay.JoinSamples is not null||sample.Values is not{Length:>=1 and <=3}
            ||sample.Values.Any(value=>value is null)){return false;}
        var flow=replay.OperatorRegions?.FirstOrDefault(region=>region.InstanceId==sample.InstanceId
            &&region.SampleableNodes?.Contains(sample.NodeId)==true)?.Flows.FirstOrDefault(item=>item.NodeId==sample.NodeId&&item.PlanKey==sample.PlanKey);
        if(flow is null){return false;}
        var ticks=sample.Output?flow.OutputTicks:flow.InputTicks;
        return sample.Values.Select(value=>value.Ticks).SequenceEqual(ticks.Take(sample.Values.Length))
            &&ValidSampleValues(sample.Values.Select(value=>(value.Ticks,value.Json)),replay.DurationTicks);
    }

    private static bool ValidWhereSamples(QueryStageWhereSamples sample,QueryOptimizationReplay replay){
        if(!Enum.IsDefined(sample.Port)||sample.Values is not {Length:>=1 and <=3}){return false;}
        var region=replay.WhereRegions?.FirstOrDefault(region=>region.PlanKey==sample.PlanKey&&region.InstanceId==sample.InstanceId);
        var count=region?.Counts.FirstOrDefault(count=>count.NodeId==sample.NodeId);
        if(count is null){return false;}
        var observed=sample.Port switch{
            global::Seamless.Execution.QueryProfileWherePort.Passed=>count.OutputCount,
            global::Seamless.Execution.QueryProfileWherePort.Rejected=>count.InputCount-count.OutputCount,
            _=>count.InputCount
        };
        return sample.Values.Length<=observed&&sample.Values.All(value=>value is not null)
            &&ValidSampleValues(sample.Values.Select(value=>(value.Ticks,value.Json)),replay.DurationTicks);
    }

    private static bool ValidJoinSamples(QueryOptimizationReplay replay){
        if(replay.JoinSampleSourceKey is null){
            return replay.JoinSampleSites is null&&replay.JoinSamples is null;
        }
        if(replay.JoinSampleSourceKey.Length!=64||!replay.JoinSampleSourceKey.All(Uri.IsHexDigit)
            ||replay.JoinSampleSites is not {} sites||replay.Joins is not {} joins||sites.Length!=joins.Length
            ||sites.All(site=>site is null)||sites.Any(site=>site is {Length:0 or >128})){return false;}
        if(replay.JoinSamples is not {} sample){return true;}
        if(replay.WhereSamples is not null||!Enum.IsDefined(sample.Port)||sample.JoinNumber<1||sample.JoinNumber>joins.Length
            ||sites[sample.JoinNumber-1] is null||sample.Values is not {Length:>=1 and <=3}){return false;}
        var counts=joins[sample.JoinNumber-1];
        var observed=sample.Port switch{
            global::Seamless.Linq.JoinStageMeasurement.PortKind.Left=>counts.Left,
            global::Seamless.Linq.JoinStageMeasurement.PortKind.Right=>counts.Right,
            _=>counts.Output
        };
        return sample.Values.Length<=observed&&sample.Values.All(value=>value is not null)
            &&ValidSampleValues(sample.Values.Select(value=>(value.Ticks,value.Json)),replay.DurationTicks);
    }

    private static bool ValidSampleValues(IEnumerable<(long Ticks,string? Json)> values,long duration){
        var previous=0L;
        foreach(var value in values){
            if(value.Ticks<previous||value.Ticks>duration){return false;}
            previous=value.Ticks;
            if(value.Json is not {} json){continue;}
            if(global::System.Text.Encoding.UTF8.GetByteCount(json)>1024){return false;}
            try{using var _=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=4});}
            catch(JsonException){return false;}
        }
        return true;
    }

    private static bool Ordered(long[] ticks,long duration){
        var previous=0L;
        foreach(var tick in ticks){
            if(tick<previous||tick>duration){return false;}
            previous=tick;
        }
        return true;
    }
}

internal sealed record SavedStageSource(StageReplayTarget Target,QueryOptimizationStage Stage,Guid ExecutionId,Guid ComparisonId,
    string ArtifactHash,JsonElement Trace,string? PlanKey,string[] MeasuredNodes);
