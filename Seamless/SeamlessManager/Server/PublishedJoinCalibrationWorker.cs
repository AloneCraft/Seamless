using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

namespace Seamless.Management.Server;

internal sealed class PublishedJoinCalibrationWorker:IDisposable{
    private static readonly TimeSpan PerQueryRoundLimit=TimeSpan.FromSeconds(60);
    private readonly ManagementStore store;
    private readonly ConcurrentDictionary<string,byte> queued=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,long> generations=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string DefinitionId,string ObjectId),(long After,Round Work)> retryOnIdle=new();
    private readonly Channel<Round> ready=Channel.CreateUnbounded<Round>(new(){SingleReader=true});
    private readonly CancellationTokenSource stopping=new();
    private readonly Task loop;

    internal PublishedJoinCalibrationWorker(ManagementStore store,Func<string,CancellationToken,PublishedCalibrationTarget[]> discover,
        Func<PublishedCalibrationTarget,TimeSpan,CancellationToken,Task<PublishedJoinCalibrationAttempt?>> measure){
        this.store=store;
        this.store.PublishedCalibrationQueued+=this.Queue;
        this.store.QueryActivity.ForegroundBecameIdle+=this.QueueInterrupted;
        this.loop=Task.Run(()=>this.RunAsync(discover,measure,this.stopping.Token));
    }

    private void Queue(string definitionId){
        this.generations.AddOrUpdate(definitionId,1,static(_,previous)=>checked(previous+1));
        if(this.queued.TryAdd(definitionId,0)){this.ready.Writer.TryWrite(new(definitionId,0,null));}
    }

    private void QueueInterrupted(){
        var completed=this.store.QueryActivity.CompletedForegroundPeriods;
        foreach(var entry in this.retryOnIdle){
            if(completed>entry.Value.After&&this.retryOnIdle.TryRemove(entry)){this.ready.Writer.TryWrite(entry.Value.Work);}
        }
    }

    private async Task RunAsync(Func<string,CancellationToken,PublishedCalibrationTarget[]> discover,
        Func<PublishedCalibrationTarget,TimeSpan,CancellationToken,Task<PublishedJoinCalibrationAttempt?>> measure,CancellationToken cancellation){
        try{
            foreach(var id in this.store.PublishedCalibrationDefinitions()){this.Queue(id);}
            await foreach(var work in this.ready.Reader.ReadAllAsync(cancellation).ConfigureAwait(false)){
                var id=work.DefinitionId;
                try{
                    await this.store.QueryActivity.WaitForIdleAsync(cancellation).ConfigureAwait(false);
                    if(work.Candidates is null){
                        this.queued.TryRemove(id,out _);
                        var generation=this.generations[id];
                        foreach(var group in discover(id,cancellation).GroupBy(target=>target.ObjectId,StringComparer.Ordinal)){
                            this.ready.Writer.TryWrite(new(id,generation,group.ToArray()));
                        }
                        continue;
                    }
                    if(work.Generation!=this.generations[id]){continue;}
                    var target=work.Candidates[work.Index];
                    var period=this.store.QueryActivity.CompletedForegroundPeriods;
                    var attempt=await measure(target,PerQueryRoundLimit,cancellation).ConfigureAwait(false);
                    if(attempt is{State:PublishedJoinCalibrationState.Interrupted}||attempt is null){
                        this.retryOnIdle[(id,target.ObjectId)]=(period,work);
                        this.QueueInterrupted();
                    }else if(work.Index+1<work.Candidates.Length){
                        // 他のクエリの待ち行列の後ろから、次の一箇所を評価する。
                        this.ready.Writer.TryWrite(work with{Index=work.Index+1});
                    }
                }catch(Exception error) when(!cancellation.IsCancellationRequested){
                    Trace.TraceError("公開ビューのバックグラウンド校正に失敗しました。DB={0} {1}",id,error);
                }
            }
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){}
    }

    public void Dispose(){
        this.store.PublishedCalibrationQueued-=this.Queue;
        this.store.QueryActivity.ForegroundBecameIdle-=this.QueueInterrupted;
        this.ready.Writer.TryComplete();
        this.stopping.Cancel();
        try{this.loop.GetAwaiter().GetResult();}finally{this.stopping.Dispose();}
    }

    private sealed record Round(string DefinitionId,long Generation,PublishedCalibrationTarget[]? Candidates,int Index=0);
}
