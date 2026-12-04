using System.Text.Json.Serialization;

namespace Benchmark.Dynamic.Core;

/// <summary>採否台帳に明記された工程の到達状態と根拠。</summary>
public sealed record DatabaseCalibrationStage(DatabaseCalibrationStageStatus Status,string Basis);

[JsonConverter(typeof(JsonStringEnumConverter<DatabaseCalibrationStageStatus>))]
public enum DatabaseCalibrationStageStatus{
    Verified,
    Partial,
    Incomplete,
    NotApplicable,
}
