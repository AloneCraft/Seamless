using Seamless.Execution;
using Xunit;

using 検証対象=global::Seamless.Execution.ImportedJoinComparison;

namespace Test.Management.校正試験;

public sealed class ImportedJoinComparison{
    [Fact]
    public void FixedCostsApplyOnlyToTheMatchingSnapshotAndPolicy(){
        var 入力=new 取り込み結合校正入力(12,8,1,1,3,2,16384);
        var 方式選択=new 取り込み結合の方式選択入力("fixed-join",null,true,入力,設定版:4);
        var 校正値=new 取り込み結合費用校正(入力,2,1,"fixed",default){VerifiedPreferenceRevision=4};
        Assert.Equal(ImportedJoinLookupRoute.PrimaryKeyCalibrated,検証対象.方式を選択する(校正値,方式選択));
        Assert.Equal(ImportedJoinLookupRoute.HashCalibrated,検証対象.方式を選択する(校正値 with{HashMilliseconds=1},方式選択));
        Assert.Equal(ImportedJoinLookupRoute.HashCalibrated,検証対象.方式を選択する(校正値 with{HashMilliseconds=0.5},方式選択));
        Assert.Equal(ImportedJoinLookupRoute.HashCalibrationMismatch,検証対象.方式を選択する(校正値,方式選択 with{設定版=5}));
        Assert.Equal(ImportedJoinLookupRoute.HashCalibrationMismatch,検証対象.方式を選択する(校正値,方式選択 with{校正入力=null}));
        Assert.Equal(ImportedJoinLookupRoute.HashCalibrationMismatch,検証対象.方式を選択する(校正値,
            方式選択 with{校正入力=入力 with{StoreRevision=4}}));
        Assert.Equal(ImportedJoinLookupRoute.HashCalibrationMismatch,検証対象.方式を選択する(校正値,方式選択 with{主キー探索が可能か=false}));
        Assert.Equal(ImportedJoinLookupRoute.HashPinned,検証対象.方式を選択する(校正値,
            方式選択 with{固定方式=ImportedJoinComparisonMode.Hash}));
    }

    [Fact]
    public void ImportedJoinLookupStagesTreatARepeatedMissingBuildBoundaryAsUnavailable(){
        const string 演算箇所="legacy-join-without-build-end";
        using var 試行=検証対象.比較計測を開始する(演算箇所,ImportedJoinComparisonMode.Hash,校正入力を計測するか:false,探索表構築を計測するか:true);
        Assert.Equal(ImportedJoinLookupRoute.HashComparison,検証対象.実行した経路を記録する(演算箇所,ImportedJoinLookupRoute.HashSwitchDisabled,2));
        Assert.Equal(0,試行.探索表構築の観測.Builds);
        Assert.Equal(ImportedJoinLookupRoute.HashComparison,検証対象.実行した経路を記録する(演算箇所,ImportedJoinLookupRoute.HashSwitchDisabled,2));
        検証対象.RecordLookupBuildComplete(演算箇所);
        Assert.Equal(0,試行.探索表構築の観測.Builds);
        Assert.Equal(2,試行.実行した演算ID);
    }
}
