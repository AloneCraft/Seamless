// SDB010 は、DB へ触れる手段を外の API へ渡すのを止める規則。渡す先は、この測定用のメソッドだけなので止める。
#pragma warning disable SDB010
using System.Diagnostics;
using Seamless.Execution;
using WritePath.Shop;
namespace WritePath;
internal static partial class Program{
    /// <summary>既定の排他方式での、合計・結合・集計。1つの確認だけを外した物と、交互に測る。</summary>
    private static void Queries(string root,int rounds,int orderCount,int customerCount){
        var orders=Enumerable.Range(0,orderCount).Select(id=>new Order(id,(int)((uint)(id*2654435761L)%(uint)customerCount),id%8,id%1000,id,1,2,3,4,5)).ToArray();
        var customers=Enumerable.Range(0,customerCount).Select(static id=>new Customer(id,id%50,id,1,2,3,4,5,6)).ToArray();
        Shop.Database Open(string name,bool optimistic){
            var options=Settings.Of(Path.Combine(root,name),optimistic,true,2L<<30);
            var db=new Shop.Database(options);
            for(var start=0;start<Math.Max(orderCount,customerCount);start+=4096){
                using var tx=new Scope<Shop.Database.TypedTransaction>(db.BeginTransactionAsync().AsTask().GetAwaiter().GetResult());
                if(start<orderCount){tx.Value.Orders.InsertRange(orders[start..Math.Min(orderCount,start+4096)]);}
                if(start<customerCount){tx.Value.Customers.InsertRange(customers[start..Math.Min(customerCount,start+4096)]);}
                tx.Value.CommitAsync().AsTask().GetAwaiter().GetResult();
            }
            return db;
        }
        using var plain=Open("plain",false);
        using var versioned=Open("versioned",true);
        using var manual=new Shop.Manual(orders,customers);
        var regions=customers.ToDictionary(static row=>row.Id,static row=>row.Region);
        var expected=new System.Collections.Generic.Dictionary<string,object>{
            ["合計"]=orders.Where(static row=>row.Amount>=500).Sum(static row=>row.Amount*3L),
            ["結合"]=orders.Sum(row=>row.Amount*(long)regions[row.Customer]),
            ["集計"]=orders.GroupBy(static row=>row.Customer).Select(static group=>new Group(group.Key,group.Sum(static row=>(long)row.Amount),group.Count())).OrderBy(static row=>row.Key).ToArray()
        };
        object Run(string query,Shop.Database db,bool writable){
            Shop.Database.TypedTransaction transaction;
            if(writable){
                transaction=db.BeginTransactionAsync().AsTask().GetAwaiter().GetResult();
            }else{
                transaction=db.BeginReadOnlyTransactionAsync().AsTask().GetAwaiter().GetResult();
            }
            using var read=new Scope<Shop.Database.TypedTransaction>(transaction);
            return query switch{"合計"=>Shop.Queries.Sum(read.Value),"結合"=>Shop.Queries.Join(read.Value),_=>Shop.Queries.Groups(read.Value)};
        }
        var methods=new (string Name,Func<string,object?> Run)[]{
            ("今 読み取り専用",query=>Run(query,plain,false)),
            ("今 書き込みできる取引",query=>Run(query,plain,true)),
            ("版付き 読み取り専用",query=>Run(query,versioned,false)),
            ("確認を省く 読み取り専用",query=>{
                Trial.SkipsChecks=true;
                try{return Run(query,plain,false);}finally{Trial.SkipsChecks=false;}
            }),
            ("引き直しを省く 書き込みできる取引",query=>{
                Trial.SkipsReread=true;
                try{return Run(query,plain,true);}finally{Trial.SkipsReread=false;}
            }),
            ("手書き 1件ずつの列挙",query=>{
                if(query=="合計"){
                    return manual.SumEnumerated();
                }else{
                    return null;
                }
            }),
            ("手書きA",query=>query switch{"合計"=>manual.Sum(),"結合"=>manual.Join(),_=>manual.Groups()})
        };
        var warm=6;
        foreach(var query in new[]{"合計","結合","集計"}){
            var costs=methods.Select(static _=>new List<Cost>()).ToArray();
            for(var round=-warm;round<rounds;round++){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+warm)%methods.Length;
                    object? result=null;
                    var cost=Metrics.Measure(root,static()=>(0,0),()=>result=methods[i].Run(query));
                    if(result is null){continue;}
                    bool same;
                    if(result is Group[] groups){
                        same=groups.OrderBy(static row=>row.Key).SequenceEqual((Group[])expected[query]);
                    }else{
                        same=result.Equals(expected[query]);
                    }
                    if(!same){throw new InvalidDataException($"{query} {methods[i].Name}: 結果が違います。");}
                    if(round>=0){costs[i].Add(cost);}
                }
                if(round<0){Thread.Sleep(200);}
            }
            for(var i=0;i<methods.Length;i++){
                if(costs[i].Count==0){continue;}
                var all=costs[i];
                Console.WriteLine($"{query}\t{methods[i].Name}\t{Metrics.Middle(all.Select(static cost=>cost.Milliseconds)):F2} ms ({all.Min(static cost=>cost.Milliseconds):F2}〜{all.Max(static cost=>cost.Milliseconds):F2})\t1行 {Metrics.Middle(all.Select(static cost=>cost.Milliseconds))*1e6/orderCount:F0} ns\tCPU {Metrics.Middle(all.Select(static cost=>cost.Cpu)):F0} ms\t確保 {Metrics.Middle(all.Select(static cost=>cost.AllocatedKb))*1024/orderCount:F0} B/行");
            }
        }
        Console.WriteLine($"# {orderCount} 行と {customerCount} 行。結果は System.Linq と一致");
    }
}
