using Seamless.Database;
using Seamless.Database.Query;
using Seamless.Execution;

namespace Seamless.Management.Server;

internal sealed record PublishedJoinCalibrationAttempt(Guid RunId,PublishedCalibrationTarget Target,PublishedJoinCalibrationState State,
    DateTimeOffset StartedAt,DatabaseCalibrationPosition? Position,PublishedJoinCalibrationEnvironment Environment,
    DatabaseJoinBenchmarkCalibration? Timing,DatabaseJoinCalibrationVerification? Verification,string? Reason){
    public int Round{get;init;}=1;
    public PublishedJoinCalibrationBasis[] EarlierComparisons{get;init;}=[];
    public PublishedJoinCalibrationBasis[] CheckpointPins{get;init;}=[];
    public DatabaseJoinCalibrationCheckpoint? Checkpoint{get;init;}
    public int ReusedSteadyTrials{get;init;}
    public Guid? ResumedFromRunId{get;init;}
}

internal sealed record PublishedJoinCalibrationBasis(string Site,string? ComparisonId,ImportedJoinComparisonMode? Pin);

internal enum PublishedJoinCalibrationState{Verified,ResultMismatch,Deferred,Interrupted}

internal sealed record PublishedJoinCalibrationEnvironment(Guid DatabaseModule,Guid ExecutionModule,string Machine,string Runtime,
    string OperatingSystem,string? Processor,long? Affinity){
    internal static PublishedJoinCalibrationEnvironment Capture()=>new(typeof(DatabaseContainer).Module.ModuleVersionId,
        typeof(ImportedJoinComparison).Module.ModuleVersionId,System.Environment.MachineName,System.Environment.Version.ToString(),
        System.Environment.OSVersion.VersionString,System.Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
        IntegerMembershipProfile.ReadAffinity());
}
