using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Database.Gateway.Tests;

public sealed class MigrationCopyScheduling{
    [Fact]
    public void CopiesOverlapOnlyForDisjointKnownDisks(){
        Assert.True(CpuScheduler.Shared.Usage.Capacity>=2,"This test requires two CPU scheduler slots.");
        using var activePair=new Barrier(2);
        var active=new HashSet<string>(StringComparer.Ordinal);
        var gate=new object();
        var starts=new List<string>();

        MigrationCopyJob Job(string name,string[]? disks,bool wait)=>new(name,disks?.ToHashSet(StringComparer.Ordinal),context=>{
            lock(gate){
                Assert.DoesNotContain("unknown",active);
                if(disks is null){Assert.Empty(active);}
                else{Assert.DoesNotContain(disks,active.Contains);}
                foreach(var disk in disks??["unknown"]){Assert.True(active.Add(disk));}
                starts.Add(name);
            }
            try{
                if(wait){Assert.True(activePair.SignalAndWait(TimeSpan.FromSeconds(10),context.CancellationToken));}
                return 1;
            }finally{
                lock(gate){foreach(var disk in disks??["unknown"]){Assert.True(active.Remove(disk));}}
            }
        });

        var count=MigrationCopyScheduler.Run([
            Job("a",["read-a","write-a"],true),
            Job("shares-a",["read-z","write-a"],false),
            Job("b",["read-b","write-b"],true),
            Job("unknown",null,false),
            Job("c",["write-c"],false),
        ],new(),2);

        Assert.Equal(5,count);
        Assert.Empty(active);
        Assert.Equal(new[]{"a","b"},starts.Take(2).Order());
        Assert.Equal(new[]{"shares-a","unknown","c"},starts.Skip(2));
    }

    [Fact]
    public void FailedCopyCancelsAndJoinsOtherWorkers(){
        Assert.True(CpuScheduler.Shared.Usage.Capacity>=2,"This test requires two CPU scheduler slots.");
        using var entered=new ManualResetEventSlim();
        var failure=new InvalidDataException("conversion failed");
        var workerExited=false;

        var error=Assert.Throws<InvalidDataException>(()=>MigrationCopyScheduler.Run([
            new("failure",new HashSet<string>{"a"},context=>{
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10),context.CancellationToken));
                throw failure;
            }),
            new("other",new HashSet<string>{"b"},context=>{
                entered.Set();
                try{
                    Assert.True(context.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)));
                    context.ThrowIfCancellationRequested();
                    return 0;
                }finally{workerExited=true;}
            }),
        ],new MigrationContext(),2));

        Assert.Same(failure,error);
        Assert.True(workerExited);
    }
}
