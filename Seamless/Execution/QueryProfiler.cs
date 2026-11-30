using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Immutable;
using System.Diagnostics;

namespace Seamless.Execution;

public sealed record QueryProfileCallSite(string Path,int Start,int Length,string Caller);
public sealed record QueryProfileTarget(string MethodKey,string SourceHash,string GeneratedBodyHash,QueryProfileCallSite CallSite,string NodeId);
public enum QueryProfileDiagnostic{WorkerNotCollected,HelperBodiesNotExpanded,UnsupportedQueryShape,InputCountNotCollected,ActiveRegionsAtComplete,DisposedBeforeComplete,RegionLimit,OutOfOrderDispose}
public sealed record QueryProfileWhereCount(string NodeId,long InputCount,long OutputCount);
public readonly record struct QueryProfileFlowEvent(string NodeId,long Timestamp,bool Output,string? Upstream=null,bool Scalar=false);
public sealed record QueryProfileRegion(long InstanceId,QueryProfileTarget Target,long StartTimestamp,long EndTimestamp,int ManagedThreadId,
    long InputCount,long OutputCount,bool InputCountKnown,bool OutputCountKnown,bool Complete,string Outcome,string Scope="FusedPipelineInclusive"){
    public QueryProfileWhereCount[]? WhereCounts{get;init;}
    public QueryProfileFlowEvent[]? FlowEvents{get;init;}
    public bool FlowTruncated{get;init;}
}
public sealed record QueryProfileSnapshot(Guid ExecutionId,long StopwatchFrequency,DateTimeOffset StartedAtUtc,long StartedTimestamp,
    ImmutableArray<QueryProfileRegion> Regions,long DroppedRegions,bool Complete,ImmutableArray<QueryProfileDiagnostic> Diagnostics);

/// <summary>呼出し入口で選ぶ計測セッション。Complete後の子ExecutionContextには閉じたholderが残り、別セッションへ転記しない。</summary>
public sealed class QueryProfiler:IDisposable{
    private const int MaximumReplayRegions=8;
    private static long MemoryBytes(int regions)=>4096L+regions*512L+Math.Min(regions,MaximumReplayRegions)*1536L;
    private sealed class Holder(QueryProfiler owner){internal readonly QueryProfiler Owner=owner;}
    private static readonly AsyncLocal<Holder?> ambient=new();
    private readonly object gate=new();
    private readonly Holder holder;
    private readonly Holder? previous;
    private readonly ResourceReservation memory;
    private readonly QueryProfileRegionScope?[] regions;
    private readonly HashSet<QueryProfileDiagnostic> diagnostics=[QueryProfileDiagnostic.WorkerNotCollected,QueryProfileDiagnostic.HelperBodiesNotExpanded];
    private readonly Guid executionId;
    private readonly long started=Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedAt=DateTimeOffset.UtcNow;
    private int count,closed,disposed;
    private long dropped;
    private QueryProfileSnapshot? snapshot;

    public static QueryProfiler? Current{get{var value=ambient.Value?.Owner;if(value is not null&&Volatile.Read(ref value.closed)==0){return value;}return null;}}
    internal bool Closed=>Volatile.Read(ref this.closed)!=0;
    private QueryProfiler(ResourceBudget budget,Guid executionId,int maximumRegions){
        this.executionId=executionId;this.memory=budget.ReserveMemory(MemoryBytes(maximumRegions));
        try{this.regions=new QueryProfileRegionScope[maximumRegions];this.holder=new(this);this.previous=ambient.Value;}
        catch{this.memory.Dispose();throw;}
    }
    public static QueryProfiler Begin(ResourceBudget? budget=null,Guid? executionId=null,int maximumRegions=1024){
        if(maximumRegions is <1 or >1024||executionId==Guid.Empty){throw new ArgumentOutOfRangeException(nameof(maximumRegions));}
        budget??=new(MemoryBytes(maximumRegions),0);
        var value=new QueryProfiler(budget,executionId??Guid.NewGuid(),maximumRegions);ambient.Value=value.holder;return value;
    }
    public QueryProfileRegionScope Enter(QueryProfileTarget target,bool countInputs,bool countOutputs=true)=>this.Enter(target,countInputs,countOutputs,[]);
    public QueryProfileRegionScope Enter(QueryProfileTarget target,bool countInputs,bool countOutputs,string[] whereNodeIds){
        ArgumentNullException.ThrowIfNull(target);Validate(target);
        ArgumentNullException.ThrowIfNull(whereNodeIds);
        if(whereNodeIds.Length>4||whereNodeIds.Any(id=>string.IsNullOrWhiteSpace(id)||id.Length>32)||whereNodeIds.Distinct(StringComparer.Ordinal).Count()!=whereNodeIds.Length){throw new ArgumentException("The generated Where targets are invalid.",nameof(whereNodeIds));}
        lock(this.gate){
            if(this.closed!=0){return new(null,target,0,false,false);}
            if(this.count==this.regions.Length){this.dropped++;this.diagnostics.Add(QueryProfileDiagnostic.RegionLimit);return new(null,target,0,false,false);}
            var region=new QueryProfileRegionScope(this,target,this.count+1,countInputs,countOutputs,whereNodeIds,this.count<MaximumReplayRegions);this.regions[this.count++]=region;
            if(!countInputs){this.diagnostics.Add(QueryProfileDiagnostic.InputCountNotCollected);}return region;
        }
    }
    public void Report(QueryProfileDiagnostic diagnostic){lock(this.gate){if(this.closed==0){this.diagnostics.Add(diagnostic);}}}
    public QueryProfileSnapshot Complete(){
        lock(this.gate){
            if(this.snapshot is not null){return this.snapshot;}
            Volatile.Write(ref this.closed,1);var now=Stopwatch.GetTimestamp();var complete=true;var rows=ImmutableArray.CreateBuilder<QueryProfileRegion>(this.count);
            for(var index=0;index<this.count;index++){
                var region=this.regions[index]!;if(!region.Finished){complete=false;this.diagnostics.Add(QueryProfileDiagnostic.ActiveRegionsAtComplete);}
                rows.Add(region.Freeze(now));
            }
            if(this.dropped>0){complete=false;}
            this.snapshot=new(this.executionId,Stopwatch.Frequency,this.startedAt,this.started,rows.MoveToImmutable(),this.dropped,complete,this.diagnostics.Order().ToImmutableArray());return this.snapshot;
        }
    }
    public void Dispose(){
        if(Interlocked.Exchange(ref this.disposed,1)!=0){return;}
        try{
            if(ReferenceEquals(ambient.Value,this.holder)){ambient.Value=this.previous;}
            else{this.Report(QueryProfileDiagnostic.OutOfOrderDispose);}
            if(Volatile.Read(ref this.closed)==0){this.Report(QueryProfileDiagnostic.DisposedBeforeComplete);_=this.Complete();}
        }finally{this.memory.Dispose();}
    }
    private static void Validate(QueryProfileTarget target){
        if(string.IsNullOrWhiteSpace(target.MethodKey)||target.MethodKey.Length>4096||string.IsNullOrWhiteSpace(target.NodeId)||target.NodeId.Length>4096||target.SourceHash is not{Length:64}||!target.SourceHash.All(Uri.IsHexDigit)||target.GeneratedBodyHash is not{Length:64}||!target.GeneratedBodyHash.All(Uri.IsHexDigit)||target.CallSite is null||string.IsNullOrWhiteSpace(target.CallSite.Path)||target.CallSite.Path.Length>4096||string.IsNullOrWhiteSpace(target.CallSite.Caller)||target.CallSite.Caller.Length>4096||target.CallSite.Start<0||target.CallSite.Length<=0){throw new ArgumentException("The generated profile target is invalid.",nameof(target));}
    }
}

/// <summary>一つの同期消費区間。既に選ばれた計測経路はセッション終了後も切り替えず、閉じたscopeへの加算を止める。</summary>
public sealed class QueryProfileRegionScope:IDisposable{
    private const int MaximumFlowEvents=24;
    private readonly object gate=new();
    private readonly QueryProfiler? owner;
    private readonly QueryProfileTarget target;
    private readonly long instance;
    private readonly bool inputKnown,outputKnown;
    private readonly string[] whereNodeIds;
    private readonly (long Input,long Output)[]? whereCounts;
    private readonly List<QueryProfileFlowEvent>? flowEvents;
    private int flowInputSeen;
    private bool flowTruncated;
    private readonly long started=Stopwatch.GetTimestamp();
    private readonly int thread=Environment.CurrentManagedThreadId;
    private long input,output,ended;
    private int finished,succeeded;
    private string outcome="Incomplete";
    internal QueryProfileRegionScope(QueryProfiler? owner,QueryProfileTarget target,long instance,bool inputKnown,bool outputKnown,string[]? whereNodeIds=null,bool recordFlow=false){
        this.owner=owner;this.target=target;this.instance=instance;this.inputKnown=inputKnown;this.outputKnown=outputKnown;
        this.whereNodeIds=whereNodeIds is {Length:>0}?(string[])whereNodeIds.Clone():[];
        if(this.whereNodeIds.Length>0){this.whereCounts=new (long,long)[this.whereNodeIds.Length];}
        if(recordFlow){this.flowEvents=new(MaximumFlowEvents);}
        else if(owner is not null){this.flowTruncated=true;}
    }
    internal bool Finished=>Volatile.Read(ref this.finished)!=0;
    public void Input()=>this.Input(null);
    internal void Input(string? upstream){if(this.owner is not null&&!this.owner.Closed&&!this.Finished){Interlocked.Increment(ref this.input);if(this.inputKnown){this.Flow(this.target.NodeId,false,upstream,true);}}}
    public void Output(){if(this.owner is not null&&!this.owner.Closed&&!this.Finished){Interlocked.Increment(ref this.output);if(this.outputKnown){this.Flow(this.target.NodeId,true,null,true);}}}
    internal void Flow(string nodeId,bool output,string? upstream,bool scalar=false){
        if(this.owner is null||this.owner.Closed||this.flowEvents is null||this.Finished){return;}
        lock(this.gate){
            if(!this.Finished&&!this.owner.Closed){this.AddFlow(nodeId,output,upstream,scalar);}
        }
    }
    internal void WhereInput(int index){
        if(this.owner is null||this.owner.Closed||this.flowEvents is null||this.Finished){return;}
        lock(this.gate){
            if(!this.Finished&&!this.owner.Closed){
                this.flowInputSeen|=1<<index;
                this.AddFlow(this.whereNodeIds[index],false);
            }
        }
    }
    private void AddFlow(string nodeId,bool output,string? upstream=null,bool scalar=false){
        if(this.flowEvents is null){return;}
        if(this.flowEvents.Count==MaximumFlowEvents){this.flowTruncated=true;return;}
        this.flowEvents.Add(new(nodeId,Stopwatch.GetTimestamp(),output,upstream,scalar));
    }
    internal void Where(int index,bool passed){
        if(this.owner is null||this.owner.Closed||this.whereCounts is null||this.Finished){return;}
        lock(this.gate){
            if(this.Finished||this.owner.Closed){return;}
            ref var counter=ref this.whereCounts[index];
            counter.Input++;
            if(passed){
                counter.Output++;
                if((this.flowInputSeen&(1<<index))!=0){this.AddFlow(this.whereNodeIds[index],true);}
            }
        }
    }
    public void Succeeded(){Volatile.Write(ref this.succeeded,1);this.outcome="Succeeded";}
    public void Fail(Exception error){Volatile.Write(ref this.succeeded,0);this.outcome="Failed";if(error is OperationCanceledException){this.outcome="Cancelled";}}
    public void Dispose(){lock(this.gate){if(this.finished!=0){return;}this.ended=Stopwatch.GetTimestamp();Volatile.Write(ref this.finished,1);}}
    internal QueryProfileRegion Freeze(long now){
        lock(this.gate){
            var end=this.ended;var complete=this.Finished&&end<=now&&Volatile.Read(ref this.succeeded)!=0;
            var outcome=this.outcome;if(!this.Finished||end>now){end=now;outcome="Incomplete";complete=false;}
            QueryProfileWhereCount[]? counts=null;
            if(this.whereCounts is{} values){
                counts=new QueryProfileWhereCount[values.Length];
                for(var index=0;index<values.Length;index++){counts[index]=new(this.whereNodeIds[index],values[index].Input,values[index].Output);}
            }
            return new(this.instance,this.target,this.started,end,this.thread,Interlocked.Read(ref this.input),Interlocked.Read(ref this.output),this.inputKnown,this.outputKnown,complete,outcome){
                WhereCounts=counts,FlowEvents=this.flowEvents?.ToArray(),FlowTruncated=this.flowTruncated
            };
        }
    }
}
