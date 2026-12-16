using System.Text.Json;

namespace Seamless.Management;

public enum ObjectExecutionMeasurementMode{None,Summary,Profiled}
public sealed record ObjectExecutionRequest(string Database,string ObjectId,JsonElement[] Arguments,int Limit=100,long? ExpectedVersion=null){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ObjectExecutionMeasurementMode MeasurementMode{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryTraceOptions? TraceOptions{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResourceHeatOptions? ResourceHeatOptions{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryOptimizationStage[]? OptimizationStages{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CaptureStageReplay{get;init;}
    public bool MeasureStages{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageWhereSampleRequest? WhereSample{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageJoinSampleRequest? JoinSample{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageOperatorSampleRequest? OperatorSample{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeOptimizationCode{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedArtifactHash{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JoinBenchmarkSelection? JoinBenchmark{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Calibrate{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SqlText{get;init;}
    public ObjectExecutionRequest Freeze(){
        if(this.Arguments is null){throw new ManagementException("InvalidRequest","引数を指定してください。");}
        this.ResourceHeatOptions?.Validate();
        return this with{Arguments=this.Arguments.Select(value=>value.Clone()).ToArray(),OptimizationStages=this.OptimizationStages?.ToArray()};
    }
}
public sealed record ObjectExecutionResult(long Version,bool IsSequence,JsonElement? Value,JsonElement[] Rows,CatalogField[] Columns,bool HasMore){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ObjectExecutionStatistics? Statistics{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SqlStatementResult[]? SqlStatements{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Seamless.Execution.OptimizationDecisionSnapshot? SqlDecisions{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SqlGroupPlanNode[]? SqlGroupPlan{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TraceExecutionId{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResourceHeatTrace? ResourceHeat{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ObjectExecutionProfile? Profile{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryOptimizationComparison? OptimizationComparison{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JoinBenchmarkRecord? JoinBenchmark{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JoinRoutePin? JoinPin{get;init;}
}
/// <summary>SQLバッチ内の一文の結果。行を返す文と更新件数を区別する。</summary>
public sealed record SqlStatementResult(int Number,string Kind,ObjectExecutionResult? Data,int? RowsAffected,string? Error=null,int? ErrorLine=null);
public sealed record SqlGroupPlanNode(string Site,int Offset,int Length);
public sealed record JoinBenchmarkSelection(string PlanKey,string NodeId,bool ReadSaved=false){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JoinRoutePinChange? ChangePin{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DevelopmentComparison{get;init;}
}
public sealed record JoinRoutePinChange(string? Route,Guid? BenchmarkId,Guid? ExpectedPinId);
public sealed record JoinRoutePin(Guid Id,string ObjectId,string PlanKey,string NodeId,string Site,string Route,Guid BenchmarkId,DateTimeOffset AppliedAt);
public sealed record JoinBenchmarkRecord(Guid Id,string DefinitionId,string ObjectId,long Version,string ArtifactHash,
    string PlanKey,string NodeId,string Site,DateTimeOffset StartedAt,JoinBenchmarkResult Result){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? OperatorId{get;init;}
}
public sealed record JoinBenchmarkResult(long Rows,JoinBenchmarkTrial[] Trials){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JoinBenchmarkCalibration? DedicatedCalibration{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JoinBenchmarkStorageObservation[]? StorageObservations{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public global::Seamless.Execution.ResidentJoinKernelProfile? ResidentKernel{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public global::Seamless.Execution.JoinLookupStageObservation[]? LookupStageObservations{get;init;}
}
public sealed record JoinBenchmarkStorageObservation(Guid ExecutionId,string Mode,string Route,int? OperatorId,
    global::Seamless.Execution.QueryStorageReadSummary Reads);
public sealed record JoinBenchmarkCalibration(double ElapsedMilliseconds,JoinBenchmarkTrial[] Trials,string? ComparisonId,
    string? SelectedRoute,string? UnavailableReason,global::Seamless.Execution.OptimizationDecisionValue[] Values);
public sealed record JoinBenchmarkTrial(Guid ExecutionId,string Mode,string Route,int Iteration,double Milliseconds,long ThreadAllocatedBytes){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? OperatorId{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? ReservedMemoryBytes{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public global::Seamless.Execution.ResidentJoinDecision? ResidentDecision{get;init;}
}
/// <summary>DBゲートの待機開始から結果構築・列挙・読取セッション解放までの実測。</summary>
public sealed record ObjectExecutionStatistics(Guid ExecutionId,string DefinitionId,string ObjectId,long Version,string ArtifactHash,
    DateTimeOffset StartedAtUtc,DateTimeOffset CompletedAtUtc,TimeSpan Elapsed,TimeSpan DatabaseGateWait,TimeSpan? TimeToFirstOutput,
    long ObservedOutputCount,long ReturnedOutputCount,bool IsPartial){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TimeSpan? GateWaitStartedOffset{get;init;}
}
