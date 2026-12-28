using System.Diagnostics;
using MemoryPack;
using Seamless.Collections;
using Seamless.Collections.Partitioned;
using Store=Seamless.Execution.Store;
// 独自の保存先の行の形を比べる。公開の入口だけを使うので、形を変える前の版でも同じファイルをビルドして比べられる。
// 1人で使い、メモリに収まる。処理の順番は毎回混ぜる。
// 引数: 行の形(int|tuple|date|text) 件数 回数
if(args.Length!=3){
    Console.WriteLine("usage: SavedRows int|tuple|date|text rows repeats");
    return 1;
}
var rows=int.Parse(args[1]);
var repeats=int.Parse(args[2]);
var start=new DateTimeOffset(2026,12,26,0,0,0,TimeSpan.Zero);
switch(args[0]){
    case "int":
        Run<int,Numbers>(static i=>i*7,static i=>new(i*7,i,i*2L,i*3L,i),static row=>row.Count);
        break;
    case "tuple":
        // 組は、.NET が列を大きい順に並べ替えるので、整数だけでもメモリの並びと決めた形が違う
        Run<(int,long),NumberPair>(static i=>(i*7,i*3L),static i=>new(i*7,i*3L,i*2L,i),static row=>row.Count);
        break;
    case "date":
        Run<int,Dated>(static i=>i*7,i=>new(i*7,start.AddSeconds(i),i,start.AddMinutes(i),i),static row=>row.At);
        break;
    case "text":
        Run<string,Customer>(static i=>"customer-"+i*7,static i=>new("customer-"+i*7,"name-"+i,"東京都"+i%1000,i*3L,i),static row=>row.City);
        break;
    default:
        Console.WriteLine("unknown row "+args[0]);
        return 1;
}
return 0;
void Run<TKey,TRecord>(Func<int,TKey> keyOf,Func<int,TRecord> rowOf,System.Linq.Expressions.Expression<Func<TRecord,object?>> column) where TRecord:struct,IRecord<TKey>{
    using var store=Store.CreateTemporary(new(){MemoryBytes=8L<<30,DiskBytes=8L<<30});
    using var data=store.CreatePartitionedSet<TKey,TRecord>(rows);
    using var table=data.Create();
    // 集合には行を丸ごと書き換える入口がないので、辞書で測る
    using var pairData=store.CreatePartitioned<TKey,TRecord>(rows);
    using var pairs=pairData.Create();
    var keys=new TKey[rows];
    var records=new TRecord[rows];
    for(var i=0;i<rows;i++){
        keys[i]=keyOf(i);
        records[i]=rowOf(i);
        table.Add(records[i]);
        pairs.Add(keys[i],records[i]);
    }
    var order=Enumerable.Range(0,rows).ToArray();
    new Random(1).Shuffle(order);
    var columns=Seamless.Collections.Partitioned.Set<TKey,TRecord>.Columns(column);
    var sum=0L;
    (string Name,Action Do)[] all=[
        ("検索",()=>{
            foreach(var i in order){
                if(table.TryGetValue(keys[i],out var found)){
                    sum+=found.FirstBytes();
                }else{
                }
            }
        }),
        ("追加",()=>{
            using var other=store.CreatePartitionedSet<TKey,TRecord>(rows);
            using var target=other.Create();
            foreach(var i in order){
                target.Add(records[i]);
            }
            sum+=target.Count;
        }),
        ("行の更新",()=>{
            foreach(var i in order){
                pairs[keys[i]]=records[i];
            }
        }),
        ("列の更新",()=>{
            foreach(var i in order){
                if(table.Update(records[i],columns)){
                    sum++;
                }else{
                }
            }
        }),
        ("全件読み",()=>{
            foreach(var row in table){
                sum+=row.FirstBytes();
            }
        }),
    ];
    var results=all.Select(static _=>new List<(double Time,double Garbage)>()).ToArray();
    var turns=Enumerable.Range(0,all.Length).ToArray();
    var random=new Random(2);
    // .NET の実行時の最適化が終わるまで慣らす
    var warmUp=Stopwatch.StartNew();
    for(var turn=0;turn<repeats;){
        var warm=warmUp.Elapsed.TotalSeconds>6;
        random.Shuffle(turns);
        foreach(var n in turns){
            GC.Collect();
            var garbage=GC.GetAllocatedBytesForCurrentThread();
            var watch=Stopwatch.StartNew();
            all[n].Do();
            var time=watch.Elapsed.TotalNanoseconds/rows;
            if(warm){
                results[n].Add((time,(GC.GetAllocatedBytesForCurrentThread()-garbage)/(double)rows));
            }else{
            }
        }
        if(warm){
            turn++;
        }else{
        }
    }
    for(var n=0;n<all.Length;n++){
        var sorted=results[n].OrderBy(static each=>each.Time).ToArray();
        Console.WriteLine($"{args[0]} {rows} {all[n].Name}: {sorted[sorted.Length/2].Time:F1} ({sorted[0].Time:F1}〜{sorted[^1].Time:F1}) ごみ {sorted[0].Garbage:F0}");
    }
    GC.KeepAlive(sum);
}
/// <summary>整数だけの行。</summary>
internal readonly record struct Numbers(int Key,long Amount,long Total,long Balance,int Count):IRecord<int>;
/// <summary>組をキーにした、整数だけの行。</summary>
internal readonly record struct NumberPair(int Store,long Number,long Total,int Count):IRecord<(int,long)>{
    public (int,long) Key{get=>(this.Store,this.Number);init=>throw new NotSupportedException();}
}
/// <summary>日時のある行。</summary>
internal readonly record struct Dated(int Key,DateTimeOffset At,long Total,DateTimeOffset Ended,int Count):IRecord<int>;
/// <summary>文字列のある行。</summary>
[MemoryPackable]internal readonly partial record struct Customer(string Key,string Name,string City,long Points,int Count):IRecord<string>;
internal static class RowReading{
    /// <summary>読んだ行を使ったことにして、読み取りが最適化で消えないようにする。</summary>
    internal static int FirstBytes<T>(this T value) where T:struct=>System.Runtime.CompilerServices.Unsafe.As<T,int>(ref value);
}
