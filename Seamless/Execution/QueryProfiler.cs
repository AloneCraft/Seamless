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
public enum QueryProfileWherePort{Input,Passed,Rejected}
public sealed record QueryProfileWhereSampling(QueryProfileTarget Target,long InstanceId,QueryProfileWherePort Port,Action<long,object?> Capture);
internal sealed record QueryProfileOperatorSampling(QueryProfileTarget Target,long InstanceId,bool Output,Action<long,object?> Capture);
public enum QueryProfileDiagnostic{WorkerNotCollected,HelperBodiesNotExpanded,UnsupportedQueryShape,InputCountNotCollected,ActiveRegionsAtComplete,DisposedBeforeComplete,RegionLimit,OutOfOrderDispose}
public sealed record QueryProfileWhereCount(string NodeId,long InputCount,long OutputCount);
public readonly record struct QueryProfileFlowEvent(string NodeId,long Timestamp,bool Output,string? Upstream=null,bool Scalar=false);
public sealed record QueryProfileRegion(long InstanceId,QueryProfileTarget Target,long StartTimestamp,long EndTimestamp,int ManagedThreadId,
    long InputCount,long OutputCount,bool InputCountKnown,bool OutputCountKnown,bool Complete,string Outcome,string Scope="FusedPipelineInclusive"){
    public QueryProfileWhereCount[]? WhereCounts{get;init;}
    public QueryProfileFlowEvent[]? FlowEvents{get;init;}
    public bool FlowTruncated{get;init;}
    internal IReadOnlyDictionary<(string NodeId,bool Output),long>? StagePortCounts{get;init;}
    internal IReadOnlyDictionary<(string NodeId,string Source),long>? StageTransferCounts{get;init;}
}
public sealed record QueryProfileSnapshot(Guid ExecutionId,long StopwatchFrequency,DateTimeOffset StartedAtUtc,long StartedTimestamp,
    ImmutableArray<QueryProfileRegion> Regions,long DroppedRegions,bool Complete,ImmutableArray<QueryProfileDiagnostic> Diagnostics){
    public OptimizationDecisionSnapshot? OptimizationDecisions{get;init;}
}

/// <summary>呼出し入口で選ぶ計測セッション。Complete後の子ExecutionContextには閉じたholderが残り、別セッションへ転記しない。</summary>
public sealed class QueryProfiler:IDisposable{
    private const int MaximumReplayRegions=8;
    private const int MaximumDecisions=16;
    private const long DecisionBytes=MaximumDecisions*2048L;
    private static long MemoryBytes(int regions)=>4096L+regions*512L+Math.Min(regions,MaximumReplayRegions)*18432L;
    private sealed class Holder(QueryProfiler owner){internal readonly QueryProfiler Owner=owner;}
    private static readonly AsyncLocal<Holder?> ambient=new();
    private readonly object gate=new();
    private readonly Holder holder;
    private readonly Holder? previous;
    private readonly ResourceReservation memory;
    private readonly ResourceBudget budget;
    private ResourceReservation? decisionMemory;
    private List<OptimizationDecision>? decisions;
    private long droppedDecisions;
    private readonly QueryProfileRegionScope?[] regions;
    private readonly HashSet<QueryProfileDiagnostic> diagnostics=[QueryProfileDiagnostic.WorkerNotCollected,QueryProfileDiagnostic.HelperBodiesNotExpanded];
    private readonly Guid executionId;
    private readonly long started=Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedAt=DateTimeOffset.UtcNow;
    private int count,closed,disposed;
    private long dropped;
    private QueryProfileSnapshot? snapshot;
    private readonly QueryProfileWhereSampling? whereSampling;
    private readonly QueryProfileOperatorSampling? operatorSampling;
    private readonly bool stageFlowRecords;
    private int sampled;

    public static QueryProfiler? Current{get{var value=ambient.Value?.Owner;if(value is not null&&Volatile.Read(ref value.closed)==0){return value;}return null;}}
    internal bool Closed=>Volatile.Read(ref this.closed)!=0;
    private QueryProfiler(ResourceBudget budget,Guid executionId,int maximumRegions,QueryProfileWhereSampling? whereSampling,QueryProfileOperatorSampling? operatorSampling,bool stageFlowRecords){
        this.whereSampling=whereSampling;
        this.operatorSampling=operatorSampling;
        this.stageFlowRecords=stageFlowRecords;
        this.executionId=executionId;this.budget=budget;this.memory=budget.ReserveMemory(MemoryBytes(maximumRegions));
        try{this.regions=new QueryProfileRegionScope[maximumRegions];this.holder=new(this);this.previous=ambient.Value;}
        catch{this.memory.Dispose();throw;}
    }
    public static QueryProfiler Begin(ResourceBudget? budget=null,Guid? executionId=null,int maximumRegions=1024)=>Begin(budget,executionId,maximumRegions,null);
    public static QueryProfiler Begin(ResourceBudget? budget,Guid? executionId,int maximumRegions,QueryProfileWhereSampling? whereSampling)=>
        Begin(budget,executionId,maximumRegions,whereSampling,null);
    internal static QueryProfiler Begin(ResourceBudget? budget,Guid? executionId,int maximumRegions,QueryProfileWhereSampling? whereSampling,
        QueryProfileOperatorSampling? operatorSampling,bool stageFlowRecords=false){
        if(maximumRegions is <1 or >1024||executionId==Guid.Empty){throw new ArgumentOutOfRangeException(nameof(maximumRegions));}
        budget??=new(MemoryBytes(maximumRegions)+DecisionBytes,0);
        var value=new QueryProfiler(budget,executionId??Guid.NewGuid(),maximumRegions,whereSampling,operatorSampling,stageFlowRecords);ambient.Value=value.holder;return value;
    }
    public QueryProfileRegionScope Enter(QueryProfileTarget target,bool countInputs,bool countOutputs=true)=>this.Enter(target,countInputs,countOutputs,[]);
    public QueryProfileRegionScope Enter(QueryProfileTarget target,bool countInputs,bool countOutputs,string[] whereNodeIds)=>
        this.Enter(target,countInputs,countOutputs,whereNodeIds,false);

    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public QueryProfileRegionScope EnterStage(QueryProfileTarget target,string[] whereNodeIds)=>
        this.Enter(target,false,false,whereNodeIds,true);

    private QueryProfileRegionScope Enter(QueryProfileTarget target,bool countInputs,bool countOutputs,string[] whereNodeIds,bool finishWithStage){
        ArgumentNullException.ThrowIfNull(target);Validate(target);
        ArgumentNullException.ThrowIfNull(whereNodeIds);
        if(whereNodeIds.Length>4||whereNodeIds.Any(id=>string.IsNullOrWhiteSpace(id)||id.Length>32)||whereNodeIds.Distinct(StringComparer.Ordinal).Count()!=whereNodeIds.Length){throw new ArgumentException("The generated Where targets are invalid.",nameof(whereNodeIds));}
        lock(this.gate){
            if(this.closed!=0){return new(null,target,0,false,false);}
            if(this.count==this.regions.Length){this.dropped++;this.diagnostics.Add(QueryProfileDiagnostic.RegionLimit);return new(null,target,0,false,false);}
            var region=new QueryProfileRegionScope(this,target,this.count+1,countInputs,countOutputs,whereNodeIds,
                this.count<MaximumReplayRegions,finishWithStage,stageFlowRecords:finishWithStage||this.stageFlowRecords);this.regions[this.count++]=region;
            if(!countInputs){this.diagnostics.Add(QueryProfileDiagnostic.InputCountNotCollected);}return region;
        }
    }
    public void Report(QueryProfileDiagnostic diagnostic){lock(this.gate){if(this.closed==0){this.diagnostics.Add(diagnostic);}}}

    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public static void RecordImportedJoinDecision(string site,ImportedJoinLookupRoute route)=>取り込み結合の判断を記録する(site,route,null);

    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
    public static void RecordImportedJoinDecision(string site,ImportedJoinLookupRoute route,int operatorId)=>取り込み結合の判断を記録する(site,route,null,operatorId);

    internal static void 取り込み結合の判断を記録する(string 演算箇所,ImportedJoinLookupRoute 経路,取り込み結合費用校正? 校正,int? 演算ID=null,
        (long? 設定版,double 許容遅延率)? 方針=null){
        経路=ImportedJoinComparison.実行した経路を記録する(演算箇所,経路,演算ID);
        if(Current is not{} 実行プロファイラー||string.IsNullOrEmpty(演算箇所)||演算箇所.Length>128)
            return;
        var 実際の結果=経路 switch{
            ImportedJoinLookupRoute.PrimaryKey or ImportedJoinLookupRoute.PrimaryKeyPinned or ImportedJoinLookupRoute.PrimaryKeyCalibrated
                or ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyHashWorkspaceUnavailable
                or ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyInt32HashWorkspaceUnavailable
                or ImportedJoinLookupRoute.PrimaryKeyResidentModel=>"PrimaryKey",
            ImportedJoinLookupRoute.EmptyRight or ImportedJoinLookupRoute.EmptyRightPinned=>"EmptyRight",
            ImportedJoinLookupRoute.HashReserved=>"ReservedHash",
            ImportedJoinLookupRoute.HashReservedInt32=>"ReservedHashInt32",
            ImportedJoinLookupRoute.HashReservedTypedCalibrated=>"ReservedHashTyped",
            ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated or ImportedJoinLookupRoute.PrimaryKeyTypedHashReservationDenied
                or ImportedJoinLookupRoute.PrimaryKeyTypedHashWorkspaceUnavailable=>"PrimaryKeyTyped",
            _=>"Hash"
        };
        if(ImportedJoinComparison.常駐結合の判断を読む(演算箇所) is{} 常駐状態){
            実行プロファイラー.RecordDecision(常駐結合の判断を組み立てる(演算箇所,演算ID,経路,実際の結果,常駐状態));
            return;
        }
        var 主キー探索の時間=実際の結果 is "PrimaryKey" or "EmptyRight";
        var 拒否された予約=経路 is ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyHashWorkspaceUnavailable
            or ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyInt32HashWorkspaceUnavailable;
        var 予約付きハッシュの選択=経路 switch{
            ImportedJoinLookupRoute.HashReserved or ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyHashWorkspaceUnavailable=>"ReservedHash",
            ImportedJoinLookupRoute.HashReservedInt32 or ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyInt32HashWorkspaceUnavailable=>"ReservedHashInt32",
            _=>null
        };
        var 理由=経路.ToString();
        var 判断=new OptimizationDecision("JoinLookup",演算箇所,実際の結果,理由,[
            new(予約付きハッシュの選択??"Hash",拒否された予約?"Excluded":主キー探索の時間?"Available":"Selected",
                主キー探索の時間&&!拒否された予約?"EligibleButPointLookupSelected":理由),
            new("PrimaryKey",主キー探索の時間?"Selected":"Excluded",理由)
        ]){
            OperatorId=演算ID,
            CalibrationId=校正?.ComparisonId,
            CalibrationMeasuredAt=校正?.MeasuredAt,
            Calibration=校正 is null?null:[
                new("OuterRows",校正.Input.OuterRows,"rows","SameReadSnapshot"),
                new("InnerRows",校正.Input.InnerRows,"rows","SameReadSnapshot"),
                new("OuterPartiallyResidentInputs",ResidencyCount(校正.Input.OuterResidency,QueryStorageResidency.PartiallyResident),"tables","SameReadSnapshot"),
                new("InnerPartiallyResidentInputs",ResidencyCount(校正.Input.InnerResidency,QueryStorageResidency.PartiallyResident),"tables","SameReadSnapshot"),
                new("OuterResidentInputs",ResidencyCount(校正.Input.OuterResidency,QueryStorageResidency.Resident),"tables","SameReadSnapshot"),
                new("InnerResidentInputs",ResidencyCount(校正.Input.InnerResidency,QueryStorageResidency.Resident),"tables","SameReadSnapshot"),
                new("OuterEvictedInputs",ResidencyCount(校正.Input.OuterResidency,QueryStorageResidency.Evicted),"tables","SameReadSnapshot"),
                new("InnerEvictedInputs",ResidencyCount(校正.Input.InnerResidency,QueryStorageResidency.Evicted),"tables","SameReadSnapshot"),
                new("LogicalProcessors",校正.Input.LogicalProcessors,"workers","ExecutionEnvironment"),
                new("MemoryLimit",校正.Input.MemoryLimitBytes,"bytes","ExecutionBudget"),
                new("Hash",校正.HashMilliseconds,"ms","FixedMeasuredMedian"),
                new(校正.TypedComposite is null?"PrimaryKey":"PrimaryKeyTyped",校正.PrimaryKeyMilliseconds,"ms","FixedMeasuredMedian")
            ],
            SelectedRoute=予約付きハッシュの選択??実際の結果,
            ComparedRoutes=校正 is null?null:["Hash","PrimaryKey"]
        };
        if(校正?.TypedComposite is{} 型付きの結果){
            var 拒否されたか=経路 is ImportedJoinLookupRoute.PrimaryKeyTypedHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyTypedHashWorkspaceUnavailable;
            var 選んだ方式=拒否されたか?"ReservedHashTyped":実際の結果;
            var 候補一覧=new[]{"Hash","ReservedHashTyped","PrimaryKeyTyped"};
            var 最速時間=Math.Min(校正.HashMilliseconds,Math.Min(校正.PrimaryKeyMilliseconds,型付きの結果.ReservedMilliseconds));
            判断=判断 with{
                Candidates=候補一覧.Select(候補の判断を組み立てる).ToArray(),
                SelectedRoute=選んだ方式,
                ComparedRoutes=候補一覧,
                CalibrationPolicyRevision=方針?.設定版,
                Calibration=[
                    ..判断.Calibration!,
                    new("StoreRevision",校正.Input.StoreRevision,"revision","SameReadSnapshot"),
                    new("ReservedHashTyped",型付きの結果.ReservedMilliseconds,"ms","FixedMeasuredMedian"),
                    new("ReservedHashBytes",型付きの結果.ReservedBytes,"bytes","ExecutionBudget"),
                    new("HashLookupPayloadBytes",型付きの結果.HashLookupPayloadBytes,"bytes","LookupArrayPayloadAtBuildCompletion"),
                    ..(方針 is{} 値?new OptimizationDecisionValue[]{new("MaximumLowMemoryDelayPercent",値.許容遅延率,"%","DatabaseSetting")}:[])
                ]
            };

            OptimizationDecisionCandidate 候補の判断を組み立てる(string 候補){
                if(候補==実際の結果)
                    return new(候補,"Selected",理由);
                if(候補==選んだ方式||経路==ImportedJoinLookupRoute.HashCalibrationMismatch)
                    return new(候補,"Excluded",理由);
                var 計測済み=候補 switch{
                    "ReservedHashTyped"=>型付きの結果.ReservedMilliseconds,
                    "PrimaryKeyTyped"=>校正.PrimaryKeyMilliseconds,
                    _=>校正.HashMilliseconds
                };
                if(方針 is{} 適用した設定&&ImportedJoinComparison.相対遅延率を求める(計測済み,最速時間)>適用した設定.許容遅延率){
                    return new(候補,"Excluded","ExceedsDelayTolerance");
                }
                if(候補=="ReservedHashTyped"&&型付きの結果.ReservedMilliseconds>=校正.HashMilliseconds&&型付きの結果.ReservedBytes>=型付きの結果.HashLookupPayloadBytes){
                    return new(候補,"Excluded","WorkspaceSavingNotProven");
                }
                return new(候補,"Available","MeasuredAlternative");
            }
        }
        実行プロファイラー.RecordDecision(判断);
    }

    private static OptimizationDecision 常駐結合の判断を組み立てる(string 演算箇所,int? 演算ID,ImportedJoinLookupRoute 経路,
        string 実測値,ResidentJoinDecision 常駐するか){
        var 値一覧=new List<OptimizationDecisionValue>(10);
        Add("OuterRows",常駐するか.OuterRows,"rows","SameReadSnapshot");
        Add("InnerRows",常駐するか.InnerRows,"rows","SameReadSnapshot");
        Add("OrdinaryHashAllHit",常駐するか.OrdinaryHashHitMilliseconds,"ms","Estimated");
        Add("OrdinaryHashAllMiss",常駐するか.OrdinaryHashMissMilliseconds,"ms","Estimated");
        Add("ReservedHashAllHit",常駐するか.HashHitMilliseconds,"ms","Estimated");
        Add("ReservedHashAllMiss",常駐するか.HashMissMilliseconds,"ms","Estimated");
        Add("ReservedInt32HashAllHit",常駐するか.ReservedInt32HashHitMilliseconds,"ms","Estimated");
        Add("ReservedInt32HashAllMiss",常駐するか.ReservedInt32HashMissMilliseconds,"ms","Estimated");
        Add("PrimaryKeyAllHit",常駐するか.PrimaryKeyHitMilliseconds,"ms","Estimated");
        Add("PrimaryKeyAllMiss",常駐するか.PrimaryKeyMissMilliseconds,"ms","Estimated");
        var 理由=経路.ToString();
        if(経路==ImportedJoinLookupRoute.HashResidentModelUnavailable){理由=常駐するか.Status;}
        OptimizationDecisionCandidate[] 候補一覧=[
            Candidate("Hash",常駐するか.OrdinaryHashHitMilliseconds),
            Candidate("ReservedHash",常駐するか.HashHitMilliseconds),
            Candidate("PrimaryKey",常駐するか.PrimaryKeyHitMilliseconds)
        ];
        if(常駐するか.SupportsInt32Hash==true){候補一覧=[..候補一覧,Candidate("ReservedHashInt32",常駐するか.ReservedInt32HashHitMilliseconds)];}
        return new("JoinLookup",演算箇所,実測値,理由,候補一覧){
            OperatorId=演算ID,
            CalibrationId=常駐するか.ComparisonId.ToString("D"),
            SelectedRoute=常駐するか.SelectedRoute,
            Calibration=値一覧.ToArray()
        };

        void Add(string name,double? value,string unit,string evidence){
            if(value is{} available){値一覧.Add(new(name,available,unit,evidence));}
        }
        OptimizationDecisionCandidate Candidate(string candidate,double? estimated){
            if(estimated is null){return new(candidate,"Excluded",常駐するか.Status);}
            if(candidate==常駐するか.SelectedRoute){
                if(経路 is ImportedJoinLookupRoute.PrimaryKeyHashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyHashWorkspaceUnavailable
                    or ImportedJoinLookupRoute.PrimaryKeyInt32HashReservationDenied or ImportedJoinLookupRoute.PrimaryKeyInt32HashWorkspaceUnavailable){
                    return new(candidate,"Excluded",理由);
                }
                return new(candidate,"Selected",常駐するか.Status);
            }
            return new(candidate,"Available",常駐するか.Status);
        }
    }

    private static int ResidencyCount(ulong conditions,QueryStorageResidency residency){
        var count=0;
        for(;conditions!=0;conditions>>=2){
            if((conditions&3)==(ulong)residency){count++;}
        }
        return count;
    }
    internal void RecordDecision(OptimizationDecision decision){
        lock(this.gate){
            if(this.closed!=0){return;}
            if(this.decisions is null&&this.droppedDecisions==0){
                try{this.decisionMemory=this.budget.ReserveMemory(DecisionBytes);}
                catch(ResourceLimitException error) when(error.Kind==ResourceLimitKind.Memory){this.droppedDecisions++;return;}
                this.decisions=new(MaximumDecisions);
            }
            if(this.decisions is null||this.decisions.Count==MaximumDecisions){this.droppedDecisions++;return;}
            this.decisions.Add(decision);
        }
    }
    public QueryProfileSnapshot Complete()=>this.Complete(null);
    internal QueryProfileSnapshot Complete(bool? stageConsumed){
        lock(this.gate){
            if(this.snapshot is not null){return this.snapshot;}
            if(stageConsumed is bool consumed){
                for(var index=0;index<this.count;index++){this.regions[index]!.FinishStage(consumed);}
            }
            Volatile.Write(ref this.closed,1);var now=Stopwatch.GetTimestamp();var complete=true;var rows=ImmutableArray.CreateBuilder<QueryProfileRegion>(this.count);
            for(var index=0;index<this.count;index++){
                var region=this.regions[index]!;
                if(!region.Finished){complete=false;this.diagnostics.Add(QueryProfileDiagnostic.ActiveRegionsAtComplete);}
                rows.Add(region.Freeze(now));
            }
            if(this.dropped>0){complete=false;}
            this.snapshot=new(this.executionId,Stopwatch.Frequency,this.startedAt,this.started,rows.MoveToImmutable(),this.dropped,complete,this.diagnostics.Order().ToImmutableArray()){
                OptimizationDecisions=this.decisions is null&&this.droppedDecisions==0?null:new(1,this.executionId,this.decisions?.ToArray()??[],this.droppedDecisions)
            };return this.snapshot;
        }
    }
    public void Dispose(){
        if(Interlocked.Exchange(ref this.disposed,1)!=0){return;}
        try{
            if(ReferenceEquals(ambient.Value,this.holder)){ambient.Value=this.previous;}
            else{this.Report(QueryProfileDiagnostic.OutOfOrderDispose);}
            if(Volatile.Read(ref this.closed)==0){this.Report(QueryProfileDiagnostic.DisposedBeforeComplete);_=this.Complete();}
        }finally{try{this.decisionMemory?.Dispose();}finally{this.memory.Dispose();}}
    }
    private static void Validate(QueryProfileTarget target){
        if(string.IsNullOrWhiteSpace(target.MethodKey)||target.MethodKey.Length>4096||string.IsNullOrWhiteSpace(target.NodeId)||target.NodeId.Length>4096||target.SourceHash is not{Length:64}||!target.SourceHash.All(Uri.IsHexDigit)||target.GeneratedBodyHash is not{Length:64}||!target.GeneratedBodyHash.All(Uri.IsHexDigit)||target.CallSite is null||string.IsNullOrWhiteSpace(target.CallSite.Path)||target.CallSite.Path.Length>4096||string.IsNullOrWhiteSpace(target.CallSite.Caller)||target.CallSite.Caller.Length>4096||target.CallSite.Start<0||target.CallSite.Length<=0){throw new ArgumentException("The generated profile target is invalid.",nameof(target));}
    }
    internal void SampleWhere<T>(QueryProfileTarget actual,long instance,string node,bool passed,T value){
        if(this.whereSampling is not {} sample||this.sampled>=3||sample.InstanceId!=instance||sample.Target.NodeId!=node
            ||sample.Port!=QueryProfileWherePort.Input&&sample.Port!=(passed?QueryProfileWherePort.Passed:QueryProfileWherePort.Rejected)
            ||sample.Target.MethodKey!=actual.MethodKey||sample.Target.SourceHash!=actual.SourceHash
            ||sample.Target.GeneratedBodyHash!=actual.GeneratedBodyHash||sample.Target.CallSite!=actual.CallSite){return;}
        if(Interlocked.Increment(ref this.sampled)<=3){sample.Capture(Stopwatch.GetTimestamp(),value);}
    }
    internal void SampleOperator<T>(QueryProfileTarget actual,long instance,string node,bool output,long timestamp,T value){
        if(this.operatorSampling is not{} sample||this.sampled>=3||sample.InstanceId!=instance||sample.Output!=output||sample.Target.NodeId!=node
            ||sample.Target.MethodKey!=actual.MethodKey||sample.Target.SourceHash!=actual.SourceHash
            ||sample.Target.GeneratedBodyHash!=actual.GeneratedBodyHash||sample.Target.CallSite!=actual.CallSite){return;}
        if(Interlocked.Increment(ref this.sampled)<=3){sample.Capture(timestamp,value);}
    }
}

/// <summary>一つの同期消費区間。既に選ばれた計測経路はセッション終了後も切り替えず、閉じたscopeへの加算を止める。</summary>
public sealed class QueryProfileRegionScope:IDisposable{
    private const int MaximumFlowEvents=24;
    private const int MaximumStageFlowPorts=24,MaximumStageEventsPerPort=8;
    private readonly object gate=new();
    private readonly QueryProfiler? owner;
    private readonly QueryProfileTarget target;
    private readonly long instance;
    private readonly bool inputKnown,outputKnown,finishWithStage;
    private readonly string[] whereNodeIds;
    private readonly (long Input,long Output)[]? whereCounts;
    private readonly List<QueryProfileFlowEvent>? flowEvents;
    private readonly Dictionary<(string NodeId,bool Output),long>? stageFlowPorts;
    private Dictionary<(string NodeId,string Source),long>? stageFlowTransfers;
    private int flowInputSeen;
    private bool flowTruncated;
    private readonly long started=Stopwatch.GetTimestamp();
    private readonly int thread=Environment.CurrentManagedThreadId;
    private long input,output,ended;
    private int finished,succeeded;
    private string outcome="Incomplete";
    internal QueryProfileRegionScope(QueryProfiler? owner,QueryProfileTarget target,long instance,bool inputKnown,bool outputKnown,
        string[]? whereNodeIds=null,bool recordFlow=false,bool finishWithStage=false,bool stageFlowRecords=false){
        this.owner=owner;this.target=target;this.instance=instance;this.inputKnown=inputKnown;this.outputKnown=outputKnown;this.finishWithStage=finishWithStage;
        this.whereNodeIds=whereNodeIds is {Length:>0}?(string[])whereNodeIds.Clone():[];
        if(this.whereNodeIds.Length>0){this.whereCounts=new (long,long)[this.whereNodeIds.Length];}
        if(recordFlow){
            this.flowEvents=new(stageFlowRecords?MaximumStageFlowPorts*MaximumStageEventsPerPort:MaximumFlowEvents);
            if(stageFlowRecords){this.stageFlowPorts=new(MaximumStageFlowPorts);}
        }
        else if(owner is not null){this.flowTruncated=true;}
    }
    internal bool Finished=>Volatile.Read(ref this.finished)!=0;
    public void Input()=>this.Input(null);
    internal void Input(string? upstream){if(this.owner is not null&&!this.owner.Closed&&!this.Finished){Interlocked.Increment(ref this.input);if(this.inputKnown){this.Flow(this.target.NodeId,false,upstream,true);}}}
    public void Output(){if(this.owner is not null&&!this.owner.Closed&&!this.Finished){Interlocked.Increment(ref this.output);if(this.outputKnown){this.Flow(this.target.NodeId,true,null,true);}}}
    internal void Flow(string nodeId,bool output,string? upstream,bool scalar=false)=>this.RecordFlow(nodeId,output,upstream,scalar);
    internal void Flow<T>(string nodeId,bool output,string? upstream,T value){
        if(this.RecordFlow(nodeId,output,upstream,false) is{} timestamp){
            this.owner!.SampleOperator(this.target,this.instance,nodeId,output,timestamp,value);
        }
    }
    private long? RecordFlow(string nodeId,bool output,string? upstream,bool scalar){
        if(this.owner is null||this.owner.Closed||this.flowEvents is null||this.Finished){return null;}
        lock(this.gate){
            if(this.Finished||this.owner.Closed){return null;}
            return this.AddFlow(nodeId,output,upstream,scalar);
        }
    }
    internal void WhereInput(int index,string? upstream=null){
        if(this.owner is null||this.owner.Closed||this.flowEvents is null||this.Finished){return;}
        lock(this.gate){
            if(!this.Finished&&!this.owner.Closed){
                this.flowInputSeen|=1<<index;
                this.AddFlow(this.whereNodeIds[index],false,upstream);
            }
        }
    }
    private long? AddFlow(string nodeId,bool output,string? upstream=null,bool scalar=false){
        if(this.flowEvents is null){return null;}
        if(this.stageFlowPorts is{} ports){
            // 整列前の走査が長くても、後段の出力時刻を記録できるようにする。
            var key=(nodeId,output);
            var count=ports.GetValueOrDefault(key);
            if(count==0&&ports.Count==MaximumStageFlowPorts){this.flowTruncated=true;return null;}
            ports[key]=count+1;
            if(!output&&upstream is not null){
                var transfers=this.stageFlowTransfers??=new(MaximumStageFlowPorts);
                var transfer=(nodeId,upstream);
                var transferred=transfers.GetValueOrDefault(transfer);
                if(transferred!=0||transfers.Count<MaximumStageFlowPorts){transfers[transfer]=transferred+1;}
            }
            if(count>=MaximumStageEventsPerPort){this.flowTruncated=true;return null;}
        }else if(this.flowEvents.Count==MaximumFlowEvents){this.flowTruncated=true;return null;}
        var timestamp=Stopwatch.GetTimestamp();
        this.flowEvents.Add(new(nodeId,timestamp,output,upstream,scalar));
        return timestamp;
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
    internal void Where<T>(int index,bool passed,T value){
        this.Where(index,passed);
        if(this.owner is {} profiler&&!this.Finished&&!profiler.Closed){
            profiler.SampleWhere(this.target,this.instance,this.whereNodeIds[index],passed,value);
        }
    }
    internal void FinishStage(bool consumed){
        if(!this.finishWithStage||this.Finished){return;}
        if(consumed){this.Succeeded();}
        this.Dispose();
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
                WhereCounts=counts,FlowEvents=this.flowEvents?.ToArray(),FlowTruncated=this.flowTruncated,
                StagePortCounts=this.stageFlowPorts?.ToDictionary(),StageTransferCounts=this.stageFlowTransfers?.ToDictionary()
            };
        }
    }
}
