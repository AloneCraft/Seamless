// SDB010 は、DB へ触れる手段を外の API へ渡すのを止める規則。渡す先は、この測定用のメソッドだけなので止める。
#pragma warning disable SDB010
using System.Diagnostics;
using Seamless.Execution;
namespace WritePath;
internal static partial class Program{
    private static long SizeOf(string directory){
        var sum=0L;
        foreach(var file in new DirectoryInfo(directory).EnumerateFiles("*",SearchOption.AllDirectories)){
            try{sum+=file.Length;}catch(FileNotFoundException){}
        }
        return sum;
    }
    /// <summary>開く、保存する、保存せずに終えた後に直す時間。</summary>
    private static void Storage(string root,string[] methods,int rounds,int rows){
        var costs=new Dictionary<(string,int),List<(double Time,double Read,double Written)>>();
        var models=new Dictionary<int,Row>[methods.Length];
        string At(int i)=>Path.Combine(root,methods[i]);
        IEngine Open(int i)=>Engines.Open(methods[i],At(i),false,1L<<30);
        for(var i=0;i<methods.Length;i++){
            using var engine=Open(i);
            models[i]=Fill(engine,rows,false);
        }
        var random=new Random(42);
        for(var round=-1;round<rounds;round++){
            var few=Enumerable.Range(0,Math.Max(1000,rows/100)).Select(_=>random.Next(rows)).Distinct().ToArray();
            var amount=random.Next(1000);
            for(var n=0;n<methods.Length;n++){
                var i=(n+round+1)%methods.Length;
                void Record(string name,Action run){
                    var disk=Metrics.Disk(root);
                    var began=Stopwatch.GetTimestamp();
                    run();
                    var time=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    var end=Metrics.Disk(root);
                    if(round>=0){
                        if(!costs.TryGetValue((name,i),out var list)){costs.Add((name,i),list=[]);}
                        list.Add((time,(end.Read-disk.Read)/1048576.0,(end.Written-disk.Written)/1048576.0));
                    }else{
                    }
                }
                IEngine engine=null!;
                void OpenAndRead(){
                    engine=Open(i);
                    if(!engine.TryGet(rows/2,out var row)||row!=models[i][rows/2]){throw new InvalidDataException("行が違います。");}
                }
                void Change(){
                    foreach(var chunk in few.Chunk(5000)){engine.UpdateRange(chunk,amount);}
                    foreach(var key in few){models[i][key]=models[i][key] with{Amount=amount};}
                }
                Metrics.Forget(At(i));
                Record("開いて1件読む(OSの控えなし)",OpenAndRead);
                engine.Dispose();
                Record("開いて1件読む(OSの控えあり)",OpenAndRead);
                Record("保存(変更なし)",engine.Save);
                Change();
                Record("保存(1%を変更した後)",engine.Save);
                amount++;
                Change();
                engine.Abandon();
                Record("直して1件読む(1%の変更が記録に残る)",OpenAndRead);
                if(round==rounds-1){Check(methods[i],engine,models[i]);}
                engine.Save();
                engine.Dispose();
            }
        }
        foreach(var ((name,i),all) in costs){
            Console.WriteLine($"{rows}行\t{name}\t{methods[i]}\t{Metrics.Middle(all.Select(static one=>one.Time)):F1} ms ({all.Min(static one=>one.Time):F1}〜{all.Max(static one=>one.Time):F1})\tディスク 読む {Metrics.Middle(all.Select(static one=>one.Read)):F1} MB 書く {Metrics.Middle(all.Select(static one=>one.Written)):F1} MB");
        }
        for(var i=0;i<methods.Length;i++){Console.WriteLine($"{rows}行\tファイルの合計\t{methods[i]}\t{SizeOf(At(i))/1048576.0:F1} MB (行だけなら {rows*64.0/1048576:F1} MB)");}
        Console.WriteLine("# 直した後の中身は、同じ操作をした普通の辞書と一致");
    }
    /// <summary>1人が書き続け、1人が1件ずつ読み続ける間に保存する。保存と重なった操作の、最も長い時間を見る。</summary>
    private static void Pause(string root,string[] methods,int rounds,int rows){
        for(var i=0;i<methods.Length;i++){
            using var engine=Engines.Open(methods[i],Path.Combine(root,methods[i]),false,1L<<30);
            Fill(engine,rows,false);
            var saves=new List<double>();
            var stops=new List<double>[]{[],[]};
            var usual=new List<double>[]{[],[]};
            for(var round=0;round<rounds;round++){
                engine.UpdateRange(Enumerable.Range(round*5000%(rows-5000),5000),round);
                var stop=false;
                var logs=new List<(long Began,long Ended)>[]{new(1<<16),new(1<<16)};
                Exception? error=null;
                var threads=Enumerable.Range(0,2).Select(kind=>new Thread(()=>{
                    try{
                        var random=new Random(kind);
                        while(!Volatile.Read(ref stop)){
                            var began=Stopwatch.GetTimestamp();
                            if(kind==0){
                                engine.Update(random.Next(rows),Change.Increment);
                            }else{
                                engine.TryGet(random.Next(rows),out _);
                                // 読む回数で記録がいっぱいにならないよう、間を空ける
                                Thread.SpinWait(2000);
                            }
                            logs[kind].Add((began,Stopwatch.GetTimestamp()));
                        }
                    }catch(Exception e){
                        error=e;
                    }
                })).ToArray();
                foreach(var thread in threads){thread.Start();}
                Thread.Sleep(400);
                var from=Stopwatch.GetTimestamp();
                engine.Save();
                var to=Stopwatch.GetTimestamp();
                Thread.Sleep(400);
                Volatile.Write(ref stop,true);
                foreach(var thread in threads){thread.Join();}
                if(error is not null){throw new InvalidOperationException("途中で失敗しました。",error);}
                saves.Add(Stopwatch.GetElapsedTime(from,to).TotalMilliseconds);
                for(var kind=0;kind<2;kind++){
                    var overlapped=logs[kind].Where(one=>one.Ended>from&&one.Began<to).Select(static one=>Stopwatch.GetElapsedTime(one.Began,one.Ended).TotalMilliseconds).DefaultIfEmpty(0).Max();
                    stops[kind].Add(overlapped);
                    usual[kind].AddRange(logs[kind].Where(one=>one.Ended<=from||one.Began>=to).Select(static one=>Stopwatch.GetElapsedTime(one.Began,one.Ended).TotalMilliseconds));
                }
            }
            for(var kind=0;kind<2;kind++){
                Console.WriteLine($"{rows}行\t{methods[i]}\t{new[]{"1件書く","1件読む"}[kind]}\t保存の時間 {Metrics.Middle(saves):F1} ms ({saves.Min():F1}〜{saves.Max():F1})\t保存と重なった操作の最長 {Metrics.Middle(stops[kind]):F1} ms ({stops[kind].Min():F1}〜{stops[kind].Max():F1})\tふだん 中央 {Metrics.Middle(usual[kind]):F3} 遅い1% {Metrics.Slow(usual[kind]):F3} ms");
            }
        }
    }
    /// <summary>更新・削除・追加・保存を繰り返し、ファイルとメモリの大きさを見る。</summary>
    private static void Growth(string root,string[] methods,int cycles,int rows){
        foreach(var method in methods){
            var path=Path.Combine(root,method);
            using var engine=Engines.Open(method,path,false);
            var model=Fill(engine,rows,false);
            void Show(int cycle){
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                using var process=Process.GetCurrentProcess();
                Console.WriteLine($"{method}\t{cycle} 回\tファイル {SizeOf(path)/1048576.0:F1} MB\t管理されたメモリ {GC.GetTotalMemory(true)/1048576.0:F1} MB\tプロセス {process.PrivateMemorySize64/1048576.0:F0} MB");
            }
            Show(0);
            for(var cycle=1;cycle<=cycles;cycle++){
                for(var start=0;start<rows;start+=5000){engine.UpdateRange(Enumerable.Range(start,Math.Min(5000,rows-start)),cycle);}
                var half=Enumerable.Range(0,rows/2).ToArray();
                foreach(var some in half.Chunk(5000)){engine.RemoveRange(some);}
                foreach(var some in half.Chunk(5000)){engine.AddRange(some.Select(static id=>Row.Of(id,Groups)));}
                engine.Save();
                for(var id=0;id<rows;id++){
                    if(id<rows/2){
                        model[id]=Row.Of(id,Groups);
                    }else{
                        model[id]=model[id] with{Amount=cycle};
                    }
                }
                if(cycle<=2||cycle%10==0){Show(cycle);}
            }
            Check(method,engine,model);
        }
        Console.WriteLine("# 中身は、同じ操作をした普通の辞書と一致");
    }
}
