using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.Gateway.Hosting;

internal sealed record MigrationCopyJob(string Name,IReadOnlySet<string>? Disks,Func<MigrationContext,long> Copy);

internal sealed class MigrationPhysicalPlacement{
    private readonly Dictionary<string,IReadOnlySet<string>?> paths=new(StringComparer.Ordinal);

    internal IReadOnlySet<string>? Resolve(params string?[] directories){
        var result=new HashSet<string>(StringComparer.Ordinal);
        foreach(var path in directories){
            if(path is null){return null;}
            if(!this.paths.TryGetValue(path,out var disks)){disks=PhysicalDiskIdentity.Resolve(path);this.paths.Add(path,disks);}
            if(disks is null){return null;}
            result.UnionWith(disks);
        }
        return result;
    }
}

internal static class MigrationCopyScheduler{
    private static readonly ActivitySource Activities=new("Seamless.SchemaMigration");

    internal static long Run(IReadOnlyList<MigrationCopyJob> jobs,MigrationContext context,int maxWorkers){
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWorkers);
        var pending=jobs.ToList();
        var slots=Math.Min(maxWorkers,CpuScheduler.Shared.Usage.Capacity);
        long rows=0;
        while(pending.Count!=0){
            context.ThrowIfCancellationRequested();
            var batch=TakeBatch(pending,slots);
            var copied=batch.Count==1?Copy(batch[0],context):RunBatch(batch,context);
            rows=checked(rows+copied);
        }
        return rows;
    }

    private static List<MigrationCopyJob> TakeBatch(List<MigrationCopyJob> pending,int slots){
        var first=pending[0];
        pending.RemoveAt(0);
        var batch=new List<MigrationCopyJob>{first};
        if(first.Disks is null){return batch;}
        var occupied=new HashSet<string>(first.Disks,StringComparer.Ordinal);
        for(var index=0;index<pending.Count&&batch.Count<slots;){
            var job=pending[index];
            if(job.Disks is null){break;}
            if(occupied.Overlaps(job.Disks)){index++;continue;}
            occupied.UnionWith(job.Disks);
            batch.Add(job);
            pending.RemoveAt(index);
        }
        return batch;
    }

    private static long RunBatch(List<MigrationCopyJob> batch,MigrationContext context){
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var defaultGate=new object();
        var workerContext=new MigrationContext(column=>{lock(defaultGate){return context.EvaluateDefault(column);}},stop.Token);
        ExceptionDispatchInfo? firstFailure=null;
        long RunWorker(MigrationCopyJob job){
            try{return CpuScheduler.Shared.Run(()=>Copy(job,workerContext),stop.Token);}
            catch(Exception error){
                if(Interlocked.CompareExchange(ref firstFailure,ExceptionDispatchInfo.Capture(error),null) is null){stop.Cancel();}
                throw;
            }
        }
        using var cpu=CpuScheduler.SuspendForIo();
        var workers=batch.Select(job=>Task.Run(()=>RunWorker(job))).ToArray();
        try{return Task.WhenAll(workers).GetAwaiter().GetResult().Sum();}
        catch{firstFailure?.Throw();throw;}
    }

    private static long Copy(MigrationCopyJob job,MigrationContext context){
        context.ThrowIfCancellationRequested();
        using var activity=Activities.StartActivity("CopyStore");
        activity?.SetTag("table",job.Name);
        activity?.SetTag("physical_disks",job.Disks is null?"unknown":string.Join(",",job.Disks.Order(StringComparer.Ordinal)));
        try{
            var rows=job.Copy(context);
            activity?.SetTag("rows",rows);
            return rows;
        }catch(Exception error){activity?.SetStatus(ActivityStatusCode.Error,error.GetType().Name);throw;}
    }
}
