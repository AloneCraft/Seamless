using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seamless.Management.Components;

internal sealed record StageReplayArchive(int Format,QueryOptimizationStage Stage,Guid ExecutionId,int Observed,int Returned,
    QueryOptimizationReplay Replay){
    internal const int MaximumBytes=128*1024;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ComparisonId{get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtifactHash{get;init;}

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
            ||replay.OperatorRegions is {} operators&&!ValidOperatorRegions(operators,replay.DurationTicks)){
            throw new InvalidDataException("段階実行記録の形式が不正です。");
        }
        var eventCount=0;
        var emissionCount=0;
        foreach(var scan in replay.Scans){
            if(scan?.Events is not {Length:<=512} events||(eventCount+=events.Length)>512){
                throw new InvalidDataException("ページ計測の件数が不正です。");
            }
            if((scan.RecordsEmitted is null)!=(scan.EmissionTicks is null)
                ||scan.EmissionTicks is {} emission&&(scan.RecordsEmitted<emission.Length||emission.Length>256
                    ||(emissionCount+=emission.Length)>256||!Ordered(emission,replay.DurationTicks))){
                throw new InvalidDataException("走査の送出記録が不正です。");
            }
            var previous=0L;
            foreach(var entry in events){
                if(entry is null||entry.Page<0||entry.Frame is not (0 or 1)||entry.Ticks<previous||entry.Ticks>replay.DurationTicks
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

    private static bool ValidOperatorRegions(QueryStageOperatorRegion[] regions,long duration){
        if(regions.Length>8){return false;}
        var instances=new HashSet<long>();
        foreach(var region in regions){
            if(region is null||region.InstanceId<=0||!instances.Add(region.InstanceId)||region.Flows is not {Length:>=1 and <=24}
                ||region.Labels is null||region.Labels.Count!=region.Flows.Length){return false;}
            var planKey=region.Flows[0]?.PlanKey;
            if(planKey is not {Length:64}||!planKey.All(Uri.IsHexDigit)){return false;}
            var nodes=new HashSet<string>(StringComparer.Ordinal);
            var total=0;
            foreach(var flow in region.Flows){
                if(flow is null||flow.PlanKey!=planKey||string.IsNullOrWhiteSpace(flow.NodeId)||flow.NodeId.Length>32||!nodes.Add(flow.NodeId)
                    ||!region.Labels.TryGetValue(flow.NodeId,out var label)||label is not {Length:>0 and <=64}
                    ||flow.InputTicks is not {Length:<=24} inputs||flow.OutputTicks is not {Length:<=24} outputs
                    ||(total+=inputs.Length+outputs.Length)>24||!Ordered(inputs,duration)||!Ordered(outputs,duration)){return false;}
                if(flow.Incoming is not {} incoming){continue;}
                if(incoming.Length>inputs.Length){return false;}
                var sources=new HashSet<string>(StringComparer.Ordinal);
                var remaining=inputs.GroupBy(tick=>tick).ToDictionary(group=>group.Key,group=>group.Count());
                foreach(var edge in incoming){
                    if(edge is null||edge.SourceNodeId is null||!region.Labels.ContainsKey(edge.SourceNodeId)||!sources.Add(edge.SourceNodeId)
                        ||edge.Ticks is not {Length:>=1 and <=24} ticks||!Ordered(ticks,duration)){return false;}
                    foreach(var tick in ticks){
                        if(!remaining.TryGetValue(tick,out var count)||count==0){return false;}
                        remaining[tick]=count-1;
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

    private static bool Ordered(long[] ticks,long duration){
        var previous=0L;
        foreach(var tick in ticks){
            if(tick<previous||tick>duration){return false;}
            previous=tick;
        }
        return true;
    }
}
