using System.Diagnostics;
using System.Runtime.InteropServices;
using QueryExecution;
using Seamless.Database;
using Seamless.Transactions;
/// <summary>引数: フォルダー 注文の件数 客の件数 メモリの上限MB 使う人の数 回数 クエリ(,区切り) 方法(,区切り) [mem|cold]</summary>
internal static partial class Program{
    [StructLayout(LayoutKind.Sequential)]private struct IoCounters{internal ulong ReadOperations,WriteOperations,OtherOperations,ReadBytes,WriteBytes,OtherBytes;}
    [LibraryImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static partial bool GetProcessIoCounters(nint process,out IoCounters counters);
    private readonly record struct Cost(double Milliseconds,double Cpu,double Read,double Written,double Allocated,int Collections,double Reading,double Waiting);
    /// <summary>検証用の時計。製品の部品だけで動かすときは null。</summary>
    private static readonly Type? trial=typeof(DatabaseContainerOptions).Assembly.GetType("Seamless.Execution.Trial")??typeof(TransactionConcurrencyMode).Assembly.GetType("Seamless.Execution.Trial");
    private const System.Reflection.BindingFlags Hidden=System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic;
    private static readonly Action<Action> Reopen=trial?.GetMethod("Reopen",Hidden)!.CreateDelegate<Action<Action>>()??(static action=>action());
    /// <summary>行が少ないと1回が短すぎるので、続けて動かして割る。</summary>
    private static int repeats=1;
    private static double TrialTime(string name)=>trial is null?0:Stopwatch.GetElapsedTime(0,(long)trial.GetField(name,Hidden)!.GetValue(null)!).TotalMilliseconds;
    private static DatabaseContainerOptions Options(string root,long memory,int workers,bool inMemory=false)=>new(){
        TransactionConcurrency=TransactionConcurrencyMode.Optimistic,StorageMode=inMemory?DatabaseStorageMode.Memory:DatabaseStorageMode.Storage,
        StorageDirectory=Path.Combine(root,"data"),TemporaryDirectory=Path.Combine(root,"temporary"),
        ManagedMemoryLimitBytes=memory<<20,TemporaryStorageLimitBytes=64L<<30,MaximumQueryWorkers=workers,
        TransactionHistory=new(){MaxRetainedMemoryBytes=32L<<20,MaxRetainedStorageBytes=1L<<30,MaxMetadataBytes=64L<<20,MaintenanceReserveMemoryBytes=2L<<20,MaintenanceReserveStorageBytes=2L<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(15)}
    };
    private static async Task Main(string[] args){
        var root=args[0];
        var orders=int.Parse(args[1]);
        var customers=int.Parse(args[2]);
        var mode="";
        if(args.Length>8){
            mode=args[8];
            if(mode=="cold"){
                await Cold(args);
                return;
            }else{
            }
        }else{
        }
        repeats=Math.Max(1,200000/Math.Max(1,orders));
        var clock=Stopwatch.StartNew();
        using var db=new Database(Options(root,long.Parse(args[3]),int.Parse(args[4]),mode=="mem"));
        await Fill(db,orders,customers);
        Console.WriteLine($"# 注文 {orders} 客 {customers} 上限 {args[3]} MB 人 {args[4]} 準備 {clock.Elapsed.TotalSeconds:F1} 秒");
        var rounds=int.Parse(args[5]);
        await using var transaction=await db.BeginReadOnlyTransactionAsync();
        if(rounds==0){
            // 結果だけを並べて見る
            foreach(var query in args[6].Split(',')){
                foreach(var method in args[7].Split(',')){
                    Console.WriteLine($"{query}\t{method}\t{Describe(Run(method,query,transaction))}");
                }
            }
            return;
        }
        foreach(var query in args[6].Split(',')){
            var methods=args[7].Split(',');
            var all=methods.ToDictionary(static name=>name,static _=>new List<Cost>());
            string? expected=null;
            for(var round=-4;round<rounds;round++){
                for(var n=0;n<methods.Length;n++){
                    // 回ごとに始める方法をずらす
                    var method=methods[(n+Math.Abs(round))%methods.Length];
                    var (cost,result)=Measure(()=>Run(method,query,transaction));
                    var text=Describe(result);
                    if(expected is null){
                        expected=text;
                    }else if(expected!=text){
                        throw new InvalidDataException($"{query} の {method} の結果が違います。");
                    }else{
                    }
                    if(round>=0){all[method].Add(cost);}
                }
                if(round<0){Thread.Sleep(250);}
            }
            foreach(var method in methods){
                var list=all[method].OrderBy(static cost=>cost.Milliseconds).ToArray();
                var middle=list[list.Length/2];
                Console.WriteLine($"{query}\t{method}\t{middle.Milliseconds:F4}\t({list[0].Milliseconds:F4}〜{list[^1].Milliseconds:F4}) ms\tコア {list.Average(static cost=>cost.Cpu/cost.Milliseconds):F2}\t読 {middle.Read:F1} 書 {middle.Written:F1} 確保 {middle.Allocated:F1} MB\tGC {middle.Collections}\t読む間 {middle.Reading:F1} 待つ間 {middle.Waiting:F1} ms");
            }
        }
        var usage=db.ResourceUsage;
        using var self=Process.GetCurrentProcess();
        Console.WriteLine($"# いちばん多く使ったメモリ {self.PeakWorkingSet64>>20} MB、予算の中では {usage.PeakMemoryBytes>>20} MB");
        Console.WriteLine($"# {usage}");
    }
    private static object Run(string method,string query,Database.TypedTransaction transaction)=>method switch{
        "生成"=>Calls.Transaction(query,transaction),
        "生成I"=>Calls.Reader(query,transaction),
        "手書A"=>Manual.Run(query,transaction,false),
        "手書B"=>Manual.Run(query,transaction,true),
        "Linq"=>Linq(query,transaction.Orders,transaction.Customers),
        _=>throw new ArgumentException(method)
    };
    private static object Linq(string query,IEnumerable<Order> orders,IEnumerable<Customer> customers)=>query switch{
        "sum"=>orders.Where(static row=>row.Amount>=500).Select(static row=>row.Amount*3L).Sum(),
        "array"=>orders.Where(static row=>row.Amount>=500).Select(static row=>new Named(row.Id,row.Customer,row.Amount)).ToArray(),
        "join"=>orders.Join(customers,static row=>row.Customer,static row=>row.Id,static(left,right)=>left.Amount*(long)right.Region).Sum(),
        "lookup"=>customers.Join(orders,static row=>row.Id,static row=>row.Customer,static(left,right)=>left.Region*(long)right.Amount).Sum(),
        "groups"=>orders.GroupBy(static row=>row.Customer).Select(static group=>new Group(group.Key,group.Sum(static row=>(long)row.Amount),group.Count())).ToArray(),
        "first"=>orders.OrderBy(static row=>row.Amount).ThenBy(static row=>row.Id).Take(100).ToArray(),
        "distinct"=>orders.Select(static row=>row.Customer).Distinct().Count(),
        "view"=>orders.Where(static row=>row.Amount>=500).Join(customers,static row=>row.Customer,static row=>row.Id,static(left,right)=>left.Amount*(long)right.Region).Sum(),
        _=>throw new ArgumentException(query)
    };
    /// <summary>順番を決めていない結果は、キーで並べてから比べる。</summary>
    private static string Describe(object result){
        var hash=new HashCode();
        switch(result){
            case Named[] rows:
                foreach(var row in rows.OrderBy(static row=>row.Id)){hash.Add(row);}
                return rows.Length+":"+hash.ToHashCode();
            case Group[] rows:
                foreach(var row in rows.OrderBy(static row=>row.Key)){hash.Add(row);}
                return rows.Length+":"+hash.ToHashCode();
            case Order[] rows:
                foreach(var row in rows){hash.Add(row);}
                return rows.Length+":"+hash.ToHashCode();
            default:
                return result.ToString()!;
        }
    }
    private static (Cost,object) Measure(Func<object> run){
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using var process=Process.GetCurrentProcess();
        GetProcessIoCounters(process.Handle,out var before);
        var allocated=GC.GetTotalAllocatedBytes(true);
        var collections=GC.CollectionCount(0);
        var reading=TrialTime("ReadTicks");
        var waiting=TrialTime("WaitTicks");
        var cpu=process.TotalProcessorTime;
        var start=Stopwatch.GetTimestamp();
        var result=run();
        for(var i=1;i<repeats;i++){result=run();}
        var elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds/repeats;
        process.Refresh();
        cpu=process.TotalProcessorTime-cpu;
        GetProcessIoCounters(process.Handle,out var after);
        return (new(elapsed,cpu.TotalMilliseconds/repeats,(after.ReadBytes-before.ReadBytes)/1048576.0,(after.WriteBytes-before.WriteBytes)/1048576.0,(GC.GetTotalAllocatedBytes(true)-allocated)/1048576.0/repeats,GC.CollectionCount(0)-collections,TrialTime("ReadTicks")-reading,TrialTime("WaitTicks")-waiting),result);
    }
    private static async Task Fill(Database db,int orders,int customers){
        await using(var check=await db.BeginReadOnlyTransactionAsync()){
            if(check.Orders.LongCount()==orders&&check.Customers.LongCount()==customers){return;}
        }
        const int batch=4096;
        for(var start=0;start<customers;start+=batch){
            await using var write=await db.BeginTransactionAsync();
            write.Customers.InsertRange(Enumerable.Range(start,Math.Min(batch,customers-start)).Select(static n=>new Customer(n,n%97,n*3L,1,2,3,4,5,6)));
            await write.CommitAsync();
        }
        for(var start=0;start<orders;start+=batch){
            await using var write=await db.BeginTransactionAsync();
            write.Orders.InsertRange(Enumerable.Range(start,Math.Min(batch,orders-start)).Select(n=>{
                var mixed=(uint)((ulong)n*0x9E3779B97F4A7C15UL>>32);
                return new Order(n,(int)(mixed%(uint)customers),n%8,(int)(mixed>>8)%1000,1,2,3,4,5,6);
            }));
            await write.CommitAsync();
        }
        if(db.Options.StorageMode==DatabaseStorageMode.Storage){
            await db.CheckpointTransactionsAsync();
        }else{
        }
    }
    /// <summary>OS の控えを毎回捨ててから、開いて1回だけ動かす。</summary>
    private static async Task Cold(string[] args){
        var root=args[0];
        var data=Path.Combine(root,"data");
        var methods=args[7].Split(',');
        foreach(var query in args[6].Split(',')){
            // 機械語を作る時間を外すため、控えのある状態で先に動かす
            for(var i=0;i<6;i++){
                foreach(var method in methods){await Once(method,query,false);}
                Thread.Sleep(150);
            }
            foreach(var cold in new[]{true,false}){
                var all=methods.ToDictionary(static name=>name,static _=>new List<(Cost Cost,double Disk)>());
                for(var round=0;round<int.Parse(args[5]);round++){
                    for(var n=0;n<methods.Length;n++){
                        var method=methods[(n+round)%methods.Length];
                        all[method].Add(await Once(method,query,cold));
                    }
                }
                foreach(var method in methods){
                    var list=all[method].OrderBy(static one=>one.Cost.Milliseconds).ToArray();
                    var middle=list[list.Length/2];
                    var name=cold?"控えなし":"控えあり";
                    Console.WriteLine($"{query}\t{name}\t{method}\t{middle.Cost.Milliseconds:F1}\t({list[0].Cost.Milliseconds:F1}〜{list[^1].Cost.Milliseconds:F1}) ms\tCPU {middle.Cost.Cpu:F0} ms\t読む間 {middle.Cost.Reading:F1} 待つ間 {middle.Cost.Waiting:F1} ms\t頼んだ読み {middle.Cost.Read:F1} MB\tディスク {middle.Disk:F1} MB");
                }
            }
        }
        async Task<(Cost,double)> Once(string method,string query,bool cold){
            if(cold){
                Disk.Forget(data);
            }else{
            }
            if(method=="読むだけ"){
                var start=Disk.Read(root);
                var (only,_)=Measure(()=>Disk.ReadAll(data));
                return (only,(Disk.Read(root)-start)/1048576.0);
            }else{
            }
            using var db=new Database(Options(root,long.Parse(args[3]),int.Parse(args[4])));
            await using var transaction=await db.BeginReadOnlyTransactionAsync();
            if(cold){
                // 開くときに全体を確かめるので、もう控えに載っている
                Reopen(()=>Disk.Forget(data));
            }else{
            }
            var before=Disk.Read(root);
            var (cost,_)=Measure(()=>Run(method,query,transaction));
            return (cost,(Disk.Read(root)-before)/1048576.0);
        }
    }
}
