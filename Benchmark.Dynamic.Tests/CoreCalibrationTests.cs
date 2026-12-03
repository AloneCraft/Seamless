using Benchmark.Dynamic.Core;
using Xunit;

namespace Benchmark.Dynamic.Tests;

public sealed class CoreCalibrationTests{
    [Theory]
    [InlineData(1,2,MembershipCalibrationBenchmark.Route.Linear)]
    [InlineData(2,1,MembershipCalibrationBenchmark.Route.Hash)]
    [InlineData(1,1,MembershipCalibrationBenchmark.Route.Linear)]
    public void ChoosesByMeasuredCost(double linear,double hash,MembershipCalibrationBenchmark.Route expected){
        Assert.Equal(expected,MembershipCalibrationBenchmark.Select(linear,hash));
    }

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

    [Theory]
    [InlineData(2,1,true)]
    [InlineData(-2,1,false)]
    [InlineData(2,0,false)]
    [InlineData(0,2,false)]
    public void PerformanceFailsOnlyWhenBothSeedsLose(double first,double second,bool failed){
        Assert.Equal(failed,new MembershipCalibrationVerdict(456,789,first,second).Failed);
    }

    [Fact]public void ReplayUsesSavedValuesAndTrainingCosts(){
        var costs=new List<MembershipCalibrationBenchmark.Sample>();
        foreach(var route in new[]{MembershipCalibrationBenchmark.Route.Linear,MembershipCalibrationBenchmark.Route.Hash}){
            for(var i=0;i<6;i++){costs.Add(new("校正",route.ToString(),route,i,1,route==MembershipCalibrationBenchmark.Route.Hash?1:2,0));}
        }
        var saved=new MembershipCalibrationBenchmark.Result(4,1,3,MembershipCalibrationBenchmark.Route.Hash,costs){
            Performance=new(456,789,1,1),FailureInputs=[new(123,[9,8,7,6],[6]),new(456,[7,2,7,7],[7]),new(789,[3,3,3,3],[5])]
        };
        var result=MembershipCalibrationBenchmark.Replay(saved);
        Assert.Equal(3,result.OutputRows);
        Assert.Equal(saved.Selected,result.Selected);
        Assert.Equal(costs,result.Samples.Where(s=>s.Phase=="校正"));
        Assert.Equal(12,result.Samples.Count(s=>s.Mode=="Auto"&&s.Executed==saved.Selected));
        Assert.Throws<InvalidDataException>(()=>MembershipCalibrationBenchmark.Replay(saved with{Selected=MembershipCalibrationBenchmark.Route.Linear}));
    }
}
