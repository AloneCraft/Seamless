using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Seamless.Database;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed partial class ExternalTableStorage{
    private sealed record CutoverSample(string Outcome,double PauseMs,double WriterWaitMs,double? WalMs,double? PublishMs,double? ReplaceManifestMs,
        bool WalPending,bool BufferedCommitApplied);
    private sealed record MoveTrial(bool Loaded,int Number,double MoveMs,long TargetWrites,long OtherWrites,long OtherReads,
        CutoverSample[] Attempts,double[] TargetWriteMs,double[] OtherWriteMs,double[] OtherReadMs);

    internal static async Task<int> MeasureOnlineMoveAsync(string source,string destination,int trials){
        source=Path.GetFullPath(source);
        destination=Path.GetFullPath(destination);
        if(trials is <1 or >100||Path.Exists(source)||Path.Exists(destination)||
            string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(destination),StringComparison.OrdinalIgnoreCase)){
            throw new ArgumentException("別々のボリュームにある未使用の作業領域と、1～100回の試行数を指定してください。");
        }
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        var trialsRun=new List<MoveTrial>();
        for(var number=1;number<=trials;number++){
            // 先に完了する条件を交互に変え、経時変化が一方に偏らないようにする。
            foreach(var loaded in number%2==1?new[]{false,true}:new[]{true,false}){
                var trial=await MeasureTrialAsync(source,destination,number,loaded);
                trialsRun.Add(trial);
                var published=Assert.Single(trial.Attempts,sample=>sample.Outcome=="Published");
                Console.WriteLine($"{number} loaded={loaded} pause={published.PauseMs:F3} ms writes={trial.TargetWrites}/{trial.OtherWrites} reads={trial.OtherReads}");
                await File.WriteAllTextAsync(Path.Combine(source,"trials.json"),JsonSerializer.Serialize(trialsRun,ManagementJson.Options));
            }
        }
        var summary=trialsRun.GroupBy(trial=>trial.Loaded).Select(group=>{
            var attempts=group.SelectMany(trial=>trial.Attempts).ToArray();
            var published=attempts.Where(sample=>sample.Outcome=="Published").ToArray();
            var deferred=attempts.Where(sample=>sample.Outcome=="Deferred").ToArray();
            return new{
                loaded=group.Key,trials=group.Count(),
                targetWrites=group.Sum(trial=>trial.TargetWrites),otherWrites=group.Sum(trial=>trial.OtherWrites),otherReads=group.Sum(trial=>trial.OtherReads),
                pause=Distribution(published.Select(sample=>sample.PauseMs)),
                writerWait=Distribution(published.Select(sample=>sample.WriterWaitMs)),
                wal=Distribution(published.Select(sample=>sample.WalMs!.Value)),
                publish=Distribution(published.Select(sample=>sample.PublishMs!.Value)),
                replaceManifest=Distribution(published.Select(sample=>sample.ReplaceManifestMs!.Value)),
                publishOutsideReplace=Distribution(published.Select(sample=>sample.PublishMs!.Value-sample.ReplaceManifestMs!.Value)),
                deferred=Distribution(deferred.Select(sample=>sample.PauseMs)),
                walPending=attempts.Count(sample=>sample.WalPending),
                bufferedCommitApplied=attempts.Count(sample=>sample.BufferedCommitApplied),
                targetWrite=Distribution(group.SelectMany(trial=>trial.TargetWriteMs)),
                otherWrite=Distribution(group.SelectMany(trial=>trial.OtherWriteMs)),
                otherRead=Distribution(group.SelectMany(trial=>trial.OtherReadMs))
            };
        }).ToArray();
        await File.WriteAllTextAsync(Path.Combine(source,"summary.json"),JsonSerializer.Serialize(summary,ManagementJson.Options));
        return 0;

        static object? Distribution(IEnumerable<double> samples){
            var sorted=samples.Order().ToArray();
            if(sorted.Length==0){return null;}
            return new{count=sorted.Length,min=sorted[0],p50=At(.50),p95=At(.95),p99=At(.99),max=sorted[^1]};
            double At(double percentile)=>sorted[(int)Math.Ceiling(sorted.Length*percentile)-1];
        }
    }

    private static async Task<MoveTrial> MeasureTrialAsync(string source,string destination,int number,bool loaded){
        const int rowCount=8192;
        var name=$"{number:D3}-{loaded}";
        var generation=Directory.CreateDirectory(Path.Combine(source,name)).FullName;
        var placement=TableStorage.Allocate(generation,new Dictionary<string,string>{{"Rows",Path.Combine(generation,"original")}});
        var layout=TableStorage.Read(generation)!;
        var original=TableStorage.OpenDirectories(generation,placement)!["Rows"];
        var target=TableStorage.AllocateMove(layout,"Rows",Path.Combine(destination,name));
        var options=DatabaseContainerOptions.OnStorage(Path.Combine(generation,"data")) with{
            SharedStoreOptions=new(){ComponentDirectories=new Dictionary<string,string>{{"Rows",original}}},
            RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
            IndexSize=256,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        };
        using var db=new CopyDatabase(options);
        using(var seed=db.BeginTransaction()){
            for(var id=1;id<=rowCount;id++){db.Rows.Insert(new(id,id));}
            db.Other[1]=new(1,1);db.Other[2]=new(2,2);
            seed.Commit();
        }
        await db.CheckpointTransactionsAsync();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var workload=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var context=new Activity("Measure online store move").Start();
        var attempts=new ConcurrentQueue<CutoverSample>();
        var replacements=new ConcurrentDictionary<string,double>(StringComparer.Ordinal);
        using var listener=new ActivityListener{
            ShouldListenTo=activitySource=>activitySource.Name is "Seamless.StoreMove" or "Seamless.Checkpoint.Store",
            Sample=(ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllData,
            ActivityStopped=activity=>{
                if(activity.OperationName=="Replace store manifest"&&activity.Parent is{ParentId:var rootId} parent&&rootId==context.Id
                    &&parent.Source.Name=="Seamless.StoreMove"){
                    replacements.TryAdd(parent.Id!,activity.Duration.TotalMilliseconds);
                    return;
                }
                if(activity.ParentId==context.Id&&activity.GetTagItem("store.move.outcome") is string outcome&&
                    activity.GetTagItem("store.move.write_pause.ms") is double pause&&activity.GetTagItem("store.move.wait_for_writer.ms") is double wait){
                    double? replacement=null;
                    if(replacements.TryRemove(activity.Id!,out var elapsed)){replacement=elapsed;}
                    attempts.Enqueue(new(outcome,pause,wait,activity.GetTagItem("store.move.wal_followup.ms") as double?,activity.GetTagItem("store.move.publish.ms") as double?,
                        replacement,activity.GetTagItem("store.move.wal_pending") is true,activity.GetTagItem("store.move.buffered_commit_applied") is true));
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var copying=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var targetReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var targetWriteMs=new List<double>();var otherWriteMs=new List<double>();var readMs=new List<double>();
        long targetWrites=0,otherWrites=0,reads=0;
        Task[] traffic=[];
        if(loaded){
            traffic=[Task.Run(()=>WriteAsync(true)),Task.Run(()=>WriteAsync(false)),Task.Run(ReadAsync)];
        }
        var move=Stopwatch.StartNew();
        try{
            await ((IOnlineStoreTable)db.Rows).MoveStoreAsync(Path.Combine(Path.GetDirectoryName(target)!,"transfer-work"),target,phase=>{
                if(loaded&&phase==StoreTransferPhase.Copying){
                    copying.SetResult();
                    Task.WhenAll(targetReady.Task,otherReady.Task,readReady.Task).WaitAsync(deadline.Token).GetAwaiter().GetResult();
                }
            },deadline.Token);
        }catch{
            Console.Error.WriteLine(JsonSerializer.Serialize(new{loaded,number,moveMs=move.Elapsed.TotalMilliseconds,attempts=attempts.ToArray()},ManagementJson.Options));
            throw;
        }finally{
            move.Stop();
            workload.Cancel();
            await Task.WhenAll(traffic);
        }
        Assert.Equal(rowCount,db.Rows.LongCount);
        Assert.Equal(new CopyRow(1,checked(1+(int)targetWrites)),db.Rows[1]);
        Assert.Equal(new CopyRow(1,checked(1+(int)otherWrites)),db.Other[1]);
        Assert.Equal(target,TableStorage.OpenDirectories(generation,placement)!["Rows"]);
        var published=Assert.Single(attempts,sample=>sample.Outcome=="Published");
        Assert.NotNull(published.ReplaceManifestMs);
        return new(loaded,number,move.Elapsed.TotalMilliseconds,targetWrites,otherWrites,reads,attempts.ToArray(),targetWriteMs.ToArray(),otherWriteMs.ToArray(),readMs.ToArray());

        async Task WriteAsync(bool targetTable){
            var table=targetTable?db.Rows:db.Other;
            var samples=targetTable?targetWriteMs:otherWriteMs;
            var ready=targetTable?targetReady:otherReady;
            var token=workload.Token;
            try{
                await copying.Task.WaitAsync(token);
                while(true){
                    var started=Stopwatch.GetTimestamp();
                    await using(var scope=await db.BeginLoadScope(table.Name,true,token)){
                        var rows=db.GetTransactionCollection(scope,table);
                        rows[1]=new(1,rows[1].Value+1);
                        await scope.CommitAsync(ReadOnlyMemory<byte>.Empty,deadline.Token);
                    }
                    if(targetTable){targetWrites++;}else{otherWrites++;}
                    samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    ready.TrySetResult();
                    await Task.Delay(5,token);
                }
            }catch(OperationCanceledException) when(workload.IsCancellationRequested){}
        }

        async Task ReadAsync(){
            var token=workload.Token;
            try{
                await copying.Task.WaitAsync(token);
                while(true){
                    var started=Stopwatch.GetTimestamp();
                    await using(var scope=await db.BeginLoadScope(db.Other.Name,false,token)){
                        Assert.Equal(new CopyRow(2,2),db.GetTransactionCollection(scope,db.Other)[2]);
                    }
                    reads++;
                    readMs.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    readReady.TrySetResult();
                    await Task.Delay(5,token);
                }
            }catch(OperationCanceledException) when(workload.IsCancellationRequested){}
        }
    }
}
