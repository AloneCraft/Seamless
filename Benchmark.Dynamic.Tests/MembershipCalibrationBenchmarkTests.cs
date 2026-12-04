using Benchmark.Dynamic.Core;
using Xunit;

using 検証対象=global::Benchmark.Dynamic.Core.MembershipCalibrationBenchmark;

namespace Benchmark.Dynamic.Tests.校正試験;

public sealed class MembershipCalibrationBenchmark{
    [Theory]
    [InlineData(1,2,検証対象.Route.Linear)]
    [InlineData(2,1,検証対象.Route.Hash)]
    [InlineData(1,1,検証対象.Route.Linear)]
    public void ChoosesByMeasuredCost(double linear,double hash,検証対象.Route expected){
        Assert.Equal(expected,検証対象.Select(linear,hash));
    }

    [Fact]public void ReplayUsesSavedValuesAndTrainingCosts(){
        var 費用一覧=new List<検証対象.Sample>();
        foreach(var 経路 in new[]{検証対象.Route.Linear,検証対象.Route.Hash}){
            for(var 試行番号=0;試行番号<6;試行番号++){費用一覧.Add(new("校正",経路.ToString(),経路,試行番号,1,経路==検証対象.Route.Hash?1:2,0));}
        }
        var 保存済み設定=new 検証対象.Result(4,1,3,検証対象.Route.Hash,費用一覧){
            Performance=new(456,789,1,1),FailureInputs=[new(123,[9,8,7,6],[6]),new(456,[7,2,7,7],[7]),new(789,[3,3,3,3],[5])]
        };
        var 結果=検証対象.Replay(保存済み設定);
        Assert.Equal(3,結果.OutputRows);
        Assert.Equal(保存済み設定.Selected,結果.Selected);
        Assert.Equal(費用一覧,結果.Samples.Where(試行の項目=>試行の項目.Phase=="校正"));
        Assert.Equal(12,結果.Samples.Count(試行の項目=>試行の項目.Mode=="Auto"&&試行の項目.Executed==保存済み設定.Selected));
        Assert.Throws<InvalidDataException>(()=>検証対象.Replay(保存済み設定 with{Selected=検証対象.Route.Linear}));
    }
}
