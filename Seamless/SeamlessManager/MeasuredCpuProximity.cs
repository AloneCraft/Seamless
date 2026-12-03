namespace Seamless.Management;

internal static class MeasuredCpuProximity{
    internal sealed record Candidate(string Source,string Destination,int ComparedPeers);

    // 同じ起点から観測した最新の安定窓だけを比較する。RTTから物理接続や逆方向の値を補わない。
    internal static Candidate[] Infer(IEnumerable<PhysicalCoreMeasurement> observations){
        var candidates=new List<Candidate>();
        var latest=observations.Where(sample=>!sample.DeferredForHostLoad&&sample.SourceProcessor!=sample.DestinationProcessor)
            .GroupBy(sample=>(sample.SourceProcessor,sample.DestinationProcessor))
            .Select(group=>group.MaxBy(sample=>sample.ObservedAt)!);
        foreach(var source in latest.GroupBy(sample=>sample.SourceProcessor).OrderBy(group=>group.Key,StringComparer.Ordinal)){
            var peers=source.Where(sample=>sample.LatencyWindow is {Provisional:false,MinimumBatchNanoseconds:double low,MaximumBatchNanoseconds:double high}
                &&double.IsFinite(high)&&low>0&&low<=sample.RoundTripNanoseconds&&sample.RoundTripNanoseconds<=high)
                .OrderBy(sample=>sample.LatencyWindow!.MinimumBatchNanoseconds).ToArray();
            if(peers.Length>=2&&peers[0].LatencyWindow!.MaximumBatchNanoseconds<peers[1].LatencyWindow!.MinimumBatchNanoseconds){
                candidates.Add(new(source.Key,peers[0].DestinationProcessor,peers.Length));
            }
        }
        return candidates.ToArray();
    }
}
