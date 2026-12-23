namespace Seamless.Management;

public sealed record QueryPlanRequest(string DefinitionId,string ObjectId,long? ExpectedVersion=null,long? DraftRevision=null,string? BundleHash=null){
    public long? HistoricalVersion{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DraftKey? ValidatedSnapshot{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeGeneratedCode{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeOptimizationTrace{get;init;}
}
public sealed record QueryPlanSelection(string ObjectId,string[] Methods,ExecutionPlanDocument[] Plans,string? UnavailableReason=null){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionPlanDocument? UnexpandedSourcePlan{get;init;}
    /// <summary>Plans と同じ順の、計画の識別値。結合方式の比較で対象の計画を指定するときに使う。</summary>
    public string[] PlanKeys=>Array.ConvertAll(this.Plans,QueryVisualizationData.PlanKey);
}
public sealed record QueryPlanResult(string DefinitionId,long Version,string ArtifactHash,string SourceHash,bool FromDraft,QueryPlanSelection Selection,long? DraftRevision=null){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? OptimizationTrace{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SourceSnapshot? HistoricalSource{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SourceSnapshot? SnapshotSource{get;init;}
}
