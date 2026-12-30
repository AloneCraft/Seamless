namespace Seamless.Management;

/// <summary>Manager の物理構成画面が接続先ホストから取得する観測窓と配置情報。</summary>
public sealed record PhysicalHostReading(DateTimeOffset Started,DateTimeOffset Finished,ResourceLane[] Lanes,
    ResourceSample[] Samples,string[] Diagnostics,PhysicalStoreLocation[] Stores,PhysicalVolume[] Volumes,string[]? ProbeProcessors=null){
    public string? PlacementFingerprint{get;init;}
    public PhysicalHardware? Hardware{get;init;}
    public bool StoreMoveSupported{get;init;}
    public bool StorePlacementComparisonSupported{get;init;}
    public PhysicalNumaCountDecision[]? NumaCountDecisions{get;init;}
}
public sealed record PhysicalNumaCountDecision(DateTimeOffset ObservedAt,int Partition,int TableId,string Outcome,bool Reverted,
    int Wins,int BaselineWorkers,int? CandidateWorkers,double? BaselineMilliseconds,double? CandidateMilliseconds);
public sealed record PhysicalPlacementMeasurement(string Operation,string Shape,string SourceVolume,string TargetVolume,
    long Rows,bool Evicted,long MemoryBytes,DateTimeOffset MeasuredAt,int Runs,double BaselineMilliseconds,double TargetMilliseconds);
public sealed record PhysicalPlacementMeasurements(string Fingerprint,PhysicalPlacementMeasurement[] Evidence);
public sealed record PhysicalStoreLocation(string DatabaseId,string DatabaseName,string Role,string Path,string? Volume){
    public bool Dedicated{get;init;}
    public long PublishedVersion{get;init;}
    // 実移動の実行側が宛先ストアを用意した後に設定する。配置候補はここに入れない。
    public PhysicalStoreCopy? ActiveCopy{get;init;}
}
public sealed record PhysicalStoreCopy(string DestinationVolume,bool Transferring);
public sealed record PhysicalStoreMoveRequest(Guid Id,string DatabaseId,string Table,string SourcePath,string DestinationVolume,string DestinationIdentity);
public sealed record PhysicalStorePlacementRequest(string DatabaseId,string Table,long PublishedVersion,string SourcePath,
    string CandidateVolume,string CandidateIdentity,string PlacementFingerprint,bool Run=false){
    /// <summary>比較試行の資源使用量と、定常計測後の各候補のデバイス読取を記録する。</summary>
    public bool CaptureReadDiagnostics{get;init;}
}
public sealed record PhysicalStorePlacementTrial(bool Candidate,int Iteration,double ReadMilliseconds){
    /// <summary>読取と全行照合を含む区間のサーバープロセスCPU時間。単位はms。</summary>
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? ProcessCpuMilliseconds{get;init;}
    /// <summary>同区間の実行スレッドの累積割り当て。単位はB。</summary>
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? ThreadAllocatedBytes{get;init;}
    /// <summary>同区間の比較専用ストアの予約メモリのピーク。単位はB。</summary>
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? PeakReservedMemoryBytes{get;init;}
}
public sealed record PhysicalStorePlacementComparison(Guid Id,DateTimeOffset Started,DateTimeOffset Finished,
    string SourceVolume,string CandidateVolume,long ReadPosition,long Rows,PhysicalStorePlacementTrial[] Trials){
    public PhysicalStorePlacementReadDiagnostics? ReadDiagnostics{get;init;}
}
public sealed record PhysicalStorePlacementReadDiagnostics(global::Seamless.Execution.QueryStorageReadSummary Source,
    global::Seamless.Execution.QueryStorageReadSummary Candidate);
public sealed record PhysicalStorePlacementResponse(PhysicalStorePlacementComparison? Comparison);
public sealed record PhysicalStoreMoveStatus(Guid Id,string DatabaseId,string Table,string SourcePath,string DestinationVolume,
    string State,string? DestinationPath=null,string? Error=null){
    public long PublishedVersion{get;init;}
    public string? SourceVolume{get;init;}
    public PhysicalStoreMoveMeasurement? Measurement{get;init;}
}
public sealed record PhysicalStoreMoveMeasurement(DateTimeOffset CompletedAt,long? SourceFileBytes,
    double TransferMilliseconds,double InitialCopyMilliseconds,long InitialRows,long InitialPayloadBytes,long WalChanges,long WalPayloadBytes,
    int CutoverAttempts,double WritePauseMilliseconds,double LongestWritePauseMilliseconds){
    public PhysicalStoreMoveLoad? Load{get;init;}
}
public sealed record PhysicalStoreMoveLoad(DateTimeOffset StartedAt,DateTimeOffset FinishedAt,double? HostCpuPercent,
    bool SourceDisksIdentified,bool DestinationDisksIdentified,PhysicalStoreMoveDiskLoad[] Disks){
    public bool Equals(PhysicalStoreMoveLoad? other)=>other is not null&&this.StartedAt==other.StartedAt&&this.FinishedAt==other.FinishedAt&&
        this.HostCpuPercent==other.HostCpuPercent&&this.SourceDisksIdentified==other.SourceDisksIdentified&&
        this.DestinationDisksIdentified==other.DestinationDisksIdentified&&this.Disks.AsSpan().SequenceEqual(other.Disks);
    public override int GetHashCode(){
        var hash=new HashCode();
        hash.Add(this.StartedAt);
        hash.Add(this.FinishedAt);
        hash.Add(this.HostCpuPercent);
        hash.Add(this.SourceDisksIdentified);
        hash.Add(this.DestinationDisksIdentified);
        foreach(var disk in this.Disks){hash.Add(disk);}
        return hash.ToHashCode();
    }
}
public sealed record PhysicalStoreMoveDiskLoad(string Device,bool Source,bool Destination,double? ReadBytesPerSecond,double? WriteBytesPerSecond);
public sealed record PhysicalVolume(string Root,long AvailableBytes,long TotalBytes,bool PlacementAllowed){
    public string? PlacementIdentity{get;init;}
    public bool StoreMoveAllowed{get;init;}
}
public sealed record PhysicalCorePair(string Source,string Destination,bool LowLoadOnly=false);
public sealed record PhysicalPairSmokeRequest(string[] Processors,int Start,int Count);
public sealed record PhysicalPairSmokeResult(int Total,int Completed);
public sealed record PhysicalInterferenceRequest(int Steps=0,string? Source=null,string? Destination=null,int OfferedLoadPercent=100);
public sealed record PhysicalInterferenceRoute(string Source,string Destination);
public sealed record PhysicalInterferenceCpuProfile(string Processor,double OperationsPerSecond,double SmallSetNanoseconds,double LargeSetNanoseconds);
public sealed record PhysicalInterferenceSample(PhysicalInterferenceRoute Route,PhysicalInterferenceRoute? Concurrent,
    DateTimeOffset Started,int Bytes,long TransferredBytes,double Milliseconds,double Bandwidth,double Latency,double HostLoad,int OfferedLoadPercent){
    public Guid? Comparison{get;init;}
    public int Repetition{get;init;}
    public bool Validation{get;init;}
}
public sealed record PhysicalInterferenceEstimate(PhysicalInterferenceRoute Route,PhysicalInterferenceRoute Concurrent,
    double? BandwidthLoss,double? LatencyIncrease,int Samples,bool Measured,double? BandwidthError=null);
public sealed record PhysicalInterferenceReport(int Processors,int Baselines,int BaselineTotal,int Comparisons,
    string State,PhysicalInterferenceEstimate[] Estimates){
    public int Validated{get;init;}
    public int PredictedValidationCases{get;init;}
    public int SevereValidationCases{get;init;}
    public int MissedSevereCases{get;init;}
    public double? MedianBandwidthError{get;init;}
    public double? P90BandwidthError{get;init;}
    public int CpuProfiles{get;init;}
}
public sealed record PhysicalCoreMeasurement(string SourceProcessor,string DestinationProcessor,double RoundTripNanoseconds,double TransferBytesPerSecond,DateTimeOffset ObservedAt,
    PhysicalCoreWindow? LatencyWindow=null,PhysicalCoreWindow? BandwidthWindow=null,bool DeferredForHostLoad=false);
public sealed record PhysicalCoreWindow(DateTimeOffset Started,double ElapsedMilliseconds,int Iterations,long TransferredBytes,double BatchVariationPercent,double? HostCpuPercent,
    bool Provisional=false){
    // 完了した16往復のバッチ平均の範囲。個別の往復時間の分布とは区別する。
    public double? MinimumBatchNanoseconds{get;init;}
    public double? MaximumBatchNanoseconds{get;init;}
}
public sealed record PhysicalCacheProbeRequest(string Processor,int Bytes,bool Instructions=false,string? PressureProcessor=null,
    int PressureBytes=0,bool LowLoadOnly=true,int Trial=0){
    public int? AccessMiB{get;init;}
}
public sealed record PhysicalCacheProbeReading(string Processor,int Bytes,bool Instructions,string? PressureProcessor,int PressureBytes,
    double? NanosecondsPerStep,PhysicalCoreWindow? Window,string State){
    public double? EffectiveBytesPerSecond{get;init;}
    public long? AccessBytes{get;init;}
    public long? TargetAccessBytes{get;init;}
}
