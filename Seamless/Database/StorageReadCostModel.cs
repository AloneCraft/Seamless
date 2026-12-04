using System.ComponentModel;
using Seamless.Collections;
using Seamless.Execution;

namespace Seamless.Database;

/// <summary>通常DBで観測した読取量を、条件がそろう基礎単価で試算する。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class StorageReadCostModel{
    public sealed record Result(Guid ComparisonId,Guid ExecutionId,string QuantityEvidence,ReadCost[] Reads);
    public sealed record ReadCost(string LogFile,string DeviceType,uint RequestBytes,int? PeakInFlight,long Requests,
        double ObservedCompletionMilliseconds,string Status,double? SequentialScenarioMilliseconds,double? RandomScenarioMilliseconds);

    /// <summary>基礎単価と診断の条件を照合し、発行から完了までの要求時間を合計する二つの仮定を返す。</summary>
    public static Result Evaluate(StorageReadCalibrationBenchmark.Result profile,Guid executionId,QueryStorageReadSummary observed){
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(observed);
        return new(profile.ComparisonId,executionId,"ObservedRequests",observed.Groups.Select(読取群の費用を試算する).ToArray());

        ReadCost 読取群の費用を試算する(QueryStorageReadSummary.ReadGroup 読取群){
            if(profile.SchemaVersion!=1||profile.ComparisonId==Guid.Empty||profile.Measurement!="TsavoriteDefaultNativeRead"
                ||profile.FileCache!="Bypassed"||profile.IssueSchedule!="WaitForBatch"){
                return 結果を組み立てる("UnsupportedBasis");
            }
            if(observed.RuntimeIdentity is null||profile.RuntimeIdentity!=observed.RuntimeIdentity){
                return 結果を組み立てる("RuntimeMismatch");
            }
            if(observed.OperatingSystem is null||observed.Architecture is null||observed.LogicalProcessors is null
                ||profile.OperatingSystem!=observed.OperatingSystem||profile.Architecture!=observed.Architecture
                ||profile.LogicalProcessors!=observed.LogicalProcessors){
                return 結果を組み立てる("HostConditionsMismatch");
            }
            if(profile.DeviceType!=読取群.DeviceType||profile.PhysicalDeviceIds is not [var デバイス]
                ||読取群.PhysicalDeviceIds is not [var 観測したデバイス]||デバイス!=観測したデバイス){
                return 結果を組み立てる("DeviceMismatchOrUnavailable");
            }
            if(observed.Pending!=0||読取群.Requests<=0||読取群.RequestBytes==0||読取群.Requests!=読取群.Completed||読取群.Failed!=0
                ||読取群.CompletedBytes<0||読取群.CompletedBytes%読取群.RequestBytes!=0||読取群.CompletedBytes/読取群.RequestBytes!=読取群.Completed
                ||!double.IsFinite(読取群.CompletionMilliseconds)||読取群.CompletionMilliseconds<=0){
                return 結果を組み立てる("IncompleteReadObservation");
            }
            if(読取群.PeakInFlight is not >0||読取群.OtherGroupsOverlapped is null){
                return 結果を組み立てる("IssueConditionsUnavailable");
            }
            if(読取群.OtherGroupsOverlapped.Value){
                return 結果を組み立てる("ConcurrentReadGroups");
            }
            var 連続読取単価=読取単価を探す(StorageAccessPattern.Sequential,読取群);
            var ランダム読取単価=読取単価を探す(StorageAccessPattern.Random,読取群);
            if(連続読取単価 is null||ランダム読取単価 is null)
                return 結果を組み立てる("RequestShapeUnmeasured");
            var 連続読取費用=連続読取単価.Value*読取群.Requests;
            var ランダム読取費用=ランダム読取単価.Value*読取群.Requests;
            if(!double.IsFinite(連続読取費用)||!double.IsFinite(ランダム読取費用))
                return 結果を組み立てる("CostOutOfRange");
            return 結果を組み立てる("EstimatedScenarios",連続読取費用,ランダム読取費用);

            ReadCost 結果を組み立てる(string 判定状態,double? 連続読取費用=null,double? ランダム読取費用=null)=>new(読取群.LogFile,読取群.DeviceType,読取群.RequestBytes,
                読取群.PeakInFlight,読取群.Requests,読取群.CompletionMilliseconds,判定状態,連続読取費用,ランダム読取費用);
        }

        double? 読取単価を探す(StorageAccessPattern 読取パターン,QueryStorageReadSummary.ReadGroup 読取群){
            var 一致した校正=profile.SteadyCosts.Where(費用=>費用.Pattern==読取パターン&&費用.RequestBytes==読取群.RequestBytes
                &&費用.RequestedQueueDepth==読取群.PeakInFlight).Take(2).ToArray();
            if(一致した校正 is not [var 単価]||単価.SteadyTrials<6||単価.MinimumPeakInFlight!=単価.RequestedQueueDepth
                ||単価.MaximumPeakInFlight!=単価.RequestedQueueDepth||!double.IsFinite(単価.MedianIoCallMillisecondsPerRequest)
                ||単価.MedianIoCallMillisecondsPerRequest<=0){
                return null;
            }
            return 単価.MedianIoCallMillisecondsPerRequest;
        }
    }
}
