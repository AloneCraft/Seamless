using System.Runtime.InteropServices;
using System.Text.Json;
using Seamless.Execution;
namespace Seamless.Database.Query;
/*
候補29a。通常SQLのGROUP BYを、証明済み値域、読取スナップショットの既知行数、
ストア形状、環境と版、クエリ予算、DBの許容遅延率が一致する場合だけ校正する。

代表結果は試験用校正 d67232b02a73336d。固定288試行から、直接ハッシュの最速固定方式に対する
最大の中央値差を2.737923523%、クエリの予約ピークを115,680 Bと記録した。
当該校正は隔離比較用。製品既定値への適用と配布は未採用。
*/
internal sealed record 整数グループ集計ストア条件(string Mode,long IndexBytes,long PageBytes,long SegmentBytes,long BufferBytes);
internal sealed record 整数グループ集計校正(int SchemaVersion,string CandidateId,string Strategy,string CalibrationId,
    Guid DatabaseModuleVersionId,string Runtime,string OperatingSystemVersion,string ProcessorIdentifier,long ProcessorAffinity,
    整数グループ集計ストア条件 Store,long SnapshotInputRows,long DomainSize,long GroupsUpperBound,long MemoryLimitBytes,
    int MaximumQueryWorkers,long PeakQueryReservationBytes,double MaximumMeasuredDelayPercent,string[] ComparisonIds,
    bool DeploymentReady){
    private static readonly string ランタイム版=Environment.Version.ToString();
    private static readonly string Windows版=Environment.OSVersion.VersionString;
    internal static 整数グループ集計校正 保存済みの校正を読む(Stream 入力){
        var 校正=JsonSerializer.Deserialize<整数グループ集計校正>(入力)??throw new InvalidDataException("SQL GROUP BY profile is missing.");
        if(校正 is not{SchemaVersion:1,CandidateId:"29a",Strategy:"SqlIntegerGroupBy",DeploymentReady:false}
            ||校正.DatabaseModuleVersionId==Guid.Empty||string.IsNullOrWhiteSpace(校正.CalibrationId)
            ||string.IsNullOrWhiteSpace(校正.Runtime)||string.IsNullOrWhiteSpace(校正.OperatingSystemVersion)
            ||string.IsNullOrWhiteSpace(校正.ProcessorIdentifier)||校正.ProcessorAffinity<=0
            ||校正.Store is not{Mode:"Storage",IndexBytes:>0,PageBytes:>0,SegmentBytes:>0,BufferBytes:>0}
            ||校正.SnapshotInputRows<=0||校正.DomainSize<=0||校正.GroupsUpperBound!=Math.Min(校正.SnapshotInputRows,校正.DomainSize)
            ||校正.MemoryLimitBytes<=0||校正.PeakQueryReservationBytes<=0||校正.PeakQueryReservationBytes>校正.MemoryLimitBytes
            ||校正.MaximumQueryWorkers<=0||!double.IsFinite(校正.MaximumMeasuredDelayPercent)||校正.MaximumMeasuredDelayPercent<0
            ||校正.ComparisonIds is not{Length:>=4}||校正.ComparisonIds.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("SQL GROUP BY trial profile is invalid.");
        return 校正;
    }
    internal string? 適用できない理由を取得する(long? 値域の大きさ,long? 入力行数,整数グループ集計ストア条件? ストア,ExecutionScope 実行スコープ,double 許容遅延率){
        if(this.DatabaseModuleVersionId!=typeof(SqlQueryEngine).Module.ModuleVersionId)
            return "CalibrationExpired";
        if(!global::System.OperatingSystem.IsWindows()||this.Runtime!=ランタイム版
            ||this.OperatingSystemVersion!=Windows版
            ||!プロセッサ識別子が一致するか(this.ProcessorIdentifier)
            ||!GetProcessAffinityMask(GetCurrentProcess(),out var 実際の親和性マスク,out _)||this.ProcessorAffinity!=unchecked((long)実際の親和性マスク))
            return "EnvironmentMismatch";
        if(値域の大きさ is null)
            return "RangeProofUnavailable";
        if(入力行数 is null)
            return "SnapshotRowCountUnavailable";
        if(this.Store!=ストア)
            return "StoreShapeMismatch";
        var メモリ上限=実行スコープ.Budget.MemoryLimitBytes;
        for(var 親予算=実行スコープ.Budget.Parent;親予算 is not null;親予算=親予算.Parent)
            メモリ上限=Math.Min(メモリ上限,親予算.MemoryLimitBytes);
        if(this.DomainSize!=値域の大きさ||this.SnapshotInputRows!=入力行数||this.GroupsUpperBound!=Math.Min(入力行数.Value,値域の大きさ.Value)
            ||this.MemoryLimitBytes!=メモリ上限||this.MaximumQueryWorkers!=実行スコープ.MaximumQueryWorkers)
            return "InputShapeMismatch";
        if(this.MaximumMeasuredDelayPercent>許容遅延率)
            return "ExceedsDelayTolerance";
        return null;
    }

    private static bool プロセッサ識別子が一致するか(string 期待する識別子){
        if(期待する識別子.Length>512)
            return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")==期待する識別子;
        Span<char> 実際の識別子=stackalloc char[期待する識別子.Length+1];
        var 受信領域=MemoryMarshal.Cast<char,ushort>(実際の識別子);
        var 取得した長さ=GetEnvironmentVariableW("PROCESSOR_IDENTIFIER",ref 受信領域[0],(uint)受信領域.Length);
        return 取得した長さ==(uint)期待する識別子.Length&&実際の識別子[..(int)取得した長さ].SequenceEqual(期待する識別子.AsSpan());
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint GetEnvironmentVariableW(string 変数名,ref ushort 受信領域,uint 領域の長さ);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(IntPtr プロセス,out nuint プロセスのマスク,out nuint システムのマスク);
}
