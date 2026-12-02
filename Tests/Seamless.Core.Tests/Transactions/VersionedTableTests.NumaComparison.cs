using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Seamless.Database;
using Seamless.Execution;
using Seamless.Transactions.Collections;

namespace Seamless.Transactions.Tests;

public sealed partial class VersionedTableTests{
    [Fact]
    public void NumaCountPolicyAdoptsOnlyRepeatedWinsAndRevertsOnRegression(){
        var policy=new NumaCountPolicy();
        var shape=new NumaCountPolicy.Shape(10,64,8,2);
        var baseline=TimeSpan.FromMilliseconds(10);
        var quick=TimeSpan.FromMilliseconds(8);
        for(var i=0;i<NumaCountPolicy.ComparisonInterval;i++){
            Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(shape,idle:false).Plan);
        }
        for(var i=0;i<3;i++){
            var trial=NextTrial(policy,shape,NumaCountPolicy.Plan.Baseline);
            Assert.Equal(i%2!=0,trial.CandidateFirst);
            Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(shape,idle:true).Plan);
            var decision=policy.Observe(trial,true,baseline,quick);
            Assert.Equal(i==2?NumaCountPolicy.Outcome.Adopted:NumaCountPolicy.Outcome.Learning,decision.Outcome);
            Assert.Equal(i+1,decision.Wins);
            Assert.False(decision.Reverted);
        }
        var review=NextTrial(policy,shape,NumaCountPolicy.Plan.Candidate);
        var reverted=policy.Observe(review,true,baseline,baseline);
        Assert.Equal(NumaCountPolicy.Outcome.NoImprovement,reverted.Outcome);
        Assert.True(reverted.Reverted);
        var stale=NextTrial(policy,shape,NumaCountPolicy.Plan.Baseline);
        var changed=shape with{TableVersion=11,LogHead=4096};
        Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(changed,idle:true).Plan);
        Assert.Equal(NumaCountPolicy.Outcome.Stale,policy.Observe(stale,true,baseline,quick).Outcome);
        policy.Reject(stale);
        for(var i=1;i<NumaCountPolicy.ComparisonInterval-1;i++){
            Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(changed,idle:true).Plan);
        }
        var source=policy.Select(changed,idle:true);
        Assert.Equal(NumaCountPolicy.Plan.ObserveSource,source.Plan);
        policy.ObserveSource(source,[1,2]);
        var mismatch=policy.Select(changed,idle:true);
        Assert.Equal(NumaCountPolicy.Plan.Compare,mismatch.Plan);
        Assert.Equal(NumaCountPolicy.Outcome.ResultMismatch,policy.Observe(mismatch,false,baseline,quick).Outcome);
        Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(changed,idle:true).Plan);
    }

    [Fact]
    public void NumaCountPolicyDoesNotCompareDisksAndRechecksAfterLogEviction(){
        var policy=new NumaCountPolicy();
        var shape=new NumaCountPolicy.Shape(10,64,8,2);
        for(var i=1;i<NumaCountPolicy.ComparisonInterval;i++){
            Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(shape,idle:true).Plan);
        }
        var source=policy.Select(shape,idle:true);
        Assert.Equal(NumaCountPolicy.Plan.ObserveSource,source.Plan);
        policy.ObserveSource(source,null);
        for(var i=1;i<NumaCountPolicy.ComparisonInterval;i++){
            Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(shape,idle:true).Plan);
        }
        source=policy.Select(shape,idle:true);
        Assert.Equal(NumaCountPolicy.Plan.ObserveSource,source.Plan);
        policy.ObserveSource(source,[1,2]);
        Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(shape with{LogHead=4096},idle:true).Plan);
    }

    [Fact]
    public void NumaCountPolicyReportsTheMeasurementForTheAdoptedShapeOnly(){
        var policy=new NumaCountPolicy();
        var shape=new NumaCountPolicy.Shape(10,64,8,2);
        var baseline=TimeSpan.FromMilliseconds(10);
        var candidate=TimeSpan.FromMilliseconds(8);
        for(var sample=0;sample<3;sample++){
            policy.Observe(NextTrial(policy,shape,NumaCountPolicy.Plan.Baseline),true,baseline,candidate);
        }
        var adopted=policy.Select(shape,idle:true);
        Assert.Equal(NumaCountPolicy.Plan.Candidate,adopted.Plan);
        Assert.Equal(new NumaCountPolicy.Calibration(baseline,candidate),adopted.Calibration);
        var changed=policy.Select(shape with{LogHead=128},idle:true);
        Assert.Equal(NumaCountPolicy.Plan.Baseline,changed.Plan);
        Assert.Null(changed.Calibration);
    }

    [Fact]
    public void NumaCountPolicyDoesNotTransferWinsToDifferentCpuMasks(){
        var policy=new NumaCountPolicy();
        var shape=new NumaCountPolicy.Shape(10,64,8,2);
        var baseline=TimeSpan.FromMilliseconds(10);
        var quick=TimeSpan.FromMilliseconds(8);
        for(var i=0;i<3;i++){
            var trial=NextTrial(policy,shape,NumaCountPolicy.Plan.Baseline);
            Assert.Equal(new nuint[]{1,2},trial.Masks);
            policy.Observe(trial,true,baseline,quick);
        }
        var changed=NextTrial(policy,shape,NumaCountPolicy.Plan.Candidate,[2,2]);
        Assert.Equal(new nuint[]{2,2},changed.Masks);
        policy.Observe(changed,true,baseline,quick);
        Assert.Equal(NumaCountPolicy.Plan.Baseline,policy.Select(shape,idle:true).Plan);
    }

    [Fact]
    public void NumaCountPolicyTriesFullWidthWhenReducedWidthDoesNotImproveEnough(){
        var policy=new NumaCountPolicy();
        var shape=new NumaCountPolicy.Shape(10,64,8,2);
        var baseline=TimeSpan.FromMilliseconds(10);
        var reduced=NextTrial(policy,shape,NumaCountPolicy.Plan.Baseline,[1],preferReduced:true);
        policy.Observe(reduced,true,baseline,TimeSpan.FromMilliseconds(9.5));
        for(var sample=0;sample<3;sample++){
            var full=NextTrial(policy,shape,NumaCountPolicy.Plan.Baseline,preferReduced:false);
            policy.Observe(full,true,baseline,TimeSpan.FromMilliseconds(8));
        }
        var review=NextTrial(policy,shape,NumaCountPolicy.Plan.Candidate,preferReduced:false);
        policy.Observe(review,true,baseline,baseline);
        NextTrial(policy,shape,NumaCountPolicy.Plan.Baseline,[1],preferReduced:true);
    }

    private static NumaCountPolicy.Choice NextTrial(NumaCountPolicy policy,NumaCountPolicy.Shape shape,NumaCountPolicy.Plan usual,
        nuint[]? masks=null,bool? preferReduced=null){
        for(var i=1;i<NumaCountPolicy.ComparisonInterval;i++){
            Assert.Equal(usual,policy.Select(shape,idle:true).Plan);
        }
        var source=policy.Select(shape,idle:true);
        Assert.Equal(NumaCountPolicy.Plan.ObserveSource,source.Plan);
        if(preferReduced is{} expected){Assert.Equal(expected,source.PreferReduced);}
        policy.ObserveSource(source,masks??[1,2]);
        var result=policy.Select(shape,idle:true);
        Assert.Equal(NumaCountPolicy.Plan.Compare,result.Plan);
        return result;
    }

    [Fact]
    public void AdaptiveNumaCountObservationIntervalSupportsExistingConfigurationsAndExplicitOptOut(){
        Assert.Equal(32,JsonSerializer.Deserialize<DatabaseContainerOptions>("{}")!.NumaCountObservationInterval);
        Assert.Equal(0,JsonSerializer.Deserialize<DatabaseContainerOptions>("""{"NumaCountObservationInterval":0}""")!.NumaCountObservationInterval);
        var custom=JsonSerializer.Deserialize<DatabaseContainerOptions>("""{"NumaCountObservationInterval":5}""")!;
        Assert.Equal(5,(custom with{StorageDirectory="new-generation"}).NumaCountObservationInterval);
        Assert.Throws<ArgumentOutOfRangeException>(()=>new DatabaseContainerOptions{NumaCountObservationInterval=-1});
    }

    [Theory]
    [InlineData(32)]
    [InlineData(3)]
    [InlineData(0)]
    public async Task AdaptiveNumaCountSamplesOnlyEligibleReadsAndKeepsVisibleRows(int interval){
        var allowed=NumaScanPlacement.AllowedWindowsProcessors();
        if(BitOperations.PopCount((ulong)allowed)<2||CpuScheduler.Shared.Usage.Capacity<2){return;}
        var first=allowed&unchecked((nuint)0-allowed);
        var remaining=allowed&~first;
        var second=remaining&unchecked((nuint)0-remaining);
        await using var fixture=new Fixture(adaptiveNuma:new([first,second]),indexBytes:32<<10,numaObservationInterval:interval);
        await fixture.Seed(128);
        using var context=new Activity("Adaptive NUMA count").Start();
        var order=new List<bool>();
        using var listener=ListenToComparison(context,activity=>order.Add(Assert.IsType<bool>(activity.GetTagItem("scan.numa_candidate"))));
        var decisions=new List<Activity>();
        using var decisionListener=ListenToComparison(context,decisions.Add,"Seamless.NumaCount");
        var observationAfter=interval==0?NumaCountPolicy.ComparisonInterval:interval;
        await using(var read=await fixture.Owner.BeginReadOnlyAsync()){
            var rows=fixture.Left.For(read).Rows;
            for(var i=0;i<observationAfter;i++){Assert.Equal(128,rows.GetLongCount());}
            Assert.Equal(observationAfter,order.Count);
            Assert.DoesNotContain(true,order);
            Assert.Equal(128,rows.GetLongCount());
        }
        Assert.Equal(observationAfter+(interval==0?1:2),order.Count);
        Assert.All(order.SkipLast(1),candidate=>Assert.False(candidate));
        Assert.Equal(interval!=0,order[^1]);
        if(interval==0){Assert.Empty(decisions);}
        else{
            Assert.Equal(2,decisions.Count);
            Assert.Equal("CandidateReady",decisions[0].GetTagItem("numa.count.outcome"));
            var measured=decisions[1];
            Assert.Contains(Assert.IsType<string>(measured.GetTagItem("numa.count.outcome")),
                new[]{"Learning","NoImprovement","InsufficientImprovement"});
            Assert.Equal(fixture.Left.TableId,measured.GetTagItem("numa.count.table_id"));
            Assert.Equal(2,measured.GetTagItem("numa.count.baseline_workers"));
            Assert.InRange(Assert.IsType<int>(measured.GetTagItem("numa.count.candidate_workers")),1,2);
            Assert.True(Assert.IsType<double>(measured.GetTagItem("numa.count.baseline_ms"))>0);
            Assert.True(Assert.IsType<double>(measured.GetTagItem("numa.count.candidate_ms"))>0);
        }
        order.Clear();
        await using(var write=await fixture.Owner.BeginAsync()){
            var table=fixture.Left.For(write);
            Assert.True(table.Remove(1));
            Assert.Equal(127,table.Rows.GetLongCount());
            await write.CommitAsync();
        }
        await using(var read=await fixture.Owner.BeginReadOnlyAsync()){
            Assert.Equal(127,fixture.Left.For(read).Rows.GetLongCount());
        }
        Assert.Equal(new[]{false},order);
    }

    [Theory]
    [InlineData(false,2)]
    [InlineData(true,2)]
    [InlineData(false,1)]
    [InlineData(true,1)]
    public async Task NumaComparisonUsesSameSnapshotInBothOrdersAndAtReducedParallelism(bool candidateFirst,int candidateWorkers){
        var allowed=NumaScanPlacement.AllowedWindowsProcessors();
        if(BitOperations.PopCount((ulong)allowed)<2||CpuScheduler.Shared.Usage.Capacity<2){return;}
        var first=allowed&unchecked((nuint)0-allowed);
        var remaining=allowed&~first;
        var second=remaining&unchecked((nuint)0-remaining);
        await using var fixture=new Fixture(numa:new([first,second]),indexBytes:32<<10);
        await fixture.Seed(128);
        await using var read=await fixture.Owner.BeginReadOnlyAsync();
        using var context=new Activity("Compare NUMA plans").Start();
        var scans=new List<(bool Candidate,int Workers)>();
        using var listener=ListenToComparison(context,activity=>scans.Add((Assert.IsType<bool>(activity.GetTagItem("scan.numa_candidate")),
            Assert.IsType<int>(activity.GetTagItem("scan.workers")))));
        var result=Assert.IsType<NumaScanComparison<ParallelSum>>(fixture.Left.CompareNumaScans(read,new ParallelSum(null),candidateFirst,candidateWorkers));
        Assert.Equal(candidateFirst?new[]{(true,candidateWorkers),(false,2)}:new[]{(false,2),(true,candidateWorkers)},scans);
        Assert.Equal(2,result.Workers);
        Assert.Equal(candidateWorkers,result.CandidateWorkers);
        CheckEqual(result,128);
        Assert.Equal(0,CpuScheduler.Shared.Usage.Outstanding);
    }

    [Fact]
    public async Task NumaComparisonRequiresReadOnlyScopeAndAnAvailableCandidate(){
        await using var fixture=new Fixture(indexBytes:32<<10);
        await fixture.Seed();
        await using(var write=await fixture.Owner.BeginAsync()){
            Assert.Throws<InvalidOperationException>(()=>fixture.Left.CompareNumaScans(write,new ParallelSum(null),false));
        }
        await using var read=await fixture.Owner.BeginReadOnlyAsync();
        var recorded=0;
        using var context=new Activity("No NUMA comparison").Start();
        using var listener=ListenToComparison(context,_=>recorded++);
        Assert.Null(fixture.Left.CompareNumaScans(read,new ParallelSum(null),false));
        Assert.Equal(0,recorded);
    }

    internal static async Task<int> RunNumaComparisonProbeAsync(int measurements){
        if(measurements is <1 or >100){throw new ArgumentOutOfRangeException(nameof(measurements));}
        var placement=NumaScanPlacement.Discover();
        if(placement is null||CpuScheduler.Shared.Usage.Capacity<2){
            Console.WriteLine(JsonSerializer.Serialize(new{status="Unavailable",reason="Two usable NUMA nodes and CPU slots are required."}));
            return 0;
        }
        const int rows=1024;
        await using var fixture=new Fixture(numa:placement,indexBytes:256<<10,queryWorkers:Math.Min(8,CpuScheduler.Shared.Usage.Capacity));
        await fixture.Seed(rows);
        await using var read=await fixture.Owner.BeginReadOnlyAsync();
        var locality=new List<Dictionary<string,object?>>();
        using(var context=new Activity("Observe NUMA locality").Start()){
            using var listener=ListenToComparison(context,activity=>locality.Add(activity.TagObjects.ToDictionary(tag=>tag.Key,tag=>tag.Value)));
            var observed=fixture.Left.CompareNumaScans(read,new ParallelSum(null),false);
            if(observed is null){
                Console.WriteLine(JsonSerializer.Serialize(new{status="Unavailable",reason="The snapshot cannot accommodate two scan workers."}));
                return 0;
            }
            CheckEqual(observed.Value,rows);
        }
        var timings=new List<object>(measurements);
        for(var sample=0;sample<measurements;sample++){
            var candidateFirst=(sample&1)!=0;
            var comparison=fixture.Left.CompareNumaScans(read,new ParallelSum(null),candidateFirst)
                ??throw new InvalidOperationException("The same snapshot no longer supports a paired scan.");
            CheckEqual(comparison,rows);
            timings.Add(new{candidateFirst,comparison.ReadVersion,comparison.Workers,baselineMs=comparison.BaselineElapsed.TotalMilliseconds,
                candidateMs=comparison.CandidateElapsed.TotalMilliseconds});
        }
        Console.WriteLine(JsonSerializer.Serialize(new{status="Measured",rows,locality,timings}));
        return 0;
    }

    private static ActivityListener ListenToComparison(Activity context,Action<Activity> record,string sourceName="Seamless.ParallelScan"){
        var listener=new ActivityListener{
            ShouldListenTo=source=>source.Name==sourceName,
            Sample=(ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllData,
            ActivityStopped=activity=>{if(activity.ParentId==context.Id){record(activity);}}
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static void CheckEqual(NumaScanComparison<ParallelSum> result,int rows){
        Assert.Equal(rows,result.Baseline.Count);
        Assert.Equal(result.Baseline.Count,result.Candidate.Count);
        Assert.Equal(100L*rows,result.Baseline.Value);
        Assert.Equal(result.Baseline.Value,result.Candidate.Value);
    }
}
