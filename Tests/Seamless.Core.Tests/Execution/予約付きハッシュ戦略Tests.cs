using Seamless.Execution;
using Xunit;

using 検証対象=global::Seamless.Execution.予約付きハッシュ戦略;

namespace Seamless.Core.Tests.Execution.校正試験;

public sealed class 予約付きハッシュ戦略{
    [Theory]
    [InlineData(10,10,10,32,64,0,ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated)]
    [InlineData(12,10,8,32,64,25,ImportedJoinLookupRoute.PrimaryKeyTypedCalibrated)]
    [InlineData(12,10,8,32,64,24.99,ImportedJoinLookupRoute.HashReservedTypedCalibrated)]
    [InlineData(10,20,8,64,64,0,ImportedJoinLookupRoute.HashReservedTypedCalibrated)]
    [InlineData(10,20,10,64,64,0,ImportedJoinLookupRoute.HashCalibrated)]
    [InlineData(10,20,10,32,64,0,ImportedJoinLookupRoute.HashReservedTypedCalibrated)]
    [InlineData(8,20,10,32,64,25,ImportedJoinLookupRoute.HashReservedTypedCalibrated)]
    [InlineData(8,20,10,32,64,24.99,ImportedJoinLookupRoute.HashCalibrated)]
    [InlineData(8,20,10,64,64,25,ImportedJoinLookupRoute.HashCalibrated)]
    public void 方式を選択する(double 通常ハッシュ,double 主キー探索,double 予約付きハッシュ,long 予約量,long 通常量,double 許容遅延率,
        ImportedJoinLookupRoute 期待値){
        var 校正=new 取り込み結合費用校正(default,通常ハッシュ,主キー探索,"fixed",default);
        var 複合キー校正=new 型付き複合キー結合費用校正(予約付きハッシュ,予約量,通常量);
        Assert.Equal(期待値,検証対象.方式を選択する(校正,複合キー校正,許容遅延率));
    }

    [Theory]
    [InlineData(1,1,1,1,1,true)]
    [InlineData(0,1,1,1,1,false)]
    [InlineData(1,double.PositiveInfinity,1,1,1,false)]
    [InlineData(1,1,double.NaN,1,1,false)]
    [InlineData(1,1,1,0,1,false)]
    [InlineData(1,1,1,1,-1,false)]
    public void 校正を使用できるか(double 通常ハッシュ,double 主キー探索,double 予約付きハッシュ,long 予約量,long 通常量,bool 期待値){
        var 校正=new 取り込み結合費用校正(default,通常ハッシュ,主キー探索,"fixed",default);
        var 複合キー校正=new 型付き複合キー結合費用校正(予約付きハッシュ,予約量,通常量);
        Assert.Equal(期待値,検証対象.校正を使用できるか(校正,複合キー校正));
    }
}
