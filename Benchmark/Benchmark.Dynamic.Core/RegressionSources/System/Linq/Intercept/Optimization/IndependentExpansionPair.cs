using global::System.Text.Json;
using global::System.Text.Json.Nodes;
using global::System.Diagnostics;

namespace Test.System.Linq.Intercept.Optimization;

public sealed class IndependentExpansionPair{
    [Theory]
    [InlineData(456)]
    [InlineData(789)]
    public void CountAndProjectionHaveIndependentExecutionEvidence(int seed){
        var (input,expected)=CreateInput(seed);
        GeneratedInterceptorAssert.ContainsMethod<IndependentExpansionPair>(nameof(CountGenerated));
        GeneratedInterceptorAssert.ContainsMethod<IndependentExpansionPair>(nameof(ProjectGenerated));
        GeneratedInterceptorAssert.ContainsMethod<IndependentExpansionPair>(nameof(RunGeneratorDefault));

        var variants=new[]{
            (Name:"Baseline",CountExpanded:false,ProjectionExpanded:false),
            (Name:"CountOnly",CountExpanded:true,ProjectionExpanded:false),
            (Name:"ProjectionOnly",CountExpanded:false,ProjectionExpanded:true),
            (Name:"Both",CountExpanded:true,ProjectionExpanded:true)
        };
        var checks=new JsonArray();
        foreach(var variant in variants){
            RecordCheck(variant.Name,variant.CountExpanded,variant.ProjectionExpanded,()=>{
                var count=variant.CountExpanded?CountGenerated(input):CountOrdinary(input);
                var rows=variant.ProjectionExpanded?ProjectGenerated(input,count):ProjectOrdinary(input,count);
                return (count,rows);
            });
        }
        RecordCheck("GeneratorDefault",true,true,()=>RunGeneratorDefault(input));
        global::Benchmark.Dynamic.Core.RegressionEvidence.Record(new JsonObject{
            ["SchemaVersion"]=1,["Kind"]="IndependentFLinqExpansionPair",["Seed"]=seed,
            ["Input"]=JsonSerializer.SerializeToNode(input),["ExpectedRows"]=JsonSerializer.SerializeToNode(expected),["Checks"]=checks
        }.ToJsonString());

        void RecordCheck(string name,bool countExpanded,bool projectionExpanded,Func<(int Count,int[] Rows)> run){
            using var execution=LinqCounterScope.Start();
            var (count,rows)=run();
            Assert.Equal(input.Length,count);
            Assert.Equal(expected,rows);
            var countCalls=execution.Counter.TryGetNonEnumeratedCount;
            var projectionCalls=execution.Counter.LogicalSelect;
            Assert.Equal(countExpanded?1L:0L,countCalls);
            Assert.Equal(projectionExpanded?input.LongLength:0L,projectionCalls);
            checks.Add(new JsonObject{
                ["Name"]=name,["ExecutionId"]=Guid.NewGuid(),["Count"]=count,["Rows"]=rows.Length,
                ["CountRoute"]=countCalls==0?"System.Linq":"Generated",
                ["ProjectionRoute"]=projectionCalls==0?"System.Linq":"Generated",
                ["CountCalls"]=countCalls,["ProjectionCalls"]=projectionCalls
            });
        }
    }

    [Theory]
    [InlineData(456)]
    [InlineData(789)]
    public void CompareCountAndProjectionPerformance(int seed){
        var (input,expected)=CreateInput(seed);
        var modes=new (string Name,Func<(int Count,int[] Rows)> Execute)[]{
            ("Baseline",()=>{
                var count=CountOrdinary(input);
                return (count,ProjectOrdinary(input,count));
            }),
            ("CountOnly",()=>{
                var count=CountTimed(input);
                return (count,ProjectOrdinary(input,count));
            }),
            ("ProjectionOnly",()=>{
                var count=CountOrdinary(input);
                return (count,ProjectTimed(input,count));
            }),
            ("Both",()=>{
                var count=CountTimed(input);
                return (count,ProjectTimed(input,count));
            }),
            ("GeneratorDefault",()=>RunDefaultTimed(input))
        };
        var generated=GeneratedInterceptorAssert.SourceFor<IndependentExpansionPair>(nameof(RunDefaultTimed));
        foreach(var method in new[]{nameof(CountTimed),nameof(ProjectTimed),nameof(RunDefaultTimed)}){
            GeneratedInterceptorAssert.ContainsMethod<IndependentExpansionPair>(method);
        }
        var samples=new JsonArray();
        var steadyRounds=2*modes.Length;
        var milliseconds=new double[modes.Length,steadyRounds];
        var allocatedBytes=new double[modes.Length,steadyRounds];
        using var process=Process.GetCurrentProcess();
        for(var mode=0;mode<modes.Length;mode++){
            Measure(mode,-1,mode,1);
        }

        // 全方式で同じ反復数。短い計時がプロセス CPU の分解能を下回る影響を抑える。
        var repetitions=4096;
        while(true){
            var shortest=double.PositiveInfinity;
            foreach(var (_,execute) in modes){
                var start=Stopwatch.GetTimestamp();
                var result=Consume(execute,repetitions);
                shortest=Math.Min(shortest,Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                Check(result);
            }
            if(shortest>=25||repetitions==524288){break;}
            repetitions*=2;
        }
        for(var round=0;round<steadyRounds;round++){
            for(var position=0;position<modes.Length;position++){
                var order=round%2==0?position:modes.Length-1-position;
                var mode=(round/2+order)%modes.Length;
                Measure(mode,round,position,repetitions);
            }
        }
        var summary=new JsonArray();
        for(var mode=0;mode<modes.Length;mode++){
            var elapsed=Values(round=>milliseconds[mode,round]);
            var againstDefault=Values(round=>milliseconds[4,round]-milliseconds[mode,round]);
            var allocations=Values(round=>allocatedBytes[mode,round]);
            summary.Add(new JsonObject{
                ["Mode"]=modes[mode].Name,["MedianMillisecondsPerOperation"]=Median(elapsed),
                ["MinimumMillisecondsPerOperation"]=elapsed[0],["MaximumMillisecondsPerOperation"]=elapsed[^1],
                ["DefaultMinusModeMedianMillisecondsPerOperation"]=Median(againstDefault),
                ["MedianAllocatedBytesPerOperation"]=Median(allocations)
            });
        }
        var interaction=Values(round=>milliseconds[3,round]-milliseconds[2,round]-milliseconds[1,round]+milliseconds[0,round]);
        global::Benchmark.Dynamic.Core.RegressionEvidence.Record(new JsonObject{
            ["SchemaVersion"]=1,["Kind"]="IndependentFLinqExpansionPairTiming",
            ["ComparisonId"]=Guid.NewGuid(),["Seed"]=seed,["SteadyRounds"]=steadyRounds,
            ["TimingBoundary"]="CountAndProjectionToAllRows",
            ["CodeVersion"]=Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(generated))),
            ["Runtime"]=Environment.Version.ToString(),["ProcessorAffinity"]=process.ProcessorAffinity.ToInt64(),
            ["Input"]=JsonSerializer.SerializeToNode(input),["ExpectedRows"]=JsonSerializer.SerializeToNode(expected),
            ["Summary"]=summary,["Samples"]=samples,
            ["InteractionMedianMillisecondsPerOperation"]=Median(interaction),
            ["InteractionMinimumMillisecondsPerOperation"]=interaction[0],["InteractionMaximumMillisecondsPerOperation"]=interaction[^1]
        }.ToJsonString());

        double[] Values(Func<int,double> get){
            var values=new double[steadyRounds];
            for(var round=0;round<values.Length;round++){
                values[round]=get(round);
            }
            Array.Sort(values);
            return values;
        }
        static double Median(double[] sorted)=>(sorted[sorted.Length/2-1]+sorted[sorted.Length/2])/2;

        void Check((int Count,int[] Rows) result){
            Assert.Equal(input.Length,result.Count);
            Assert.Equal(expected,result.Rows);
        }
        void Measure(int mode,int round,int position,int operations){
            process.Refresh();
            var cpu=process.TotalProcessorTime;
            var allocation=GC.GetAllocatedBytesForCurrentThread();
            var start=Stopwatch.GetTimestamp();
            var result=Consume(modes[mode].Execute,operations);
            var elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var allocated=GC.GetAllocatedBytesForCurrentThread()-allocation;
            process.Refresh();
            var cpuMilliseconds=(process.TotalProcessorTime-cpu).TotalMilliseconds;
            Check(result);
            if(round>=0){
                milliseconds[mode,round]=elapsed/operations;
                allocatedBytes[mode,round]=(double)allocated/operations;
            }
            samples.Add(new JsonObject{
                ["TrialId"]=Guid.NewGuid(),["Mode"]=modes[mode].Name,["Round"]=round,["Position"]=position,
                ["Operations"]=operations,["ElapsedMilliseconds"]=elapsed,["ProcessCpuMilliseconds"]=cpuMilliseconds,
                ["AllocatedBytes"]=allocated,["ProcessLifetimePeakWorkingSetBytes"]=process.PeakWorkingSet64
            });
        }
    }

    private static (int[] Input,int[] Expected) CreateInput(int seed){
        var random=new Random(seed);
        var input=new int[64];
        var expected=new int[input.Length];
        for(var index=0;index<input.Length;index++){
            input[index]=random.Next(-20,21);
            expected[index]=input[index]*input.Length;
        }
        return (input,expected);
    }

    private static (int Count,int[] Rows) Consume(Func<(int Count,int[] Rows)> execute,int operations){
        (int Count,int[] Rows) result=default;
        for(var operation=0;operation<operations;operation++){
            result=execute();
        }
        return result;
    }

    [global::Seamless.FLinq.LinqIntercept(false)]
    private static int CountOrdinary(int[] input)=>
        input.TryGetNonEnumeratedCount(out var count)?count:throw new InvalidOperationException("配列件数を取得できません。");

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static int CountGenerated(int[] input){
        var found=input.TryGetNonEnumeratedCount(out var count);
        return found?count:throw new InvalidOperationException("配列件数を取得できません。");
    }

    [global::Seamless.FLinq.LinqIntercept(false)]
    private static int[] ProjectOrdinary(int[] input,int count)=>input.Select(value=>value*count).ToArray();

    [global::Seamless.FLinq.LinqIntercept(true,global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static int[] ProjectGenerated(int[] input,int count)=>input.Select(value=>value*count).ToArray();

    [global::Seamless.FLinq.LinqIntercept(Instrumentation=global::Seamless.FLinq.LinqInstrumentation.Counter)]
    private static (int Count,int[] Rows) RunGeneratorDefault(int[] input){
        var found=input.TryGetNonEnumeratedCount(out var count);
        if(!found){
            throw new InvalidOperationException("配列件数を取得できません。");
        }
        var rows=input.Select(value=>value*count).ToArray();
        return (count,rows);
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    private static int CountTimed(int[] input){
        var found=input.TryGetNonEnumeratedCount(out var count);
        return found?count:throw new InvalidOperationException("配列件数を取得できません。");
    }

    [global::Seamless.FLinq.LinqIntercept(true)]
    private static int[] ProjectTimed(int[] input,int count)=>input.Select(value=>value*count).ToArray();

    private static (int Count,int[] Rows) RunDefaultTimed(int[] input){
        var found=input.TryGetNonEnumeratedCount(out var count);
        if(!found){
            throw new InvalidOperationException("配列件数を取得できません。");
        }
        var rows=input.Select(value=>value*count).ToArray();
        return (count,rows);
    }
}
