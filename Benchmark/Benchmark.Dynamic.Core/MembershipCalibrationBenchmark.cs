using System.Diagnostics;

namespace Benchmark.Dynamic.Core;

// 整数配列の存在判定を比較する独立ベンチマーク。SQL照合や製品の実行計画には使わない。
public static class MembershipCalibrationBenchmark{
    public enum Route{Linear,Hash}
    public sealed record FailureInput(int Seed,int[] Outer,int[] Inner);
    public sealed record Sample(string Phase,string Mode,Route Executed,int Iteration,int Repetitions,double Milliseconds,double AllocatedBytes){
        public double? ProcessCpuMillisecondsPerOperation{get;init;}
        public long? ProcessLifetimePeakWorkingSetBytes{get;init;}
    }
    public sealed record Result(int OuterRows,int InnerRows,int OutputRows,Route Selected,IReadOnlyList<Sample> Samples){
        public MembershipCalibrationVerdict? Performance{get;init;}
        public IReadOnlyList<FailureInput>? FailureInputs{get;init;}
    }

    public static IReadOnlyList<Result> Run(){
        return new[]{Measure(4,1),Measure(64,2),Measure(64,4),Measure(64,8),Measure(64,16),Measure(8192,1024)};
    }

    public static Result Replay(Result saved){
        if(saved.FailureInputs is not {Count:3} inputs||saved.Performance?.Failed!=true
            ||saved.OuterRows is <3 or >8192||saved.InnerRows is <1 or >1024){
            throw new InvalidDataException("不合格時の3組の入力が必要です。");
        }
        foreach(var seed in new[]{123,456,789}){
            if(inputs.Count(input=>input.Seed==seed&&input.Outer?.Length==saved.OuterRows&&input.Inner?.Length==saved.InnerRows)!=1){
                throw new InvalidDataException("保存したシードまたは入力件数が一致しません。");
            }
        }
        return Measure(saved.OuterRows,saved.InnerRows,saved);
    }

    private static Result Measure(int outerRows,int innerRows,Result? saved=null){
        (int[] Outer,int[] Inner,int[] Expected) Input(int seed){
            if(saved is null){return Inputs(seed,outerRows,innerRows);}
            var input=saved.FailureInputs!.Single(record=>record.Seed==seed);
            return (input.Outer,input.Inner,input.Outer.Where(key=>Array.IndexOf(input.Inner,key)>=0).ToArray());
        }
        var training=Input(123);
        var samples=new List<Sample>();
        using var process=Process.GetCurrentProcess();
        double linearCost=0,hashCost=0;
        if(saved is null){
            foreach(var route in Forward){RunTrial(training,route,"初回",route.ToString(),0);}
            for(var i=0;i<6;i++){
                foreach(var route in i%2==0?Forward:Reverse){
                    RunTrial(training,route,"校正",route.ToString(),i);
                }
            }
        }else{
            foreach(var route in Forward){
                var measured=saved.Samples.Where(s=>s.Phase=="校正"&&s.Mode==route.ToString()).OrderBy(s=>s.Iteration).ToArray();
                if(!measured.Select(s=>s.Iteration).SequenceEqual(Enumerable.Range(0,6))||
                    measured.Any(s=>s.Executed!=route||!double.IsFinite(s.Milliseconds)||s.Milliseconds<=0)){
                    throw new InvalidDataException("固定方式の校正6試行を復元できません。");
                }
                samples.AddRange(measured);
            }
        }
        linearCost=Median("Linear");
        hashCost=Median("Hash");
        var selected=Select(linearCost,hashCost);
        if(saved is not null&&selected!=saved.Selected){throw new InvalidDataException("保存した実測値と選択方式が一致しません。");}
        var validation=Input(456);
        var recheck=Input(789);
        Validate(validation,"検証");
        Validate(recheck,"再検証");
        var verdict=MembershipCalibrationVerdict.FromSamples(selected,samples,456,789);
        return new(outerRows,innerRows,validation.Expected.Length,selected,samples.AsReadOnly()){
            Performance=verdict,FailureInputs=verdict.Failed?
                [new(123,training.Outer,training.Inner),new(456,validation.Outer,validation.Inner),new(789,recheck.Outer,recheck.Inner)]:null
        };

        void Validate((int[] Outer,int[] Inner,int[] Expected) data,string phase){
            for(var i=0;i<6;i++){
                // 3方式の順列をすべて使い、各方式が各位置で2回ずつ走る。
                for(var j=0;j<3;j++){
                    var position=(i/2+(i%2==0?j:3-j))%3;
                    var mode=position==0?"Linear":position==1?"Hash":"Auto";
                    RunTrial(data,selected,phase,mode,i);
                }
            }
        }

        double Median(string mode){
            var times=samples.Where(s=>s.Phase=="校正"&&s.Mode==mode).Select(s=>s.Milliseconds).Order().ToArray();
            return (times[2]+times[3])/2;
        }
        void RunTrial((int[] Outer,int[] Inner,int[] Expected) data,Route trained,string phase,string mode,int iteration){
            var repetitions=phase=="初回"?1:outerRows<=64?512:1;
            (int[] Rows,Route Executed) result=default;
            Route? forcedRoute=mode switch{"Linear"=>Route.Linear,"Hash"=>Route.Hash,"Auto"=>null,_=>throw new ArgumentOutOfRangeException(nameof(mode))};
            process.Refresh();
            var cpu=process.TotalProcessorTime;
            var begin=Stopwatch.GetTimestamp();
            var allocated=GC.GetAllocatedBytesForCurrentThread();
            for(var repeat=0;repeat<repetitions;repeat++){
                var route=forcedRoute??Select(linearCost,hashCost);
                result=Execute(data.Outer,data.Inner,route);
            }
            var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
            var elapsed=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            process.Refresh();
            var cpuElapsed=process.TotalProcessorTime-cpu;
            var peak=process.PeakWorkingSet64;
            if(result.Executed!=(forcedRoute??trained)){throw new InvalidDataException("指定した存在判定方式と実行経路が一致しません。");}
            if(!result.Rows.AsSpan().SequenceEqual(data.Expected)){throw new InvalidDataException("存在判定の値・出現回数・順序が一致しません。");}
            samples.Add(new(phase,mode,result.Executed,iteration,repetitions,elapsed/repetitions,(double)bytes/repetitions){
                ProcessCpuMillisecondsPerOperation=cpuElapsed.TotalMilliseconds/repetitions,ProcessLifetimePeakWorkingSetBytes=peak
            });
        }
    }

    private static readonly Route[] Forward=[Route.Linear,Route.Hash];
    private static readonly Route[] Reverse=[Route.Hash,Route.Linear];
    public static Route Select(double linearMilliseconds,double hashMilliseconds){
        if(!double.IsFinite(linearMilliseconds)||linearMilliseconds<=0){throw new ArgumentOutOfRangeException(nameof(linearMilliseconds));}
        if(!double.IsFinite(hashMilliseconds)||hashMilliseconds<=0){throw new ArgumentOutOfRangeException(nameof(hashMilliseconds));}
        return hashMilliseconds<linearMilliseconds?Route.Hash:Route.Linear;
    }

    private static (int[] Outer,int[] Inner,int[] Expected) Inputs(int seed,int outerRows,int innerRows){
        var rand=new Random(seed);
        var outer=Enumerable.Range(0,outerRows).Select(_=>rand.Next(innerRows*2)).ToArray();
        var inner=Enumerable.Range(0,innerRows).Select(_=>rand.Next(innerRows*2)).ToArray();
        // 小さい対照にも一致、同じ左行の再出現、不一致を必ず含める。
        outer[0]=inner[0];
        outer[1]=inner[0];
        outer[2]=-1;
        var expected=outer.Where(x=>inner.Any(y=>x==y)).ToArray();
        return (outer,inner,expected);
    }

    private static (int[] Rows,Route Executed) Execute(int[] outer,int[] inner,Route route){
        switch(route){
            case Route.Linear:
                return (outer.Where(x=>Array.IndexOf(inner,x)>=0).ToArray(),Route.Linear);
            case Route.Hash:
                var keys=inner.ToHashSet();
                return (outer.Where(keys.Contains).ToArray(),Route.Hash);
            default:
                throw new ArgumentOutOfRangeException(nameof(route));
        }
    }
}
