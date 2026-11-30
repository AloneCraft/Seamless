using Seamless.Management;

namespace Management.Tests;

public sealed class MeasuredCpuProximityTests{
    [Fact]
    public void UsesOnlyObservedDirectionAndIsIndependentOfIdAndInputOrder(){
        var a=Sample("opaque","socket-looking-label",10,12);
        var b=Sample("opaque","unknown",15,19);
        Assert.Equal(new("opaque","socket-looking-label",2),Assert.Single(MeasuredCpuProximity.Infer([b,a])));
        Assert.Equal(new("z","x",2),Assert.Single(MeasuredCpuProximity.Infer([
            a with{SourceProcessor="z",DestinationProcessor="x"},b with{SourceProcessor="z",DestinationProcessor="a"}])));
    }

    [Fact]
    public void OverlapMissingOrProvisionalWindowsCannotEstablishAWinner(){
        var a=Sample("a","b",10,15);
        var b=Sample("a","c",15,18);
        Assert.Empty(MeasuredCpuProximity.Infer([a,b]));
        var fast=Sample("a","b",5,7);
        var later=fast with{ObservedAt=fast.ObservedAt.AddMinutes(1),LatencyWindow=fast.LatencyWindow! with{Provisional=true}};
        Assert.Empty(MeasuredCpuProximity.Infer([later,fast,b]));
        Assert.Empty(MeasuredCpuProximity.Infer([fast,b with{LatencyWindow=null}]));
    }
    private static PhysicalCoreMeasurement Sample(string source,string destination,double low,double high)=>
        new(source,destination,(low+high)/2,0,DateTimeOffset.UnixEpoch,
            new(DateTimeOffset.UnixEpoch,5,160,0,2,5){MinimumBatchNanoseconds=low,MaximumBatchNanoseconds=high});
}
