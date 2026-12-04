using System.Reflection;
using Seamless.Transactions;

namespace Seamless.Execution;

/// <summary>現在の読取取引が捕捉した校正を生成済みの演算へ渡す。</summary>
[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
public readonly struct PlanCalibrationSnapshot{
    private readonly TransactionScope 読取スコープ;
    private readonly Assembly 公開アセンブリ;

    internal PlanCalibrationSnapshot(TransactionScope 読取スコープ,Assembly 公開アセンブリ){
        this.読取スコープ=読取スコープ;
        this.公開アセンブリ=公開アセンブリ;
    }

    public ImportedJoinLookupRoute SelectImportedJoinStrategy(string site,bool typedCompositeEligible,in StrategySelectionInput input){
        if(this.読取スコープ is null||!ReferenceEquals(input.内側入力?.読取スコープ,this.読取スコープ)){
            return ImportedJoinComparison.SelectRoute(site,null,false);
        }
        var 専用校正=ImportedJoinComparison.専用校正を取得する(site,this.読取スコープ,this.公開アセンブリ);
        var 校正=専用校正??this.読取スコープ.取り込み結合校正を取得する(site,this.公開アセンブリ);
        var 校正入力=校正 is not null||ImportedJoinComparison.校正入力を取得するか(site)
            ?input.結合の校正入力を取得する(this.読取スコープ):null;
        ImportedJoinComparison.校正入力を記録する(site,校正入力,this.読取スコープ,this.公開アセンブリ,in input);
        var 固定方式=専用校正 is null?this.読取スコープ.取り込み結合の固定方式を取得する(site,this.公開アセンブリ):null;
        var 校正設定=固定方式 is null&&校正 is not null&&校正入力==校正.Input&&
            (校正.VerifiedPreferenceRevision is not null||typedCompositeEligible&&校正.TypedComposite is not null)
            ?this.読取スコープ.取り込み結合の校正設定:default;
        var 選択入力=new 取り込み結合の方式選択入力(site,固定方式,input.主キー探索を使えるか,校正入力,
            typedCompositeEligible,校正設定.許容遅延率,校正設定.設定版);
        return ImportedJoinComparison.方式を選択する(校正,in 選択入力);
    }
}
