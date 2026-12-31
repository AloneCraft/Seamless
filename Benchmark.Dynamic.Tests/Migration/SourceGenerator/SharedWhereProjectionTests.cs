using Seamless.FLinq;

namespace Test.SourceGenerator;

[LinqIntercept(false)]
public sealed class SharedWhereProjectionTests{
    private const string Source="""
        using System;
        using System.Linq;
        using Seamless.FLinq;
        using Seamless.Linq;
        namespace Sample;
        public sealed class Container{
            public static string Run(int[] values)=>Direct(values);
            [LinqIntercept(true)]
            private static string Direct(int[] values){
                var a=values.Where(x=>x>=1).Select(x=>x+1).ToArray();
                var b=values.Where(y=>y>=1).Select(y=>y*2).ToArray();
                return string.Join(",",a)+"|"+string.Join(",",b);
            }
            public static string RunBuffered(int[] values)=>Buffered(values);
            [LinqIntercept(true)]
            private static string Buffered(int[] values){
                var a=values.Where(x=>x>=0).Select(x=>checked(x+2147483647)).ToArray();
                var b=values.Where(x=>x>=0).Select(x=>10/x).ToArray();
                return string.Join(",",a)+"|"+string.Join(",",b);
            }
        }
        """;

    [Fact]
    public void TotalProjectionsShareOneInputLoopAndKeepOrderAndDuplicates(){
        var (compilation,generated)=ExecutableGeneration.Generate(Source,"SharedWhereOnArray",2);
        Assert.Contains("共通 Where の入力を一度読み",generated);
        Assert.Contains("共通 Where を保存し",generated);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            Assert.Equal("4,2,4|6,2,6",type.GetMethod("Run")!.Invoke(null,[new[]{3,-1,1,3}]));
            Assert.Equal("|",type.GetMethod("Run")!.Invoke(null,[Array.Empty<int>()]));
            var failure=Assert.Throws<global::System.Reflection.TargetInvocationException>(
                ()=>type.GetMethod("RunBuffered")!.Invoke(null,[new[]{0,1}]));
            Assert.IsType<OverflowException>(failure.InnerException);
            return true;
        });
    }

    [Theory]
    [InlineData("HashSet","Create")]
    [InlineData("Set","CreateSet")]
    public void PartitionedSetKeepsDistinctProjectionResultsWhenTheSecondBranchReadsTemporaryStorage(string typeName,string createMethod){
        var source=$$"""
            using System;
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Linq;
            using Seamless.Collections.Partitioned;
            namespace Sample;
            public sealed class Container{
                public static int[][] Run(){
                    using var owner=global::Seamless.Execution.Store.CreateMemory();
                    using var values=owner.CreatePartitionedHashSet<int>("data").{{createMethod}}();
                    foreach(var item in new[]{1,2,3,4}){values.Add(item);}
                    return Project(values);
                }
                [LinqIntercept(true)]
                private static int[][] Project({{typeName}}<int> values){
                    var left=values.Where(x=>x>0).Select(x=>x%2).ToArray();
                    var right=values.Where(y=>y>0).Select(y=>y/2).ToArray();
                    return new[]{left,right};
                }
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"SharedWhereOnPartitioned"+typeName,1);
        Assert.Contains("CreatePersistedSet<int>",generated);
        Assert.DoesNotContain("CompactSave",generated);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            var rows=(int[][])type.GetMethod("Run")!.Invoke(null,null)!;
            Assert.Equal(new[]{0,1},rows[0].Order());
            Assert.Equal(new[]{0,1,2},rows[1].Order());
            return true;
        });
    }

    [Fact]
    public void MarkedPredicateAndChangedSourceAreConsumedIndependently(){
        const string source="""
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Linq;
            namespace Sample;
            public sealed class Container{
                public static int Calls;
                [LinqIntercept(false)]
                public static bool Mark(int x){Calls++;return x>0;}
                public static string Run(int[] values)=>Protected(values);
                public static string RunChanged(int[] values)=>Changed(values);
                [LinqIntercept(true)]
                private static string Protected(int[] values){
                    var a=values.Where(x=>Mark(x).NoHoist).Select(x=>x+1).ToArray();
                    var b=values.Where(x=>Mark(x).NoHoist).Select(x=>x*2).ToArray();
                    return string.Join(",",a)+"|"+string.Join(",",b);
                }
                [LinqIntercept(true)]
                private static string Changed(int[] values){
                    var a=values.Where(x=>x>0).Select(x=>x+1).ToArray();
                    values=new[]{8};
                    var b=values.Where(x=>x>0).Select(x=>x*2).ToArray();
                    return string.Join(",",a)+"|"+string.Join(",",b);
                }
            }
            """;
        var (compilation,generated)=ExecutableGeneration.Generate(source,"SharedWhereIndependent",2);
        Assert.DoesNotContain("共通 Where",generated);
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            Assert.Equal("2|2",type.GetMethod("Run")!.Invoke(null,[new[]{-1,1}]));
            Assert.Equal(4,type.GetField("Calls")!.GetValue(null));
            Assert.Equal("2|16",type.GetMethod("RunChanged")!.Invoke(null,[new[]{1}]));
            return true;
        });
    }
}
