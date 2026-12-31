using System.Diagnostics;
using System.Runtime;
namespace WritePath;
internal static partial class Program{
    private static readonly string[] FirstSteps=["起動から Main まで","DBを開く","最初の1件を読む","2回目","3〜1000回目(1回あたり)","最初の全件読み","2回目の全件読み","最初の1件追加と確定","2回目の追加と確定"];
    /// <summary>同じプログラムを何度も起動し、最初の操作までの時間を測る。</summary>
    private static void First(string root,string[] methods,int rounds,string variants){
        const int rows=10000;
        foreach(var method in methods){
            using var engine=Engines.Open(method,Path.Combine(root,method),false);
            Fill(engine,rows,false);
        }
        foreach(var variant in variants.Split(',')){
            var all=methods.Select(static _=>new List<double[]>()).ToArray();
            for(var round=-1;round<rounds;round++){
                for(var n=0;n<methods.Length;n++){
                    var i=(n+round+1)%methods.Length;
                    var start=new ProcessStartInfo(Environment.ProcessPath!){RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true};
                    if(variant!="既定"){
                        var pair=variant.Split('=');
                        start.Environment[pair[0]]=pair[1];
                    }else{
                    }
                    foreach(var argument in new[]{"first-run",Path.Combine(root,methods[i]),methods[i],DateTime.UtcNow.Ticks.ToString()}){start.ArgumentList.Add(argument);}
                    using var child=Process.Start(start)!;
                    var text=child.StandardOutput.ReadToEnd();
                    child.WaitForExit();
                    if(child.ExitCode!=0){throw new InvalidOperationException("子が失敗しました: "+text);}
                    if(round>=0){all[i].Add(text.Trim().TrimStart('\uFEFF').Split(' ').Select(static value=>double.Parse(value,System.Globalization.CultureInfo.InvariantCulture)).ToArray());}
                }
            }
            for(var i=0;i<methods.Length;i++){
                var total=all[i].Select(static one=>one[0]+one[3]+one[6]).ToArray();
                Console.WriteLine($"{variant}\t{methods[i]}\t起動から最初の1件まで {Metrics.Middle(total):F1} ms ({total.Min():F1}〜{total.Max():F1})");
                for(var step=0;step<FirstSteps.Length;step++){
                    var times=all[i].Select(one=>one[step*3]).ToArray();
                    Console.WriteLine($"{variant}\t{methods[i]}\t{FirstSteps[step]}\t{Metrics.Middle(times):F3} ms ({times.Min():F3}〜{times.Max():F3})\t翻訳 {Metrics.Middle(all[i].Select(one=>one[step*3+1])):F0} 個 {Metrics.Middle(all[i].Select(one=>one[step*3+2])):F1} ms");
                }
            }
        }
    }
    private static void FirstRun(string root,string method,long launched){
        var values=new List<double>();
        var boot=(DateTime.UtcNow.Ticks-launched)/10000.0;
        values.AddRange([boot,JitInfo.GetCompiledMethodCount(),JitInfo.GetCompilationTime().TotalMilliseconds]);
        void Step(double divisor,Action run){
            var count=JitInfo.GetCompiledMethodCount();
            var compiling=JitInfo.GetCompilationTime();
            var began=Stopwatch.GetTimestamp();
            run();
            var time=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
            values.AddRange([time/divisor,JitInfo.GetCompiledMethodCount()-count,(JitInfo.GetCompilationTime()-compiling).TotalMilliseconds]);
        }
        void Get(int key){
            if(!WritePathRead(key,out var row)||row.Id!=key){throw new InvalidDataException("行が違います。");}
        }
        IEngine engine=null!;
        bool WritePathRead(int key,out Row row)=>engine.TryGet(key,out row);
        Step(1,()=>engine=Engines.Open(method,root,false));
        Step(1,()=>Get(1));
        Step(1,()=>Get(2));
        Step(998,()=>{for(var key=3;key<=1000;key++){Get(key);}});
        Step(1,()=>engine.Scan());
        Step(1,()=>engine.Scan());
        Step(1,()=>engine.Add(Row.Of(1_000_000,Groups)));
        Step(1,()=>engine.Add(Row.Of(1_000_001,Groups)));
        engine.RemoveRange([1_000_000,1_000_001]);
        engine.Save();
        engine.Dispose();
        Console.WriteLine(string.Join(' ',values.Select(static value=>value.ToString("F4",System.Globalization.CultureInfo.InvariantCulture))));
    }
}
