using Shared.UI.Core;
using Seamless.Management;

namespace Management.Tests;

public sealed class ProgressTimelineTests{
    [Fact]
    public void DifferentUnitsAreWeightedByTime(){
        var stages=new[]{
            new ProgressStage("ファイル",2,2,"files",10,true),
            new ProgressStage("行",25,100,"rows",5,false)
        };
        var snapshot=ProgressTimeline.Calculate(15,ProgressOutcome.Running,stages,true);
        Assert.Equal(15d,snapshot.RemainingSeconds);
        Assert.Equal(30d,snapshot.TotalSeconds);
        Assert.Equal(.5d,snapshot.CompletedFraction);
        Assert.Equal(1d,snapshot.KnownFraction);
        Assert.Equal(1d/3,snapshot.Boundaries[0].Fraction);
    }

    [Fact]
    public void DiscoveryAndUnknownRateInvalidateTheEstimate(){
        var active=new ProgressStage("行",10,100,"rows",5,false);
        Assert.Equal(45d,ProgressTimeline.Calculate(5,ProgressOutcome.Running,[active],true).RemainingSeconds);
        Assert.Null(ProgressTimeline.Calculate(5,ProgressOutcome.Running,[active],false).CompletedFraction);
        Assert.Null(ProgressTimeline.Calculate(5,ProgressOutcome.Running,[active,new("確定",null,null,null,0,false)],true).RemainingSeconds);
        Assert.Equal(65d,ProgressTimeline.Calculate(10,ProgressOutcome.Running,[active with{Completed=20,ElapsedSeconds=10,Total=150}],true).RemainingSeconds);
    }

    [Fact]
    public void AnEstimatedAmountDoesNotCountAsConfirmed(){
        var previous=new ProgressStage("行",100,100,"rows",10,true);
        var next=new ProgressStage("行",null,null,"rows",0,false,EstimatedTotal:200);
        var snapshot=ProgressTimeline.Calculate(10,ProgressOutcome.Running,[previous,next],true);
        Assert.Equal(20d,snapshot.RemainingSeconds);
        Assert.Equal(1d/3,snapshot.KnownFraction);
        Assert.Null(ProgressTimeline.Calculate(10,ProgressOutcome.Running,[previous,next with{Unit="files"}],true).RemainingSeconds);
    }

    [Theory]
    [InlineData(0,0d)]
    [InlineData(12,1d)]
    public void ACountedPlanShowsProgressBeforeItsRunningTimeCanBeEstimated(long done,double fraction){
        var snapshot=ProgressTimeline.Calculate(2,ProgressOutcome.Running,[new("探索",done,12,"ケース",2,false)],true);
        Assert.Equal(1d,snapshot.KnownFraction);
        Assert.Equal(fraction,snapshot.CompletedFraction);
        Assert.Null(snapshot.RemainingSeconds);
    }

    [Theory]
    [InlineData((int)ProgressOutcome.Succeeded,0d)]
    [InlineData((int)ProgressOutcome.Failed,null)]
    [InlineData((int)ProgressOutcome.Cancelled,null)]
    public void TerminalStatesKeepActualTime(int state,double? remaining){
        var outcome=(ProgressOutcome)state;
        var snapshot=ProgressTimeline.Calculate(24,outcome,[],false);
        Assert.Equal(24d,snapshot.ElapsedSeconds);
        Assert.Equal(remaining,snapshot.RemainingSeconds);
        Assert.Equal(outcome==ProgressOutcome.Succeeded?24d:null,snapshot.TotalSeconds);
    }
}
