using System.Diagnostics;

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
    private long dropped;
    private int eventCount;
    private bool completed;
    private readonly global::Seamless.Linq.JoinStageMeasurement joins=new();

    internal StageReplayCapture(){
        this.scope=new Activity("FLinq optimization stage").SetIdFormat(ActivityIdFormat.W3C)
            .SetParentId(this.traceId,ActivitySpanId.CreateRandom()).Start();
        this.listener=new(){
            ShouldListenTo=static source=>source.Name=="Tsavorite.ScanPageTimeline",
            Sample=(ref ActivityCreationOptions<ActivityContext> options)=>options.Parent.TraceId==this.traceId
                ?ActivitySamplingResult.AllData:ActivitySamplingResult.None,
            ActivityStopped=this.Record
        };
        ActivitySource.AddActivityListener(this.listener);
    }

    internal void Output(long started){
        if(this.outputTicks.Count<MaximumOutputEvents){
            this.outputTicks.Add(Stopwatch.GetElapsedTime(started).Ticks);
        }
    }

    private void Record(Activity scan){
        if(scan.TraceId!=this.traceId){return;}
        lock(this.gate){
            if(this.completed){return;}
            if(scan.GetTagItem("events.dropped") is long omitted){this.dropped+=omitted;}
            if(this.scans.Count==MaximumScans){
                this.dropped+=Math.Max(1,scan.Events.Count());
                return;
            }
            var events=new List<QueryScanEvent>();
            foreach(var entry in scan.Events){
                if(this.eventCount==MaximumScanEvents){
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
                this.eventCount++;
            }
            this.scans.Add(new(events.ToArray()){
                RecordsEmitted=scan.GetTagItem("records.emitted") as long?,
                EmissionTicks=scan.GetTagItem("records.emission.timestamps") as long[]
            });
        }
    }

    internal QueryOptimizationReplay Complete(long started,TimeSpan elapsed,int observed,bool outputComplete){
        lock(this.gate){
            this.completed=true;
            var timelines=new List<QueryScanTimeline>(this.scans.Count);
            var remainingEmissionEvents=MaximumOutputEvents;
            foreach(var scan in this.scans){
                var events=new List<QueryScanEvent>(scan.Events.Length);
                foreach(var entry in scan.Events){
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
                        .Where(ticks=>ticks>=0&&ticks<=elapsed.Ticks).Take(remainingEmissionEvents).ToArray();
                    remainingEmissionEvents-=emissionTicks.Length;
                }
                timelines.Add(scan with{Events=events.OrderBy(entry=>entry.Ticks).ToArray(),EmissionTicks=emissionTicks});
            }
            var joinCounts=this.joins.Snapshot();
            return new(elapsed.Ticks,this.outputTicks.ToArray(),outputComplete&&observed==this.outputTicks.Count,timelines.ToArray(),this.dropped){
                Joins=joinCounts.Length==0?null:joinCounts.Select(counts=>new QueryStageJoinCounts(counts.Left,counts.Right,counts.Output,counts.Complete)).ToArray(),
                DroppedJoins=this.joins.Dropped
            };
        }
    }

    public void Dispose(){
        this.listener.Dispose();
        this.scope.Dispose();
        this.joins.Dispose();
    }
}
