using Seamless.Collections;
using Seamless.Database;
using Seamless.Execution;

using 検証対象=global::Seamless.Database.StorageReadCostModel;

namespace Database.Verification.Tests.Calibration.校正試験;

public sealed class StorageReadCostModel{
    [Fact]
    public void FixedCostsRequireMatchingObservationAndPreserveBothScenarios(){
        var 校正値=new StorageReadCalibrationBenchmark.Result(1,Guid.NewGuid(),default,default,"TsavoriteDefaultNativeRead",
            "runtime",Guid.NewGuid(),"fixture",["disk-a"],"os","x64",4,65536,1,1,"Bypassed","Unknown",[],[
            new(StorageAccessPattern.Sequential,4096,6,0.25,0.25,0.25,0),
            new(StorageAccessPattern.Random,4096,6,0.5,0.5,0.5,0)
        ]){DeviceType="SSD",IssueSchedule="WaitForBatch"};
        var グループ=new QueryStorageReadSummary.ReadGroup("log","SSD",4096,4,4,0,16384,0,3){
            PeakInFlight=1,OtherGroupsOverlapped=false,PhysicalDeviceIds=["disk-a"]
        };
        var 観測値=new QueryStorageReadSummary(1,0,[グループ]){
            RuntimeIdentity="runtime",OperatingSystem="os",Architecture="x64",LogicalProcessors=4
        };
        var 実行=Guid.NewGuid();
        var 結果=検証対象.Evaluate(校正値,実行,観測値);
        Assert.Equal(校正値.ComparisonId,結果.ComparisonId);
        Assert.Equal(実行,結果.ExecutionId);
        Assert.Equal("ObservedRequests",結果.QuantityEvidence);
        var 試算値=Assert.Single(結果.Reads);
        Assert.Equal("EstimatedScenarios",試算値.Status);
        Assert.Equal(1,試算値.SequentialScenarioMilliseconds);
        Assert.Equal(2,試算値.RandomScenarioMilliseconds);
        Assert.Equal(3,試算値.ObservedCompletionMilliseconds);
        Check(校正値 with{SchemaVersion=2},観測値,"UnsupportedBasis");
        Check(校正値,観測値 with{RuntimeIdentity="other"},"RuntimeMismatch");
        Check(校正値,観測値 with{LogicalProcessors=5},"HostConditionsMismatch");
        Check(校正値,観測値 with{Groups=[グループ with{PhysicalDeviceIds=["disk-b"]}]},"DeviceMismatchOrUnavailable");
        Check(校正値,観測値 with{Pending=1},"IncompleteReadObservation");
        Check(校正値,観測値 with{Groups=[グループ with{OtherGroupsOverlapped=true}]},"ConcurrentReadGroups");
        Check(校正値,観測値 with{Groups=[グループ with{PeakInFlight=2}]},"RequestShapeUnmeasured");
        Check(校正値 with{SteadyCosts=[校正値.SteadyCosts[0]]},観測値,"RequestShapeUnmeasured");

        void Check(StorageReadCalibrationBenchmark.Result 比較根拠,QueryStorageReadSummary 読取一覧,string 期待結果){
            var 費用=Assert.Single(検証対象.Evaluate(比較根拠,実行,読取一覧).Reads);
            Assert.Equal(期待結果,費用.Status);
            Assert.Null(費用.SequentialScenarioMilliseconds);
            Assert.Null(費用.RandomScenarioMilliseconds);
        }
    }
}
