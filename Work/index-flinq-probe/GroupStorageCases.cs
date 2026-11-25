#nullable enable
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Seamless.Collections.Persisted;
using Seamless.Collections.Tsavorite;
using Seamless.Execution;
using Seamless.FLinq;
using Storage=Seamless.Execution.Store;

internal static class GroupStorageCases{
    internal static readonly string[] Methods=["memory","scoped","sets","hash","keys","ranges","packed","hash-packed","keys-packed"];
    private const int Seed=0x51E7;

    [LinqIntercept(false)]
    public static void Run(string[] args){
        if(args is ["verify"]){
            Verify();
            return;
        }
        var (method,residency,count,keys,width,budget,shape,type)=(args[0],args[1],int.Parse(args[2]),int.Parse(args[3]),int.Parse(args[4]),long.Parse(args[5]),args[6],args[7]);
        using var input=Storage.CreateTemporary();
        using var table=input.CreateTsavoriteHashSet<int>("input",
            new TsavoriteTuning{IndexSize=65536,PageSize=4096,SegmentSize=1048576,LogMemorySize=4194304},count);
        using var rows=table.Create();
        var fixture=Enumerable.Range(0,count).ToArray();
        new Random(Seed).Shuffle(fixture);
        foreach(var row in fixture){rows.Add(row);}
        var log=table.Store.Log;
        if(residency=="evicted"){log.FlushAndEvict(true);}
        if(residency=="evicted"?log.HeadAddress!=log.TailAddress:log.HeadAddress>log.BeginAddress){
            throw new InvalidOperationException($"Invalid input residency: {log.BeginAddress}, {log.HeadAddress}, {log.TailAddress}");
        }
        // The oracle command writes the expected digest in a separate process.
        var payload=new string('x',width);
        var fullReplay=args.Length>9&&args[9]=="full-replay";
        int Key(int id)=>shape=="skew"&&id%10!=0?0:shape=="skew"?(id/10)%keys:id%keys;
        var keyWidth=args.Length>8?int.Parse(args[8]):8;
        var digits=new string('0',keyWidth);
        string StringKey(int id)=>Key(id).ToString(digits,CultureInfo.InvariantCulture);
        string Value(int id)=>string.Concat((char)('a'+id%7),payload);
        Console.WriteLine(JsonSerializer.Serialize(new{eventName="fixture",method,residency,count,keys,width,keyWidth,budget,shape,type,
            head=log.HeadAddress,tail=log.TailAddress,begin=log.BeginAddress,heapLimit=GC.GetGCMemoryInfo().TotalAvailableMemoryBytes}));
        try{
            if(type=="int"){Measure(rows,Key,Value,Comparer<int>.Default,x=>x,method,budget,fullReplay);}
            else{Measure(rows,StringKey,Value,StringComparer.Ordinal,x=>x,method,budget,fullReplay);}
        }catch(OutOfMemoryException error){
            Fail("oom",error);
        }catch(ResourceLimitException error){
            Fail("budget",error);
        }catch(IOException error){
            Fail("io",error);
        }catch(Exception error){
            Fail("unexpected",error);
        }
    }

    private static void Fail(string status,Exception error){
        Console.WriteLine(JsonSerializer.Serialize(new{eventName="failure",status,error=error.ToString()}));
        Environment.ExitCode=2;
    }

    [LinqIntercept(false)]
    private static void Measure<TKey>(IEnumerable<int> input,Func<int,TKey> key,Func<int,string> value,
        IComparer<TKey> order,Func<TKey,TKey> canonical,string method,long budget,bool fullReplay){
        GC.Collect();
        using var probe=new Measurements();
        int keyCalls=0,valueCalls=0;
        var start=Stopwatch.GetTimestamp();
        long rows=0,groups=0;
        ulong first=DigestSeed,second=DigestSeed;
        double firstMs=0,secondMs=0;
        // The optional replay run keeps handles, without materializing the contents of each group.
        List<IGrouping<TKey,string>>? heldGroups=fullReplay?[]:null;
        using(var run=new GroupRun<TKey>(method,budget,order,canonical,probe)){
            var result=method=="oracle"
                ?input.GroupBy(id=>{keyCalls++;return key(id);},id=>{valueCalls++;return value(id);})
                :run.Build(input,id=>{keyCalls++;return key(id);},id=>{valueCalls++;return value(id);});
            using var cursor=result.GetEnumerator();
            var available=cursor.MoveNext();
            var built=Stopwatch.GetTimestamp();
            while(available){
                var group=cursor.Current;
                groups++;
                var read=Stopwatch.GetTimestamp();
                var firstCount=Consume(group,ref first);
                firstMs+=Stopwatch.GetElapsedTime(read).TotalMilliseconds;
                if(heldGroups is not null){heldGroups.Add(group);}
                else{
                    read=Stopwatch.GetTimestamp();
                    var secondCount=Consume(group,ref second);
                    secondMs+=Stopwatch.GetElapsedTime(read).TotalMilliseconds;
                    if(firstCount!=secondCount){throw new InvalidDataException("Group length changed on re-enumeration.");}
                }
                rows+=firstCount;
                available=cursor.MoveNext();
            }
            if(heldGroups is not null){
                var replay=Stopwatch.GetTimestamp();
                long replayRows=0;
                foreach(var group in heldGroups){replayRows+=Consume(group,ref second);}
                secondMs=Stopwatch.GetElapsedTime(replay).TotalMilliseconds;
                if(replayRows!=rows){throw new InvalidDataException("Row count changed in the second pass.");}
            }
            var elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if(first!=second||rows!=keyCalls||rows!=valueCalls){throw new InvalidDataException("Grouping result or selector count mismatch.");}
            var metrics=probe.Stop();
            probe.Snapshot();
            Console.WriteLine(JsonSerializer.Serialize(new{eventName="measurement",method,rows,groups,keyCalls,valueCalls,digest=first,
                totalMs=elapsed-secondMs,totalTwiceMs=elapsed,buildMs=Stopwatch.GetElapsedTime(start,built).TotalMilliseconds,
                run.IngestMs,run.SortMs,run.RangeMs,firstMs,secondMs,fullReplay,
                spilled=method=="scoped"&&run.Scope.Budget.PeakTemporaryStorageBytes>0,
                budgetDiskPeak=run.DiskPeak,inventory=probe.Inventory,metrics}));
        }
        probe.VerifyClean();
    }

    private const ulong DigestSeed=14695981039346656037UL;
    private static long Consume<TKey>(IGrouping<TKey,string> group,ref ulong digest){
        Mix(ref digest,0x10000);
        if(group.Key is int number){Mix(ref digest,unchecked((uint)number));}
        else{Mix(ref digest,(string?)(object?)group.Key);}
        long count=0;
        foreach(var value in group){
            // Generated values have a distinguishing first character and a common tail.
            Mix(ref digest,(uint)value.Length);
            if(value.Length>0){Mix(ref digest,value[0]);}
            count++;
        }
        Mix(ref digest,(ulong)count);
        return count;
    }
    private static void Mix(ref ulong digest,ulong value)=>digest=unchecked((digest^value)*1099511628211UL);
    private static void Mix(ref ulong digest,string? value){
        Mix(ref digest,value is null?ulong.MaxValue:(ulong)value.Length);
        if(value is not null){foreach(var ch in value){Mix(ref digest,ch);}}
    }

    [LinqIntercept(false)]
    private static void Verify(){
        string?[][] fixtures=[[],["A"],["C","A","B"],[null,"B","A","B",null,"A"],["a","B","A","b",null]];
        foreach(var method in Methods){
            foreach(var limit in new[]{8192L,1048576L}){
                foreach(var input in fixtures){
                    Check(method,input,limit,StringComparer.Ordinal,x=>x,false);
                    Check(method,input,limit,StringComparer.OrdinalIgnoreCase,x=>x?.ToUpperInvariant(),false);
                    Check(method,input,limit,StringComparer.Ordinal,x=>x,true);
                }
            }
            if(method=="scoped"){
                var spillFixture=Enumerable.Range(0,128).Select(i=>new string?[]{null,"B","b","A","a"}[i%5]).ToArray();
                Check(method,spillFixture,8192,StringComparer.OrdinalIgnoreCase,x=>x?.ToUpperInvariant(),false,requireSpill:true);
            }
            using var probe=new Measurements();
            using(var run=new GroupRun<string?>(method,1048576,StringComparer.Ordinal,x=>x,probe)){
                try{
                    _=run.Build(new[]{1,2},x=>x==2?throw new ExpectedSelectorException():"A",x=>"value").ToArray();
                    throw new InvalidDataException("Selector exception was not propagated.");
                }catch(ExpectedSelectorException){}
            }
            probe.VerifyClean();
            Console.WriteLine(JsonSerializer.Serialize(new{eventName="verified",method}));
        }
    }

    [LinqIntercept(false)]
    private static void Check(string method,string?[] source,long budget,StringComparer comparer,Func<string?,string?> canonical,bool setOrder,bool requireSpill=false){
        var rows=Enumerable.Range(0,source.Length);
        string Value(int index)=>(index%2).ToString(CultureInfo.InvariantCulture);
        var expected=rows.GroupBy(i=>source[i],Value,comparer).ToArray();
        if(setOrder){expected=expected.OrderBy(g=>g.Key is null).ToArray();}
        using var probe=new Measurements();
        IGrouping<string?,string>? held=null;
        using(var run=new GroupRun<string?>(method,budget,comparer,canonical,probe)){
            var actual=run.Build(rows,i=>source[i],Value,setOrder,comparer).ToArray();
            if(actual.Length!=expected.Length){throw new InvalidDataException($"{method}: group count");}
            for(var i=0;i<actual.Length;i++){
                if(actual[i].Key!=expected[i].Key||!actual[i].SequenceEqual(expected[i])||!actual[i].SequenceEqual(expected[i])){
                    throw new InvalidDataException($"{method}: wrong group at {i}");
                }
            }
            using(var early=run.Build(rows,i=>source[i],Value,setOrder,comparer).GetEnumerator()){
                if(early.MoveNext()){held=early.Current;}
            }
            if(held is not null&&!held.SequenceEqual(expected[0])){throw new InvalidDataException($"{method}: held group");}
            if(actual.Length>1){
                using var a=actual[0].GetEnumerator();
                using var b=actual[1].GetEnumerator();
                foreach(var pair in expected[0].Zip(expected[1])){
                    if(!a.MoveNext()||!b.MoveNext()||a.Current!=pair.First||b.Current!=pair.Second){
                        throw new InvalidDataException($"{method}: interleaved enumeration");
                    }
                }
            }
            if(requireSpill&&run.DiskPeak==0){throw new InvalidDataException("Expected a disk-backed lookup.");}
        }
        probe.VerifyClean();
    }

    private sealed class ExpectedSelectorException:Exception;

    internal sealed class Group<TKey,T>(TKey key,Func<IEnumerable<T>> elements):IGrouping<TKey,T>{
        public TKey Key=>key;
        public IEnumerator<T> GetEnumerator()=>elements().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}
