using System.Diagnostics;
using System.Text.Json;
using Seamless.Execution;
// この生成名には Container.cs の Query 呼び出し位置が含まれる。
using Steps=global::Intercept.Sample.Container.OptimizedLinq_Query_Container_Run_13_39_Steps;

if(args.Length is <1 or >2||args[0] is not ("original" or "logical" or "pipeline" or "final")
    ||(args.Length==2&&args[1]!="--measure")){
    Console.Error.WriteLine("使い方: [original | logical | pipeline | final] [--measure]");
    return 2;
}

int[] input=[10,4,-1,4,0,7];
var stage=args[0];
QueryProfiler? profiler=null;
if(args.Length==2){
    profiler=QueryProfiler.Begin(maximumRegions:8);
}
using(profiler){
    var start=Stopwatch.GetTimestamp();
    int[] result;
    if(profiler is null){
        result=Run(stage,input);
    }else{
        result=RunMeasured(stage,input);
    }
    var elapsedTicks=Stopwatch.GetTimestamp()-start;
    var profile=profiler?.Complete();
    if(!result.SequenceEqual(input.Where(value=>value>0).Where(value=>value<10))
        ||!result.SequenceEqual(new Sample.Container().Run(input))
        ||(profiler is not null&&profile is not {Regions.Length:>0})){
        throw new InvalidOperationException("段階の結果または詳細記録が、配列フィルターの検証条件と一致しません。");
    }
    Console.WriteLine(JsonSerializer.Serialize(new{
        Stage=stage,
        Result=result,
        ElapsedTicks=elapsedTicks,
        StopwatchFrequency=Stopwatch.Frequency,
        Profile=profile
    }));
}
return 0;

static int[] Run(string stage,int[] input){
    // 選んだ呼び出し行にブレークポイントを置き、F11 で生成された C# を開く。
    switch(stage){
        case "original":
            return Steps.Original(input);
        case "logical":
            return Steps.AfterLogicalOptimization(input);
        case "pipeline":
            return Steps.AfterPipelineOptimization(input);
        case "final":
            return Steps.Final(input);
        default:
            throw new ArgumentOutOfRangeException(nameof(stage));
    }
}

static int[] RunMeasured(string stage,int[] input)=>stage switch{
    "original"=>Steps.MeasureOriginal(input),
    "logical"=>Steps.MeasureAfterLogicalOptimization(input),
    "pipeline"=>Steps.MeasureAfterPipelineOptimization(input),
    // 最終インターセプターは有効なプロファイラーを使って同じ本体を計測する。
    "final"=>Steps.Final(input),
    _=>throw new ArgumentOutOfRangeException(nameof(stage))
};
