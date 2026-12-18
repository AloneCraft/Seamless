using System.Diagnostics;
using System.Text.Json;
using Seamless.Execution;
using Seamless.Transactions;
namespace ProductTransactions;
internal sealed partial class Program{
    private sealed record SavepointBudgetCommit(int FirstKey,Guid Id,long Lsn);
    private sealed record SavepointBudgetBatch(string Mode,int Writers,int Round,double StageMs,double RestoreMs,double FinishMs,
        double TotalMs,int FilesBeforeRestore,int FilesAfterRestore,long TempBytesBeforeRestore,SavepointBudgetCommit[] Commits);
    private sealed record SavepointBudgetWal(string Mode,int Writers,long Lsn,int Rows,int Bytes);
    private static async Task MeasureSavepointSpillBudget(string root,string report){
        Directory.CreateDirectory(root);
        if(Directory.EnumerateFileSystemEntries(root).Any()){throw new InvalidOperationException("Use a fresh benchmark data root.");}
        using var codecs=new ExecutionScope(new(){TemporaryDirectory=Path.Combine(root,"codec")});
        var retained=CalibrateBudget("retained",8*MiB,false,codecs);
        var staged=CalibrateBudget("staged",76*MiB,true,codecs);
        var wal=new WalOptions();
        if(wal.MaxFrameBytes!=4*MiB){throw new InvalidOperationException("The product WAL default is no longer 4 MiB.");}
        var samples=new List<SavepointBudgetBatch>();
        var frames=new List<SavepointBudgetWal>();
        foreach(var writers in new[]{1,2}){
            var path=Path.Combine(root,writers.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
            using var db=new SpillDatabase(BudgetOptions(path,4));
            await using(var initialize=await db.OpenSpillRead()){_=db.SpillRows(initialize);}
            var cell=new List<SavepointBudgetBatch>();
            for(var round=0;round<=6;round++){
                var batch=await RunSavepointBudgetBatch(db,path,retained.Rows,staged.Rows,writers,round,checked(round*writers*staged.Rows));
                cell.Add(batch);
                Console.WriteLine($"Committed: writers={writers} round={round} total={batch.TotalMs:F2} ms.");
            }
            var commits=cell.SelectMany(batch=>batch.Commits).ToArray();
            await VerifySavepointBudgetRows(db,commits,retained.Rows,staged.Rows);
            frames.AddRange(VerifySavepointBudgetWal(path,"two-files",writers,commits,retained.Rows,wal,codecs));
            samples.AddRange(cell);
            Console.WriteLine($"Verified retained values, discarded values and the 4 MiB WAL: writers={writers}.");
            await WriteReport(writers==2);
        }
        Task WriteReport(bool complete)=>File.WriteAllTextAsync(report,
            JsonSerializer.Serialize(new{Complete=complete,TransactionLimitMiB=64,WalFrameLimitBytes=wal.MaxFrameBytes,
                Retained=retained,Staged=staged,Samples=samples,Wal=frames},new JsonSerializerOptions{WriteIndented=true}));
    }
    private static async Task<SavepointBudgetBatch> RunSavepointBudgetBatch(SpillDatabase db,string root,int retained,int rows,
        int writers,int round,int start){
        var staged=Enumerable.Range(0,writers).Select(_=>new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var restored=Enumerable.Range(0,writers).Select(_=>new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var launch=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rollback=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storageBaseline=db.ResourceUsage.TemporaryStorageBytes;
        var running=new Task<SavepointBudgetCommit>[writers];
        for(var worker=0;worker<writers;worker++){running[worker]=RunWriter(worker);}
        var begin=Stopwatch.GetTimestamp();
        launch.TrySetResult();
        async Task<SavepointBudgetCommit> RunWriter(int worker){
            await launch.Task.ConfigureAwait(false);
            try{
                var first=start+worker*rows;
                await using var tx=await db.OpenSpillTransaction();
                var table=db.SpillRows(tx);
                if(table.InsertRange(BudgetRows(first,retained))!=retained){throw new InvalidDataException("Missing retained rows.");}
                tx.CreateSavepoint("retained");
                if(table.InsertRange(Suffix(first,retained,rows))!=rows-retained){throw new InvalidDataException("Missing speculative rows.");}
                staged[worker].TrySetResult();
                await rollback.Task.ConfigureAwait(false);
                tx.RollbackToSavepoint("retained");
                tx.ReleaseSavepoint("retained");
                restored[worker].TrySetResult();
                await commit.Task.ConfigureAwait(false);
                var result=await tx.CommitAsync();
                if(result.Kind!=TransactionCommitKind.Committed||result.Lsn<=0){throw new InvalidDataException("The retained work did not commit.");}
                return new(first,result.Id,result.Lsn);
            }catch(Exception error){
                staged[worker].TrySetException(error);
                restored[worker].TrySetException(error);
                throw;
            }
        }
        try{
            await Task.WhenAll(staged.Select(gate=>gate.Task));
            var stage=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            var before=SpillFiles(root);
            if(before!=writers*2){throw new InvalidDataException($"Expected live transaction spill files; found {before}.");}
            var bytes=db.ResourceUsage.TemporaryStorageBytes-storageBaseline;
            if(bytes<=0){throw new InvalidDataException("The expected spill was not charged.");}
            var restoreStart=Stopwatch.GetTimestamp();
            rollback.TrySetResult();
            await Task.WhenAll(restored.Select(gate=>gate.Task));
            var restore=Stopwatch.GetElapsedTime(restoreStart).TotalMilliseconds;
            var after=SpillFiles(root);
            if(after!=0||db.ResourceUsage.TemporaryStorageBytes!=storageBaseline){
                throw new InvalidDataException("Rollback to the in-memory savepoint retained spill resources.");
            }
            var finishStart=Stopwatch.GetTimestamp();
            commit.TrySetResult();
            var committed=await Task.WhenAll(running);
            var finish=Stopwatch.GetElapsedTime(finishStart).TotalMilliseconds;
            return new("two-files",writers,round,stage,restore,finish,stage+restore+finish,before,after,bytes,committed);
        }catch{
            rollback.TrySetCanceled();commit.TrySetCanceled();
            try{await Task.WhenAll(running);}catch{ }
            throw;
        }
    }
    private static IEnumerable<SpillRow> Suffix(int start,int retained,int rows){
        for(var offset=retained;offset<rows;offset++){yield return BudgetRow(start+offset,offset);}
    }
    private static async Task VerifySavepointBudgetRows(SpillDatabase db,SavepointBudgetCommit[] commits,int retained,int staged){
        await using var tx=await db.OpenSpillRead();
        var table=db.SpillRows(tx);
        foreach(var committed in commits){
            for(var offset=0;offset<staged;offset++){
                var key=checked(committed.FirstKey+offset);
                var found=table.TryGetValue(key,out var row);
                if(found!=(offset<retained)||(found&&row!=BudgetRow(key,offset))){
                    throw new InvalidDataException($"Unexpected Tsavorite result for key {key} after savepoint rollback.");
                }
            }
        }
        if(table.LongCount!=(long)retained*commits.Length){throw new InvalidDataException("Unexpected count of committed rows.");}
    }
    private static List<SavepointBudgetWal> VerifySavepointBudgetWal(string root,string mode,int writers,SavepointBudgetCommit[] commits,
        int retained,WalOptions options,ExecutionScope scope){
        var expected=commits.ToDictionary(commit=>commit.Lsn);
        var verified=new List<SavepointBudgetWal>();
        var keyCodec=scope.Codecs.Get<int>();
        var rowCodec=scope.Codecs.Get<SpillRow>();
        var header=new byte[WalFormat.HeaderBytes];
        var wal=Path.Combine(root,"database","wal-mvcc-v1");
        foreach(var path in Directory.EnumerateFiles(wal,"segment-*.wal").Order(StringComparer.Ordinal)){
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
            stream.Position=options.SectorBytes;
            while(stream.Position<stream.Length){
                stream.ReadExactly(header);
                var info=WalFormat.ReadHeader(header,options.MaxFrameBytes);
                var frame=new byte[info.Length];
                header.CopyTo(frame,0);
                stream.ReadExactly(frame.AsSpan(header.Length));
                if(info.Type==2){WalFormat.CheckBody(frame);continue;}
                var record=WalFormat.Decode(frame,options.MaxFrameBytes);
                if(record.Draft.IsPreparation||!expected.Remove(record.Lsn,out var commit)||record.Draft.Id!=commit.Id||record.Draft.Entries.Count!=retained){
                    throw new InvalidDataException("Unexpected transaction or mutation count in the WAL.");
                }
                var seen=new bool[retained];
                foreach(var entry in record.Draft.Entries){
                    var key=keyCodec.Decode(entry.Key);
                    var offset=key-commit.FirstKey;
                    if((uint)offset>=(uint)retained||seen[offset]||entry.Mutation!=WalMutation.Upsert||entry.Row is null
                        ||rowCodec.Decode(entry.Row)!=BudgetRow(key,offset)){
                        throw new InvalidDataException("The WAL did not contain exactly the retained changes.");
                    }
                    seen[offset]=true;
                }
                verified.Add(new(mode,writers,record.Lsn,retained,frame.Length));
            }
        }
        if(expected.Count!=0){throw new InvalidDataException("Missing durable WAL frame.");}
        return verified;
    }
}
