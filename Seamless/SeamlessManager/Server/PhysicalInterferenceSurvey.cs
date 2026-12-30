using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed class PhysicalInterferenceSurvey{
    private const int InitialComparisons=84;
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private readonly string path;
    private readonly string[] cpus;
    private readonly PhysicalInterferenceRoute[] routes;
    private readonly List<PhysicalInterferenceSample> samples;
    private readonly List<PhysicalInterferenceCpuProfile> profiles;
    private readonly List<FrozenPrediction> predictions;

    private sealed record FrozenPrediction(PhysicalInterferenceRoute Route,PhysicalInterferenceRoute Concurrent,int OfferedLoadPercent,double? BandwidthLoss);
    private sealed record Saved(List<PhysicalInterferenceSample> Samples,List<PhysicalInterferenceCpuProfile> Profiles,List<FrozenPrediction>? Predictions);

    internal PhysicalInterferenceSurvey(string root,string fingerprint,string[] cpus){
        this.cpus=cpus;
        this.routes=[..Rounds(cpus).SelectMany(round=>round).SelectMany(route=>new[]{route,new PhysicalInterferenceRoute(route.Destination,route.Source)})];
        var identity=System.Text.Encoding.UTF8.GetBytes("v2|"+fingerprint+"|"+string.Join(';',cpus));
        this.path=Path.Combine(root,"physical-interference",Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(identity))+".json");
        using var stream=File.Exists(this.path)?File.OpenRead(this.path):null;
        var saved=stream is null?null:JsonSerializer.Deserialize<Saved>(stream,Json);
        this.samples=saved?.Samples??[];
        this.profiles=saved?.Profiles??[];
        this.predictions=saved?.Predictions??[];
    }

    internal static IEnumerable<PhysicalInterferenceRoute[]> Rounds(string[] cpus){
        var circle=cpus.Cast<string?>().ToList();
        if(circle.Count%2!=0){circle.Add(null);}
        for(var round=1;round<circle.Count;round++){
            yield return [..Enumerable.Range(0,circle.Count/2)
                .Select(i=>(Source:circle[i],Destination:circle[^(i+1)]))
                .Where(pair=>pair.Source is not null&&pair.Destination is not null)
                .Select(pair=>new PhysicalInterferenceRoute(pair.Source!,pair.Destination!))];
            var last=circle[^1];
            circle.RemoveAt(circle.Count-1);
            circle.Insert(1,last);
        }
    }

    internal PhysicalInterferenceReport Run(PhysicalInterferenceRequest request,double? load,CancellationToken token){
        var baseline=this.samples.Where(sample=>sample.Comparison is null).Select(sample=>sample.Route).ToHashSet();
        var initialCount=this.samples.Count;
        var initialProfiles=this.profiles.Count;
        var comparisons=this.samples.Where(sample=>sample.Concurrent is not null).Select(sample=>Case(sample.Route,sample.Concurrent!)).ToHashSet();
        var attemptedRoutes=new HashSet<PhysicalInterferenceRoute>();
        var attemptedComparisons=new HashSet<(PhysicalInterferenceRoute First,PhysicalInterferenceRoute Second)>();
        var state=request.Steps>0?"計測済み":"保存済み";
        try{
        for(var step=0;step<request.Steps;step++){
            token.ThrowIfCancellationRequested();
            if(load is not {} percent||PhysicalCoreProbe.IsBusy(percent)){state="低負荷待ち";break;}
            var unprofiled=this.cpus.FirstOrDefault(cpu=>this.profiles.All(profile=>profile.Processor!=cpu));
            if(unprofiled is not null){
                this.profiles.Add(PhysicalCoreProbe.ProfileCpu(unprofiled,token));
                continue;
            }
            var route=this.routes.FirstOrDefault(route=>!baseline.Contains(route)&&!attemptedRoutes.Contains(route));
            if(route is not null){
                attemptedRoutes.Add(route);
                var result=PhysicalCoreProbe.MeasureInterference([route],percent,100,token);
                if(!result.All(Valid)){state="試料不足";continue;}
                this.samples.AddRange(result);
                baseline.Add(route);
                continue;
            }
            if(baseline.Count<this.routes.Length){break;}
            var candidates=this.Candidates().Distinct().ToArray();
            var selected=candidates.Take(InitialComparisons).Where(Available).Take(1).ToArray();
            var validation=selected.Length==0;
            if(validation){
                var trainingQuartets=candidates.Select(Quartet).ToHashSet();
                var validations=this.samples.Where(sample=>sample.Validation).Select(sample=>sample.Comparison).Distinct().Count();
                if(validations<32){
                    var order=this.cpus.ToArray();
                    new Random(91731).Shuffle(order.AsSpan());
                    selected=PhysicalCoreProbe.PairSmokeCases(order.Length).Select(pair=>Case(new(order[pair.A],order[pair.B]),new(order[pair.C],order[pair.D])))
                        .Where(pair=>!trainingQuartets.Contains(Quartet(pair))&&Available(pair)).Take(1).ToArray();
                }
                if(selected.Length==0){
                    validation=false;
                    selected=candidates.Skip(InitialComparisons).Where(Available).Take(1).ToArray();
                }
            }
            if(selected.Length==0){
                state=attemptedComparisons.Any(pair=>!comparisons.Contains(pair))?"試料不足":"探索完了";
                break;
            }
            var pair=selected[0];
            attemptedComparisons.Add(pair);
            var batch=new List<PhysicalInterferenceSample>();
            var forecasts=new List<FrozenPrediction>();
            var comparison=Guid.NewGuid();
            foreach(var offeredLoad in new[]{50,100}){
                if(validation){
                    RememberPrediction(pair.First,pair.Second,offeredLoad);
                    RememberPrediction(pair.Second,pair.First,offeredLoad);
                }
                for(var repeat=0;repeat<3;repeat++){
                    PhysicalInterferenceRoute[][] conditions=[[pair.First],[pair.Second],[pair.First,pair.Second]];
                    foreach(var condition in conditions.Skip(repeat).Concat(conditions.Take(repeat))){
                        batch.AddRange(PhysicalCoreProbe.MeasureInterference(condition,percent,offeredLoad,token)
                            .Select(sample=>sample with{Comparison=comparison,Repetition=repeat,Validation=validation}));
                    }
                }
            }
            if(!batch.All(Valid)){state="試料不足";continue;}
            this.samples.AddRange(batch);
            this.predictions.AddRange(forecasts);
            comparisons.Add(pair);

            void RememberPrediction(PhysicalInterferenceRoute measured,PhysicalInterferenceRoute other,int offeredLoad){
                var result=this.Estimates(new(0,measured.Source,measured.Destination,offeredLoad),baseline.Count,comparisons.Count,state);
                var predicted=result.Estimates.FirstOrDefault(estimate=>estimate.Concurrent==other);
                forecasts.Add(new(measured,other,offeredLoad,predicted?.BandwidthLoss));
            }
        }
        }finally{
        if(this.samples.Count!=initialCount||this.profiles.Count!=initialProfiles){this.Save();}
        }
        return this.Estimates(request,baseline.Count,comparisons.Count,state);

        bool Available((PhysicalInterferenceRoute First,PhysicalInterferenceRoute Second) pair)=>
            !comparisons.Contains(pair)&&!attemptedComparisons.Contains(pair);
    }

    private static bool Valid(PhysicalInterferenceSample sample)=>sample.TransferredBytes>=16*1024&&sample.Milliseconds is >0 and <=25&&sample.Latency>0;

    private IEnumerable<(PhysicalInterferenceRoute First,PhysicalInterferenceRoute Second)> Candidates(){
        var random=new Random(20261127);
        var ranked=this.samples.Where(s=>s.Comparison is null)
            .GroupBy(s=>s.Route).ToDictionary(group=>group.Key,group=>Median(group.Select(s=>s.Bandwidth)));
        var sweeps=(int)Math.Ceiling((double)InitialComparisons/Math.Max(1,this.cpus.Length/4*3));
        for(var sweep=0;sweep<sweeps;sweep++){
            var order=this.cpus.ToArray();
            random.Shuffle(order.AsSpan());
            if(sweep%3==1){order=[..order.OrderBy(cpu=>Median(ranked.Where(pair=>pair.Key.Source==cpu).Select(pair=>pair.Value)))];}
            if(sweep%3==2){order=[..order.OrderBy(cpu=>Median(ranked.Where(pair=>pair.Key.Source==cpu).Select(pair=>pair.Value)))
                .Select((cpu,index)=>(cpu,index)).OrderBy(item=>Math.Min(item.index,order.Length-1-item.index)).Select(item=>item.cpu)];}
            foreach(var group in order.Chunk(4).Where(group=>group.Length==4)){
                foreach(var (a,b,c,d) in PhysicalCoreProbe.PairSmokeCases(4)){
                    yield return Case(new(group[a],group[b]),new(group[c],group[d]));
                }
            }
        }
        // Compare exhaustive groups selected from different points of the measured performance distribution.
        if(this.cpus.Length>=8){
            var signatures=this.profiles.ToDictionary(profile=>profile.Processor);
            var order=this.cpus.OrderBy(cpu=>signatures[cpu].OperationsPerSecond)
                .ThenBy(cpu=>signatures[cpu].LargeSetNanoseconds/signatures[cpu].SmallSetNanoseconds)
                .ThenBy(cpu=>Median(ranked.Where(pair=>pair.Key.Source==cpu).Select(pair=>pair.Value)))
                .ThenBy(cpu=>cpu,StringComparer.Ordinal).ToArray();
            foreach(var group in order.Chunk(8).Select(group=>group.Length==8?group:order.TakeLast(8).ToArray())
                .Prepend([..order.Take(4),..order.TakeLast(4)])){
                foreach(var (a,b,c,d) in PhysicalCoreProbe.PairSmokeCases(8)){
                    yield return Case(new(group[a],group[b]),new(group[c],group[d]));
                }
            }
        }
    }

    private PhysicalInterferenceReport Estimates(PhysicalInterferenceRequest request,int baselines,int comparisons,string state){
        var baseline=this.samples.Where(s=>s.Comparison is null).GroupBy(s=>(s.Route,s.OfferedLoadPercent))
            .ToDictionary(group=>group.Key,group=>(Bandwidth:Median(group.Select(s=>s.Bandwidth)),Latency:Median(group.Select(s=>s.Latency))));
        var standalone=this.samples.Where(s=>s.Concurrent is null&&s.Comparison is not null)
            .ToDictionary(s=>(s.Route,s.Comparison,s.OfferedLoadPercent,s.Repetition));
        var measured=this.samples.Where(s=>s.Concurrent is not null&&s.OfferedLoadPercent==request.OfferedLoadPercent)
            .GroupBy(s=>(s.Route,Concurrent:s.Concurrent!,s.Validation)).Select(group=>{
                var ratios=group.Select(sample=>{
                    var basis=standalone[(sample.Route,sample.Comparison,request.OfferedLoadPercent,sample.Repetition)];
                    return (Loss:1-sample.Bandwidth/basis.Bandwidth,Increase:sample.Latency/basis.Latency-1);
                }).ToArray();
                return (group.Key.Validation,Value:new PhysicalInterferenceEstimate(group.Key.Route,group.Key.Concurrent,
                    Median(ratios.Select(value=>value.Loss)),Median(ratios.Select(value=>value.Increase)),ratios.Length,true));
            }).ToArray();
        var training=measured.Where(item=>!item.Validation).Select(item=>item.Value).ToArray();
        var responses=training.ToLookup(item=>item.Route);
        var frozen=this.predictions.Where(item=>item.OfferedLoadPercent==request.OfferedLoadPercent)
            .ToDictionary(item=>(item.Route,item.Concurrent),item=>item.BandwidthLoss);
        var validation=measured.Where(item=>item.Validation).Select(item=>(Actual:item.Value,
            Predicted:frozen.GetValueOrDefault((item.Value.Route,item.Value.Concurrent)))).ToArray();
        var errors=validation.Where(item=>item.Predicted.HasValue)
            .Select(item=>Math.Abs(item.Actual.BandwidthLoss!.Value-item.Predicted!.Value)).Order().ToArray();
        var severe=validation.Where(item=>item.Actual.BandwidthLoss>=0.20).ToArray();
        double? p90=errors.Length>0?errors[(int)Math.Ceiling(errors.Length*0.9)-1]:null;
        PhysicalInterferenceEstimate[] estimates=[];
        if(request.Source is not null&&request.Destination is not null){
            var target=new PhysicalInterferenceRoute(request.Source,request.Destination);
            estimates=[..this.routes.Where(other=>Disjoint(target,other)).Select(other=>
                measured.FirstOrDefault(item=>item.Value.Route==target&&item.Value.Concurrent==other).Value
                    ?? Predict(target,other) with{BandwidthError=p90})];
        }
        return new(this.cpus.Length,baselines,this.routes.Length,comparisons,state,estimates){
            Validated=validation.Length,PredictedValidationCases=errors.Length,SevereValidationCases=severe.Length,
            MissedSevereCases=severe.Count(item=>item.Predicted<0.10),
            MedianBandwidthError=errors.Length>0?Median(errors):null,P90BandwidthError=p90,CpuProfiles=this.profiles.Count
        };

        PhysicalInterferenceEstimate Predict(PhysicalInterferenceRoute target,PhysicalInterferenceRoute other){
            var neighbors=training.Where(value=>value.Route==target||value.Concurrent==other)
                .Select(value=>(Value:value,Distance:Distance(value.Route,target)+Distance(value.Concurrent,other)))
                .Where(value=>value.Distance<=0.5).OrderBy(value=>value.Distance).Take(5).Select(value=>value.Value).ToArray();
            return neighbors.Length<3?new(target,other,null,null,neighbors.Length,false):
                new PhysicalInterferenceEstimate(target,other,Median(neighbors.Select(value=>value.BandwidthLoss!.Value)),
                    Median(neighbors.Select(value=>value.LatencyIncrease!.Value)),neighbors.Length,false);
        }

        double Distance(PhysicalInterferenceRoute left,PhysicalInterferenceRoute right){
            if(left==right){return 0;}
            if(!baseline.TryGetValue((left,100),out var a)||!baseline.TryGetValue((right,100),out var b)){
                return double.PositiveInfinity;
            }
            var common=responses[left].Join(responses[right],x=>x.Concurrent,x=>x.Concurrent,
                (x,y)=>Math.Abs(x.BandwidthLoss!.Value-y.BandwidthLoss!.Value)
                    +Math.Abs(x.LatencyIncrease!.Value-y.LatencyIncrease!.Value)).ToArray();
            if(common.Length<2){return double.PositiveInfinity;}
            return Math.Abs(Math.Log(a.Bandwidth/b.Bandwidth))+Math.Abs(Math.Log(a.Latency/b.Latency))+Median(common);
        }
    }

    private static string Quartet((PhysicalInterferenceRoute First,PhysicalInterferenceRoute Second) pair)=>
        string.Join(';',new[]{pair.First.Source,pair.First.Destination,pair.Second.Source,pair.Second.Destination}.Order(StringComparer.Ordinal));

    private static bool Disjoint(PhysicalInterferenceRoute left,PhysicalInterferenceRoute right)=>
        left.Source!=right.Source&&left.Source!=right.Destination&&left.Destination!=right.Source&&left.Destination!=right.Destination;

    private static (PhysicalInterferenceRoute First,PhysicalInterferenceRoute Second) Case(PhysicalInterferenceRoute a,PhysicalInterferenceRoute b)=>
        string.CompareOrdinal(a.Source,b.Source)<0?(a,b):(b,a);

    private static double Median(IEnumerable<double> values){
        var sorted=values.Order().ToArray();
        return sorted.Length==0?0:(sorted[(sorted.Length-1)/2]+sorted[sorted.Length/2])/2;
    }

    private void Save(){
        Directory.CreateDirectory(Path.GetDirectoryName(this.path)!);
        var temporary=this.path+".tmp";
        using(var stream=File.Create(temporary)){JsonSerializer.Serialize(stream,new Saved(this.samples,this.profiles,this.predictions),Json);stream.Flush(true);}
        File.Move(temporary,this.path,true);
    }
}
