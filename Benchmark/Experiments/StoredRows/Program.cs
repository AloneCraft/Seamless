using System.Diagnostics;
using MemoryPack;
using Seamless.Collections.Partitioned;
using Seamless.Collections.Serializers;
using Store=Seamless.Execution.Store;
// 値に直して扱う場合と、書き出した形のまま扱う場合を比べる。1人で使い、メモリに収まる。方法の順番は毎回混ぜる。
// 引数: 行の形(text|number) 件数 回数
if(args.Length!=3){
    Console.WriteLine("usage: StoredRows text|number rows repeats");
    return 1;
}
var rows=int.Parse(args[1]);
var repeats=int.Parse(args[2]);
if(args[0]=="text"){
    Run(static i=>"customer-"+Scatter(i).ToString("x16"),static i=>new Customer("name-"+i,"city-"+i%1000,"note about the customer "+i,i,i*3L));
}else{
    Run(static i=>(long)(Scatter(i)>>1),static i=>new Numbers(i,i*2L,i*3L,i*4L,i*5L));
}
return 0;
static ulong Scatter(int i)=>unchecked((ulong)i*0x9E3779B97F4A7C15UL);
void Run<TKey,TValue>(Func<int,TKey> keyOf,Func<int,TValue> valueOf) where TKey:notnull{
    using var store=Store.CreateTemporary(new(){MemoryBytes=8L<<30,DiskBytes=8L<<30});
    using var data=store.CreatePartitioned<TKey,TValue>(rows);
    using var table=data.Create();
    // 前の半分は入れるキー、後ろの半分は入っていないキー
    var keys=new TKey[rows*2];
    var bytes=new byte[rows*2][];
    for(var i=0;i<keys.Length;i++){
        keys[i]=keyOf(i);
        bytes[i]=SavedForm<TKey>.EncodeKey(ref keys[i]).ToArray();
    }
    for(var i=0;i<rows;i++){
        table.Add(keys[i],valueOf(i));
    }
    var order=Enumerable.Range(0,rows*2).ToArray();
    new Random(1).Shuffle(order);
    order=order[..Math.Min(order.Length,400_000)];
    var hits=order.Where(i=>i<rows).ToArray();
    var row=Seamless.Collections.Partitioned.Dictionary<TKey,TValue>.CreateStoredRow();
    var output=new byte[1<<16];
    var sum=0L;
    (string Name,int Count,Action Do)[] all=[
        ("検索：値のキー",order.Length,()=>{
            foreach(var i in order){
                if(table.ContainsKey(keys[i])){
                    sum++;
                }else{
                }
            }
        }),
        ("検索：バイトのキー",order.Length,()=>{
            foreach(var i in order){
                if(table.ContainsKeyBytes(KeyBytes<TKey>.FromSerialized(bytes[i]))){
                    sum++;
                }else{
                }
            }
        }),
        ("検索：バイトのキーを値に戻してから",order.Length,()=>{
            foreach(var i in order){
                if(table.ContainsKey(SavedForm<TKey>.Decode(bytes[i]))){
                    sum++;
                }else{
                }
            }
        }),
        ("1行を写す：値にして、バイトに書き直す",hits.Length,()=>{
            foreach(var i in hits){
                table.TryGetValue(keys[i],out var value);
                var each=Auto<TValue>.Serialize(ref value!);
                each.CopyTo(output);
                sum+=each.Length;
            }
        }),
        ("1行を写す：バイトのキーで、バイトのまま",hits.Length,()=>{
            foreach(var i in hits){
                table.TryReadStoredRowByKeyBytes(KeyBytes<TKey>.FromSerialized(bytes[i]),row);
                row.Bytes.CopyTo(output);
                sum+=row.Bytes.Length;
            }
        }),
        ("全件を別の表へ写す：値で",rows,()=>{
            using var other=store.CreatePartitioned<TKey,TValue>(rows);
            using var target=other.Create();
            foreach(var pair in table){
                target.Add(pair.Key,pair.Value);
            }
            sum+=target.Count;
        }),
        ("全件を別の表へ写す：バイトのまま",rows,()=>{
            using var other=store.CreatePartitioned<TKey,TValue>(rows);
            using var target=other.Create();
            foreach(var each in table.ReadStoredRows()){
                target.TryAddStoredRow(each);
            }
            sum+=target.Count;
        }),
        ("全件のキーで別の表を引く：値で",rows,()=>{
            foreach(var pair in table){
                if(table.ContainsKey(pair.Key)){
                    sum++;
                }else{
                }
            }
        }),
        ("全件のキーで別の表を引く：バイトのまま",rows,()=>{
            foreach(var each in table.ReadStoredRows()){
                if(table.ContainsKeyBytes(each.Key)){
                    sum++;
                }else{
                }
            }
        }),
    ];
    var results=all.Select(static _=>new List<(double Time,double Garbage)>()).ToArray();
    var turns=Enumerable.Range(0,all.Length).ToArray();
    var random=new Random(2);
    // .NET の実行時の最適化が終わるまで慣らす。短いと、バイトの写し方が遅いまま測ってしまう
    var warmUp=Stopwatch.StartNew();
    for(var turn=0;turn<repeats;){
        var warm=warmUp.Elapsed.TotalSeconds>6;
        random.Shuffle(turns);
        foreach(var n in turns){
            GC.Collect();
            var garbage=GC.GetAllocatedBytesForCurrentThread();
            var watch=Stopwatch.StartNew();
            all[n].Do();
            var time=watch.Elapsed.TotalNanoseconds/all[n].Count;
            if(warm){
                results[n].Add((time,(GC.GetAllocatedBytesForCurrentThread()-garbage)/(double)all[n].Count));
            }else{
            }
        }
        if(warm){
            turn++;
        }else{
        }
    }
    Console.WriteLine($"{args[0]} {rows} 件（中央値、最小〜最大、ナノ秒／件。ごみはバイト／件）");
    for(var n=0;n<all.Length;n++){
        var sorted=results[n].OrderBy(static each=>each.Time).ToArray();
        Console.WriteLine($"{all[n].Name}: {sorted[sorted.Length/2].Time:F0} ({sorted[0].Time:F0}〜{sorted[^1].Time:F0}) ごみ {sorted[0].Garbage:F0}");
    }
    GC.KeepAlive(sum);
}
[MemoryPackable]internal partial record Customer(string Name,string City,string Note,long Points,long Since);
internal readonly record struct Numbers(long A,long B,long C,long D,long E);
