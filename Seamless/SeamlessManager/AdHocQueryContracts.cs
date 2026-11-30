namespace Seamless.Management;

public sealed record AdHocQueryRequest(string Database,long ExpectedVersion,string Code,bool ValidateOnly=false){
    public DraftKey? Draft{get;init;}
    public ObjectExecutionRequest? DraftObject{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludePlan{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryOptimizationStage[]? OptimizationStages{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CaptureStageReplay{get;init;}
}

public sealed record AdHocQueryResult(DiagnosticInfo[] Diagnostics,ObjectExecutionResult? Result){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryPlanResult? Plan{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryOptimizationComparison? OptimizationComparison{get;init;}
}

public enum QueryOptimizationStage{Original,AfterLogicalOptimization,AfterPipelineOptimization,Final}

public sealed record QueryOptimizationComparison(Guid ComparisonId,QueryOptimizationExecution[] Executions){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtifactHash{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? Trace{get;init;}
}
public sealed record QueryOptimizationExecution(QueryOptimizationStage Stage,Guid? ExecutionId,ObjectExecutionResult? Result,
    double? ElapsedMilliseconds,string? UnavailableReason,string? ErrorType){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ObservedOutputCount{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryOptimizationReplay? Replay{get;init;}
}

public sealed record QueryOptimizationReplay(long DurationTicks,long[] OutputTicks,bool OutputComplete,QueryScanTimeline[] Scans,long DroppedScanEvents){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageJoinCounts[]? Joins{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long DroppedJoins{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageWhereRegion[]? WhereRegions{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long DroppedWhereProfileRegions{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageOperatorRegion[]? OperatorRegions{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OperatorRegionsOmitted{get;init;}
}
public sealed record QueryStageJoinCounts(long Left,long Right,long Output,bool Complete);
public sealed record QueryStageWhereRegion(string PlanKey,long InstanceId,bool Complete,ObjectExecutionWhereCount[] Counts);
public sealed record QueryStageOperatorRegion(long InstanceId,QueryExecutionOperatorFlow[] Flows,Dictionary<string,string> Labels);
public sealed record QueryScanTimeline(QueryScanEvent[] Events){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? RecordsEmitted{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long[]? EmissionTicks{get;init;}
}
public sealed record QueryScanEvent(string Kind,long Page,long Frame,long Ticks,long? EndTicks,bool? ReadAhead,uint? ErrorCode);
