using Benchmark.Dynamic.Core;
using Xunit;

using 検証対象=global::Benchmark.Dynamic.Core.MembershipCalibrationVerdict;

namespace Benchmark.Dynamic.Tests.校正試験;

public sealed class MembershipCalibrationVerdict{
    [Theory]
    [InlineData(2,1,true)]
    [InlineData(-2,1,false)]
    [InlineData(2,0,false)]
    [InlineData(0,2,false)]
    public void PerformanceFailsOnlyWhenBothSeedsLose(double first,double second,bool failed){
        Assert.Equal(failed,new 検証対象(456,789,first,second).Failed);
    }
}
