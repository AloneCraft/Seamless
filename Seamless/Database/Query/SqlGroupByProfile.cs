using System.Runtime.InteropServices;
using System.Text.Json;
using Seamless.Execution;

namespace Seamless.Database.Query;

internal sealed record SqlGroupByStore(string Mode,long IndexBytes,long PageBytes,long SegmentBytes,long BufferBytes);

internal sealed record SqlGroupByProfile(int SchemaVersion,string CandidateId,string Strategy,string CalibrationId,
    Guid DatabaseModuleVersionId,string Runtime,string OperatingSystemVersion,string ProcessorIdentifier,long ProcessorAffinity,
    SqlGroupByStore Store,long SnapshotInputRows,long DomainSize,long GroupsUpperBound,long MemoryLimitBytes,
    int MaximumQueryWorkers,long PeakQueryReservationBytes,double MaximumMeasuredDelayPercent,string[] ComparisonIds,
    bool DeploymentReady){
    private static readonly string RuntimeVersion=Environment.Version.ToString();
    private static readonly string WindowsVersion=Environment.OSVersion.VersionString;
    internal static SqlGroupByProfile Read(Stream input){
        var profile=JsonSerializer.Deserialize<SqlGroupByProfile>(input)??throw new InvalidDataException("SQL GROUP BY profile is missing.");
        if(profile is not {SchemaVersion:1,CandidateId:"29a",Strategy:"SqlIntegerGroupBy",DeploymentReady:false}
            ||profile.DatabaseModuleVersionId==Guid.Empty||string.IsNullOrWhiteSpace(profile.CalibrationId)
            ||string.IsNullOrWhiteSpace(profile.Runtime)||string.IsNullOrWhiteSpace(profile.OperatingSystemVersion)
            ||string.IsNullOrWhiteSpace(profile.ProcessorIdentifier)||profile.ProcessorAffinity<=0
            ||profile.Store is not {Mode:"Storage",IndexBytes:>0,PageBytes:>0,SegmentBytes:>0,BufferBytes:>0}
            ||profile.SnapshotInputRows<=0||profile.DomainSize<=0||profile.GroupsUpperBound!=Math.Min(profile.SnapshotInputRows,profile.DomainSize)
            ||profile.MemoryLimitBytes<=0||profile.PeakQueryReservationBytes<=0||profile.PeakQueryReservationBytes>profile.MemoryLimitBytes
            ||profile.MaximumQueryWorkers<=0||!double.IsFinite(profile.MaximumMeasuredDelayPercent)||profile.MaximumMeasuredDelayPercent<0
            ||profile.ComparisonIds is not {Length:>=4}||profile.ComparisonIds.Any(string.IsNullOrWhiteSpace)){
            throw new InvalidDataException("SQL GROUP BY trial profile is invalid.");
        }
        return profile;
    }

    internal string? RejectReason(long? domain,long? rows,SqlGroupByStore? store,ExecutionScope scope,double tolerance){
        if(this.DatabaseModuleVersionId!=typeof(SqlQueryEngine).Module.ModuleVersionId){return "CalibrationExpired";}
        if(!global::System.OperatingSystem.IsWindows()||this.Runtime!=RuntimeVersion
            ||this.OperatingSystemVersion!=WindowsVersion
            ||!SameProcessorIdentifier(this.ProcessorIdentifier)
            ||!GetProcessAffinityMask(GetCurrentProcess(),out var actual,out _)||this.ProcessorAffinity!=unchecked((long)actual)){
            return "EnvironmentMismatch";
        }
        if(domain is null){return "RangeProofUnavailable";}
        if(rows is null){return "SnapshotRowCountUnavailable";}
        if(this.Store!=store){return "StoreShapeMismatch";}
        var limit=scope.Budget.MemoryLimitBytes;
        for(var parent=scope.Budget.Parent;parent is not null;parent=parent.Parent){limit=Math.Min(limit,parent.MemoryLimitBytes);}
        if(this.DomainSize!=domain||this.SnapshotInputRows!=rows||this.GroupsUpperBound!=Math.Min(rows.Value,domain.Value)
            ||this.MemoryLimitBytes!=limit||this.MaximumQueryWorkers!=scope.MaximumQueryWorkers){return "InputShapeMismatch";}
        if(this.MaximumMeasuredDelayPercent>tolerance){return "ExceedsDelayTolerance";}
        return null;
    }

    private static bool SameProcessorIdentifier(string expected){
        if(expected.Length>512){return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")==expected;}
        Span<char> actual=stackalloc char[expected.Length+1];
        var buffer=MemoryMarshal.Cast<char,ushort>(actual);
        var length=GetEnvironmentVariableW("PROCESSOR_IDENTIFIER",ref buffer[0],(uint)buffer.Length);
        return length==(uint)expected.Length&&actual[..(int)length].SequenceEqual(expected.AsSpan());
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint GetEnvironmentVariableW(string name,ref ushort buffer,uint capacity);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(IntPtr process,out nuint processMask,out nuint systemMask);
}
