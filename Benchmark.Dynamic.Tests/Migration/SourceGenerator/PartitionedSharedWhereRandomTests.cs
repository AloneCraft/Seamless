using Seamless.FLinq;

namespace Test.SourceGenerator;

[LinqIntercept(false)]
public sealed class PartitionedSharedWhereRandomTests{
    // saved のときは、保存して開き直したストアを渡す。行はファイルにあるので、クエリーは読み込みから始まる。
    private const string Place="""

        internal sealed class Place:IDisposable{
            private readonly string folder=global::System.IO.Path.Combine(global::System.IO.Path.GetTempPath(),"Seamless","saved-"+Guid.NewGuid().ToString("N"));
            private readonly bool saved;
            public Place(bool saved,Func<global::Seamless.Execution.Store,IDisposable[]> fill){
                this.saved=saved;
                if(saved){
                    using(var writer=global::Seamless.Execution.Store.Open(this.folder)){
                        // 表を閉じると中身が捨てられるので、保存するまで開いておく。
                        var tables=fill(writer);
                        writer.Save();
                        foreach(var table in tables){table.Dispose();}
                    }
                    this.Owner=global::Seamless.Execution.Store.Open(this.folder);
                }else{
                    this.Owner=global::Seamless.Execution.Store.CreateTemporary();
                }
            }
            public global::Seamless.Execution.Store Owner{get;}
            public void Dispose(){
                this.Owner.Dispose();
                if(this.saved){global::System.IO.Directory.Delete(this.folder,true);}
            }
        }
        """;
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FixedSeedBranchesPreserveResultsAndOnlyShareEligibleInput(bool saved){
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
                using Seamless.Collections.Partitioned;
                namespace Sample;
                public sealed class Container {
                    public static int Calls;
                    [LinqIntercept(false)]
                    public static bool Observe(int value,int boundary){Calls++;return value>boundary;}
                    public static int[][] Run(int[] data,bool saved){
                        using var place=new Place(saved,owner=>Fill(owner,data));
                        using var firstStore=place.Owner.CreatePartitionedHashSet<int>("first");
                        using var secondStore=place.Owner.CreatePartitionedHashSet<int>("second");
                        using var first=firstStore.CreateSet();
                        using var second=secondStore.CreateSet();
                        if(!saved){Load(first,second,data);}
                        return Project(first,second);
                    }
                    private static IDisposable[] Fill(global::Seamless.Execution.Store owner,int[] data){
                        var firstStore=owner.CreatePartitionedHashSet<int>("first");
                        var secondStore=owner.CreatePartitionedHashSet<int>("second");
                        using var first=firstStore.CreateSet();
                        using var second=secondStore.CreateSet();
                        Load(first,second,data);
                        return [firstStore,secondStore];
                    }
                    private static void Load(Set<int> first,Set<int> second,int[] data){
                        foreach(var value in data){first.Add(value);second.Add(value+5);}
                    }
                    [LinqIntercept(true)]
                    private static int[][] Project(Set<int> values,Set<int> other){
                        var left=values.Where(x=>{{leftPredicate}}).Select(x=>{{leftProjection}}).ToArray();
                        var right={{rightSource}}.Where(x=>{{rightPredicate}}).Select(x=>x*{{multiplier}}).ToArray();
                        return new[]{left,right};
                    }
                }
                """+Place;
            var caseName=$"PartitionedRandomBranches_{seed:X4}_{scenario}_{saved}";
            var (compilation,generated)=ExecutableGeneration.Generate(source,caseName,1);
            if(scenario==0){Assert.Contains("共通 Where の入力を一度読み",generated);}
            else if(scenario==1){Assert.Contains("CreatePersistedSet<int>",generated);}
            else{Assert.DoesNotContain("共通 Where",generated);}
            if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_GENERATED_ROOT") is{} evidence){
                File.WriteAllText(Path.Combine(evidence,caseName+".input.cs"),source);
                File.WriteAllText(Path.Combine(evidence,caseName+".input.json"),
                    global::System.Text.Json.JsonSerializer.Serialize(new{seed,scenario,saved,boundary,offset,multiplier,input}));
            }
            ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
                var result=(int[][])type.GetMethod("Run")!.Invoke(null,[input,saved])!;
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
    public void FixedSeedGroupsComputeBothAggregatesFromEachInputRow(bool saved){
        const int seed=0x51E7;
        var rng=new Random(seed);
        var input=Enumerable.Range(1,128).ToArray();
        rng.Shuffle(input);
        var mask=(1<<rng.Next(2,5))-1;
        var source=$$"""
            using System;
            using System.Linq;
            using Seamless.FLinq;
            using Seamless.Collections.Partitioned;
            namespace Sample;
            public sealed class Container {
                public static (int Key,int Sum,double Average)[] Run(int[] data,bool saved){
                    using var place=new Place(saved,owner=>Fill(owner,data));
                    using var store=place.Owner.CreatePartitionedHashSet<int>("input");
                    using var values=store.Create();
                    if(!saved){Load(values,data);}
                    return Project(values);
                }
                private static IDisposable[] Fill(global::Seamless.Execution.Store owner,int[] data){
                    var store=owner.CreatePartitionedHashSet<int>("input");
                    using var values=store.Create();
                    Load(values,data);
                    return [store];
                }
                private static void Load(HashSet<int> values,int[] data){
                    foreach(var value in data){values.Add(value);}
                }
                [LinqIntercept(true)]
                private static (int Key,int Sum,double Average)[] Project(HashSet<int> values)=>
                    values.AsEnumerable().GroupBy(x=>x&{{mask}})
                        .Select(g=>new{g.Key,Sum=g.Sum(),Average=g.Average()})
                        .Select(row=>(row.Key,row.Sum,row.Average)).ToArray();
            }
            """+Place;
        var caseName=$"PartitionedRandomGroups_{seed:X4}_{saved}";
        var (compilation,generated)=ExecutableGeneration.Generate(source,caseName,1);
        Assert.Contains("DeferredGroupSum<int>",generated);
        Assert.DoesNotContain("g.Sum()",generated);
        Assert.DoesNotContain("g.Average()",generated);
        if(Environment.GetEnvironmentVariable("SEAMLESS_TEST_GENERATED_ROOT") is{} evidence){
            File.WriteAllText(Path.Combine(evidence,caseName+".input.cs"),source);
            File.WriteAllText(Path.Combine(evidence,caseName+".input.json"),
                global::System.Text.Json.JsonSerializer.Serialize(new{seed,saved,mask,input}));
        }
        ExecutableGeneration.Run(compilation,"Sample.Container",type=>{
            var result=((int Key,int Sum,double Average)[])type.GetMethod("Run")!.Invoke(null,[input,saved])!;
            Assert.Equal(input.GroupBy(x=>x&mask).Select(g=>(Key:g.Key,Sum:g.Sum(),Average:g.Average())).OrderBy(row=>row.Key),
                result.OrderBy(row=>row.Key));
            return true;
        });
    }
}
