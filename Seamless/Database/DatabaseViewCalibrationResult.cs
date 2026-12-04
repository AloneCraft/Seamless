namespace Seamless.Database;

/// <summary>ビューの展開済み計画で見つかった校正対象と各比較の結果。</summary>
public sealed record DatabaseViewCalibrationResult(IReadOnlyList<DatabaseOperatorCalibrationResult> Operators);

/// <summary>一つの候補の比較と、通常実行に適用した校正 ID。</summary>
public sealed record DatabaseOperatorCalibrationResult(int OperatorId,Guid RunId,string? CalibrationId,string? UnavailableReason,
    DatabaseJoinBenchmarkResult? Comparison);
