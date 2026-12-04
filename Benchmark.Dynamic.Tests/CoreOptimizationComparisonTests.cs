using System.Text.Json;
using Benchmark.Dynamic.Core;
using Xunit;

namespace Benchmark.Dynamic.Tests;

public sealed class CoreOptimizationComparisonTests{
    [Fact]
    public void ReplayUsesTheSavedInputAndOrder(){
        var first=Create(326,OptimizationComparisonSiteKind.FLinq,OptimizationComparisonSiteKind.FLinq);
        var saved=JsonSerializer.Serialize(first);
        var replay=JsonSerializer.Deserialize<OptimizationComparisonCase<int[]>>(saved)!;
        Assert.Equal(saved,JsonSerializer.Serialize(replay));
        Assert.Equal(first.Input,replay.Input);
        Assert.Equal(first.Order,replay.Order);
        Assert.Equal(first.Order,Enumerable.Range(0,5).Select(position=>replay.ConditionAt(-1,position)));
        for(var position=0;position<5;position++){
            var counts=Enumerable.Range(0,10).GroupBy(round=>replay.ConditionAt(round,position));
            Assert.Equal(5,counts.Count());
            Assert.All(counts,group=>Assert.Equal(2,group.Count()));
        }
    }

    [Theory]
    [InlineData(OptimizationComparisonSiteKind.FLinq,OptimizationComparisonSiteKind.FLinq)]
    [InlineData(OptimizationComparisonSiteKind.FLinq,OptimizationComparisonSiteKind.Calibration)]
    [InlineData(OptimizationComparisonSiteKind.Calibration,OptimizationComparisonSiteKind.Calibration)]
    public void BothObservationsBelongToOneExecution(OptimizationComparisonSiteKind first,OptimizationComparisonSiteKind second){
        var comparison=Create(326,first,second);
        var checks=OptimizationComparisonRunner.Run(comparison,comparison.Input,static (left,right)=>left.SequenceEqual(right),
            (rows,condition,executionId,_)=>new(executionId,rows,[
                Observe(comparison.A,condition is OptimizationComparisonCondition.AOnly or OptimizationComparisonCondition.Both),
                Observe(comparison.B,condition is OptimizationComparisonCondition.BOnly or OptimizationComparisonCondition.Both or OptimizationComparisonCondition.Automatic),
            ]));
        Assert.Equal(comparison.Order,checks.Select(check=>check.Condition));
        Assert.Equal(5,checks.Select(check=>check.ExecutionId).Distinct().Count());
        Assert.All(checks,check=>{
            Assert.True(check.ResultsMatch);
            Assert.True(check.RoutesMatch);
            Assert.Equal(new[]{comparison.A.Id,comparison.B.Id},check.Routes.Select(route=>route.SiteId));
            Assert.Equal(first==OptimizationComparisonSiteKind.Calibration?"calibration-reference":null,check.Routes[0].CalibrationId);
            Assert.Equal(second==OptimizationComparisonSiteKind.Calibration?"calibration-reference":null,check.Routes[1].CalibrationId);
        });
    }

    [Fact]
    public void MissingAndFallbackRoutesDoNotBecomeSuccesses(){
        var comparison=Create(463,OptimizationComparisonSiteKind.FLinq,OptimizationComparisonSiteKind.Calibration);
        var checks=OptimizationComparisonRunner.Run(comparison,comparison.Input,static (left,right)=>left.SequenceEqual(right),
            (rows,condition,executionId,_)=>condition switch{
                OptimizationComparisonCondition.AOnly=>new(executionId,[],[],"この組の通常DB入口は未接続"),
                OptimizationComparisonCondition.BOnly=>new(executionId,rows,[Observe(comparison.A,false)]),
                OptimizationComparisonCondition.Automatic=>new(executionId,rows,[Observe(comparison.A,false),
                    Observe(comparison.B,true) with{Executed=comparison.B.Baseline,Reason="ReservationDenied"}]),
                OptimizationComparisonCondition.Both=>new(executionId,rows.Reverse().ToArray(),[Observe(comparison.A,true),Observe(comparison.B,true)]),
                _=>new(executionId,rows,[Observe(comparison.A,false),Observe(comparison.B,false)]),
            });
        Assert.Null(checks[1].ResultsMatch);
        Assert.Null(checks[1].RoutesMatch);
        Assert.NotNull(checks[1].UnavailableReason);
        Assert.True(checks[2].ResultsMatch);
        Assert.False(checks[2].RoutesMatch);
        Assert.False(checks[3].ResultsMatch);
        Assert.True(checks[3].RoutesMatch);
        Assert.True(checks[4].ResultsMatch);
        Assert.False(checks[4].RoutesMatch);
        Assert.Equal("ReservationDenied",checks[4].Routes[1].Reason);
    }

    [Fact]
    public void EvidenceFromAnotherExecutionIsRejected(){
        var comparison=Create(463,OptimizationComparisonSiteKind.FLinq,OptimizationComparisonSiteKind.Calibration);
        Assert.Throws<InvalidDataException>(()=>OptimizationComparisonRunner.Run(comparison,comparison.Input,
            static (left,right)=>left.SequenceEqual(right),static (rows,_,_,_)=>new(Guid.Empty,rows,[])));
    }

    private static OptimizationComparisonCase<int[]> Create(int seed,OptimizationComparisonSiteKind a,OptimizationComparisonSiteKind b)=>
        OptimizationComparisonCase<int[]>.Create("registered-two-sites","test-input-v1",Seed256.FromUInt64((uint)seed),[3,1,3,2],
            new("node-7",a,"baseline-a","changed-a"),new("node-9",b,"baseline-b","changed-b"));

    private static OptimizationComparisonRoute Observe(OptimizationComparisonSite site,bool alternative){
        var route=site.Baseline;
        if(alternative){route=site.Alternative;}
        string? calibrationId=null;
        if(site.Kind==OptimizationComparisonSiteKind.Calibration){calibrationId="calibration-reference";}
        return new(site.Id,route,route,"test-route-observation",CalibrationId:calibrationId);
    }
}
