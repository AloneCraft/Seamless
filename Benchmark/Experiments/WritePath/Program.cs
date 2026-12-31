using System.Diagnostics;
using System.Runtime.CompilerServices;
using Seamless.Execution;
using Seamless.Transactions;
namespace WritePath;
internal static partial class Program{
    private const int Groups=1000;
    private static int Main(string[] args){
        Console.OutputEncoding=System.Text.Encoding.UTF8;
        switch(args[0]){
            case "device":Device(args[1],int.Parse(args[2]),args[3].Split(','));break;
            case "single":Single(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]),int.Parse(args[5]),args[6]=="mem");break;
            case "batch":Batch(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]),int.Parse(args[5]),args[6]=="mem",int.Parse(args[7]));break;
            case "concurrent":Concurrent(args[1],args[2].Split(','),int.Parse(args[3]),args[4].Split(',').Select(int.Parse).ToArray(),args[5]=="same",double.Parse(args[6]),args[7]=="mem");break;
            case "mixed":Mixed(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]),double.Parse(args[5]));break;
            case "points":Points(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]));break;
            case "cold":Cold(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]),int.Parse(args[5]));break;
            case "links":Links(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]),int.Parse(args[5]),args[6]=="mem");break;
            case "limit":Limit(args[1],args[2].Split(','),args[3]=="mem",int.Parse(args[4]));break;
            case "deletes":Deletes(args[1],int.Parse(args[2]),int.Parse(args[3]),int.Parse(args[4]),args[5].Split(',').Select(int.Parse).ToArray(),args[6]=="mem");break;
            case "queries":Queries(args[1],int.Parse(args[2]),int.Parse(args[3]),int.Parse(args[4]));break;
            case "shapes":Shapes(args[1],int.Parse(args[2]),args[3].Split(','));break;
            case "storage":Storage(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]));break;
            case "pause":Pause(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]));break;
            case "growth":Growth(args[1],args[2].Split(','),int.Parse(args[3]),int.Parse(args[4]));break;
            case "first":First(args[1],args[2].Split(','),int.Parse(args[3]),args[4]);break;
            case "first-run":FirstRun(args[1],args[2],long.Parse(args[3]));break;
            case "crash-run":CrashRun(args[1],args[2],args[3],int.Parse(args[4]));break;
            case "crash-check":return CrashCheck(args[1],args[2],args[3]);
            default:throw new ArgumentException(args[0]);
        }
        return 0;
    }
    private static (long,long) LogOf(IEngine engine){
        if(engine is Manual{Log:{} log}){
            return (log.Bytes,log.Syncs);
        }else if(engine is Manual){
            return (0,0);
        }else{
            return (Trial.Counted(Trial.Write),Trial.Counted(Trial.Flush));
        }
    }
    /// <summary>行を入れて、保存しておく。前に入れた物があれば、そのまま使う。</summary>
    private static Dictionary<int,Row> Fill(IEngine engine,int rows,bool memory){
        var model=engine.All().ToDictionary(static row=>row.Id);
        if(model.Count==rows){
            return model;
        }else if(model.Count!=0){
            throw new InvalidDataException("前の回の行が残っています: "+model.Count);
        }else{
        }
        for(var start=0;start<rows;start+=4096){
            var some=Enumerable.Range(start,Math.Min(4096,rows-start)).Select(static id=>Row.Of(id,Groups)).ToArray();
            engine.AddRange(some);
            foreach(var row in some){model.Add(row.Id,row);}
        }
        if(!memory){
            engine.Save();
        }else{
        }
        return model;
    }
    private static void Check(string name,IEngine engine,Dictionary<int,Row> model){
        var rows=engine.All();
        if(rows.Length!=model.Count){
            throw new InvalidDataException($"{name}: 件数が違います。{rows.Length} と {model.Count}");
        }else{
        }
        foreach(var row in rows){
            if(!model.TryGetValue(row.Id,out var expected)||expected!=row){
                throw new InvalidDataException($"{name}: 行が違います。{row} と {expected}");
            }else{
            }
        }
        if(engine is Manual manual){
            manual.CheckIndexes();
        }else{
        }
    }
    private static void Report(string label,string method,List<Cost> all,double operations,double userBytes,List<double>? each){
        var middle=Metrics.Middle(all.Select(static cost=>cost.Milliseconds));
        double Of(Func<Cost,double> of)=>Metrics.Middle(all.Select(of))/operations;
        var phases=string.Join(" ",Enumerable.Range(0,Trial.Phases).Select(i=>$"{Metrics.Names[i]} {Of(cost=>cost.Phases[i])*1000:F1}"));
        var slow="";
        if(each is not null){
            slow=$"\t1件の中央 {Metrics.Middle(each)*1000:F1} 遅い1% {Metrics.Slow(each)*1000:F1} µs";
        }else{
        }
        Console.WriteLine($"{label}\t{method}\t{middle/operations*1000:F2} µs/件 ({all.Min(static cost=>cost.Milliseconds)/operations*1000:F2}〜{all.Max(static cost=>cost.Milliseconds)/operations*1000:F2}){slow}\tCPU {Of(static cost=>cost.Cpu)*1000:F1} µs\t確保 {Of(static cost=>cost.AllocatedKb):F3} KB\t記録 {Of(static cost=>cost.LogBytes):F1} B ({Of(static cost=>cost.LogBytes)/userBytes:F1}倍) 確定 {Of(static cost=>cost.Syncs):F3} 回\tプロセスが書いた {Of(static cost=>cost.WrittenKb):F2} KB ディスク {Of(static cost=>cost.DiskKb):F2} KB {Of(static cost=>cost.DiskWrites):F2} 回\t翻訳 {Of(static cost=>cost.Compiled):F2} 個\t{phases}");
    }
    private static void Single(string root,string[] methods,int rounds,int operations,int rows,bool memory){
        var engines=methods.Select(name=>Engines.Open(name,Path.Combine(root,name),memory)).ToArray();
        var models=engines.Select(engine=>Fill(engine,rows,memory)).ToArray();
        var random=new Random(42);
        var warm=3;
        var costs=new Dictionary<(string,int),(List<Cost> All,List<double> Each)>();
        for(var round=-warm;round<rounds;round++){
            var keys=Enumerable.Range(0,operations).Select(_=>random.Next(rows)).ToArray();
            var amount=random.Next(1000);
            foreach(var operation in new[]{"追加","更新","削除"}){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+warm)%methods.Length;
                    var engine=engines[i];
                    var model=models[i];
                    var each=new double[operations];
                    void One(int k){
                        var began=Stopwatch.GetTimestamp();
                        if(operation=="追加"){
                            engine.Add(Row.Of(rows+k,Groups));
                        }else if(operation=="更新"){
                            engine.Update(keys[k],amount);
                        }else{
                            engine.Remove(rows+k);
                        }
                        each[k]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    }
                    var cost=Metrics.Measure(root,()=>LogOf(engine),()=>{for(var k=0;k<operations;k++){One(k);}});
                    for(var k=0;k<operations;k++){
                        if(operation=="追加"){
                            model.Add(rows+k,Row.Of(rows+k,Groups));
                        }else if(operation=="更新"){
                            model[keys[k]]=model[keys[k]] with{Amount=amount};
                        }else{
                            model.Remove(rows+k);
                        }
                    }
                    if(round>=0){
                        if(!costs.TryGetValue((operation,i),out var list)){costs.Add((operation,i),list=([],[]));}
                        list.All.Add(cost);
                        list.Each.AddRange(each);
                    }else{
                    }
                }
            }
        }
        foreach(var ((operation,i),(all,each)) in costs.OrderBy(static pair=>pair.Key.Item1,StringComparer.Ordinal).ThenBy(static pair=>pair.Key.Item2)){
            var bytes=64.0;
            if(operation=="削除"){bytes=4;}
            Report("1件"+operation,methods[i],all,operations,bytes,each);
        }
        Finish(root,methods,engines,models,memory);
    }
    private static void Batch(string root,string[] methods,int rounds,int count,int rows,bool memory,int part){
        var engines=methods.Select(name=>Engines.Open(name,Path.Combine(root,name),memory)).ToArray();
        var models=engines.Select(engine=>Fill(engine,rows,memory)).ToArray();
        var random=new Random(42);
        var warm=2;
        var costs=new Dictionary<(string,int),List<Cost>>();
        for(var round=-warm;round<rounds;round++){
            // 重ならないキーを選ぶ
            var step=Math.Max(1,rows/count);
            var from=random.Next(step);
            var keys=Enumerable.Range(0,count).Select(k=>from+k*step).ToArray();
            var amount=random.Next(1000);
            var added=Enumerable.Range(rows,count).Select(static id=>Row.Of(id,Groups)).ToArray();
            var addedKeys=added.Select(static row=>row.Id).ToArray();
            foreach(var operation in new[]{"追加","更新","削除"}){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+warm)%methods.Length;
                    var engine=engines[i];
                    var model=models[i];
                    var cost=Metrics.Measure(root,()=>LogOf(engine),()=>{
                        for(var start=0;start<count;start+=part){
                            var range=start..Math.Min(count,start+part);
                            if(operation=="追加"){
                                engine.AddRange(added[range]);
                            }else if(operation=="更新"){
                                engine.UpdateRange(keys[range],amount);
                            }else{
                                engine.RemoveRange(addedKeys[range]);
                            }
                        }
                    });
                    foreach(var usage in Seamless.Execution.Trial.Usage){Console.WriteLine($"{round} 回目 {operation}の後: {usage()}");}
                    if(operation=="追加"){
                        foreach(var row in added){model.Add(row.Id,row);}
                    }else if(operation=="更新"){
                        foreach(var key in keys){model[key]=model[key] with{Amount=amount};}
                    }else{
                        foreach(var key in addedKeys){model.Remove(key);}
                    }
                    if(round>=0){
                        if(!costs.TryGetValue((operation,i),out var list)){costs.Add((operation,i),list=[]);}
                        list.Add(cost);
                    }else{
                    }
                }
            }
        }
        foreach(var ((operation,i),all) in costs.OrderBy(static pair=>pair.Key.Item1,StringComparer.Ordinal).ThenBy(static pair=>pair.Key.Item2)){
            var bytes=64.0;
            if(operation=="削除"){bytes=4;}
            Report($"{count}件{operation}({part}件ずつ)",methods[i],all,count,bytes,null);
        }
        Finish(root,methods,engines,models,memory);
    }
    /// <summary>中身を比べ、閉じてから開き直してもう一度比べる。1回目は保存せずに閉じ、記録から直す。</summary>
    private static void Finish(string root,string[] methods,IEngine[] engines,Dictionary<int,Row>[] models,bool memory){
        for(var i=0;i<engines.Length;i++){
            Check(methods[i],engines[i],models[i]);
            engines[i].Abandon();
            if(!memory){
                using var again=Engines.Open(methods[i],Path.Combine(root,methods[i]),false);
                Check(methods[i]+"を記録から直した物",again,models[i]);
            }else{
            }
        }
        Console.WriteLine("# 中身は、同じ操作をした普通の辞書と一致");
    }
    private static void Concurrent(string root,string[] methods,int rounds,int[] people,bool same,double seconds,bool memory){
        const int rows=100000;
        var engines=methods.Select(name=>Engines.Open(name,Path.Combine(root,name),memory)).ToArray();
        var totals=engines.Select(engine=>Fill(engine,rows,memory).Values.Sum(static row=>(long)row.Amount)).ToArray();
        var costs=new Dictionary<(int,int),(List<Cost> All,List<double> Each,List<double> Commits,List<double> Retries,List<double> Waits)>();
        for(var round=-1;round<rounds;round++){
            foreach(var count in people){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+1)%methods.Length;
                    var engine=engines[i];
                    var each=Enumerable.Range(0,count).Select(static _=>new List<double>()).ToArray();
                    var retries=engine.Retries;
                    var waited=engine.WaitedMilliseconds;
                    var cost=Metrics.Measure(root,()=>LogOf(engine),()=>{
                        var until=Stopwatch.GetTimestamp()+(long)(seconds*Stopwatch.Frequency);
                        var threads=Enumerable.Range(0,count).Select(person=>new Thread(()=>{
                            var random=new Random(person*31+round);
                            while(Stopwatch.GetTimestamp()<until){
                                var key=0;
                                if(!same){
                                    key=random.Next(rows/count)*count+person;
                                }else{
                                }
                                var began=Stopwatch.GetTimestamp();
                                if(!engine.Update(key,Change.Increment)){throw new InvalidDataException("行がありません。");}
                                each[person].Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                            }
                        })).ToArray();
                        foreach(var thread in threads){thread.Start();}
                        foreach(var thread in threads){thread.Join();}
                    });
                    var commits=each.Sum(static list=>list.Count);
                    totals[i]+=commits;
                    if(round>=0){
                        if(!costs.TryGetValue((count,i),out var list)){costs.Add((count,i),list=([],[],[],[],[]));}
                        list.All.Add(cost);
                        foreach(var one in each){list.Each.AddRange(one);}
                        list.Commits.Add(commits/cost.Milliseconds*1000);
                        list.Retries.Add((engine.Retries-retries)/(double)commits);
                        list.Waits.Add((engine.WaitedMilliseconds-waited)/commits);
                    }else{
                    }
                }
            }
        }
        var label="違う行";
        if(same){label="同じ行";}
        foreach(var ((count,i),list) in costs.OrderBy(static pair=>pair.Key.Item1).ThenBy(static pair=>pair.Key.Item2)){
            var per=Metrics.Middle(list.All.Select((cost,k)=>cost.Syncs/(list.Commits[k]*cost.Milliseconds/1000)));
            Console.WriteLine($"{label}\t{count}人\t{methods[i]}\t毎秒 {Metrics.Middle(list.Commits):F1} 件 ({list.Commits.Min():F1}〜{list.Commits.Max():F1})\t1件の中央 {Metrics.Middle(list.Each):F3} 遅い1% {Metrics.Slow(list.Each):F3} ms\t確定1件あたりのディスク確定 {per:F3} 回\t始めるまで待つ {Metrics.Middle(list.Waits):F3} ms\tやり直し {Metrics.Middle(list.Retries):F3} 回/件\tCPU {Metrics.Middle(list.All.Select(static cost=>cost.Cpu/cost.Milliseconds)):F2} コア");
        }
        for(var i=0;i<engines.Length;i++){
            var sum=engines[i].All().Sum(static row=>(long)row.Amount);
            if(sum!=totals[i]){throw new InvalidDataException($"{methods[i]}: 消えた変更があります。{sum} と {totals[i]}");}
            engines[i].Dispose();
        }
        Console.WriteLine("# 足した回数の合計は、確定した件数と一致。古い版の置き場がいっぱいで断られた回数 "+Pressures.Count);
    }
    /// <summary>1人が1件ずつ書き続け、1人が全件を読む。片方だけの回と比べる。</summary>
    private static void Mixed(string root,string[] methods,int rounds,int rows,double seconds){
        var engines=methods.Select(name=>Engines.Open(name,Path.Combine(root,name),false)).ToArray();
        var models=engines.Select(engine=>Fill(engine,rows,false)).ToArray();
        var expected=models.Select(static model=>model.Values.Sum(static row=>(long)row.Amount)).ToArray();
        var all=new Dictionary<(int,string),(List<double> Writes,List<double> Reads)>();
        for(var round=-1;round<rounds;round++){
            foreach(var kind in new[]{"書くだけ","読むだけ","両方"}){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+1)%methods.Length;
                    var engine=engines[i];
                    var writes=new List<double>();
                    var reads=new List<double>();
                    var until=Stopwatch.GetTimestamp()+(long)(seconds*Stopwatch.Frequency);
                    var writer=new Thread(()=>{
                        var random=new Random(round);
                        while(Stopwatch.GetTimestamp()<until){
                            var began=Stopwatch.GetTimestamp();
                            // 同じ値を足し引きしないよう、A の列ではなく Amount を 1 ずつ増やす
                            engine.Update(random.Next(rows),Change.Increment);
                            writes.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                        }
                    });
                    var reader=new Thread(()=>{
                        var last=0L;
                        while(Stopwatch.GetTimestamp()<until){
                            var began=Stopwatch.GetTimestamp();
                            var sum=engine.Scan();
                            reads.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                            // 書き込みは1ずつ増えるだけなので、読んだ合計は減らない
                            if(sum<last||sum<expected[i]){throw new InvalidDataException("途中の状態が見えました。");}
                            last=sum;
                        }
                    });
                    if(kind!="読むだけ"){writer.Start();}
                    if(kind!="書くだけ"){reader.Start();}
                    if(kind!="読むだけ"){writer.Join();}
                    if(kind!="書くだけ"){reader.Join();}
                    expected[i]+=writes.Count;
                    if(engine.All().Sum(static row=>(long)row.Amount)!=expected[i]){throw new InvalidDataException("合計が違います。");}
                    if(round>=0){
                        if(!all.TryGetValue((i,kind),out var list)){all.Add((i,kind),list=([],[]));}
                        list.Writes.AddRange(writes);
                        list.Reads.AddRange(reads);
                    }else{
                    }
                }
            }
        }
        foreach(var ((i,kind),(writes,reads)) in all.OrderBy(static pair=>pair.Key.Item1)){
            static string Of(List<double> list){
                if(list.Count==0){
                    return "なし";
                }else{
                    return $"中央 {Metrics.Middle(list):F3} 遅い1% {Metrics.Slow(list):F3} 最大 {list.Max():F3} ms ({list.Count} 回)";
                }
            }
            Console.WriteLine($"{rows}行\t{methods[i]}\t{kind}\t書く: {Of(writes)}\t読む: {Of(reads)}");
        }
        foreach(var engine in engines){engine.Dispose();}
    }
}
