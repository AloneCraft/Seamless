using Benchmark.Dynamic.Core;
using Xunit;

namespace Benchmark.Dynamic.Tests;

public sealed class CoreCalibrationTests{
    [Fact]
    public void ValidationRunsTheCalibratedRouteAndBothControls(){
        foreach(var result in MembershipCalibrationBenchmark.Run()){
            var first=result.Samples.Where(sample=>sample.Phase=="初回").ToArray();
            Assert.Equal(2,first.Length);
            Assert.All(first,sample=>Assert.Equal(1,sample.Repetitions));
            Assert.Equal(2,first.Select(sample=>sample.Executed).Distinct().Count());
            var training=result.Samples.Where(sample=>sample.Phase=="校正").ToArray();
            double Median(MembershipCalibrationBenchmark.Route route){
                var times=training.Where(sample=>sample.Executed==route).Select(sample=>sample.Milliseconds).Order().ToArray();
                Assert.Equal(6,times.Length);
                return (times[2]+times[3])/2;
            }
            Assert.Equal(MembershipCalibrationBenchmark.Select(Median(MembershipCalibrationBenchmark.Route.Linear),
                Median(MembershipCalibrationBenchmark.Route.Hash)),result.Selected);
            var validation=result.Samples.Where(sample=>sample.Phase=="検証").ToArray();
            Assert.Equal(18,validation.Length);
            Assert.All(validation.Where(sample=>sample.Mode=="Auto"),sample=>Assert.Equal(result.Selected,sample.Executed));
            Assert.Equal(6,validation.Count(sample=>sample.Mode=="Auto"));
            Assert.Equal(6,validation.Count(sample=>sample.Mode=="Linear"&&sample.Executed==MembershipCalibrationBenchmark.Route.Linear));
            Assert.Equal(6,validation.Count(sample=>sample.Mode=="Hash"&&sample.Executed==MembershipCalibrationBenchmark.Route.Hash));
            var verdict=Assert.IsType<MembershipCalibrationVerdict>(result.Performance);
            Assert.NotEqual(verdict.ValidationSeed,verdict.RecheckSeed);
            var alternative=result.Selected==MembershipCalibrationBenchmark.Route.Hash?"Linear":"Hash";
            foreach(var (phase,expected) in new[]{("検証",verdict.ValidationMedianDifferenceMilliseconds),
                ("再検証",verdict.RecheckMedianDifferenceMilliseconds)}){
                var pairs=result.Samples.Where(sample=>sample.Phase==phase).GroupBy(sample=>sample.Iteration).ToArray();
                Assert.Equal(Enumerable.Range(0,6),pairs.Select(pair=>pair.Key).Order());
                var differences=pairs.Select(pair=>{
                    Assert.Equal(3,pair.Count());
                    return pair.Single(s=>s.Mode=="Auto").Milliseconds-pair.Single(s=>s.Mode==alternative).Milliseconds;
                }).Order().ToArray();
                Assert.Equal((differences[2]+differences[3])/2,expected);
            }
        }
    }
}
