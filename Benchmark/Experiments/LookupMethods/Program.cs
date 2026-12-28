using System.Diagnostics;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
// 複数のキーをまとめて引く3つの処理と、統計で選ぶ場合を、交互に測る。
// 引数: 行の形(fixed/text) 表の件数 ファイルへ溢れさせる割合(%) まとめる件数(カンマ区切り) 引くキー(hit/miss/hot)
if(args.Length<5){
    Console.WriteLine("usage: LookupMethods fixed|text rows spillPercent batch[,batch...] hit|miss|hot");
    return 1;
}
var rows=int.Parse(args[1]);
var spill=int.Parse(args[2]);
var batches=args[3].Split(',').Select(int.Parse).ToArray();
if(args[0]=="fixed"){
    Measure<long,Wide>(static i=>(long)i*7919,static i=>new(i,i*2L,i*3L),32);
}else{
    Measure<string,string>(static i=>"customer-"+i,static i=>new string((char)('a'+i%26),20+i%40),88);
}
return 0;
void Measure<TKey,TValue>(Func<int,TKey> key,Func<int,TValue> value,int rowBytes) where TKey:notnull{
    // 索引は全部メモリに残るので、行の分のメモリだけを減らして溢れさせる。実際に溢れた割合は、結果に出す
    var memory=1L<<30;
    if(spill!=0){
        memory=512L*(long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)Math.Max(16,rows/64*3/2))+(long)rows*rowBytes*(100-spill)/100+(1L<<20);
    }
    using var store=Store.CreateTemporary(new(){MemoryBytes=memory,DiskBytes=8L<<30});
    using var data=store.CreatePartitioned<TKey,TValue>("table",rows);
    using var table=data.Create();
    for(var i=0;i<rows;i++){
        table[key(i)]=value(i);
    }
    LookupMethod?[] methods=[LookupMethod.OneByOne,LookupMethod.Prefetch,LookupMethod.Scan,null];
    foreach(var batch in batches){
        var keys=new TKey[batch];
        var values=new TValue[batch];
        var found=new bool[batch];
        var samples=methods.Select(static _=>new List<double>()).ToArray();
        var random=new Random(batch+rows);
        var chosen=new System.Collections.Generic.Dictionary<LookupMethod,int>();
        var fraction=0.0;
        // 溢れている時は、引いた行がメモリへ戻って割合が変わるので、少なめに引く
        var limit=Stopwatch.StartNew();
        for(var turn=0;turn<2000&&(turn<9||limit.ElapsedMilliseconds<2500);turn++){
            // 直前の処理がメモリに残した行の影響を受けるので、順番を毎回混ぜる
            int[] order=[0,1,2,3];
            random.Shuffle(order);
            foreach(var at in order){
                if(methods[at]==LookupMethod.Scan&&turn>=3&&samples[at].Min()>samples[0].Min()*20){
                    continue;
                }
                // 短すぎて測れないまとまりは、続けて何度か引いて1件あたりに直す
                var repeat=Math.Max(1,2048/batch);
                if(methods[at]==LookupMethod.Scan){
                    repeat=1;
                }
                var elapsed=0L;
                for(var r=0;r<repeat;r++){
                    for(var i=0;i<batch;i++){
                        var number=random.Next(rows);
                        if(args[4]=="hot"){
                            number%=Math.Max(1,rows/100);
                        }else if(args[4]=="miss"){
                            number+=rows;
                        }
                        keys[i]=key(number);
                    }
                    var start=Stopwatch.GetTimestamp();
                    table.TryGetValues(keys,values,found,methods[at]);
                    elapsed+=Stopwatch.GetTimestamp()-start;
                }
                samples[at].Add(elapsed*1e9/Stopwatch.Frequency/batch/repeat);
                if(methods[at] is null){
                    foreach(var step in table.LastLookup){
                        chosen[step.Method]=chosen.GetValueOrDefault(step.Method)+1;
                        fraction=step.SpilledFraction;
                    }
                }
            }
        }
        var medians=samples.Select(static s=>s.Order().ElementAt(s.Count/2)).ToArray();
        Console.WriteLine($"{args[0],-5} {args[4],-4} rows {rows,9} spill {fraction*100,3:F0}% batch {batch,8}: one {medians[0],8:F1} prefetch {medians[1],8:F1} scan {medians[2],10:F1} auto {medians[3],8:F1} ns/key  {string.Join(",",chosen.Select(static c=>c.Key+"x"+c.Value))}");
    }
}
readonly record struct Wide(long A,long B,long C);
