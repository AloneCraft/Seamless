using System.Diagnostics;
using Seamless.Execution;
using Seamless.Linq;
internal readonly record struct Wide(long A,long B,long C,long D,long E,long F,long G,long H,long I,long J,long K);
/// <summary>製品の部品で、検索表を1行ずつ引く形と、両方を分けて書く形を比べる。一時ファイルは OS の記憶に載る大きさなので、今の形にいちばん有利な条件になる。</summary>
internal static class Product{
    /// <summary>引数: product 作業フォルダー 相手の件数 引く件数 メモリMB 回数 スレッド数</summary>
    internal static void Run(string[] args){
        var inner=int.Parse(args[2]);
        var outer=int.Parse(args[3]);
        Directory.CreateDirectory(args[1]);
        var times=new Dictionary<bool,List<(double,double)>>{[false]=[],[true]=[]};
        for(var i=0;i<=int.Parse(args[5]);i++){
            foreach(var deferred in new[]{false,true}){
                using var scope=new ExecutionScope(new(){MemoryLimitBytes=long.Parse(args[4])<<20,TemporaryStorageLimitBytes=1L<<40,MaximumQueryWorkers=8,TemporaryDirectory=args[1]});
                var clock=Stopwatch.StartNew();
                using var lookup=new PartitionedLookupBuilder<long,Wide>(scope,null,int.Parse(args[6]));
                var limit=long.MaxValue;
                if(deferred){limit=0;}
                using var join=new DeferredJoin<long,Wide,Wide>(scope,lookup,null,limit);
                lookup.Build(to=>{for(var n=0L;n<inner;n++){to.Add(Key(n),new(n*3,n,1,2,3,4,5,6,7,8,9));}});
                var build=clock.Elapsed.TotalMilliseconds;
                var sum=0L;
                for(var n=0L;n<outer;n++){
                    var target=(long)((ulong)n*0xD6E8FEB86659FD93UL%(ulong)inner);
                    var row=new Wide(n,target,1,2,3,4,5,6,7,8,9);
                    if(!join.TryAdd(Key(target),row)){
                        foreach(var found in lookup.Match(Key(target))){sum=unchecked(sum*31+(n^found.A));}
                    }
                }
                foreach(var (row,found) in join.Read()){sum=unchecked(sum*31+(row.A^found.A));}
                if(sum!=Joins.Expected(inner,outer)){throw new InvalidDataException("結果が違います。");}
                if(i!=0){times[deferred].Add((build,clock.Elapsed.TotalMilliseconds));}
            }
        }
        foreach(var (deferred,all) in times){
            var name="1行ずつ引く";
            if(deferred){name="分けて書く";}
            all.Sort(static (a,b)=>a.Item2.CompareTo(b.Item2));
            Console.WriteLine($"{string.Join(' ',args[2..])}\t{name}\t作る {all[all.Count/2].Item1:F0} ms\t計 {all[all.Count/2].Item2:F0} ({all[0].Item2:F0}〜{all[^1].Item2:F0}) ms");
        }
    }
    private static long Key(long n)=>unchecked(n*0x1E3779B97F4A7C15L);
}
