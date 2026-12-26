using System.Diagnostics;
using System.Runtime.InteropServices;
using Seamless.Collections.Partitioned;
using Seamless.Collections.Persisted;
using Seamless.Execution;
using Store=Seamless.Execution.Store;
// 索引の置き場所だけを替えて測る。1人で使う。方法の順番は毎回混ぜる。
// 引数: 行の形(number|pair|text) 件数 上限のメモリMB(0なら溢れない) 方法(カンマ区切り) 回数
if(args.Length<3){
    Console.WriteLine("usage: IndexPlacements number|pair|text rows memoryMB [memory,mapped,move,persisted,managed] [repeats]");
    return 1;
}
var shape=args[0];
var rows=int.Parse(args[1]);
var limit=long.Parse(args[2])<<20;
if(limit==0){
    limit=8L<<30;
}
string[] methods=["memory","mapped","move","persisted"];
if(args.Length>3){
    methods=args[3].Split(',');
}
var repeats=5;
if(args.Length>4){
    repeats=int.Parse(args[4]);
}
var random=new Random(1);
// 前の半分は入れるキー、後ろの半分は入っていないキー
var keys=new long[rows*2];
for(var i=0;i<keys.Length;i++){
    keys[i]=(long)(unchecked((ulong)i*0x9E3779B97F4A7C15UL)>>1);
}
var probes=(long[])keys.Clone();
random.Shuffle(probes);
probes=probes[..Math.Min(probes.Length,2_000_000)];
var texts=new System.Collections.Generic.Dictionary<long,string>();
if(shape=="text"){
    foreach(var key in keys){
        texts.Add(key,"customer-"+key.ToString("x16"));
    }
}
var results=methods.ToDictionary(method=>method,_=>new List<Result>());
for(var turn=0;turn<=repeats;turn++){
    random.Shuffle(methods);
    foreach(var method in methods){
        GC.Collect();
        var result=Run(method);
        if(turn!=0&&result is not null){
            results[method].Add(result);
        }
    }
}
foreach(var (method,runs) in results.OrderBy(pair=>pair.Key)){
    if(runs.Count==0){
        Console.WriteLine($"{method,-10} {shape,-6} rows {rows} mem {args[2],4}: 上限に入らない");
    }else{
        Console.WriteLine($"{method,-10} {shape,-6} rows {rows} mem {args[2],4}: add {Median(r=>r.Add),6:F0} ({runs.Min(r=>r.Add):F0}-{runs.Max(r=>r.Add):F0}) find {Median(r=>r.Find),6:F0} ({runs.Min(r=>r.Find):F0}-{runs.Max(r=>r.Find):F0}) dispose {Median(r=>r.Dispose),6:F1} ms | mapped {runs[0].Mapped/1024} KB disk {runs[0].Disk>>20} MB");
    }
    double Median(Func<Result,double> value)=>runs.Select(value).Order().ElementAt(runs.Count/2);
}
return 0;
Result? Run(string method){
    using var store=Store.CreateTemporary(new(){MemoryBytes=limit,DiskBytes=16L<<30});
    var placement=method switch{"mapped"=>IndexPlacement.Mapped,"move"=>IndexPlacement.MoveWhenFull,_=>IndexPlacement.Memory};
    try{
        if(method=="managed"){
            // 標準の集合に、文字列をそのまま持つ。使うメモリは数えない
            if(shape=="text"){
                var set=new System.Collections.Generic.HashSet<string>();
                return Time(new Target(key=>set.Add(texts[key]),key=>set.Contains(texts[key]),()=>0,()=>0,()=>{}));
            }else{
                var set=new System.Collections.Generic.HashSet<long>();
                return Time(new Target(key=>set.Add(key),set.Contains,()=>0,()=>0,()=>{}));
            }
        }else if(method=="persisted"){
            if(shape=="pair"){
                var scope=new ExecutionScope(new(){MemoryLimitBytes=limit,TemporaryStorageLimitBytes=16L<<30});
                var index=new ScopedByteIndex(scope);
                return Time(new Target(key=>index.Set(MemoryMarshal.AsBytes(new ReadOnlySpan<long>(in key)),key),key=>index.TryGetValue(MemoryMarshal.AsBytes(new ReadOnlySpan<long>(in key)),out _),()=>0,()=>scope.Budget.TemporaryStorageBytes,()=>{index.Dispose();scope.Dispose();}));
            }else if(shape=="number"){
                var set=store.CreatePersistedHashSet<long>("rows");
                return Time(new Target(key=>set.Add(key),set.Contains,()=>0,()=>store.Budget.TemporaryStorageBytes,set.Dispose));
            }else{
                var set=store.CreatePersistedHashSet<string>("rows");
                return Time(new Target(key=>set.Add(texts[key]),key=>set.Contains(texts[key]),()=>0,()=>store.Budget.TemporaryStorageBytes,set.Dispose));
            }
        }else if(shape=="pair"){
            using var data=store.CreatePartitioned<long,long>(index:placement);
            using var target=data.Create();
            return Time(new Target(key=>target[key]=key,target.ContainsKey,()=>data.MappedIndexBytes,()=>store.Budget.TemporaryStorageBytes,data.Dispose));
        }else if(shape=="number"){
            using var data=store.CreatePartitionedHashSet<long>(index:placement);
            using var target=data.Create();
            return Time(new Target(key=>target.Add(key),target.Contains,()=>data.MappedIndexBytes,()=>store.Budget.TemporaryStorageBytes,data.Dispose));
        }else{
            using var data=store.CreatePartitionedHashSet<string>(index:placement);
            using var target=data.Create();
            return Time(new Target(key=>target.Add(texts[key]),key=>target.Contains(texts[key]),()=>data.MappedIndexBytes,()=>store.Budget.TemporaryStorageBytes,data.Dispose));
        }
    }catch(ResourceLimitException){
        return null;
    }
}
Result Time(Target target){
    var watch=Stopwatch.StartNew();
    for(var i=0;i<rows;i++){
        target.Add(keys[i]);
    }
    var add=watch.Elapsed.TotalNanoseconds/rows;
    watch.Restart();
    var hits=0L;
    foreach(var key in probes){
        if(target.Find(key)){
            hits++;
        }
    }
    var find=watch.Elapsed.TotalNanoseconds/probes.Length;
    if(Math.Abs(hits*2-probes.Length)>probes.Length/50){
        throw new InvalidOperationException($"見つかった数が合わない: {hits}/{probes.Length}");
    }
    var mapped=target.Mapped();
    var disk=target.Disk();
    watch.Restart();
    target.Dispose();
    return new(add,find,watch.Elapsed.TotalMilliseconds,mapped,disk);
}
internal sealed record Target(Action<long> Add,Func<long,bool> Find,Func<long> Mapped,Func<long> Disk,Action Dispose);
internal sealed record Result(double Add,double Find,double Dispose,long Mapped,long Disk);
