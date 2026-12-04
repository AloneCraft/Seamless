using Seamless.Execution;
using Xunit;

using 検証対象=global::Seamless.Execution.NumaCountPolicy;

namespace Seamless.Core.Tests.Execution.校正試験;

public sealed class NumaCountPolicy{
    [Fact]
    public void NumaCountPolicyAdoptsOnlyRepeatedWinsAndRevertsOnRegression(){
        var 適用方針=new 検証対象();
        var 入力形状=new 検証対象.Shape(10,64,8,2);
        var 基準方式=TimeSpan.FromMilliseconds(10);
        var 短い計測時間=TimeSpan.FromMilliseconds(8);
        for(var 試行番号=0;試行番号<検証対象.ComparisonInterval;試行番号++){
            Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(入力形状,idle:false).Plan);
        }
        for(var 試行番号=0;試行番号<3;試行番号++){
            var 試行=NextTrial(適用方針,入力形状,検証対象.Plan.Baseline);
            Assert.Equal(試行番号%2!=0,試行.CandidateFirst);
            Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(入力形状,idle:true).Plan);
            var 判断=適用方針.Observe(試行,true,基準方式,短い計測時間);
            Assert.Equal(試行番号==2?検証対象.Outcome.Adopted:検証対象.Outcome.Learning,判断.Outcome);
            Assert.Equal(試行番号+1,判断.Wins);
            Assert.False(判断.Reverted);
        }
        var 再評価=NextTrial(適用方針,入力形状,検証対象.Plan.Candidate);
        var 復帰した結果=適用方針.Observe(再評価,true,基準方式,基準方式);
        Assert.Equal(検証対象.Outcome.NoImprovement,復帰した結果.Outcome);
        Assert.True(復帰した結果.Reverted);
        var 失効した試行=NextTrial(適用方針,入力形状,検証対象.Plan.Baseline);
        var 変更後=入力形状 with{TableVersion=11,LogHead=4096};
        Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(変更後,idle:true).Plan);
        Assert.Equal(検証対象.Outcome.Stale,適用方針.Observe(失効した試行,true,基準方式,短い計測時間).Outcome);
        適用方針.Reject(失効した試行);
        for(var 試行番号=1;試行番号<検証対象.ComparisonInterval-1;試行番号++){
            Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(変更後,idle:true).Plan);
        }
        var 入力元=適用方針.Select(変更後,idle:true);
        Assert.Equal(検証対象.Plan.ObserveSource,入力元.Plan);
        適用方針.ObserveSource(入力元,[1,2]);
        var 不一致=適用方針.Select(変更後,idle:true);
        Assert.Equal(検証対象.Plan.Compare,不一致.Plan);
        Assert.Equal(検証対象.Outcome.ResultMismatch,適用方針.Observe(不一致,false,基準方式,短い計測時間).Outcome);
        Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(変更後,idle:true).Plan);
    }

    [Fact]
    public void NumaCountPolicyDoesNotCompareDisksAndRechecksAfterLogEviction(){
        var 適用方針=new 検証対象();
        var 入力形状=new 検証対象.Shape(10,64,8,2);
        for(var 試行番号=1;試行番号<検証対象.ComparisonInterval;試行番号++){
            Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(入力形状,idle:true).Plan);
        }
        var 入力元=適用方針.Select(入力形状,idle:true);
        Assert.Equal(検証対象.Plan.ObserveSource,入力元.Plan);
        適用方針.ObserveSource(入力元,null);
        for(var 試行番号=1;試行番号<検証対象.ComparisonInterval;試行番号++){
            Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(入力形状,idle:true).Plan);
        }
        入力元=適用方針.Select(入力形状,idle:true);
        Assert.Equal(検証対象.Plan.ObserveSource,入力元.Plan);
        適用方針.ObserveSource(入力元,[1,2]);
        Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(入力形状 with{LogHead=4096},idle:true).Plan);
    }

    [Fact]
    public void NumaCountPolicyReportsTheMeasurementForTheAdoptedShapeOnly(){
        var 適用方針=new 検証対象();
        var 入力形状=new 検証対象.Shape(10,64,8,2);
        var 基準方式=TimeSpan.FromMilliseconds(10);
        var 候補=TimeSpan.FromMilliseconds(8);
        for(var 標本=0;標本<3;標本++){
            適用方針.Observe(NextTrial(適用方針,入力形状,検証対象.Plan.Baseline),true,基準方式,候補);
        }
        var 採用済みか=適用方針.Select(入力形状,idle:true);
        Assert.Equal(検証対象.Plan.Candidate,採用済みか.Plan);
        Assert.Equal(new 検証対象.Calibration(基準方式,候補),採用済みか.Calibration);
        var 変更後=適用方針.Select(入力形状 with{LogHead=128},idle:true);
        Assert.Equal(検証対象.Plan.Baseline,変更後.Plan);
        Assert.Null(変更後.Calibration);
    }

    [Fact]
    public void NumaCountPolicyDoesNotTransferWinsToDifferentCpuMasks(){
        var 適用方針=new 検証対象();
        var 入力形状=new 検証対象.Shape(10,64,8,2);
        var 基準方式=TimeSpan.FromMilliseconds(10);
        var 短い計測時間=TimeSpan.FromMilliseconds(8);
        for(var 試行番号=0;試行番号<3;試行番号++){
            var 試行=NextTrial(適用方針,入力形状,検証対象.Plan.Baseline);
            Assert.Equal(new nuint[]{1,2},試行.Masks);
            適用方針.Observe(試行,true,基準方式,短い計測時間);
        }
        var 変更後=NextTrial(適用方針,入力形状,検証対象.Plan.Candidate,[2,2]);
        Assert.Equal(new nuint[]{2,2},変更後.Masks);
        適用方針.Observe(変更後,true,基準方式,短い計測時間);
        Assert.Equal(検証対象.Plan.Baseline,適用方針.Select(入力形状,idle:true).Plan);
    }

    [Fact]
    public void NumaCountPolicyTriesFullWidthWhenReducedWidthDoesNotImproveEnough(){
        var 適用方針=new 検証対象();
        var 入力形状=new 検証対象.Shape(10,64,8,2);
        var 基準方式=TimeSpan.FromMilliseconds(10);
        var 縮小幅=NextTrial(適用方針,入力形状,検証対象.Plan.Baseline,[1],preferReduced:true);
        適用方針.Observe(縮小幅,true,基準方式,TimeSpan.FromMilliseconds(9.5));
        for(var 標本=0;標本<3;標本++){
            var 全幅=NextTrial(適用方針,入力形状,検証対象.Plan.Baseline,preferReduced:false);
            適用方針.Observe(全幅,true,基準方式,TimeSpan.FromMilliseconds(8));
        }
        var 再評価=NextTrial(適用方針,入力形状,検証対象.Plan.Candidate,preferReduced:false);
        適用方針.Observe(再評価,true,基準方式,基準方式);
        NextTrial(適用方針,入力形状,検証対象.Plan.Baseline,[1],preferReduced:true);
    }

    private static 検証対象.Choice NextTrial(検証対象 policy,検証対象.Shape shape,検証対象.Plan usual,
        nuint[]? masks=null,bool? preferReduced=null){
        for(var 試行番号=1;試行番号<検証対象.ComparisonInterval;試行番号++){
            Assert.Equal(usual,policy.Select(shape,idle:true).Plan);
        }
        var 入力元=policy.Select(shape,idle:true);
        Assert.Equal(検証対象.Plan.ObserveSource,入力元.Plan);
        if(preferReduced is{} 期待結果){Assert.Equal(期待結果,入力元.PreferReduced);}
        policy.ObserveSource(入力元,masks??[1,2]);
        var 結果=policy.Select(shape,idle:true);
        Assert.Equal(検証対象.Plan.Compare,結果.Plan);
        return 結果;
    }
}
