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
        return new(profile.ComparisonId,executionId,"ObservedRequests",observed.Groups.Select(EvaluateGroup).ToArray());

        ReadCost EvaluateGroup(QueryStorageReadSummary.ReadGroup group){
            if(profile.SchemaVersion!=1||profile.ComparisonId==Guid.Empty||profile.Measurement!="TsavoriteDefaultNativeRead"
                ||profile.FileCache!="Bypassed"||profile.IssueSchedule!="WaitForBatch"){
                return Record("UnsupportedBasis");
            }
            if(observed.RuntimeIdentity is null||profile.RuntimeIdentity!=observed.RuntimeIdentity){
                return Record("RuntimeMismatch");
            }
            if(observed.OperatingSystem is null||observed.Architecture is null||observed.LogicalProcessors is null
                ||profile.OperatingSystem!=observed.OperatingSystem||profile.Architecture!=observed.Architecture
                ||profile.LogicalProcessors!=observed.LogicalProcessors){
                return Record("HostConditionsMismatch");
            }
            if(profile.DeviceType!=group.DeviceType||profile.PhysicalDeviceIds is not [var device]
                ||group.PhysicalDeviceIds is not [var observedDevice]||device!=observedDevice){
                return Record("DeviceMismatchOrUnavailable");
            }
            if(observed.Pending!=0||group.Requests<=0||group.RequestBytes==0||group.Requests!=group.Completed||group.Failed!=0
                ||group.CompletedBytes<0||group.CompletedBytes%group.RequestBytes!=0||group.CompletedBytes/group.RequestBytes!=group.Completed
                ||!double.IsFinite(group.CompletionMilliseconds)||group.CompletionMilliseconds<=0){
                return Record("IncompleteReadObservation");
            }
            if(group.PeakInFlight is not >0||group.OtherGroupsOverlapped is null){
                return Record("IssueConditionsUnavailable");
            }
            if(group.OtherGroupsOverlapped.Value){
                return Record("ConcurrentReadGroups");
            }
            var seq=FindCost(StorageAccessPattern.Sequential,group);
            var rnd=FindCost(StorageAccessPattern.Random,group);
            if(seq is null||rnd is null){return Record("RequestShapeUnmeasured");}
            var sequential=seq.Value*group.Requests;
            var random=rnd.Value*group.Requests;
            if(!double.IsFinite(sequential)||!double.IsFinite(random)){return Record("CostOutOfRange");}
            return Record("EstimatedScenarios",sequential,random);

            ReadCost Record(string status,double? sequential=null,double? random=null)=>new(group.LogFile,group.DeviceType,group.RequestBytes,
                group.PeakInFlight,group.Requests,group.CompletionMilliseconds,status,sequential,random);
        }

        double? FindCost(StorageAccessPattern pattern,QueryStorageReadSummary.ReadGroup group){
            var match=profile.SteadyCosts.Where(cost=>cost.Pattern==pattern&&cost.RequestBytes==group.RequestBytes
                &&cost.RequestedQueueDepth==group.PeakInFlight).Take(2).ToArray();
            if(match is not [var unit]||unit.SteadyTrials<6||unit.MinimumPeakInFlight!=unit.RequestedQueueDepth
                ||unit.MaximumPeakInFlight!=unit.RequestedQueueDepth||!double.IsFinite(unit.MedianIoCallMillisecondsPerRequest)
                ||unit.MedianIoCallMillisecondsPerRequest<=0){
                return null;
            }
            return unit.MedianIoCallMillisecondsPerRequest;
        }
    }
}
