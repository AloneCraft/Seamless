using System;
using System.ComponentModel;

namespace Seamless.Execution;

/// <summary>方式の適格性と、今回の選択を区別する。</summary>
public sealed record OptimizationDecisionCandidate(string Route,string Status,string Reason);

/// <summary>判断に使った値。時間の単位は ms、件数の単位は rows または workers。</summary>
public sealed record OptimizationDecisionValue(string Name,double Value,string Unit,string Evidence);

/// <summary>通常実行の演算箇所または表で観測した選択。Site は同じ成果物の計画内で照合する。</summary>
public sealed record OptimizationDecision(string Kind,string? Site,string ActualRoute,string Reason,OptimizationDecisionCandidate[] Candidates){
    public OptimizationDecisionValue[]? Calibration{get;init;}
    public string? CalibrationId{get;init;}
    public string? SelectedRoute{get;init;}
    public long? CalibrationPolicyRevision{get;init;}
    public string[]? ComparedRoutes{get;init;}
    public int? Partition{get;init;}
    public int? TableId{get;init;}
    public long? ReadVersion{get;init;}
    public string? PlanKey{get;init;}
    public string? NodeId{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? OperatorId{get;init;}
    public string? SourceVolume{get;init;}
    public string? ActualVolume{get;init;}
    public string? CandidateVolume{get;init;}
    public DateTimeOffset? CalibrationMeasuredAt{get;init;}
}

/// <summary>実行 ID に結び付く、上限付きの方式選択記録。欠落件数には予算不足も含む。</summary>
public sealed record OptimizationDecisionSnapshot(int SchemaVersion,Guid ExecutionId,OptimizationDecision[] Decisions,long DroppedDecisions);

/// <summary>FLinqの主キー結合が実際に選んだ経路。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum ImportedJoinLookupRoute{HashSwitchDisabled,HashReadOnlyCanonicalUnavailable,PrimaryKey,EmptyRight,HashComparison,HashPinned,PrimaryKeyPinned,EmptyRightPinned,HashPinIneligible,HashCalibrationMismatch,HashCalibrated,PrimaryKeyCalibrated,HashReserved,PrimaryKeyHashReservationDenied,PrimaryKeyHashWorkspaceUnavailable,PrimaryKeyResidentModel,HashResidentModelUnavailable,HashResidentModel,HashReservedInt32,PrimaryKeyInt32HashReservationDenied,PrimaryKeyInt32HashWorkspaceUnavailable,
    HashReservedTypedCalibrated,PrimaryKeyTypedCalibrated,PrimaryKeyTypedHashReservationDenied,PrimaryKeyTypedHashWorkspaceUnavailable
}
