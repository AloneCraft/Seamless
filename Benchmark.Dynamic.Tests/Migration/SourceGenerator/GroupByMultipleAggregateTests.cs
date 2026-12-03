using Seamless.FLinq;

namespace Test.SourceGenerator;

[LinqIntercept(false)]
public sealed class GroupByMultipleAggregateTests{
    [Fact]
    public void SumAndAverageUseOnePerKeyAccumulator(){
        const string source="""
            using System;
            using System.Linq;
            using Seamless.FLinq;
            namespace Sample;
            public sealed class Container{
                public static string Run(int[] values)=>string.Join(",",Group(values));
                [LinqIntercept(true)]
                private static string[] Group(int[] values)=>values.GroupBy(x=>x&1)
                    .Select(g=>new{g.Key,Sum=g.Sum(),Average=g.Average()})
                    .Select(row=>$"{row.Key}:{row.Sum}:{row.Average}").ToArray();
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"GroupByMultipleAggregateProbe",1);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            var method=type.GetMethod("Run")!;
            Assert.Equal("1:9:3,0:12:4",method.Invoke(null,[new[]{1,2,3,4,5,6}]));
            Assert.Equal("",method.Invoke(null,[Array.Empty<int>()]));
            return true;
        });
        Assert.Contains("Dense GroupBy Aggregation",generated);
        Assert.Contains("DeferredGroupSum<int>",generated);
        Assert.DoesNotContain("g.Sum()",generated);
        Assert.DoesNotContain("g.Average()",generated);
    }

    [Fact]
    public void LongAverageUsesCheckedAccumulationAndThrowsWhenTheGroupIsConsumed(){
        const string source="""
            using System.Linq;
            using Seamless.FLinq;
            namespace Sample;
            public sealed class Container{
                public static double[] Run(long[] values,int count)=>Group(values,count);
                [LinqIntercept(true)]
                private static double[] Group(long[] values,int count)=>values.GroupBy(x=>(int)(x&1))
                    .Select(g=>g.Average()).Take(count).ToArray();
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"GroupByLongAverageOverflow",1);
        Assert.Contains("DeferredGroupSum<long>",generated);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            var method=type.GetMethod("Run")!;
            var values=new[]{2L,4L,long.MaxValue,long.MaxValue};
            Assert.Equal(new[]{3.0},(double[])method.Invoke(null,[values,1])!);
            var failure=Assert.Throws<global::System.Reflection.TargetInvocationException>(()=>method.Invoke(null,[values,2]));
            Assert.IsType<OverflowException>(failure.InnerException);
            return true;
        });
    }
}
