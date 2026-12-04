using Seamless.Database;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed record 公開結合校正試行(Guid RunId,公開校正対象 Target,公開結合校正の状態 State,
    DateTimeOffset StartedAt,DB校正位置? Position,公開結合校正の実行環境 Environment,
    結合校正の計測結果? Timing,結合校正の検証結果? Verification,string? Reason){
    public int Round{get;init;}=1;
    public string[]? StorageScope{get;init;}
    public 公開結合校正の先行結果[] EarlierComparisons{get;init;}=[];
    public 公開結合校正の先行結果[] CheckpointPins{get;init;}=[];
    public 結合校正チェックポイント? Checkpoint{get;init;}
    public int ReusedSteadyTrials{get;init;}
    public Guid? ResumedFromRunId{get;init;}
}

internal sealed record 公開結合校正の先行結果(string Site,string? ComparisonId,ImportedJoinComparisonMode? Pin);

internal enum 公開結合校正の状態{検証済み=0,結果不一致=1,保留=2,中断=3}

internal sealed record 公開結合校正の実行環境(Guid DatabaseModule,Guid ExecutionModule,string Machine,string Runtime,
    string OperatingSystem,string? Processor,long? Affinity){
    internal static 公開結合校正の実行環境 現在の環境を取得する()=>new(typeof(DatabaseContainer).Module.ModuleVersionId,
        typeof(ImportedJoinComparison).Module.ModuleVersionId,System.Environment.MachineName,System.Environment.Version.ToString(),
        System.Environment.OSVersion.VersionString,System.Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
        整数存在判定校正.プロセッサ親和性を読む());
}
