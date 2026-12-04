namespace Benchmark.Dynamic.Core;

/// <summary>同じ候補と戦略について採否台帳が保持する工程と再開地点。</summary>
public sealed record DatabaseCalibrationProgress(IReadOnlyDictionary<string,DatabaseCalibrationStage> Stages,
    string LastObservation,string NextAction,string Prerequisite);
