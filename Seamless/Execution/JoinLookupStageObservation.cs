using System;
using System.ComponentModel;

namespace Seamless.Execution;

/// <summary>同じ読取スナップショットで行う結合の診断試行。時間は経過ミリ秒。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record JoinLookupStageObservation(Guid ExecutionId,int? OperatorId,string Mode,string Route,int Iteration,long Rows,
    double TotalMilliseconds,double? FirstRowMilliseconds,long ThreadAllocatedBytes,long? ReservedMemoryBytes,
    string LookupBuildStatus,int LookupBuilds,double? LookupBuildMilliseconds,long? LookupBuildThreadAllocatedBytes){
    /// <summary>構築完了時に保持する探索表の配列要素領域。複数回の構築では観測した最大値。</summary>
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? LookupArrayPayloadBytes{get;init;}
}
