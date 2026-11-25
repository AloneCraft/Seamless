using System.Text.Json;
using Seamless.Collections.Tsavorite;
using Seamless.FLinq;
using Storage=Seamless.Execution.Store;
using IntSet=Seamless.Collections.Tsavorite.Set<int>;

internal static class RandomPerformance{
    public static void Run(string directory,string residency){
        if(residency is not ("resident" or "evicted")){throw new ArgumentOutOfRangeException(nameof(residency));}
        var evict=residency=="evicted";
        var iterations=evict?1:8;
        Func<IntSet,IntSet,int[][]>[] operations=[
            (a,b)=>RandomScenarioMethods.Case0(a,b),
            (a,b)=>RandomScenarioMethods.Case1(a,b),
            (a,b)=>RandomScenarioMethods.Case2(a,b),
            (a,b)=>RandomScenarioMethods.Case3(a,b),
            (a,b)=>RandomScenarioMethods.Case4(a,b),
        ];
        for(var scenario=0;scenario<operations.Length;scenario++){
            var fixture=Load(directory,$"TsavoriteRandomBranches_51E7_{scenario}_{evict}");
            RunBranches(fixture,operations[scenario],evict,iterations);
        }
        RunGroups(Load(directory,$"TsavoriteRandomGroups_51E7_{evict}"),evict,iterations);
        Console.WriteLine(JsonSerializer.Serialize(new{residency,seed=0x51E7,verified=true}));
    }

    private static void RunBranches(Fixture fixture,Func<IntSet,IntSet,int[][]> run,bool evict,int iterations){
        using var owner=Storage.CreateTemporary();
        using var firstStore=owner.CreateTsavoriteHashSet<int>("first");
        using var secondStore=owner.CreateTsavoriteHashSet<int>("second");
        using var first=firstStore.CreateSet();
        using var second=secondStore.CreateSet();
        foreach(var value in fixture.Input){first.Add(value);second.Add(value+5);}
        ConfirmResidency(firstStore.Store.Log,evict);
        ConfirmResidency(secondStore.Store.Log,evict);
        RandomScenarioMethods.Calls=0;
        var result=run(first,second);
        VerifyBranches(fixture,result,RandomScenarioMethods.Calls);
        Sample.Measure($"Random_Branch_{fixture.Scenario}",()=>result=run(first,second),iterations,7,3,fixture.Input.Length);
        GC.KeepAlive(result);
    }

    private static void RunGroups(Fixture fixture,bool evict,int iterations){
        using var owner=Storage.CreateTemporary();
        using var store=owner.CreateTsavoriteHashSet<int>("groups");
        using var values=store.Create();
        foreach(var value in fixture.Input){values.Add(value);}
        ConfirmResidency(store.Store.Log,evict);
        var result=RandomScenarioMethods.Case5(values);
        VerifyGroups(fixture,result);
        Sample.Measure("Random_Group_Multiple",()=>result=RandomScenarioMethods.Case5(values),iterations,7,3,fixture.Input.Length);
        GC.KeepAlive(result);
    }

    private static void ConfirmResidency<TFunctions,TAllocator>(global::Tsavorite.core.LogAccessor<TFunctions,TAllocator> log,bool evict)
        where TFunctions:global::Tsavorite.core.IStoreFunctions
        where TAllocator:global::Tsavorite.core.IAllocator<TFunctions>{
        if(evict){log.FlushAndEvict(true);}
        if(evict?log.HeadAddress!=log.TailAddress:log.HeadAddress>log.BeginAddress){
            throw new InvalidOperationException("Unexpected log residency.");
        }
    }

    [LinqIntercept(false)]
    private static void VerifyBranches(Fixture fixture,int[][] result,int calls){
        var expectedLeft=fixture.Input.Where(x=>x>fixture.Boundary).Select(x=>x+fixture.Offset).Order();
        var right=fixture.Scenario==4?fixture.Input.Select(x=>x+5):fixture.Input;
        var boundary=fixture.Scenario==3?fixture.Boundary+1:fixture.Boundary;
        var expectedRight=right.Where(x=>x>boundary).Select(x=>x*fixture.Multiplier).Order();
        if(!result[0].Order().SequenceEqual(expectedLeft)||!result[1].Order().SequenceEqual(expectedRight)
            ||calls!=(fixture.Scenario==2?2*fixture.Input.Length:0)){
            throw new InvalidOperationException("Unexpected branch result or callback count.");
        }
    }

    [LinqIntercept(false)]
    private static void VerifyGroups(Fixture fixture,(int Key,int Sum,double Average)[] result){
        var expected=fixture.Input.GroupBy(x=>x&fixture.Mask)
            .Select(g=>(Key:g.Key,Sum:g.Sum(),Average:g.Average())).OrderBy(row=>row.Key);
        if(!result.OrderBy(row=>row.Key).SequenceEqual(expected)){
            throw new InvalidOperationException("Unexpected group values.");
        }
    }

    private static Fixture Load(string directory,string name)=>JsonSerializer.Deserialize<Fixture>(
        File.ReadAllText(Path.Combine(directory,name+".input.json")),new JsonSerializerOptions{PropertyNameCaseInsensitive=true})
        ??throw new InvalidOperationException("The saved fixture is empty.");

    private sealed record Fixture(int Seed,int Scenario,int Boundary,int Offset,int Multiplier,int Mask,int[] Input);
}
