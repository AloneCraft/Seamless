// SDB010 は、DB へ触れる手段を外の API へ渡すのを止める規則。渡す先は、この測定用のメソッドだけなので止める。
#pragma warning disable SDB010
using System.Diagnostics;
using Seamless.Execution;
namespace WritePath;
internal static partial class Program{
    /// <summary>1件ずつ引く。表は全部メモリにある。</summary>
    private static void Points(string root,string[] methods,int rounds,int rows){
        const int operations=20000;
        var engines=methods.Select(name=>Engines.Open(name,Path.Combine(root,name),false,1L<<30)).ToArray();
        var models=engines.Select(engine=>Fill(engine,rows,false)).ToArray();
        var costs=new Dictionary<(string,int),List<Cost>>();
        var random=new Random(42);
        for(var round=-6;round<rounds;round++){
            var keys=Enumerable.Range(0,operations).Select(_=>random.Next(rows)).ToArray();
            foreach(var kind in new[]{"主キー、1件ごとに取引","主キー、取引なし","無いキー、1件ごとに取引","主キー、1つの取引で全部","無いキー、1つの取引で全部"}){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+6)%methods.Length;
                    var engine=engines[i];
                    // 版付きの表は、取引なしでは読めない(例外になる)
                    if(kind=="主キー、取引なし"&&(engine is not IProduct||methods[i]=="版付き")){continue;}
                    var shift=0;
                    if(kind.StartsWith("無い",StringComparison.Ordinal)){shift=rows;}
                    var used=keys.Select(key=>key+shift).ToArray();
                    var expected=0L;
                    if(shift==0){expected=keys.Sum(key=>(long)models[i][key].Amount);}
                    var sum=0L;
                    var cost=Metrics.Measure(root,()=>LogOf(engine),()=>{
                        if(kind.EndsWith("全部",StringComparison.Ordinal)){
                            sum=engine.Sum(used);
                        }else if(kind=="主キー、取引なし"){
                            var product=(IProduct)engine;
                            foreach(var key in used){
                                if(product.TryGetDirect(key,out var row)){sum+=row.Amount;}
                            }
                        }else{
                            foreach(var key in used){
                                if(engine.TryGet(key,out var row)){sum+=row.Amount;}
                            }
                        }
                    });
                    if(sum!=expected){throw new InvalidDataException($"{kind} {methods[i]}: {sum} と {expected}");}
                    if(round>=0){
                        if(!costs.TryGetValue((kind,i),out var list)){costs.Add((kind,i),list=[]);}
                        list.Add(cost);
                    }else{
                    }
                }
            }
            if(round<0){Thread.Sleep(200);}
        }
        foreach(var ((kind,i),all) in costs){Short(kind,methods[i],all,operations);}
        // 索引の列で引く
        costs.Clear();
        var queries=new List<(string Kind,string Method,Func<int,long> Run)>();
        for(var i=0;i<engines.Length;i++){
            if(engines[i] is Manual{HasIndexes:true} manual){
                queries.Add(("索引の列で1つの値",methods[i],value=>manual.SumWhere(0,value,value+1)));
                queries.Add(("索引の列で範囲(10個の値)",methods[i],value=>manual.SumWhere(0,value,value+10)));
            }else if(engines[i] is IProduct{Database:Plain.Database plain}){
                queries.Add(("主キーをWhereで指定",methods[i],value=>{using var read=new Lease(plain);return Plain.Queries.Key(read.Transaction,value);}));
                queries.Add(("索引の列で1つの値",methods[i],value=>{using var read=new Lease(plain);return Plain.Queries.Group(read.Transaction,value);}));
                queries.Add(("索引の列で範囲(10個の値)",methods[i],value=>{using var read=new Lease(plain);return Plain.Queries.Range(read.Transaction,value,value+10);}));
            }else if(engines[i] is IProduct{Database:Index1.Database index}){
                queries.Add(("索引の列で1つの値",methods[i],value=>{using var read=new Lease1(index);return Index1.Queries.Group(read.Transaction,value);}));
                queries.Add(("索引の列で範囲(10個の値)",methods[i],value=>{using var read=new Lease1(index);return Index1.Queries.Range(read.Transaction,value,value+10);}));
            }else{
            }
        }
        var model=models[0];
        foreach(var group in queries.GroupBy(static query=>query.Kind)){
            var all=group.ToArray();
            var times=all.Select(static _=>new List<Cost>()).ToArray();
            for(var round=-6;round<rounds;round++){
                var value=random.Next(Groups-10);
                long expected;
                if(group.Key=="主キーをWhereで指定"){
                    expected=model[value].Amount;
                }else if(group.Key=="索引の列で1つの値"){
                    expected=model.Values.Where(row=>row.Group==value).Sum(static row=>(long)row.Amount);
                }else{
                    expected=model.Values.Where(row=>row.Group>=value&&row.Group<value+10).Sum(static row=>(long)row.Amount);
                }
                for(var n=0;n<all.Length;n++){
                    var k=(n+round+6)%all.Length;
                    var sum=0L;
                    var cost=Metrics.Measure(root,static ()=>(0,0),()=>sum=all[k].Run(value));
                    if(sum!=expected){throw new InvalidDataException($"{group.Key} {all[k].Method}: {sum} と {expected}");}
                    if(round>=0){times[k].Add(cost);}
                }
                if(round<0){Thread.Sleep(200);}
            }
            for(var k=0;k<all.Length;k++){Short(group.Key,all[k].Method,times[k],1);}
        }
        foreach(var engine in engines){engine.Dispose();}
    }
    private static void Short(string kind,string method,List<Cost> all,int operations){
        double Of(Func<Cost,double> of)=>Metrics.Middle(all.Select(of))/operations;
        Console.WriteLine($"{kind}\t{method}\t{Of(static cost=>cost.Milliseconds)*1000:F3} µs/件 ({all.Min(static cost=>cost.Milliseconds)/operations*1000:F3}〜{all.Max(static cost=>cost.Milliseconds)/operations*1000:F3})\tCPU {Of(static cost=>cost.Cpu)*1000:F3} µs\t確保 {Of(static cost=>cost.AllocatedKb)*1024:F0} B/件");
    }
    private readonly struct Lease(Plain.Database db):IDisposable{
        internal Plain.Database.TypedTransaction Transaction{get;}=db.BeginReadOnlyTransactionAsync().AsTask().GetAwaiter().GetResult();
        public void Dispose()=>this.Transaction.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    private readonly struct Lease1(Index1.Database db):IDisposable{
        internal Index1.Database.TypedTransaction Transaction{get;}=db.BeginReadOnlyTransactionAsync().AsTask().GetAwaiter().GetResult();
        public void Dispose()=>this.Transaction.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    /// <summary>表がメモリに載らない上限で開き、OS の控えを捨ててから、ばらばらのキーを引く。</summary>
    private static void Cold(string root,string[] methods,int rounds,int rows,int limit){
        const int operations=100;
        foreach(var method in methods){
            var path=Path.Combine(root,method);
            using(var fill=Engines.Open(method,path,false,1L<<30)){Fill(fill,rows,false);}
        }
        var random=new Random(42);
        foreach(var kind in new[]{"主キー","無いキー"}){
            foreach(var cold in new[]{true,false}){
                var all=methods.Select(static _=>new List<(double Time,double Reads,double Kb,double Disk,double DiskKb,double Allocated)>()).ToArray();
                for(var round=-1;round<rounds;round++){
                    var keys=Enumerable.Range(0,operations).Select(_=>random.Next(rows)).ToArray();
                    for(var n=0;n<methods.Length;n++){
                        var i=(n+round+1)%methods.Length;
                        // 前の回の計測で写した塊を残さないよう、毎回開き直す
                        using var engine=Engines.Open(methods[i],Path.Combine(root,methods[i]),false,(long)limit<<20);
                        engine.TryGet(rows*2,out _);
                        for(var k=0;k<200;k++){engine.TryGet(rows*2+k,out _);}
                        if(cold){Trial.Reopen(()=>Metrics.Forget(Path.Combine(root,methods[i])));}
                        var before=Metrics.Disk(root);
                        var reads=Trial.FileReads;
                        var bytes=Trial.FileBytes;
                        var allocated=GC.GetTotalAllocatedBytes(true);
                        var start=Stopwatch.GetTimestamp();
                        foreach(var key in keys){
                            var asked=key;
                            if(kind=="無いキー"){asked+=rows*2;}
                            var found=engine.TryGet(asked,out var row);
                            if(found!=(kind=="主キー")||found&&row!=Row.Of(key,Groups)){throw new InvalidDataException("行が違います。");}
                        }
                        var time=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        var after=Metrics.Disk(root);
                        if(round>=0){all[i].Add((time/operations,(Trial.FileReads-reads)/(double)operations,(Trial.FileBytes-bytes)/1024.0/operations,(after.Reads-before.Reads)/(double)operations,(after.Read-before.Read)/1024.0/operations,(GC.GetTotalAllocatedBytes(true)-allocated)/(double)operations));}
                    }
                }
                for(var i=0;i<methods.Length;i++){
                    var name="OSの控えあり";
                    if(cold){name="OSの控えなし";}
                    Console.WriteLine($"{kind}\t{name}\t{methods[i]}\t{Metrics.Middle(all[i].Select(static one=>one.Time)):F3} ms/件 ({all[i].Min(static one=>one.Time):F3}〜{all[i].Max(static one=>one.Time):F3})\tファイルを読んだ {Metrics.Middle(all[i].Select(static one=>one.Reads)):F2} 回 {Metrics.Middle(all[i].Select(static one=>one.Kb)):F2} KB/件\tディスク {Metrics.Middle(all[i].Select(static one=>one.Disk)):F2} 回 {Metrics.Middle(all[i].Select(static one=>one.DiskKb)):F2} KB/件\t確保 {Metrics.Middle(all[i].Select(static one=>one.Allocated)):F0} B/件");
                }
            }
        }
    }
}
