namespace Benchmark.Dynamic.Core;

public sealed record MembershipCalibrationVerdict(int ValidationSeed,int RecheckSeed,
    double ValidationMedianDifferenceMilliseconds,double RecheckMedianDifferenceMilliseconds){
    public bool Failed=>this.ValidationMedianDifferenceMilliseconds>0&&this.RecheckMedianDifferenceMilliseconds>0;

    internal static MembershipCalibrationVerdict 試行から採否を判定する(MembershipCalibrationBenchmark.Route 選択方式,
        IReadOnlyList<MembershipCalibrationBenchmark.Sample> 試行一覧,int 検証シード,int 再検証シード){
        if(検証シード==再検証シード){throw new ArgumentException("再測定には異なるシードが必要です。");}
        var 対照方式=選択方式==MembershipCalibrationBenchmark.Route.Linear?
            MembershipCalibrationBenchmark.Route.Hash:MembershipCalibrationBenchmark.Route.Linear;
        return new(検証シード,再検証シード,時間差の中央値を求める("検証"),時間差の中央値を求める("再検証"));

        double 時間差の中央値を求める(string 計測段階){
            var 自動選択時間=時間一覧を取得する("Auto",選択方式);
            var 固定方式時間=時間一覧を取得する(対照方式.ToString(),対照方式);
            var 時間差一覧=自動選択時間.Zip(固定方式時間,(最初の値,次の値)=>最初の値-次の値).Order().ToArray();
            return (時間差一覧[2]+時間差一覧[3])/2;

            double[] 時間一覧を取得する(string 方式,MembershipCalibrationBenchmark.Route 期待経路){
                var 対象試行=試行一覧.Where(比較する試行の項目=>比較する試行の項目.Phase==計測段階&&比較する試行の項目.Mode==方式).OrderBy(比較する試行の項目=>比較する試行の項目.Iteration).ToArray();
                if(対象試行.Length!=6||対象試行.Where((試行の項目,試行番号)=>試行の項目.Iteration!=試行番号||試行の項目.Executed!=期待経路||
                    !double.IsFinite(試行の項目.Milliseconds)||試行の項目.Milliseconds<=0).Any()){
                    throw new InvalidDataException("性能判定には実行経路の一致する6組の試行が必要です。");
                }
                return 対象試行.Select(比較する試行の項目=>比較する試行の項目.Milliseconds).ToArray();
            }
        }
    }
}
