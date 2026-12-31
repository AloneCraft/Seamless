using System.Diagnostics;
using System.Runtime.CompilerServices;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
/// <summary>製品の表の全件の列挙を測る。読み方を変える前と後の版で、同じ引数で動かして比べる。</summary>
internal static class TableScan{
    [InlineArray(11)]private struct Payload{
        private long first;
    }
    /// <summary>引数: table 作業フォルダー spill|saved single|table|range 件数 メモリMB 回数 [並列の数]</summary>
    internal static void Run(string[] args){
        var folder=Path.Combine(args[1],"scan-"+Guid.NewGuid().ToString("N"));
        var saved=args[2]=="saved";
        var rows=int.Parse(args[4]);
        var limits=new StoreLimits{MemoryBytes=long.Parse(args[5])<<20,DiskBytes=1L<<40};
        var repeats=int.Parse(args[6]);
        var workers=1;
        if(args.Length>7){workers=int.Parse(args[7]);}
        Directory.CreateDirectory(folder);
        try{
            if(saved){
                using(var store=Store.Open(folder,new(){MemoryBytes=4L<<30,DiskBytes=1L<<40})){Build(store,args[3],rows,-1,0);}
                using var again=Store.Open(folder,limits);
                Build(again,args[3],0,repeats,workers);
            }else{
                using var store=Store.CreateTemporary(limits,folder);
                Build(store,args[3],rows,repeats,workers);
            }
        }finally{
            Directory.Delete(folder,true);
        }
        void Build(Store store,string kind,int count,int times,int parallel){
            if(kind=="single"){
                using var data=store.CreatePartitioned<long,Payload>("rows");
                using var table=data.Create();
                for(var i=0;i<count;i++){table.Add(i,Make(i));}
                Measure(times,store,()=>{var sum=0L;var n=0;foreach(var row in table){sum+=row.Key;n++;}return (n,sum);});
            }else if(kind=="table"){
                Shared<TableLock>(store,count,times,parallel);
            }else{
                Shared<RangeLock>(store,count,times,parallel);
            }
        }
        void Shared<TLock>(Store store,int count,int times,int parallel) where TLock:struct,ILockStrategy{
            using var data=store.CreatePartitioned<long,Payload,TLock>("rows");
            using(var table=data.BeginExclusive()){
                for(var i=0;i<count;i++){table.Add(i,Make(i));}
            }
            Measure(times,store,()=>{
                if(parallel>1){
                    var strategy=new Sum();
                    data.IterateParallel(ref strategy,parallel);
                    return (strategy.Count,strategy.Total);
                }else{
                    var sum=0L;var n=0;foreach(var row in data.ReadSnapshot()){sum+=row.Key;n++;}return (n,sum);
                }
            });
        }
        void Measure(int times,Store store,Func<(int,long)> scan){
            if(times<0){
                store.Save();
                return;
            }
            var elapsed=new List<double>();
            for(var i=0;i<=times;i++){
                var clock=Stopwatch.StartNew();
                var (count,sum)=scan();
                if(count!=rows||sum!=(long)rows*(rows-1)/2){throw new InvalidDataException($"行が違います。{count}件、合計{sum}");}
                if(i!=0){elapsed.Add(clock.Elapsed.TotalMilliseconds);}
            }
            if(times>0){
                elapsed.Sort();
                Console.WriteLine($"{Path.GetPathRoot(folder)} {string.Join(' ',args[2..])}\t{elapsed[elapsed.Count/2]:F0}\t({elapsed[0]:F0}〜{elapsed[^1]:F0}) ms\t空き {store.Budget.AvailableMemoryBytes>>10} KB");
            }
        }
    }
    private static Payload Make(long i){
        var row=new Payload();
        for(var j=0;j<11;j++){row[j]=i*j;}
        return row;
    }
    private struct Sum:Seamless.Collections.Iteration.IParallelStrategy<Sum,KeyValuePair<long,Payload>>{
        public int Count;
        public long Total;
        public static bool Invoke(ref Sum self,KeyValuePair<long,Payload> row){self.Count++;self.Total+=row.Key;return true;}
        public static Sum CreatePartial(in Sum seed)=>default;
        public static void Merge(ref Sum result,in Sum partial){result.Count+=partial.Count;result.Total+=partial.Total;}
    }
}
