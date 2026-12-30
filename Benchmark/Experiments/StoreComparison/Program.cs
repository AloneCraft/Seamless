using System.Diagnostics;
using System.Runtime.CompilerServices;
using Seamless.Collections.Partitioned;
using Seamless.Collections.Tsavorite;
using Seamless.Execution;
using Store=Seamless.Execution.Store;
// 同じキー、同じ行、同じメモリの上限で、Tsavorite 版と独自版の辞書を1人で使って比べる。方式の順番は毎回混ぜる。
// 引数: 作業フォルダー 行の形(fixed|text) 件数 回数 [測るもの(memory|saved)]
if(args.Length<4){
    Console.WriteLine("usage: StoreComparison directory fixed|text rows repeats [memory|saved]");
    return 1;
}
var directory=Path.GetFullPath(args[0]);
var rows=int.Parse(args[2]);
var repeats=int.Parse(args[3]);
var part="memory";
if(args.Length>4){
    part=args[4];
}
if(args[1]=="fixed"){
    Compare.Run<FixedRow,FixedRows>(directory,rows,repeats,part);
}else{
    Compare.Run<TextRow,TextRows>(directory,rows,repeats,part);
}
return 0;
static class Compare{
    public static void Run<TRow,TRows>(string directory,int rows,int repeats,string part) where TRow:struct where TRows:struct,IRows<TRow>{
        // 同じ版をもう1つ混ぜて、同じもの同士の差(揺れの幅)を見る
        string[] engines=["partitioned","tsavorite","partitioned-again"];
        var results=new System.Collections.Generic.Dictionary<(string Engine,string Phase),List<double>>();
        var random=new Random(5);
        var keys=new long[rows];
        for(var i=0;i<rows;i++){
            keys[i]=i;
        }
        var lookups=(long[])keys.Clone();
        random.Shuffle(lookups);
        var updates=(long[])keys.Clone();
        random.Shuffle(updates);
        var removes=(long[])keys.Clone();
        random.Shuffle(removes);
        var values=new TRow[rows];
        var changed=new TRow[rows];
        for(var i=0;i<rows;i++){
            values[i]=TRows.Of(i,0);
            changed[i]=TRows.Of(i,1);
        }
        for(var turn=0;turn<repeats+2;turn++){
            random.Shuffle(engines);
            foreach(var engine in engines){
                if(part=="memory"){
                    Memory<TRow>(engine,keys,lookups,updates,removes,values,changed,Add);
                }else{
                    Saved<TRow>(engine,Path.Combine(directory,engine+"-"+Guid.NewGuid().ToString("N")),keys,updates,values,changed,Add);
                }
                void Add(string phase,double value){
                    // 最初の2回は、機械語の作り直しを含むので捨てる
                    if(turn>1){
                        if(!results.TryGetValue((engine,phase),out var list)){
                            results.Add((engine,phase),list=[]);
                        }
                        list.Add(value);
                    }
                }
            }
        }
        Console.WriteLine($"rows={rows} repeats={repeats} row={typeof(TRow).Name} processors={Environment.ProcessorCount}");
        Console.WriteLine("phase | engine | median | min | max | per partitioned");
        foreach(var phase in results.Keys.Select(static key=>key.Phase).Distinct().ToArray()){
            //連続読みは Tsavorite にしかないので、独自版の普通の全件読みと比べる
            if(!results.TryGetValue(("partitioned",phase),out var basis)){
                basis=results[("partitioned","scan ns/row")];
            }
            var origin=Median(basis);
            foreach(var engine in new[]{"partitioned","partitioned-again","tsavorite"}){
                if(results.TryGetValue((engine,phase),out var list)){
                    Console.WriteLine($"{phase} | {engine} | {Median(list):F1} | {list.Min():F1} | {list.Max():F1} | {Median(list)/origin:F2}");
                }
            }
        }
    }
    private static double Median(List<double> values){
        var sorted=values.Order().ToArray();
        return sorted[sorted.Length/2];
    }
    private static double Time(int count,Action action){
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var start=Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start).TotalNanoseconds/count;
    }
    private static StoreLimits Limits()=>new(){MemoryBytes=8L<<30,DiskBytes=16L<<30};
    // Tsavorite は標準の索引では全件が入らないので、キー1つに32バイトの索引と、溢れないログを渡す
    private static TsavoriteTuning Tuning(int rows)=>new(){IndexSize=(long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)rows*32),PageSize=1L<<16,SegmentSize=1L<<26,LogMemorySize=1L<<30};
    private static Table<TRow> Create<TRow>(Store store,string engine,int rows) where TRow:struct{
        if(engine=="tsavorite"){
            return new TsavoriteTable<TRow>(store,rows,Tuning(rows));
        }else{
            return new PartitionedTable<TRow>(store,rows);
        }
    }
    private static void Memory<TRow>(string engine,long[] keys,long[] lookups,long[] updates,long[] removes,TRow[] values,TRow[] changed,Action<string,double> add) where TRow:struct{
        using var store=Store.CreateTemporary(Limits());
        var before=GC.GetTotalMemory(true);
        using var table=Create<TRow>(store,engine,keys.Length);
        add("add ns/row",Time(keys.Length,()=>table.Add(keys,values)));
        add("memory reserved MiB",store.Budget.MemoryBytes/1048576.0);
        add("managed heap growth MiB",(GC.GetTotalMemory(true)-before)/1048576.0);
        var found=0L;
        add("lookup ns/row",Time(lookups.Length,()=>found=table.Lookup(lookups)));
        Require(found==keys.Length,"lookup lost rows");
        add("missing lookup ns/row",Time(lookups.Length,()=>found=table.LookupMissing(lookups,keys.Length)));
        Require(found==0,"missing lookup found rows");
        add("update ns/row",Time(updates.Length,()=>table.Update(updates,changed)));
        add("scan ns/row",Time(keys.Length,()=>found=table.Scan()));
        Require(found==keys.Length,"scan lost rows");
        if(table.HasSequentialScan){
            add("sequential scan ns/row",Time(keys.Length,()=>found=table.ScanSequential()));
            Require(found==keys.Length,"sequential scan lost rows");
        }
        add("remove ns/row",Time(removes.Length,()=>table.Remove(removes)));
        Require(table.Scan()==0,"remove left rows");
    }
    private static void Saved<TRow>(string engine,string path,long[] keys,long[] updates,TRow[] values,TRow[] changed,Action<string,double> add) where TRow:struct{
        try{
            using(var store=Store.Open(path,Limits())){
                using var table=Create<TRow>(store,engine,keys.Length);
                table.Add(keys,values);
                add("first save ms",Time(1,()=>store.Save())/1e6);
                var part=updates[..Math.Max(1,updates.Length/100)];
                table.Update(part,changed);
                add("save after 1% update ms",Time(1,()=>store.Save())/1e6);
                add("saved files MiB",Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Sum(static file=>new FileInfo(file).Length)/1048576.0);
            }
            var found=0L;
            add("reopen to first row ms",Time(1,()=>{
                using var store=Store.Open(path,Limits());
                using var table=Create<TRow>(store,engine,keys.Length);
                found=table.Lookup(updates.AsSpan(0,1).ToArray());
            })/1e6);
            Require(found==1,"reopen lost the row");
            using(var store=Store.Open(path,Limits())){
                using var table=Create<TRow>(store,engine,keys.Length);
                Require(table.Scan()==keys.Length,"reopen lost rows");
            }
        }finally{
            if(Directory.Exists(path)){
                Directory.Delete(path,true);
            }
        }
    }
    private static void Require(bool condition,string message){
        if(!condition){
            throw new InvalidOperationException(message);
        }
    }
}
/// <summary>1つの方式の辞書。行ごとの呼び出しは中で回し、方式を分ける呼び出しは処理ごとに1回にする。</summary>
abstract class Table<TRow>:IDisposable where TRow:struct{
    public abstract bool HasSequentialScan{get;}
    public abstract void Add(long[] keys,TRow[] values);
    public abstract long Lookup(long[] keys);
    public abstract long LookupMissing(long[] keys,long offset);
    public abstract void Update(long[] keys,TRow[] values);
    public abstract long Scan();
    public virtual long ScanSequential()=>throw new NotSupportedException();
    public abstract void Remove(long[] keys);
    public abstract void Dispose();
}
sealed class PartitionedTable<TRow>:Table<TRow> where TRow:struct{
    private readonly Seamless.Collections.Partitioned.DictionaryStore<long,TRow> data;
    private readonly Seamless.Collections.Partitioned.Dictionary<long,TRow> table;
    public PartitionedTable(Store store,int rows){
        this.data=store.CreatePartitioned<long,TRow>("table",rows);
        this.table=this.data.Create();
    }
    public override bool HasSequentialScan=>false;
    public override void Add(long[] keys,TRow[] values){
        foreach(var key in keys){
            this.table.TryAdd(key,values[key]);
        }
    }
    public override long Lookup(long[] keys){
        var found=0L;
        foreach(var key in keys){
            if(this.table.TryGetValue(key,out _)){
                found++;
            }
        }
        return found;
    }
    public override long LookupMissing(long[] keys,long offset){
        var found=0L;
        foreach(var key in keys){
            if(this.table.TryGetValue(key+offset,out _)){
                found++;
            }
        }
        return found;
    }
    public override void Update(long[] keys,TRow[] values){
        foreach(var key in keys){
            this.table[key]=values[key];
        }
    }
    public override long Scan(){
        var count=0L;
        foreach(var _ in this.table){
            count++;
        }
        return count;
    }
    public override void Remove(long[] keys){
        foreach(var key in keys){
            this.table.Remove(key);
        }
    }
    public override void Dispose(){
        this.table.Dispose();
        this.data.Dispose();
    }
}
sealed class TsavoriteTable<TRow>:Table<TRow> where TRow:struct{
    private readonly Seamless.Collections.Tsavorite.DictionaryStore<long,TRow> data;
    private readonly Seamless.Collections.Tsavorite.IDictionary<long,TRow> table;
    public TsavoriteTable(Store store,int rows,TsavoriteTuning tuning){
        this.data=Seamless.Collections.Tsavorite.StoreExtensions.CreateTsavorite<long,TRow>(store,"table",tuning,rows);
        this.table=this.data.Create();
    }
    public override bool HasSequentialScan=>true;
    public override void Add(long[] keys,TRow[] values){
        foreach(var key in keys){
            this.table.TryAdd(key,values[key]);
        }
    }
    public override long Lookup(long[] keys){
        var found=0L;
        foreach(var key in keys){
            if(this.table.TryGetValue(key,out _)){
                found++;
            }
        }
        return found;
    }
    public override long LookupMissing(long[] keys,long offset){
        var found=0L;
        foreach(var key in keys){
            if(this.table.TryGetValue(key+offset,out _)){
                found++;
            }
        }
        return found;
    }
    public override void Update(long[] keys,TRow[] values){
        foreach(var key in keys){
            this.table[key]=values[key];
        }
    }
    public override long Scan(){
        var count=0L;
        foreach(var _ in (IEnumerable<KeyValuePair<long,TRow>>)this.table){
            count++;
        }
        return count;
    }
    public override long ScanSequential(){
        using var scan=Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential();
        return this.Scan();
    }
    public override void Remove(long[] keys){
        foreach(var key in keys){
            this.table.Remove(key);
        }
    }
    public override void Dispose(){
        this.table.Dispose();
        this.data.Dispose();
    }
}
interface IRows<TRow>{
    static abstract TRow Of(long key,int turn);
}
public record struct FixedRow{
    public long A{get;set;}
    public long B{get;set;}
    public Pad Rest;
}
[InlineArray(40)]public struct Pad{private byte first;}
readonly struct FixedRows:IRows<FixedRow>{
    public static FixedRow Of(long key,int turn)=>new(){A=key+turn,B=turn};
}
// 旧版は、文字列を含む行に直列化の印が必要
[MemoryPack.MemoryPackable]public partial record struct TextRow{
    public string Name{get;set;}
    public string City{get;set;}
    public string Note{get;set;}
    public int Count{get;set;}
    public int Turn{get;set;}
}
readonly struct TextRows:IRows<TextRow>{
    public static TextRow Of(long key,int turn)=>new(){Name="name-"+key,City="city-"+key%100,Note=new string((char)('a'+turn),20),Count=(int)key,Turn=turn};
}
