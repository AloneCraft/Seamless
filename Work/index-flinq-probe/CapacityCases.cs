using System.Globalization;
using System.Text.Json;
using Seamless.Collections.Tsavorite;
using Seamless.FLinq;
using Storage=Seamless.Execution.Store;
using StringSet=Seamless.Collections.Tsavorite.HashSet<string>;

internal sealed class CapacityCases{
    public static void Run(string cardinality,int count,int width){
        if(cardinality is not ("few" or "unique")){throw new ArgumentOutOfRangeException(nameof(cardinality));}
        using var owner=Storage.CreateTemporary();
        using var store=owner.CreateTsavoriteHashSet<string>("input",
            new TsavoriteTuning{IndexSize=65536,PageSize=65536,SegmentSize=16777216,LogMemorySize=4194304},count);
        using var values=store.Create();
        var body=new string('x',width-8);
        for(var i=0;i<count;i++){
            var key=((char)('A'+(i&15))).ToString()+i.ToString("D7",CultureInfo.InvariantCulture)+body;
            if(!values.Add(key)){throw new InvalidOperationException($"Unique fixture key {i} was rejected.");}
        }
        if(values.Count!=count){throw new InvalidOperationException($"The fixture reports {values.Count} rows, expected {count}.");}
        var log=store.Store.Log;
        log.FlushAndEvict(true);
        if(log.HeadAddress!=log.TailAddress){throw new InvalidOperationException("The input log was not fully evicted.");}
        GC.Collect();
        var groups=cardinality=="few"?Math.Min(16,count):count;
        var expected=(long)width*(count+groups);
        var fixture=new{cardinality,count,width,groups,expected,heapLimitBytes=GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            managedBytesAfterFixture=GC.GetTotalMemory(false),inputStringPayloadBytes=(long)count*width*2,
            head=log.HeadAddress,tail=log.TailAddress,begin=log.BeginAddress,verified=true};
        Console.WriteLine(JsonSerializer.Serialize(fixture));
        var calls=new CapacityCases();
        long digest=0;
        if(cardinality=="few"){
            Sample.Measure("GroupBy_FewKeys",()=>digest=calls.FewKeys(values),1,1,0);
        }else{
            Sample.Measure("GroupBy_UniqueKeys",()=>digest=calls.UniqueKeys(values),1,1,0);
        }
        if(digest!=expected){throw new InvalidOperationException($"Invalid checksum {digest}, expected {expected}.");}
        Console.WriteLine(JsonSerializer.Serialize(new{digest,expected,matched=true}));
    }

    [LinqIntercept(true)]
    private long FewKeys(StringSet values)=>values.AsEnumerable().GroupBy(x=>x[0])
        .Select(g=>new{Sum=g.Sum(x=>(long)x.Length),Average=g.Average(x=>x.Length)})
        .Sum(x=>x.Sum+(long)x.Average);

    [LinqIntercept(true)]
    private long UniqueKeys(StringSet values)=>values.AsEnumerable().GroupBy(x=>x)
        .Select(g=>new{Sum=g.Sum(x=>(long)x.Length),Average=g.Average(x=>x.Length)})
        .Sum(x=>x.Sum+(long)x.Average);
}
