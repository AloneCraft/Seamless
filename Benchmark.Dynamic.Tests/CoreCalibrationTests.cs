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
            var validation=result.Samples.Where(sample=>sample.Phase=="検証").ToArray();
            Assert.Equal(18,validation.Length);
            Assert.All(validation.Where(sample=>sample.Mode=="Auto"),sample=>Assert.Equal(result.Selected,sample.Executed));
            Assert.Equal(6,validation.Count(sample=>sample.Mode=="Auto"));
            Assert.Equal(6,validation.Count(sample=>sample.Mode=="Linear"&&sample.Executed==MembershipCalibrationBenchmark.Route.Linear));
            Assert.Equal(6,validation.Count(sample=>sample.Mode=="Hash"&&sample.Executed==MembershipCalibrationBenchmark.Route.Hash));
        }
    }
}
