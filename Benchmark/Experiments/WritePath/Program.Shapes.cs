// SDB010 は、DB へ触れる手段を外の API へ渡すのを止める規則。渡す先は、この測定用のメソッドだけなので止める。
#pragma warning disable SDB010
using Seamless.Database;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using WritePath.Shape;
namespace WritePath;
internal static partial class Program{
    private sealed class ShapeProduct<TRow>(Shape.Database db,Table<int,TRow> table,Func<Shape.Database.TypedTransaction,long> sum,Func<TRow,int,TRow> with,Func<TRow,int> amountOf):IStore<TRow> where TRow:struct{
        private T Use<T>(bool writes,Func<TransactionCollection<int,TRow>,T> action){
            TransactionScope scope;
            if(writes){
                scope=db.BeginTransactionScopeAsync().AsTask().GetAwaiter().GetResult();
            }else{
                scope=Opened.Read(db).AsTask().GetAwaiter().GetResult();
            }
            try{
                var result=action(db.GetTransactionCollection(scope,table));
                if(writes){scope.CommitAsync().AsTask().GetAwaiter().GetResult();}
                return result;
            }finally{
                scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        public void Add(TRow[] rows)=>this.Use(true,all=>all.InsertRange(rows));
        public void Update(int[] keys,int amount)=>this.Use(true,all=>all.UpdateRange(keys,row=>with(row,amount)));
        public long Get(int[] keys)=>this.Use(false,all=>{
            var total=0L;
            foreach(var key in keys){
                all.TryGetValue(key,out var row);
                total+=amountOf(row);
            }
            return total;
        });
        public long Sum(){
            using var read=new Scope<Shape.Database.TypedTransaction>(db.BeginReadOnlyTransactionAsync().AsTask().GetAwaiter().GetResult());
            return sum(read.Value);
        }
        public TRow[] All()=>this.Use(false,static all=>{
            var rows=new List<TRow>();
            foreach(var row in all){rows.Add(row);}
            return rows.ToArray();
        });
        public void Dispose()=>db.Dispose();
    }
    /// <summary>行の形ごとに、追加・更新・1件読み・1列だけの合計を比べる。</summary>
    private static void Shapes(string root,int rounds,string[] shapes){
        static string Words(int seed,int length)=>string.Create(length,seed,static(to,seed)=>{
            for(var i=0;i<to.Length;i++){to[i]=(char)('a'+(seed+i*7)%26);}
        });
        var day=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
        foreach(var shape in shapes){
            switch(shape){
                case "fixed":Shaped<Fixed,FixedForm>(root,"64バイト固定",rounds,20000,static id=>new(id,id%1000,id,1,2,3,4,5,6),static db=>db.Fixeds,Shape.Queries.Fixed);break;
                case "text":Shaped<Text,TextForm>(root,"長い文字列(計480文字)",rounds,20000,static id=>new(id,id%1000,Words(id,20),Words(id,60),Words(id,400)),static db=>db.Texts,Shape.Queries.Text);break;
                case "nulls":Shaped<Nulls,NullsForm>(root,"NULLを含む12列",rounds,20000,id=>{
                    if(id%2==0){
                        return new(id,id%1000,id,null,3,null,id,null,day.AddSeconds(id),null,Words(id,12),null);
                    }else{
                        return new(id,id%1000,null,2,null,id,null,1.5,null,Words(id,12),null,Words(id,8));
                    }
                },static db=>db.NullRows,Shape.Queries.Nulls);break;
                case "wide":Shaped<Wide,WideForm>(root,"24列",rounds,20000,id=>new(id,id%1000,1,2,3,4,5,6,7,8,9,10,id,1,2,3,4,5,1.5,2.5,day,day.AddSeconds(id),Words(id,12),Words(id,12)),static db=>db.Wides,Shape.Queries.Wide);break;
                case "big":Shaped<Big,BigForm>(root,"1行4KB",rounds,5000,static id=>new(id,id%1000,Words(id,4000)),static db=>db.Bigs,Shape.Queries.Big);break;
                default:throw new ArgumentException(shape);
            }
        }
    }
    private static void Shaped<TRow,TForm>(string root,string label,int rounds,int rows,Func<int,TRow> make,Func<Shape.Database,Table<int,TRow>> table,Func<Shape.Database.TypedTransaction,long> sum) where TRow:struct where TForm:struct,IForm<TRow>{
        const int part=500;
        IStore<TRow> Product(bool optimistic){
            var db=new Shape.Database(Settings.Of(Path.Combine(root,label+optimistic),optimistic,true,1L<<30));
            return new ShapeProduct<TRow>(db,table(db),sum,static(row,amount)=>TForm.With(in row,amount),static row=>TForm.Amount(in row));
        }
        var methods=new (string Name,IStore<TRow> Store)[]{
            ("今",Product(false)),
            ("版付き",Product(true)),
            ("手書きA",new Manual<TRow,TRow,TForm,WholeRow<TRow,TForm>>(static row=>TForm.Amount(in row))),
            ("手書きB",new Manual<TRow,int,TForm,AmountOnly<TRow>>(static amount=>amount))
        };
        var model=Enumerable.Range(0,rows).Select(make).ToArray();
        foreach(var (_,store) in methods){
            for(var start=0;start<rows;start+=part){store.Add(model[start..Math.Min(rows,start+part)]);}
        }
        var random=new Random(42);
        var costs=new System.Collections.Generic.Dictionary<(string,int),List<Cost>>();
        var warm=6;
        var next=rows;
        for(var round=-warm;round<rounds;round++){
            var added=Enumerable.Range(next,part).Select(make).ToArray();
            next+=part;
            var keys=Enumerable.Range(0,part).Select(_=>random.Next(next)).Distinct().ToArray();
            var amount=random.Next(1000);
            model=[..model,..added];
            foreach(var key in keys){model[key]=TForm.With(in model[key],amount);}
            var expected=model.Sum(static row=>(long)TForm.Amount(in row));
            foreach(var operation in new[]{"まとめて追加","まとめて更新","1件読む","1列だけ合計"}){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+warm)%methods.Length;
                    var store=methods[i].Store;
                    var result=0L;
                    var cost=Metrics.Measure(root,static()=>(0,0),()=>{
                        if(operation=="まとめて追加"){
                            store.Add(added);
                        }else if(operation=="まとめて更新"){
                            store.Update(keys,amount);
                        }else if(operation=="1件読む"){
                            result=store.Get(keys);
                        }else{
                            result=store.Sum();
                        }
                    });
                    if(operation=="1件読む"&&result!=(long)keys.Length*amount||operation=="1列だけ合計"&&result!=expected){
                        throw new InvalidDataException($"{label} {operation} {methods[i].Name}: 結果が違います。");
                    }else{
                    }
                    var count=operation switch{"まとめて追加"=>part,"1列だけ合計"=>model.Length,_=>keys.Length};
                    if(round>=0){
                        if(!costs.TryGetValue((operation,i),out var list)){costs.Add((operation,i),list=[]);}
                        list.Add(cost with{Milliseconds=cost.Milliseconds/count,AllocatedKb=cost.AllocatedKb/count});
                    }else{
                    }
                }
            }
            if(round<0){Thread.Sleep(150);}
        }
        foreach(var ((operation,i),all) in costs){
            Console.WriteLine($"{label}\t{operation}\t{methods[i].Name}\t{Metrics.Middle(all.Select(static cost=>cost.Milliseconds))*1000:F3} µs/件 ({all.Min(static cost=>cost.Milliseconds)*1000:F3}〜{all.Max(static cost=>cost.Milliseconds)*1000:F3})\t確保 {Metrics.Middle(all.Select(static cost=>cost.AllocatedKb))*1024:F0} B/件");
        }
        foreach(var (name,store) in methods){
            var all=store.All().OrderBy(static row=>TForm.Id(in row)).ToArray();
            if(!all.SequenceEqual(model)){throw new InvalidDataException($"{label} {name}: 中身が違います。");}
            store.Dispose();
        }
        Console.WriteLine($"# {label}: 中身は、同じ操作をした配列と一致");
    }
}
