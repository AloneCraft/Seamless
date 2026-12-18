using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Seamless.Database;
using Seamless.Execution;
using Seamless.Transactions;
namespace ProductTransactions;
internal sealed partial class Program{
    private const long MiB=1L<<20;
    private sealed record BudgetLoad(string Name,int Rows,long ChangeBytes,long EncodedBytes,bool Spills);
    private sealed record BudgetWorker(double StageMs,double FinishMs,long Lsn,string? Abort);
    private sealed record BudgetSample(string Mode,string Load,int Workers,int FrameMiB,int Round,
        double StageWallMs,double FinishWallMs,double TotalMs,long StagedMemoryDelta,long StagedTempBytes,
        int StagedFiles,BudgetWorker[] Transactions);
    private static SpillRow BudgetRow(int key,int offset)=>new(key,new((char)('a'+key%26),3000+offset%1024));
    private static BudgetLoad CalibrateBudget(string name,long target,bool spills,ExecutionScope scope){
        var keys=scope.Codecs.Get<int>();
        var rows=scope.Codecs.Get<SpillRow>();
        var count=0;
        long charged=0,encoded=0;
        while(charged<target){
            var row=BudgetRow(count,count);
            var keyBytes=keys.GetEncodedLength(row.Id);
            var rowBytes=rows.GetEncodedLength(row);
            charged=checked(charged+96+4L*keyBytes+4L*(rowBytes+1));
            encoded=checked(encoded+keyBytes+rowBytes);
            count++;
        }
        return new(name,count,charged,encoded,spills);
    }
    private static DatabaseContainerOptions BudgetOptions(string root,int frameMiB){
        var options=SpillOptions(root) with{
            TransactionMemoryLimit=new DatabaseContainerOptions().TransactionMemoryLimit,
            ManagedMemoryLimitBytes=768*MiB,TemporaryStorageLimitBytes=2L<<30,PageSize=16384,MemorySize=1<<28
        };
        if(options.TransactionMemoryLimit!=64*MiB){throw new InvalidOperationException("The product default is no longer 64 MiB.");}
        if(frameMiB!=4){
            var property=typeof(DatabaseContainerOptions).GetProperty("ExperimentalWalFrameBytes",BindingFlags.Instance|BindingFlags.NonPublic)!;
            property.SetValue(options,checked((int)(frameMiB*MiB)));
        }
        return options;
    }
    private static async Task MeasureDefaultSpillBudget(string root,string report){
        Directory.CreateDirectory(root);
        if(Directory.EnumerateFileSystemEntries(root).Any()){throw new InvalidOperationException("Use a fresh benchmark data root.");}
        using var codecScope=new ExecutionScope(new(){TemporaryDirectory=Path.Combine(root,"codec")});
        var loads=new[]{CalibrateBudget("no-spill",8*MiB,false,codecScope),CalibrateBudget("near",62*MiB,false,codecScope),
            CalibrateBudget("spill",76*MiB,true,codecScope)};
        var samples=new List<BudgetSample>();
        foreach(var load in loads){
            foreach(var workers in new[]{1,2}){
                // 既定WALでの上限確認と、拡張WALで実際に確定する比較を分ける。
                foreach(var frame in load.Name=="no-spill"?new[]{4}:new[]{4,32}){
                    var checksOnly=frame==4&&load.Name!="no-spill";
                    var rounds=checksOnly?1:3;
                    var path=Path.Combine(root,$"{load.Name}-{workers}-{frame}");
                    using var db=new SpillDatabase(BudgetOptions(path,frame));
                    await using(var initialize=await db.OpenSpillRead()){_=db.SpillRows(initialize);}
                    var completed=0;
                    for(var round=checksOnly?1:0;round<=rounds;round++){
                        var sample=await RunBudgetBatch(db,path,load,workers,frame,round,completed*load.Rows,checksOnly);
                        if(!checksOnly){completed+=workers;}
                        samples.Add(sample);
                    }
                    await VerifyBudgetRows(db,load.Rows,checksOnly?workers:completed,checksOnly);
                    await File.WriteAllTextAsync(report,JsonSerializer.Serialize(new{Complete=false,TransactionLimitMiB=64,Loads=loads,Samples=samples},
                        new JsonSerializerOptions{WriteIndented=true}));
                    Console.WriteLine($"Verified {load.Name}, writers={workers}, WAL={frame} MiB.");
                }
            }
        }
        await File.WriteAllTextAsync(report,JsonSerializer.Serialize(new{Complete=true,TransactionLimitMiB=64,Loads=loads,Samples=samples},
            new JsonSerializerOptions{WriteIndented=true}));
    }
    private static IEnumerable<SpillRow> BudgetRows(int start,int count){
        for(var offset=0;offset<count;offset++){yield return BudgetRow(start+offset,offset);}
    }
    private static async Task<BudgetSample> RunBudgetBatch(SpillDatabase db,string root,BudgetLoad load,int workers,int frame,
        int round,int start,bool checksOnly){
        var ready=Enumerable.Range(0,workers).Select(_=>new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var launch=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var baseline=db.ResourceUsage;
        var running=new Task<BudgetWorker>[workers];
        for(var worker=0;worker<workers;worker++){running[worker]=RunWriter(worker);}
        var begin=Stopwatch.GetTimestamp();
        launch.TrySetResult();
        async Task<BudgetWorker> RunWriter(int worker){
            await launch.Task.ConfigureAwait(false);
            var started=Stopwatch.GetTimestamp();
            try{
                await using var tx=await db.OpenSpillTransaction();
                var rows=db.SpillRows(tx);
                if(rows.InsertRange(BudgetRows(start+worker*load.Rows,load.Rows))!=load.Rows){throw new InvalidDataException("Incomplete staged insert.");}
                var stage=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                ready[worker].TrySetResult();
                await commit.Task;
                var finish=Stopwatch.GetTimestamp();
                try{
                    var result=await tx.CommitAsync();
                    if(result.Kind!=TransactionCommitKind.Committed||result.Lsn<=0){throw new InvalidDataException("Missing durable commit.");}
                    return new BudgetWorker(stage,Stopwatch.GetElapsedTime(finish).TotalMilliseconds,result.Lsn,null);
                }catch(TransactionAbortedException error)when(error.Reason==TransactionAbortReason.ResourceLimit){
                    return new BudgetWorker(stage,Stopwatch.GetElapsedTime(finish).TotalMilliseconds,0,error.Reason.ToString());
                }
            }catch(Exception error){ready[worker].TrySetException(error);throw;}
        }
        try{
            await Task.WhenAll(ready.Select(value=>value.Task));
            var stage=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            var temp=Path.Combine(root,"temporary");
            var files=Directory.Exists(temp)?new DirectoryInfo(temp).GetFiles("*.tmp",SearchOption.AllDirectories):[];
            if(files.Length!=(load.Spills?workers*2:0)){
                throw new InvalidDataException($"Wrong spill count for {load.Name}: {files.Length}.");
            }
            var usage=db.ResourceUsage;
            var memory=usage.MemoryBytes-baseline.MemoryBytes;
            var tempBytes=usage.TemporaryStorageBytes-baseline.TemporaryStorageBytes;
            var finish=Stopwatch.GetTimestamp();
            commit.TrySetResult();
            var batch=await Task.WhenAll(running);
            var finishMs=Stopwatch.GetElapsedTime(finish).TotalMilliseconds;
            if(batch.Any(worker=>checksOnly?worker.Abort!=nameof(TransactionAbortReason.ResourceLimit):worker.Abort is not null)){
                throw new InvalidDataException("Unexpected terminal result for this WAL limit.");
            }
            if(SpillFiles(root)!=0){throw new InvalidDataException("A transaction spill survived completion.");}
            return new("two-files",load.Name,workers,frame,round,stage,finishMs,stage+finishMs,
                memory,tempBytes,files.Length,batch);
        }catch{
            // The other writer may already be waiting at the commit gate.
            commit.TrySetCanceled();
            try{await Task.WhenAll(running);}catch{ }
            throw;
        }
    }
    private static async Task VerifyBudgetRows(SpillDatabase db,int rowsPerTransaction,int transactions,bool rejected){
        await using var tx=await db.OpenSpillRead();
        var rows=db.SpillRows(tx);
        var end=checked(rowsPerTransaction*transactions);
        for(var key=0;key<end;key++){
            var found=rows.TryGetValue(key,out var row);
            if(found==rejected||(!rejected&&row!=BudgetRow(key,key%rowsPerTransaction))){
                throw new InvalidDataException($"Unexpected Tsavorite result for key {key}.");
            }
        }
        if(rows.ContainsKey(end)){throw new InvalidDataException("The first unissued key was present.");}
    }
}
