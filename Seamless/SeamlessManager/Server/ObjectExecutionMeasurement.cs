using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed class ObjectExecutionMeasurement(bool recordReplay=false){
    private const int MaximumReplayOutputs=256;
    private readonly Guid executionId=Guid.NewGuid();
    private readonly DateTimeOffset startedAt=DateTimeOffset.UtcNow;
    private readonly long started=Stopwatch.GetTimestamp();
    private long gateEntered,gateWaitStarted,observed;
    private long? firstOutput;
    private QueryExecutionTarget? target;
    private QueryExecutionArgument[]? arguments;
    private readonly List<long>? outputTimes=recordReplay?new(MaximumReplayOutputs):null;
    private long? invocation;
    internal QueryExecutionOperatorFlow[]? OperatorFlows{get;set;}
    internal Guid ExecutionId=>this.executionId;
    internal DateTimeOffset StartedAtUtc=>this.startedAt;
    internal long StartedTimestamp=>this.started;

    internal void EnteredGate()=>this.gateEntered=Stopwatch.GetTimestamp();
    internal void WaitingForGate()=>this.gateWaitStarted=Stopwatch.GetTimestamp();
    internal void Invoking(){
        if(this.outputTimes is not null){this.invocation=Stopwatch.GetElapsedTime(this.started).Ticks;}
    }
    internal void BindInvocation(MethodInfo method,IReadOnlyList<JsonElement> values,bool extensionReceiver){
        this.target=new(method.Module.ModuleVersionId,method.MetadataToken);
        var parameters=method.GetParameters().Skip(extensionReceiver?1:0).Where(parameter=>parameter.ParameterType!=typeof(ManagementExecutionContext)).ToArray();
        if(parameters.Length!=values.Count||parameters.Length>64){return;}
        var remaining=4096;
        var recorded=new QueryExecutionArgument[parameters.Length];
        for(var index=0;index<parameters.Length;index++){
            var parameter=parameters[index];
            var name=parameter.Name;
            var type=parameter.ParameterType.FullName;
            if(name is null||type is null||values[index].ValueKind==JsonValueKind.Undefined){return;}
            var value=values[index].GetRawText();
            remaining-=name.Length+type.Length+value.Length;
            if(remaining<0){return;}
            recorded[index]=new(index,name,type,value);
        }
        this.arguments=recorded;
    }
    internal void ObservedOutput(){
        this.observed++;
        if(this.outputTimes is{Count:<MaximumReplayOutputs} outputs){
            var now=Stopwatch.GetTimestamp();
            this.firstOutput??=now;
            outputs.Add(Stopwatch.GetElapsedTime(this.started,now).Ticks);
        }else{
            this.firstOutput??=Stopwatch.GetTimestamp();
        }
    }
    internal QueryExecutionObservation Complete(ObjectExecutionRequest request,string definitionId,DefinitionVersion? version,ObjectExecutionResult? result,Exception? failure){
        var completed=Stopwatch.GetTimestamp();
        TimeSpan? first=null;
        if(this.firstOutput is{} timestamp){first=Stopwatch.GetElapsedTime(this.started,timestamp);}
        long returned=0;
        if(failure is null&&result is not null){returned=result.IsSequence?result.Rows.LongLength:1;}
        var wait=TimeSpan.Zero;TimeSpan? waitOffset=null;
        if(this.gateWaitStarted!=0){var end=this.gateEntered;if(end==0){end=completed;}wait=Stopwatch.GetElapsedTime(this.gateWaitStarted,end);waitOffset=Stopwatch.GetElapsedTime(this.started,this.gateWaitStarted);}
        var outcome="Succeeded";string? error=null;
        if(failure is OperationCanceledException){outcome="Cancelled";error="Cancelled";}
        else if(failure is not null){outcome="Failed";error=failure is ManagementException management?management.Code:failure.GetType().Name;}
        var phase="Execution";if(this.gateEntered==0){phase="DatabaseGate";}else if(version is null){phase="VersionBinding";}
        QueryExecutionReplay? replay=null;
        if(this.invocation is{} invocation&&this.outputTimes is{} outputs){
            var flows=this.OperatorFlows;
            if(flows is not null&&(failure is not null||result?.HasMore==true)){
                flows=flows.Select(flow=>flow with{Complete=false}).ToArray();
            }
            replay=new(invocation,outputs.ToArray(),outputs.Count==this.observed&&failure is null&&result?.HasMore!=true){OperatorFlows=flows};
        }
        return new(this.executionId,definitionId,request.ObjectId,version?.Version,version?.ArtifactHash,version is not null,this.startedAt,DateTimeOffset.UtcNow,
            Stopwatch.GetElapsedTime(this.started,completed),wait,first,this.observed,returned,failure is not null||result?.HasMore==true,outcome,phase,error){GateWaitStartedOffset=waitOffset,Target=this.target,Arguments=this.arguments,Replay=replay};
    }
    internal static ObjectExecutionStatistics Statistics(QueryExecutionObservation value)=>new(value.ExecutionId,value.DefinitionId,value.ObjectId,value.Version!.Value,value.ArtifactHash!,value.StartedAtUtc,value.CompletedAtUtc,value.Elapsed,value.DatabaseGateWait,value.TimeToFirstOutput,value.ObservedOutputCount,value.ReturnedOutputCount,value.IsPartial){GateWaitStartedOffset=value.GateWaitStartedOffset};
}
