using System.Diagnostics;

namespace Seamless.Management.Server;

internal sealed class NumaCountDecisionHistory:IDisposable{
    internal const int Capacity=64;
    private readonly object gate=new();
    private readonly Queue<PhysicalNumaCountDecision> decisions=new(Capacity);
    private readonly ActivityListener listener;
    private bool disposed;

    internal NumaCountDecisionHistory(){
        this.listener=new ActivityListener{
            ShouldListenTo=source=>source.Name=="Seamless.NumaCount",
            Sample=(ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllData,
            SampleUsingParentId=(ref ActivityCreationOptions<string> _)=>ActivitySamplingResult.AllData,
            ActivityStopped=this.Record,
        };
        ActivitySource.AddActivityListener(this.listener);
    }

    private void Record(Activity activity){
        if(activity.GetTagItem("numa.count.outcome") is not string outcome||
            activity.GetTagItem("numa.count.partition") is not int partition||
            activity.GetTagItem("numa.count.table_id") is not int table||
            activity.GetTagItem("numa.count.reverted") is not bool reverted||
            activity.GetTagItem("numa.count.wins") is not int wins||
            activity.GetTagItem("numa.count.baseline_workers") is not int baselineWorkers){return;}
        var decision=new PhysicalNumaCountDecision(activity.StartTimeUtc,partition,table,outcome,reverted,wins,baselineWorkers,
            activity.GetTagItem("numa.count.candidate_workers") as int?,
            activity.GetTagItem("numa.count.baseline_ms") as double?,
            activity.GetTagItem("numa.count.candidate_ms") as double?);
        lock(this.gate){
            if(this.disposed){return;}
            if(this.decisions.Count==Capacity){this.decisions.Dequeue();}
            this.decisions.Enqueue(decision);
        }
    }

    internal PhysicalNumaCountDecision[] Read(){
        lock(this.gate){return this.decisions.Reverse().ToArray();}
    }

    public void Dispose(){
        lock(this.gate){
            this.disposed=true;
            this.decisions.Clear();
        }
        this.listener.Dispose();
    }
}
