namespace Benchmark.Dynamic.Core;

public sealed record MembershipCalibrationVerdict(int ValidationSeed,int RecheckSeed,
    double ValidationMedianDifferenceMilliseconds,double RecheckMedianDifferenceMilliseconds){
    public bool Failed=>this.ValidationMedianDifferenceMilliseconds>0&&this.RecheckMedianDifferenceMilliseconds>0;

    internal static MembershipCalibrationVerdict FromSamples(MembershipCalibrationBenchmark.Route selected,
        IReadOnlyList<MembershipCalibrationBenchmark.Sample> samples,int validationSeed,int recheckSeed){
        if(validationSeed==recheckSeed){throw new ArgumentException("再測定には異なるシードが必要です。");}
        var alternative=selected==MembershipCalibrationBenchmark.Route.Linear?
            MembershipCalibrationBenchmark.Route.Hash:MembershipCalibrationBenchmark.Route.Linear;
        return new(validationSeed,recheckSeed,MedianDifference("検証"),MedianDifference("再検証"));

        double MedianDifference(string phase){
            var automatic=Times("Auto",selected);
            var fixedRoute=Times(alternative.ToString(),alternative);
            var differences=automatic.Zip(fixedRoute,(a,b)=>a-b).Order().ToArray();
            return (differences[2]+differences[3])/2;

            double[] Times(string mode,MembershipCalibrationBenchmark.Route expected){
                var trials=samples.Where(s=>s.Phase==phase&&s.Mode==mode).OrderBy(s=>s.Iteration).ToArray();
                if(trials.Length!=6||trials.Where((s,i)=>s.Iteration!=i||s.Executed!=expected||
                    !double.IsFinite(s.Milliseconds)||s.Milliseconds<=0).Any()){
                    throw new InvalidDataException("性能判定には実行経路の一致する6組の試行が必要です。");
                }
                return trials.Select(s=>s.Milliseconds).ToArray();
            }
        }
    }
}
