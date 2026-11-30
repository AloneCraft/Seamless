using Seamless.FLinq;

namespace Test.SourceGenerator;

[LinqIntercept(false)]
public sealed class TsavoriteSharedWhereRandomTests{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FixedSeedBranchesPreserveResultsAndOnlyShareEligibleInput(bool evict){
        const int seed=0x51E7;
        var rng=new Random(seed);
        for(var scenario=0;scenario<5;scenario++){
            var input=Enumerable.Range(1,64).ToArray();
            rng.Shuffle(input);
            var boundary=rng.Next(4,32);
            var offset=rng.Next(1,8);
            var multiplier=rng.Next(2,5);
            var leftPredicate=scenario==2?$"Observe(x,{boundary}).NoHoist":$"x>{boundary}";
            var rightPredicate=scenario==3?$"x>{boundary+1}":leftPredicate;
            var rightSource=scenario==4?"other":"values";
            var leftProjection=scenario==1?$"checked(x+{offset})":$"x+{offset}";
            var source=$$"""
                using System;
                using System.Linq;
                using Seamless.FLinq;
                using Seamless.Linq;
                using Seamless.Collections.Tsavorite;
                namespace Sample;
                public sealed class Container {
                    public static int Calls;
                    [LinqIntercept(false)]
                    public static bool Observe(int value,int boundary){Calls++;return value>boundary;}
                    public static int[][] Run(int[] data,bool evict){
                        using var owner=global::Seamless.Execution.Store.CreateTemporary();
                        using var firstStore=owner.CreateTsavoriteHashSet<int>("first");
                        using var secondStore=owner.CreateTsavoriteHashSet<int>("second");
                        using var first=firstStore.CreateSet();
                        using var second=secondStore.CreateSet();
                        foreach(var value in data){first.Add(value);second.Add(value+5);}
                        if(evict){
                            firstStore.Store.Log.FlushAndEvict(true);
                            secondStore.Store.Log.FlushAndEvict(true);
                            if(firstStore.Store.Log.HeadAddress!=firstStore.Store.Log.TailAddress
                                ||secondStore.Store.Log.HeadAddress!=secondStore.Store.Log.TailAddress){
                                throw new InvalidOperationException("The input must be evicted.");
                            }
                        }
                        return Project(first,second);
                    }
                    [LinqIntercept(true)]
                    private static int[][] Project(Set<int> values,Set<int> other){
                        var left=values.Where(x=>{{leftPredicate}}).Select(x=>{{leftProjection}}).ToArray();
                        var right={{rightSource}}.Where(x=>{{rightPredicate}}).Select(x=>x*{{multiplier}}).ToArray();
                        return new[]{left,right};
                    }
                }
                """;
            var caseName=$"TsavoriteRandomBranches_{seed:X4}_{scenario}_{evict}";
            var (compilation,generated)=ExecutableGeneration.Generate(source,caseName,1);
            if(scenario==0){Assert.Contains("共通 Where の入力を一度読み",generated);}
            else if(scenario==1){Assert.Contains("CreatePersistedSet<int>",generated);}
            else{Assert.DoesNotContain("共通 Where",generated);}
            if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_GENERATED_ROOT") is{} evidence){
                File.WriteAllText(Path.Combine(evidence,caseName+".input.cs"),source);
                File.WriteAllText(Path.Combine(evidence,caseName+".input.json"),
                    global::System.Text.Json.JsonSerializer.Serialize(new{seed,scenario,evict,boundary,offset,multiplier,input}));
            }
            ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
                var result=(int[][])type.GetMethod("Run")!.Invoke(null,[input,evict])!;
                Assert.Equal(input.Where(x=>x>boundary).Select(x=>x+offset).Order(),result[0].Order());
                var rightInput=scenario==4?input.Select(x=>x+5):input;
                var rightBoundary=scenario==3?boundary+1:boundary;
                Assert.Equal(rightInput.Where(x=>x>rightBoundary).Select(x=>x*multiplier).Order(),result[1].Order());
                Assert.Equal(scenario==2?2*input.Length:0,(int)type.GetField("Calls")!.GetValue(null)!);
                return true;
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FixedSeedGroupsComputeBothAggregatesFromEachInputRow(bool evict){
        const int seed=0x51E7;
        var rng=new Random(seed);
        var input=Enumerable.Range(1,128).ToArray();
        rng.Shuffle(input);
        var mask=(1<<rng.Next(2,5))-1;
        var source=$$"""
            using System;
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Collections.Tsavorite;
            namespace Sample;
            public sealed class Container {
                public static (int Key,int Sum,double Average)[] Run(int[] data,bool evict){
                    using var owner=global::Seamless.Execution.Store.CreateTemporary();
                    using var store=owner.CreateTsavoriteHashSet<int>("input");
                    using var values=store.Create();
                    foreach(var value in data){values.Add(value);}
                    if(evict){
                        store.Store.Log.FlushAndEvict(true);
                        if(store.Store.Log.HeadAddress!=store.Store.Log.TailAddress){
                            throw new InvalidOperationException("The input must be evicted.");
                        }
                    }
                    return Project(values);
                }
                [LinqIntercept(true)]
                private static (int Key,int Sum,double Average)[] Project(HashSet<int> values)=>
                    values.AsEnumerable().GroupBy(x=>x&{{mask}})
                        .Select(g=>new{g.Key,Sum=g.Sum(),Average=g.Average()})
                        .Select(row=>(row.Key,row.Sum,row.Average)).ToArray();
            }
            """;
        var caseName=$"TsavoriteRandomGroups_{seed:X4}_{evict}";
        var (compilation,generated)=ExecutableGeneration.Generate(source,caseName,1);
        Assert.Contains("DeferredGroupSum<int>",generated);
        Assert.DoesNotContain("g.Sum()",generated);
        Assert.DoesNotContain("g.Average()",generated);
        if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_GENERATED_ROOT") is{} evidence){
            File.WriteAllText(Path.Combine(evidence,caseName+".input.cs"),source);
            File.WriteAllText(Path.Combine(evidence,caseName+".input.json"),
                global::System.Text.Json.JsonSerializer.Serialize(new{seed,evict,mask,input}));
        }
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            var result=((int Key,int Sum,double Average)[])type.GetMethod("Run")!.Invoke(null,[input,evict])!;
            Assert.Equal(input.GroupBy(x=>x&mask).Select(g=>(Key:g.Key,Sum:g.Sum(),Average:g.Average())).OrderBy(row=>row.Key),
                result.OrderBy(row=>row.Key));
            return true;
        });
    }
}
