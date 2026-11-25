using System.Text.Json;
using Seamless.Collections.Tsavorite;
using Seamless.FLinq;
using Storage=Seamless.Execution.Store;
using IntSet=Seamless.Collections.Tsavorite.HashSet<int>;

internal sealed class LogCases{
    public static void Run(string residency,int count,bool supplement=false){
        if(residency is not ("resident" or "evicted")){throw new ArgumentOutOfRangeException(nameof(residency));}
        const int seed=0x51E7;
        var data=Input(count);
        new Random(seed).Shuffle(data);
        using var owner=Storage.CreateTemporary();
        using var store=owner.CreateTsavoriteHashSet<int>("input",
            new TsavoriteTuning{IndexSize=4096,PageSize=4096,SegmentSize=1048576,LogMemorySize=1048576},count);
        using var values=store.Create();
        foreach(var item in data){values.Add(item);}
        var log=store.Store.Log;
        if(residency=="evicted"){
            log.FlushAndEvict(true);
            if(log.HeadAddress!=log.TailAddress){throw new InvalidOperationException("Input log was not fully evicted.");}
        }else if(log.HeadAddress>log.BeginAddress){
            throw new InvalidOperationException("Input log was not fully resident.");
        }
        if(supplement){
            SupplementCases.Run(values,data,residency=="evicted"?1:8);
            Console.WriteLine(JsonSerializer.Serialize(new{residency,count,seed,verified=true,
                head=log.HeadAddress,tail=log.TailAddress,begin=log.BeginAddress}));
            return;
        }
        var cases=new LogCases();
        Validate(data,cases.Count(values),cases.CountEven(values),cases.Sum(values),cases.Average(values),cases.Where(values));
        Console.WriteLine(JsonSerializer.Serialize(new{residency,count,seed,verified=true,
            head=log.HeadAddress,tail=log.TailAddress,begin=log.BeginAddress}));
        int iterations=residency=="evicted"?1:8;
        long integral=0;
        int[] rows=[];
        double average=0;
        Sample.Measure("Count",()=>integral=cases.Count(values),iterations,7,3);
        Sample.Measure("Count_predicate",()=>integral=cases.CountEven(values),iterations,7,3);
        Sample.Measure("Sum_selector",()=>integral=cases.Sum(values),iterations,7,3);
        Sample.Measure("Where_predicate",()=>rows=cases.Where(values),iterations,7,3);
        Sample.Measure("Average",()=>average=cases.Average(values),iterations,7,3);
        GC.KeepAlive(integral);
        GC.KeepAlive(rows);
        GC.KeepAlive(average);
        BranchCases.Run(values,data,iterations);
    }

    [LinqIntercept(false)]
    private static int[] Input(int count)=>Enumerable.Range(1,count).ToArray();

    [LinqIntercept(false)]
    private static void Validate(int[] data,int count,int even,long sum,double average,int[] where){
        var expectedWhere=data.Where(static x=>(x&1)==0).Order().ToArray();
        if(count!=data.Length||even!=expectedWhere.Length||sum!=data.Sum(static x=>(long)x)
            ||average!=data.Average()||!where.Order().SequenceEqual(expectedWhere)){
            throw new InvalidOperationException("FLinq and System.Linq results differ.");
        }
    }

    [LinqIntercept(true)]
    private int Count(IntSet values)=>values.Count();
    [LinqIntercept(true)]
    private int CountEven(IntSet values)=>values.Count(static x=>(x&1)==0);
    [LinqIntercept(true)]
    private long Sum(IntSet values)=>values.Sum(static x=>(long)x);
    [LinqIntercept(true)]
    private int[] Where(IntSet values)=>values.AsEnumerable().Where(static x=>(x&1)==0).ToArray();
    [LinqIntercept(true)]
    private double Average(IntSet values)=>values.Average();
}
