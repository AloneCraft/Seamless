using InlineDataAttribute=Benchmark.Dynamic.Worker.RegressionDataAttribute;
using Seamless.Collections;
using Seamless.Collections.Tsavorite;
using FactAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using TheoryAttribute=Benchmark.Dynamic.Worker.RegressionContractAttribute;
using Seamless.FLinq.Generator;

namespace Test.SourceGenerator;

public sealed class JoinConsumptionPlan{
    [Fact]public void ExecutionAndTrace(){
        const string source="""
            using System.Linq;
            using Seamless.FLinq;
            namespace Sample;
            public sealed class Probe{
                [LinqIntercept(true,EmitOptimizationTrace=true)]
                private static int Count(int[] outer,int[] inner)=>outer.Join(inner,x=>x,x=>x,(a,b)=>a+b).Count();
                public static int Run()=>Count(new[]{1,2,2},new[]{2,2});
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"JoinConsumptionExecution",1);
        const string prefix="// FLinqOptimizationTrace:";
        var traces=string.Join("\n",generated.Split('\n').Where(line=>line.StartsWith(prefix,StringComparison.Ordinal))
            .Select(line=>global::System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(prefix.Length).Trim()))));
        Assert.Contains("JoinConsumptionPlan",traces);
        Assert.Equal(4,ExecutableGeneration.Run(compilation,"Sample.Probe",probe=>(int)probe.GetMethod("Run")!.Invoke(null,null)!));
    }
    [Fact]public void Create(){
        var demand=DemandAnalysis.Analyze([],new(PipelineTerminalKind.Count,false,false)).Source;
        var plan=global::Seamless.FLinq.Generator.JoinConsumptionPlan.Create(demand,false,true,true);
        Assert.False(plan.OutputValuesRequired);Assert.Equal(ResultEvaluation.Preserve,plan.Evaluation);
        Assert.Equal(JoinLookupKind.KeyCounts,plan.Lookup);Assert.False(plan.RequiresLookupDispose);Assert.Contains("NoHoist",plan.Reason);
        var elements=global::Seamless.FLinq.Generator.JoinConsumptionPlan.Create(demand,false,false,false);
        Assert.Equal(JoinLookupKind.Elements,elements.Lookup);Assert.True(elements.RequiresLookupDispose);
    }

    [Fact]public void 空または一行の内側はキーの評価順と外側の列挙を保つ(){
        const string source="""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Seamless.FLinq;
            namespace Sample;
            public sealed class Probe{
                [LinqIntercept(true)]
                public int[] Empty(IEnumerable<int?> outer,Func<int?,int?> outerKey,Func<int?,int?> innerKey) =>
                    outer.Join(Enumerable.Empty<int?>(),outerKey,innerKey,(left,right)=>left!.Value+right!.Value).ToArray();
                [LinqIntercept(true)]
                public int[] Single(IEnumerable<int?> outer,int? inner,Func<int?,int?> outerKey,Func<int?,int?> innerKey) =>
                    outer.Join(Enumerable.Repeat(inner,1),outerKey,innerKey,(left,right)=>left!.Value+right!.Value).ToArray();
                public static string Run(int mode){
                    var events=new List<string>();
                    var probe=new Probe();
                    var result=mode==0?probe.Empty(Outer(),OuterKey,InnerKey):probe.Single(Outer(),mode==1?null:7,OuterKey,InnerKey);
                    return string.Join(",",result)+"|"+string.Join(",",events);
                    int? OuterKey(int? value){events.Add("outer:"+value);return value;}
                    int? InnerKey(int? value){events.Add("inner:"+value);return value;}
                    IEnumerable<int?> Outer(){
                        events.Add("read:1");yield return 7;
                        events.Add("read:2");yield return null;
                        events.Add("read:3");yield return 7;
                    }
                }
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"FixedInnerJoin",2);
        var actual=ExecutableGeneration.Run(compilation,"Sample.Probe",probe=>
            new[]{0,1,2}.Select(mode=>(string)probe.GetMethod("Run")!.Invoke(null,[mode])!).ToArray());
        Assert.Equal(new[]{"|read:1","|read:1,inner:","14,14|read:1,inner:7,outer:7,read:2,outer:,read:3,outer:7"},actual);
        Assert.Contains("singletonKey",generated);
        Assert.DoesNotContain("ContiguousLookupBuilder",generated);
    }
}
