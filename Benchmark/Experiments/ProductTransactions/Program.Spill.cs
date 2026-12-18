using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Seamless.Database;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
[assembly:global::Seamless.FLinq.LinqIntercept(false)]
namespace ProductTransactions;
internal static partial class DatabaseGenerator;
public readonly record struct SpillRow(int Id,string Payload):global::Seamless.Collections.IRecord<int>{
    int global::Seamless.Collections.IRecord<int>.Key{get=>this.Id;init=>this.Id=value;}
}
public sealed partial class SpillDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<int,SpillRow> Rows=>this.Table<int,SpillRow>(static row=>row.Id);
    internal ValueTask<TransactionScope> OpenSpillTransaction()=>this.BeginTransactionScopeAsync();
    internal ValueTask<TransactionScope> OpenSpillRead()=>this.BeginReadOnlyTransactionScopeAsync();
    internal TransactionCollection<int,SpillRow> SpillRows(TransactionScope scope)=>this.GetTransactionCollection(scope,this.Rows);
}
internal sealed partial class Program{
    private static async Task Main(string[] args){
        if(args.Length==3&&args[0]=="--product-spill"){await MeasureProductSpill(args[1],args[2]);return;}
        if(args.Length==3&&args[0]=="--product-spill-default-budget"){await MeasureDefaultSpillBudget(args[1],args[2]);return;}
        if(args.Length==3&&args[0]=="--product-spill-savepoint-budget"){await MeasureSavepointSpillBudget(args[1],args[2]);return;}
        if(args.Length==4&&args[0]=="--product-spill-crash"){await ProbeProductSpillCrash(args[1],args[2],args[3]);return;}
        throw new ArgumentException("Expected product spill measurement or crash arguments.");
    }
    private const int SpillKeys=1024;
    private enum SpillLoad{Commit,Cancel,SavepointCommit,HotSavepointCommit}
    private sealed record SpillSample(string Mode,string Load,int Round,int Transactions,double PrepareMs,double RewindMs,double FinishMs,
        double TotalMs,int StagedFiles);
    private static DatabaseContainerOptions SpillOptions(string root)=>new(){
        StorageMode=DatabaseStorageMode.Storage,StorageDirectory=Path.Combine(root,"database"),TemporaryDirectory=Path.Combine(root,"temporary"),
        TransactionConcurrency=TransactionConcurrencyMode.Optimistic,RecordSerialization=DatabaseRecordSerialization.CanonicalV1,
        IndexSize=1024,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<24,MaximumQueryWorkers=1,
        ManagedMemoryLimitBytes=192L<<20,TemporaryStorageLimitBytes=256L<<20,TransactionMemoryLimit=4096,
        TransactionHistory=new(){MaxRetainedMemoryBytes=32L<<20,MaxRetainedStorageBytes=32L<<20,MaxMetadataBytes=32L<<20,
            MaintenanceReserveMemoryBytes=2L<<20,MaintenanceReserveStorageBytes=2L<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(15)}
    };
    private static string SpillPayload(int key,int stamp)=>new((char)('a'+(key+stamp)%26),4+(key*13+stamp*17)%257);
    private static SpillRow SpillValue(int key,int stamp)=>new(key,SpillPayload(key,stamp));
    private static int SpillFiles(string root){
        var temp=Path.Combine(root,"temporary");
        return Directory.Exists(temp)?Directory.EnumerateFiles(temp,"*.tmp",SearchOption.AllDirectories).Count():0;
    }
    private static async Task SeedSpill(SpillDatabase db){
        await using var tx=await db.OpenSpillTransaction();
        var rows=db.SpillRows(tx);
        rows.InsertRange(Enumerable.Range(0,SpillKeys).Select(key=>SpillValue(key,0)));
        await tx.CommitAsync();
        await db.CheckpointTransactionsAsync();
    }
    private static void ApplySpill(Table<int,SpillRow> rows,SpillRow[] values,bool inverse){
        // 一つの削除文にまとめ、文単位の保存点が削除キー数だけ作られることを避ける。
        rows.DeleteRange(values.Where(row=>(row.Id%8==0)!=inverse).Select(row=>row.Id));
        var missing=new List<SpillRow>();
        foreach(var row in values){if((row.Id%8==0)==inverse&&!rows.ContainsKey(row.Id)){missing.Add(row);}}
        if(missing.Count!=0){rows.InsertRange(missing);}
        var updated=values.Where(row=>(row.Id%8==0)==inverse).Select(row=>row.Id).ToArray();
        for(var write=0;write<SpillKeys;write+=values.Length){rows.UpdateRange(updated,row=>values[row.Id]);}
    }
    private static async Task VerifySpillRows(SpillDatabase db,SpillRow[] expected,int changed,bool committed){
        await using var read=await db.OpenSpillRead();
        var rows=db.SpillRows(read);
        var seen=0;
        foreach(var row in rows){
            if(row.Id<0||row.Id>=SpillKeys||(committed&&row.Id<changed&&row.Id%8==0)||row!=expected[row.Id]){
                throw new InvalidDataException($"Incorrect visible row {row.Id}.");
            }
            seen++;
        }
        var deleted=committed?changed/8:0;
        if(seen!=SpillKeys-deleted){throw new InvalidDataException($"Visible row count {seen}, expected {SpillKeys-deleted}.");}
        for(var key=0;key<SpillKeys;key++){
            var absent=committed&&key<changed&&key%8==0;
            if(rows.TryGetValue(key,out var row)==absent||(!absent&&row!=expected[key])){
                throw new InvalidDataException($"Incorrect Tsavorite lookup at {key}.");
            }
        }
    }
    private static async Task MeasureProductSpill(string root,string report){
        Directory.CreateDirectory(root);
        var samples=new List<SpillSample>();
        VerifySpillHistory(root);
        foreach(var load in Enum.GetValues<SpillLoad>()){
            var path=Path.Combine(root,load.ToString());
            using var db=new SpillDatabase(SpillOptions(path));
            await SeedSpill(db);
            for(var round=0;round<=4;round++){
                samples.Add(await MeasureSpillFixture(db,path,load,round,round==0?2:6));
            }
            Console.WriteLine($"Product Tsavorite path verified: {load}");
        }
        await File.WriteAllTextAsync(report,JsonSerializer.Serialize(samples,new JsonSerializerOptions{WriteIndented=true}));
    }
    private static async Task<SpillSample> MeasureSpillFixture(SpillDatabase db,string root,SpillLoad load,int round,int requests){
        var width=load==SpillLoad.HotSavepointCommit?32:SpillKeys;
        var saves=load is SpillLoad.SavepointCommit or SpillLoad.HotSavepointCommit;
        var commit=load!=SpillLoad.Cancel;
        var expected=Enumerable.Range(0,SpillKeys).Select(key=>SpillValue(key,0)).ToArray();
        double prepare=0,rewind=0,finish=0,total=0;var files=0;
        for(var request=1;request<=requests;request++){
            if(commit){
                await using var replenish=await db.OpenSpillTransaction();
                var rows=db.SpillRows(replenish);
                var missing=new List<SpillRow>();
                for(var key=0;key<width;key+=8){if(!rows.ContainsKey(key)){missing.Add(expected[key]);}}
                if(missing.Count!=0){rows.InsertRange(missing);}
                await replenish.CommitAsync();
            }
            var stamp=round*requests+request;
            var first=Enumerable.Range(0,width).Select(key=>SpillValue(key,stamp)).ToArray();
            var second=Enumerable.Range(0,width).Select(key=>SpillValue(key,stamp+101)).ToArray();
            var begin=Stopwatch.GetTimestamp();
            await using var tx=await db.OpenSpillTransaction();
            var table=db.SpillRows(tx);
            ApplySpill(table,first,inverse:false);
            if(round==0&&request==1){
                files=SpillFiles(root);
                if(files!=2){throw new InvalidDataException($"Expected two spill files, got {files} in {load}.");}
            }
            if(saves){
                tx.CreateSavepoint("retained");
                ApplySpill(table,second,inverse:true);
                var before=Stopwatch.GetTimestamp();
                tx.RollbackToSavepoint("retained");
                rewind+=Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                tx.ReleaseSavepoint("retained");
            }
            var staged=Stopwatch.GetTimestamp();
            if(commit){
                var result=await tx.CommitAsync();
                if(result.Kind!=TransactionCommitKind.Committed||result.Lsn<=0){throw new InvalidDataException("The durable commit was missing.");}
                Array.Copy(first,expected,first.Length);
            }else{await tx.RollbackAsync();}
            var completed=Stopwatch.GetTimestamp();
            prepare+=Stopwatch.GetElapsedTime(begin,staged).TotalMilliseconds;
            finish+=Stopwatch.GetElapsedTime(staged,completed).TotalMilliseconds;
            total+=Stopwatch.GetElapsedTime(begin,completed).TotalMilliseconds;
            await VerifySpillRows(db,expected,width,commit);
            if(SpillFiles(root)!=0){throw new InvalidDataException("Spill files remained after transaction completion.");}
        }
        return new("two-files",load.ToString(),round,requests,prepare/requests,rewind/requests,finish/requests,total/requests,files);
    }
    private static void VerifySpillHistory(string root){
        using var scope=new ExecutionScope(new(){TemporaryDirectory=Path.Combine(root,"history")});
        using var changes=new TransactionChangeSet<int,string>(scope,4096);
        changes.Set(0,new(false,"before"));
        using var point=changes.CreateHistoryPoint();
        changes.Set(0,new(true,default!));
        for(var key=1;key<SpillKeys;key++){changes.Set(key,new(false,SpillPayload(key,3)));}
        changes.RollbackToHistoryPoint(point);
        if(changes.Enumerate().Count()!=1||!changes.TryGetValue(0,out var row)||row.Deleted||row.Record!="before"||changes.TryGetValue(1023,out _)){
            throw new InvalidDataException("Spill position and hash index were not restored.");
        }
        changes.Set(1023,new(false,"reused"));
        changes.RollbackToHistoryPoint(point);
        if(changes.TryGetValue(1023,out _)){throw new InvalidDataException("The same spill savepoint could not be reused.");}
    }
    private static async Task ProbeProductSpillCrash(string action,string root,string evidence){
        Directory.CreateDirectory(root);
        using var db=new SpillDatabase(SpillOptions(root));
        if(action.StartsWith("read-",StringComparison.Ordinal)){
            var committed=action!="read-private";
            var expected=Enumerable.Range(0,SpillKeys).Select(key=>SpillValue(key,committed?1:0)).ToArray();
            await VerifySpillRows(db,expected,SpillKeys,committed);
            await WriteSpillEvidence(evidence,new{Phase=action,Rows=SpillKeys-(committed?SpillKeys/8:0),db.GetTransactionDomainDiagnostics().PublishedVersion});
            return;
        }
        await SeedSpill(db);
        await using var tx=await db.OpenSpillTransaction();
        var table=db.SpillRows(tx);
        ApplySpill(table,Enumerable.Range(0,SpillKeys).Select(key=>SpillValue(key,1)).ToArray(),inverse:false);
        var files=SpillFiles(root);
        if(files!=2){throw new InvalidDataException("Crash writer did not use the requested spill format.");}
        var id=tx.Id;
        if(action=="private"){Exit(0);}
        tx.CreateSavepoint("retained");
        ApplySpill(table,Enumerable.Range(0,SpillKeys).Select(key=>SpillValue(key,2)).ToArray(),inverse:true);
        tx.RollbackToSavepoint("retained");tx.ReleaseSavepoint("retained");
        if(action=="durable"){
            var hook=typeof(TransactionCoordinator).GetProperty("ExperimentalAfterDurableWal",BindingFlags.Static|BindingFlags.NonPublic)!;
            hook.SetValue(null,(Action<long>)Exit);
        }
        var result=await tx.CommitAsync();
        if(action=="installed"&&result.Kind==TransactionCommitKind.Committed){Exit(result.Lsn);}
        throw new InvalidOperationException("The crash point was not reached.");
        void Exit(long lsn){
            using var stream=new FileStream(evidence,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            JsonSerializer.Serialize(stream,new{Phase=action,Id=id,Lsn=lsn,SpillFiles=files});
            stream.Flush(flushToDisk:true);
            Environment.Exit(73);
        }
    }
    private static Task WriteSpillEvidence(string evidence,object value)=>File.WriteAllTextAsync(evidence,JsonSerializer.Serialize(value));
}
