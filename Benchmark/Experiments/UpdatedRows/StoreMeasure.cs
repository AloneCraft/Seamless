using System.Diagnostics;
using System.Text.Json;
using Seamless.Collections.Partitioned;
using Seamless.Collections.Serializers;
using Seamless.Execution;
using Seamless.Transactions.Collections;
using HistoryStore=Seamless.Collections.Partitioned.HistoryStore;
using Store=Seamless.Execution.Store;
namespace UpdatedRows;

/// <summary>履歴の表だけを直接動かし、退避と読み戻しを比べる。</summary>
internal static class StoreMeasure{
    internal static void Run(string shape,int rounds){
        switch(shape){
            case "text40":Run(shape,rounds,static id=>Shapes.MakeText(id,40),Shapes.TextChanges);break;
            case "text1000":Run(shape,rounds,static id=>Shapes.MakeText(id,1000),Shapes.TextChanges);break;
            case "short":Run(shape,rounds,Shapes.MakeShort,Shapes.ShortChanges);break;
            case "wide":Run(shape,rounds,Shapes.MakeWide,Shapes.WideChanges);break;
            case "widefixed":Run(shape,rounds,Shapes.MakeWideFixed,Shapes.WideFixedChanges);break;
            default:throw new ArgumentException(shape);
        }
    }
    private static void Run<T>(string shape,int rounds,Func<int,T> make,Change<T>[] changes)where T:struct{
        var row=RowColumns.Default<T>();
        var random=new Random(17);
        var cells=(from change in changes from repeat in new[]{1,10,100} select (Change:change,Columns:new UpdatedColumns(row,change.Columns),Repeat:repeat)).ToArray();
        // 最初の1周は、機械語の作り直しを済ませるためで、結果に使わない
        for(var round=0;round<=rounds;round++){
            foreach(var cell in cells.OrderBy(_=>random.Next())){
                foreach(var (name,kept) in Modes.Store.OrderBy(_=>random.Next())){
                    var result=Trial(cell.Change,cell.Columns,cell.Repeat,make,kept);
                    if(round!=0){Console.WriteLine(JsonSerializer.Serialize(new{shape,least=HistoryStore.LeastSavedBytes,change=cell.Change.Name,repeat=cell.Repeat,mode=name,round,result},Modes.Json));}
                }
            }
        }
    }
    private struct Read:IHistoryStrategy<Read>{
        internal long Count,Sum;
        public static bool Invoke(ref Read self,ReadOnlySpan<byte> key,ReadOnlySpan<byte> row,long version,bool deleted){
            self.Count++;
            self.Sum+=row.Length+row[^1];
            return true;
        }
    }
    private static System.Collections.Generic.Dictionary<string,double> Trial<T>(Change<T> change,UpdatedColumns columns,int repeat,Func<int,T> make,KeptOnUpdate kept)where T:struct{
        var keys=20000/repeat;
        HistoryStore.Saving=kept;
        HistoryStore.KeptBytes=0;
        using var store=Store.CreateMemory(new(){MemoryBytes=1L<<30,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");
        var rows=new T[keys];
        var expected=0L;
        for(var id=0;id<keys;id++){
            rows[id]=make(id);
            var bytes=Auto<T>.Serialize(ref rows[id]);
            expected+=bytes.Length+bytes[^1];
            history.AppendCommittedVersion(BitConverter.GetBytes(id),bytes,1,false);
        }
        var result=new System.Collections.Generic.Dictionary<string,double>();
        Modes.Collect();
        var memory=store.Budget.MemoryBytes;
        var times=new long[keys*repeat];
        var allocated=0L;
        var pause=GC.GetTotalPauseDuration();
        var at=0;
        for(var version=2;version<repeat+2;version++){
            for(var id=0;id<keys;id++){
                rows[id]=change.Next(rows[id],version);
                var bytes=Auto<T>.Serialize(ref rows[id]);
                var key=BitConverter.GetBytes(id);
                var begin=Stopwatch.GetTimestamp();
                history.AppendCommittedVersion(key,bytes,version,false,columns);
                times[at++]=Stopwatch.GetTimestamp()-begin;
            }
        }
        result["gc"]=(GC.GetTotalPauseDuration()-pause).TotalMilliseconds;
        // 確保した量は、行を作る分を除くため、別に200件だけ更新して測る
        Array.Sort(times);
        result["update.p50"]=times[times.Length/2]*1e9/Stopwatch.Frequency;
        result["update.p99"]=times[(int)(times.Length*.99)]*1e9/Stopwatch.Frequency;
        result["update.mean"]=times.Average()*1e9/Stopwatch.Frequency;
        Modes.Collect();
        result["memory"]=(double)(store.Budget.MemoryBytes-memory)/times.Length;
        result["kept"]=(double)HistoryStore.KeptBytes/times.Length;
        for(var id=0;id<keys;id++){
            rows[id]=change.Next(rows[id],repeat+2);
        }
        var sample=Math.Min(keys,200);
        var samples=Enumerable.Range(0,sample).Select(id=>(Key:BitConverter.GetBytes(id),Row:Auto<T>.Serialize(ref rows[id]).ToArray())).ToArray();
        var before=GC.GetAllocatedBytesForCurrentThread();
        foreach(var (key,bytes) in samples){history.AppendCommittedVersion(key,bytes,repeat+2,false,columns);}
        allocated=GC.GetAllocatedBytesForCurrentThread()-before;
        result["allocated"]=(double)allocated/sample;
        result["scan.old"]=Scan(1,expected);
        result["scan.current"]=Scan(long.MaxValue,null);
        result["point.old"]=Point(1);
        result["point.current"]=Point(long.MaxValue);
        return result;
        double Scan(long version,long? sum){
            var best=new List<double>();
            for(var turn=0;turn<5;turn++){
                var read=new Read();
                var begin=Stopwatch.GetTimestamp();
                history.IterateRecords(ref read,version);
                best.Add(Stopwatch.GetElapsedTime(begin).TotalNanoseconds/keys);
                if(read.Count!=keys||sum is {} total&&read.Sum!=total){throw new InvalidDataException("読んだ中身が違う");}
            }
            best.Sort();
            return best[2];
        }
        double Point(long version){
            var picks=new Random(3);
            var count=Math.Min(keys*5,5000);
            var chosen=Enumerable.Range(0,count).Select(_=>BitConverter.GetBytes(picks.Next(keys))).ToArray();
            var begin=Stopwatch.GetTimestamp();
            foreach(var key in chosen){
                if(history.ReadVisibleRecord(key,version) is null){throw new InvalidDataException();}
            }
            return Stopwatch.GetElapsedTime(begin).TotalNanoseconds/count;
        }
    }
}
internal static class Modes{
    internal static readonly JsonSerializerOptions Json=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal static readonly (string Name,KeptOnUpdate Kept)[] Store=[("A",KeptOnUpdate.Row),("A'",KeptOnUpdate.Row),("B",KeptOnUpdate.Columns),("C1",KeptOnUpdate.OneRange),("C2",KeptOnUpdate.ManyRanges)];
    /// <summary>「A+列」は、変更集合に列の情報を載せるが、退避には使わない。載せる費用だけが分かる。</summary>
    internal static readonly (string Name,KeptOnUpdate Kept,bool Passes)[] Database=[("A",KeptOnUpdate.Row,false),("A'",KeptOnUpdate.Row,false),("A+列",KeptOnUpdate.Row,true),("B",KeptOnUpdate.Columns,true),("C1",KeptOnUpdate.OneRange,false),("C2",KeptOnUpdate.ManyRanges,false)];
    internal static void Collect(){GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();}
}
