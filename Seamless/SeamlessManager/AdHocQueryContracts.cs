namespace Seamless.Management;

public sealed record AdHocQueryRequest(string Database,long ExpectedVersion,string Code,bool ValidateOnly=false){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsRelational{get;init;}
    public DraftKey? Draft{get;init;}
    public ObjectExecutionRequest? DraftObject{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludePlan{get;init;}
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
}

public sealed record AdHocQueryResult(DiagnosticInfo[] Diagnostics,ObjectExecutionResult? Result){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public global::Seamless.Execution.OptimizationDecisionSnapshot? OptimizationDecisions{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryPlanResult? Plan{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryOptimizationComparison? OptimizationComparison{get;init;}
}

public enum QueryOptimizationStage{Original,AfterLogicalOptimization,AfterPipelineOptimization,Final}
public sealed record QueryStageWhereSampleRequest(QueryOptimizationStage Stage,string PlanKey,long InstanceId,string NodeId,
    global::Seamless.Execution.QueryProfileWherePort Port);
public sealed record QueryStageWhereSamples(string PlanKey,long InstanceId,string NodeId,global::Seamless.Execution.QueryProfileWherePort Port,
    QueryStageWhereSampleValue[] Values);
public sealed record QueryStageWhereSampleValue(long Ticks,string? Json);
public sealed record QueryStageOperatorSampleRequest(QueryOptimizationStage Stage,string PlanKey,long InstanceId,string NodeId,bool Output);
public sealed record QueryStageOperatorSamples(string PlanKey,long InstanceId,string NodeId,bool Output,QueryStageWhereSampleValue[] Values);
public sealed record QueryStageJoinSampleRequest(QueryOptimizationStage Stage,string SourceKey,int JoinNumber,string Site,
    global::Seamless.Linq.JoinStageMeasurement.PortKind Port);
public sealed record QueryStageJoinSamples(int JoinNumber,global::Seamless.Linq.JoinStageMeasurement.PortKind Port,QueryStageJoinSampleValue[] Values);
public sealed record QueryStageJoinSampleValue(long Ticks,string? Json);

public sealed record QueryOptimizationComparison(Guid ComparisonId,QueryOptimizationExecution[] Executions){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtifactHash{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? Trace{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FinalPlanKey{get;init;}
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
    public global::Seamless.Execution.OptimizationDecisionSnapshot? OptimizationDecisions{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageJoinCounts[]? Joins{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageJoinRouteChange[]? JoinRouteChanges{get;init;}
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
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageWhereSamples? WhereSamples{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? JoinSampleSourceKey{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string?[]? JoinSampleSites{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageJoinSamples? JoinSamples{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryStageOperatorSamples? OperatorSamples{get;init;}
}
public sealed record QueryStageJoinCounts(long Left,long Right,long Output,bool Complete);
public sealed record QueryStageJoinRouteChange(int JoinNumber,long Ticks,global::Seamless.Linq.JoinStageMeasurement.LookupRoute Route,int PointProbes);
public sealed record QueryStageWhereRegion(string PlanKey,long InstanceId,bool Complete,ObjectExecutionWhereCount[] Counts);
public sealed record QueryStageOperatorRegion(long InstanceId,QueryExecutionOperatorFlow[] Flows,Dictionary<string,string> Labels){
    internal const string AnyWhenTrue="Any · 条件が真のとき";
    internal const string AnyWhenFalse="Any · 条件が偽のとき";
    internal const string AnyOnLeft="Any · 左の条件";
    internal const string AnyOnRight="Any · 右の条件";
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? SampleableNodes{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,QueryStageOperatorTotals>? Totals{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,Dictionary<string,string>>? JoinInputRoles{get;init;}
    internal long TransferTotal(string nodeId,QueryExecutionEdgeFlow edge)=>
        this.Totals?.GetValueOrDefault(nodeId)?.Incoming?.TryGetValue(edge.SourceNodeId,out var count)==true?count:edge.Ticks.Length;
}
public sealed record QueryStageOperatorTotals(long Input,long Output,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<string,long>? Incoming=null);
public sealed record QueryScanTimeline(QueryScanEvent[] Events){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Worker{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? RecordsEmitted{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long[]? EmissionTicks{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueryScanReceiver? Receiver{get;init;}
}
public sealed record QueryScanReceiver(string PlanKey,string NodeId,string Label);
public sealed record QueryScanEvent(string Kind,long Page,long Frame,long Ticks,long? EndTicks,bool? ReadAhead,uint? ErrorCode);

/// <summary>クエリ入力欄の補完と引数の案内。Position はクエリ欄の文の先頭から数えた位置。</summary>
public sealed record AdHocQueryAssistRequest(string Database,long ExpectedVersion,string Code,int Position){
    public bool IsRelational{get;init;}
}
/// <summary>呼び出し中のメソッドの宣言。Parameters は Label の中にそのまま現れる。</summary>
public sealed record QuerySignature(string Label,string[] Parameters);
public sealed record AdHocQueryAssistResult(int Start,int Length,CodeCompletionItem[] Items){
    public QuerySignature[] Signatures{get;init;}=[];
    public int ActiveSignature{get;init;}
    public int ActiveParameter{get;init;}
    public string? UnavailableReason{get;init;}
}
