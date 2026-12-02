using System.Diagnostics;

namespace Benchmark.Dynamic.Core;

// 整数配列の存在判定を比較する独立ベンチマーク。SQL照合や製品の実行計画には使わない。
public static class MembershipCalibrationBenchmark{
    public enum Route{Linear,Hash}
    public sealed record Sample(string Phase,string Mode,Route Executed,int Iteration,int Repetitions,double Milliseconds,double AllocatedBytes);
    public sealed record Result(int OuterRows,int InnerRows,int OutputRows,Route Selected,IReadOnlyList<Sample> Samples);

    public static IReadOnlyList<Result> Run(){
        return new[]{Measure(4,1),Measure(8192,1024)};
    }

    private static Result Measure(int outerRows,int innerRows){
        var training=Inputs(123,outerRows,innerRows);
        var validation=Inputs(456,outerRows,innerRows);
        var samples=new List<Sample>();
        foreach(var route in Enum.GetValues<Route>()){Execute(training.Outer,training.Inner,route);}
        for(var i=0;i<6;i++){
            foreach(var route in i%2==0?Forward:Reverse){
                RunTrial(training,route,"校正",route.ToString(),i);
            }
        }
        var selected=Select(Median("Linear"),Median("Hash"));
        for(var i=0;i<6;i++){
            // 3方式の順列をすべて使い、各方式が各位置で2回ずつ走る。
            for(var j=0;j<3;j++){
                var position=(i/2+(i%2==0?j:3-j))%3;
                var mode=position==0?"Linear":position==1?"Hash":"Auto";
                RunTrial(validation,selected,"検証",mode,i);
            }
        }
        return new(outerRows,innerRows,validation.Expected.Length,selected,samples.AsReadOnly());

        double Median(string mode){
            var times=samples.Where(s=>s.Mode==mode).Select(s=>s.Milliseconds).Order().ToArray();
            return (times[2]+times[3])/2;
        }
        void RunTrial((int[] Outer,int[] Inner,int[] Expected) data,Route trained,string phase,string mode,int iteration){
            var repetitions=outerRows<8?512:1;
            int[] result=[];
            var begin=Stopwatch.GetTimestamp();
            var allocated=GC.GetAllocatedBytesForCurrentThread();
            var actualRoute=mode switch{"Linear"=>Route.Linear,"Hash"=>Route.Hash,"Auto"=>trained,_=>throw new ArgumentOutOfRangeException(nameof(mode))};
            for(var repeat=0;repeat<repetitions;repeat++){result=Execute(data.Outer,data.Inner,actualRoute);}
            var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
            var elapsed=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            if(!result.AsSpan().SequenceEqual(data.Expected)){throw new InvalidDataException("存在判定の値・出現回数・順序が一致しません。");}
            samples.Add(new(phase,mode,actualRoute,iteration,repetitions,elapsed/repetitions,(double)bytes/repetitions));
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

    private static int[] Execute(int[] outer,int[] inner,Route route){
        if(route==Route.Linear){return outer.Where(x=>Array.IndexOf(inner,x)>=0).ToArray();}
        var keys=inner.ToHashSet();
        return outer.Where(keys.Contains).ToArray();
    }
}
