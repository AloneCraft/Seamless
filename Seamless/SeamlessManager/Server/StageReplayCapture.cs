using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed class StageReplayCapture:IDisposable{
    internal const int MaximumOutputEvents=256,MaximumScanEvents=512,MaximumScans=16;
    internal const int MaximumResponseBytes=128*1024;
    private readonly ActivityTraceId traceId=ActivityTraceId.CreateRandom();
    private readonly Activity scope;
    private readonly ActivityListener listener;
    private readonly object gate=new();
    private readonly List<long> outputTicks=new(MaximumOutputEvents);
    private readonly List<QueryScanTimeline> scans=new();
    private readonly Dictionary<ActivitySpanId,QueryScanReceiver> scanInputs=new();
    private readonly ExecutionPlanDocument[] scanPlans;
    private long dropped;
    private bool completed;
    private readonly global::Seamless.Linq.JoinStageMeasurement joins;
    private readonly string? joinSourceKey;
    private readonly QueryStageJoinSampleRequest? joinTarget;
    private readonly List<(long Timestamp,string? Json)>? joinValues;

    internal StageReplayCapture(string? joinSourceKey=null,QueryStageJoinSampleRequest? joinTarget=null,ExecutionPlanDocument[]? scanPlans=null){
        this.scanPlans=scanPlans??[];
        this.joinSourceKey=joinSourceKey;
        this.joinTarget=joinTarget;
        this.joinValues=joinTarget is null?null:new(3);
        this.joins=joinTarget is null?new():new(joinTarget.JoinNumber,joinTarget.Site,joinTarget.Port,this.RecordJoinValue);
        this.scope=new Activity("FLinq optimization stage").SetIdFormat(ActivityIdFormat.W3C)
            .SetParentId(this.traceId,ActivitySpanId.CreateRandom()).Start();
        this.listener=new(){
            ShouldListenTo=source=>IsScanTimeline(source.Name)
                ||this.scanPlans.Length>0&&source.Name==QueryScanInput.ActivityName,
            Sample=(ref ActivityCreationOptions<ActivityContext> options)=>options.Parent.TraceId==this.traceId
                ?ActivitySamplingResult.AllData:ActivitySamplingResult.None,
            ActivityStarted=this.BindScan,
            ActivityStopped=this.Record
        };
        ActivitySource.AddActivityListener(this.listener);
    }

    // 版の表の全件読みと、Tsavorite を直接読む走査が、記録を出す先の名前。
    private static bool IsScanTimeline(string name)=>name is "Seamless.ScanTimeline" or "Tsavorite.ScanPageTimeline";

    internal static string JoinSourceKey(string artifactHash,string source)=>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(artifactHash+"\n"+source)));

    private void RecordJoinValue(object? value){
        var timestamp=Stopwatch.GetTimestamp();
        var json=RuntimeValueJson.StageSample(value);
        lock(this.gate){
            if(!this.completed){this.joinValues!.Add((timestamp,json));}
        }
    }

    internal void Output(long started){
        if(this.outputTicks.Count<MaximumOutputEvents){
            this.outputTicks.Add(Stopwatch.GetElapsedTime(started).Ticks);
        }
    }

    private void BindScan(Activity opening){
        if(opening.TraceId!=this.traceId||opening.Source.Name!=QueryScanInput.ActivityName
            ||opening.GetTagItem(QueryScanInput.TargetTag) is not QueryProfileTarget {CallSite:{} site} target){return;}
        var location=new ExecutionPlanCallSite(site.Path,site.Start,site.Length,site.Caller);
        var plan=Array.Find(this.scanPlans,candidate=>candidate.MethodKey==target.MethodKey&&candidate.SourceHash==target.SourceHash
            &&candidate.GeneratedBodyHash==target.GeneratedBodyHash&&candidate.CallSite==location);
        if(plan is null||Array.Find(plan.Nodes,node=>node.Id==target.NodeId&&node.Kind=="Fragment"
            &&node.Properties.ContainsKey("GeneratedScanReceiverMarker")) is not {} receiver){return;}
        var label=receiver.Properties.GetValueOrDefault("GeneratorState.terminalKind")??receiver.Label;
        lock(this.gate){
            if(!this.completed&&this.scanInputs.Count<MaximumScans){
                this.scanInputs.TryAdd(opening.SpanId,new(QueryVisualizationData.PlanKey(plan),receiver.Id,label));
            }
        }
    }

    private void Record(Activity scan){
        if(scan.TraceId!=this.traceId||!IsScanTimeline(scan.Source.Name)){return;}
        lock(this.gate){
            if(this.completed){return;}
            if(scan.GetTagItem("events.dropped") is long omitted){this.dropped+=omitted;}
            if(this.scans.Count==MaximumScans){
                this.dropped+=Math.Max(1,scan.Events.Count());
                return;
            }
            var events=new List<QueryScanEvent>();
            foreach(var entry in scan.Events){
                if(events.Count==MaximumScanEvents){
                    this.dropped++;
                    continue;
                }
                long? page=null,frame=null,ticks=null,end=null;
                bool? readAhead=null;
                uint? errorCode=null;
                foreach(var tag in entry.Tags){
                    switch(tag.Key){
                        case "page":page=tag.Value as long?;break;
                        case "frame":frame=tag.Value as long?;break;
                        case "timestamp":ticks=tag.Value as long?;break;
                        case "end.timestamp":end=tag.Value as long?;break;
                        case "read.ahead":readAhead=tag.Value as bool?;break;
                        case "error.code":errorCode=tag.Value as uint?;break;
                    }
                }
                if(page is not long pageNumber||frame is not long frameNumber||ticks is not long timestamp){
                    this.dropped++;
                    continue;
                }
                events.Add(new(entry.Name,pageNumber,frameNumber,timestamp,end,readAhead,errorCode));
            }
            this.scans.Add(new(events.ToArray()){
                Kind=scan.OperationName=="IndexedScan"?"Indexed":null,
                Worker=scan.GetTagItem("scan.worker") as int?,
                RecordsEmitted=scan.GetTagItem("records.emitted") as long?,
                EmissionTicks=scan.GetTagItem("records.emission.timestamps") as long[],
                Receiver=this.scanInputs.GetValueOrDefault(scan.ParentSpanId)
            });
        }
    }

    internal QueryOptimizationReplay Complete(long started,TimeSpan elapsed,int observed,bool outputComplete){
        lock(this.gate){
            this.completed=true;
            var timelines=new List<QueryScanTimeline>(this.scans.Count);
            var eventQuotas=AllocateScanBudget(this.scans.Select(scan=>scan.Events.Length).ToArray(),MaximumScanEvents);
            var emissionQuotas=AllocateScanBudget(this.scans.Select(scan=>scan.EmissionTicks?.Length??0).ToArray(),MaximumOutputEvents);
            for(var index=0;index<this.scans.Count;index++){
                var scan=this.scans[index];
                var events=new List<QueryScanEvent>(eventQuotas[index]);
                this.dropped+=scan.Events.Length-eventQuotas[index];
                foreach(var entry in scan.Events.OrderBy(item=>item.Ticks).Take(eventQuotas[index])){
                    var ticks=Stopwatch.GetElapsedTime(started,entry.Ticks).Ticks;
                    long? end=entry.EndTicks is long timestamp?Stopwatch.GetElapsedTime(started,timestamp).Ticks:null;
                    if(ticks<0||ticks>elapsed.Ticks||end<ticks||end>elapsed.Ticks){
                        this.dropped++;
                        continue;
                    }
                    events.Add(entry with{Ticks=ticks,EndTicks=end});
                }
                long[]? emissionTicks=null;
                if(scan.EmissionTicks is {} recorded){
                    emissionTicks=recorded.Select(timestamp=>Stopwatch.GetElapsedTime(started,timestamp).Ticks)
                        .Where(ticks=>ticks>=0&&ticks<=elapsed.Ticks).Take(emissionQuotas[index]).ToArray();
                }
                timelines.Add(scan with{Events=events.ToArray(),EmissionTicks=emissionTicks});
            }
            var joinCounts=this.joins.Snapshot();
            var sites=this.joinSourceKey is not null&&joinCounts.Length>0?this.joins.Sites():null;
            var joinRoutes=this.joins.LookupRouteChanges().Select(change=>new QueryStageJoinRouteChange(change.JoinNumber,
                Stopwatch.GetElapsedTime(started,change.Timestamp).Ticks,change.Route,change.PointProbes))
                .Where(change=>change.Ticks>=0&&change.Ticks<=elapsed.Ticks).ToArray();
            var result=new QueryOptimizationReplay(elapsed.Ticks,this.outputTicks.ToArray(),outputComplete&&observed==this.outputTicks.Count,timelines.ToArray(),this.dropped){
                Joins=joinCounts.Length==0?null:joinCounts.Select(counts=>new QueryStageJoinCounts(counts.Left,counts.Right,counts.Output,counts.Complete)).ToArray(),
                JoinRouteChanges=joinRoutes.Length==0?null:joinRoutes,
                DroppedJoins=this.joins.Dropped,
                JoinSampleSites=sites?.Any(site=>site is not null)==true?sites:null,
                JoinSampleSourceKey=sites?.Any(site=>site is not null)==true?this.joinSourceKey:null
            };
            if(this.joinTarget is not {} target||this.joinValues is not {Count:>0} captured){return result;}
            var values=captured.Select(value=>new QueryStageJoinSampleValue(Stopwatch.GetElapsedTime(started,value.Timestamp).Ticks,value.Json))
                .Where(value=>value.Ticks>=0&&value.Ticks<=elapsed.Ticks).ToArray();
            if(values.Length==0){return result;}
            var sampled=result with{JoinSamples=new(target.JoinNumber,target.Port,values)};
            return JsonSerializer.SerializeToUtf8Bytes(sampled,ManagementJson.Options).Length<=MaximumResponseBytes-1024?sampled:result;
        }
    }

    private static int[] AllocateScanBudget(int[] counts,int capacity){
        var quotas=new int[counts.Length];
        for(var level=0;capacity>0;level++){
            var allocated=0;
            for(var index=0;index<counts.Length&&capacity>0;index++){
                if(counts[index]<=level){continue;}
                quotas[index]++;
                allocated++;
                capacity--;
            }
            if(allocated==0){break;}
        }
        return quotas;
    }

    public void Dispose(){
        this.listener.Dispose();
        this.scope.Dispose();
        this.joins.Dispose();
    }
}
