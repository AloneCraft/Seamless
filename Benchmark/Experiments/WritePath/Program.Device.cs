using System.Diagnostics;
using Seamless.Execution;
namespace WritePath;
internal static partial class Program{
    /// <summary>ディスクへ確定する方法だけを比べる。1回に 4096 バイトの倍数を書き、確定してから次へ進む。</summary>
    private static void Device(string root,int rounds,string[] sizes){
        Directory.CreateDirectory(root);
        const int operations=40;
        var names=new[]{"伸ばす+書くたび待つ+確定(今)","伸ばす+確定だけ","伸ばす+書くたび待つだけ","用意済み+確定だけ","用意済み+書くたび待つだけ","用意済み+書くたび待つ+確定","控えなし+用意済み+書くたび待つだけ"};
        foreach(var size in sizes.Select(int.Parse)){
            var all=names.ToDictionary(static name=>name,static _=>new List<Cost>());
            var each=names.ToDictionary(static name=>name,static _=>new List<double>());
            for(var round=0;round<rounds;round++){
                for(var n=0;n<names.Length;n++){
                    var name=names[(n+round)%names.Length];
                    var path=Path.Combine(root,"device.bin");
                    File.Delete(path);
                    if(name.Contains("用意済み")){
                        using var make=File.OpenHandle(path,FileMode.CreateNew,FileAccess.Write);
                        RandomAccess.Write(make,new byte[size*(operations+1)],0);
                        RandomAccess.FlushToDisk(make);
                    }else{
                    }
                    var options=FileOptions.None;
                    if(name.Contains("書くたび待つ")){options=FileOptions.WriteThrough;}
                    if(name.Contains("控えなし")){options|=(FileOptions)0x20000000;}
                    using var file=File.OpenHandle(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read,options);
                    var raw=GC.AllocateArray<byte>(size+4096,true);
                    var shift=0;
                    unsafe{
                        fixed(byte* at=raw){shift=(int)((4096-(nint)at%4096)%4096);}
                    }
                    Random.Shared.NextBytes(raw);
                    var times=new double[operations];
                    // 1回目はファイルを開いた直後の仕事が混ざるので数えない
                    void One(int k){
                        RandomAccess.Write(file,raw.AsSpan(shift,size),(long)k*size);
                        if(name.Contains("確定")){RandomAccess.FlushToDisk(file);}
                    }
                    One(0);
                    var cost=Metrics.Measure(root,static ()=>(0,0),()=>{
                        for(var k=1;k<operations;k++){
                            var began=Stopwatch.GetTimestamp();
                            One(k);
                            times[k]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                        }
                    });
                    all[name].Add(cost);
                    each[name].AddRange(times.Skip(1));
                }
            }
            foreach(var name in names){
                double Of(Func<Cost,double> of)=>Metrics.Middle(all[name].Select(of))/(operations-1);
                Console.WriteLine($"{size}バイト\t{name}\t{Of(static cost=>cost.Milliseconds):F2} ms/回 ({all[name].Min(static cost=>cost.Milliseconds)/(operations-1):F2}〜{all[name].Max(static cost=>cost.Milliseconds)/(operations-1):F2})\t1回の中央 {Metrics.Middle(each[name]):F2} 遅い1% {Metrics.Slow(each[name]):F2} ms\tディスク {Of(static cost=>cost.DiskWrites):F2} 回 {Of(static cost=>cost.DiskKb):F1} KB");
            }
        }
        File.Delete(Path.Combine(root,"device.bin"));
    }
    /// <summary>1つの取引で足せる件数の上限を探す。断られた後も、DB を使い続けられて、途中の行が残らないことを確かめる。</summary>
    private static void Limit(string root,string[] methods,bool memory,int most){
        foreach(var method in methods){
            var path=Path.Combine(root,method);
            using var engine=Engines.Open(method,path,memory,1L<<30);
            var low=0;
            var high=most;
            var reason="";
            while(high-low>100){
                var count=(low+high)/2;
                var rows=Enumerable.Range(0,count).Select(static id=>Row.Of(id,Groups)).ToArray();
                try{
                    engine.AddRange(rows);
                    low=count;
                    for(var start=0;start<count;start+=2000){engine.RemoveRange(Enumerable.Range(start,Math.Min(2000,count-start)));}
                }catch(Exception e) when(e is Seamless.Transactions.TransactionCommitException or Seamless.Transactions.TransactionAbortedException or Seamless.Execution.ResourceLimitException){
                    high=count;
                    reason=e.GetType().Name+": "+e.Message+" / "+e.InnerException?.Message;
                }
                if(engine.All().Length!=0){throw new InvalidDataException("断られた行が残っています。");}
                engine.Add(Row.Of(1,Groups));
                engine.Remove(1);
            }
            Console.WriteLine($"{method}\t1つの取引で足せた {low} 件、断られた {high} 件\t{reason}\t断られた後も、読み書きできて、途中の行は残っていない");
        }
    }
    // ---- 強制終了 ----
    private const int Settled=100;
    /// <summary>j 番目の操作を行う。model も同じに変える。</summary>
    private static void Step(IEngine? engine,Dictionary<int,Row>? model,int j){
        switch(j%4){
            case 0:
                engine?.Add(Row.Of(1000+j,Groups));
                model?.Add(1000+j,Row.Of(1000+j,Groups));
                break;
            case 1:
                engine?.Update(j%Settled,j+5000);
                if(model is not null){model[j%Settled]=model[j%Settled] with{Amount=j+5000};}
                break;
            case 2:
                engine?.Remove(1000+j-2);
                model?.Remove(1000+j-2);
                break;
            default:
                var rows=Enumerable.Range(100000+j*100,50).Select(static id=>Row.Of(id,Groups)).ToArray();
                engine?.AddRange(rows);
                foreach(var row in rows){model?.Add(row.Id,row);}
                break;
        }
    }
    private static void Kill(){
        using var self=Process.GetCurrentProcess();
        self.Kill();
        Thread.Sleep(Timeout.Infinite);
    }
    /// <param name="point">止める場所。random なら、4人で書いている途中の決めない時に止める。</param>
    private static void CrashRun(string root,string method,string point,int step){
        var path=Path.Combine(root,method);
        var engine=Engines.Open(method,path,false);
        Fill(engine,Settled,false);
        var acks=Path.Combine(root,"応答");
        Directory.CreateDirectory(acks);
        if(point=="random"){
            var threads=Enumerable.Range(0,4).Select(person=>new Thread(()=>{
                using var ack=new FileStream(Path.Combine(acks,person.ToString()),FileMode.Create,FileAccess.Write,FileShare.Read,0);
                while(true){
                    engine.Update(person,Change.Increment);
                    ack.WriteByte(1);
                }
            })).ToArray();
            foreach(var thread in threads){thread.Start();}
            Thread.Sleep(step);
            Kill();
        }else{
            using var ack=new FileStream(Path.Combine(acks,"0"),FileMode.Create,FileAccess.Write,FileShare.Read,0);
            for(var j=0;;j++){
                if(j==step){
                    var passed=0;
                    Trial.Crash=now=>{
                        // 反映の途中は、まとめて足す行の半分まで進んだ所で止める
                        if(now==point&&(point!="applying"||j%4!=3||++passed==25)){Kill();}
                    };
                }else{
                }
                Step(engine,null,j);
                ack.WriteByte(1);
                if(j>step){throw new InvalidOperationException("止める場所を通りませんでした。");}
            }
        }
    }
    private static int CrashCheck(string root,string method,string point){
        var acks=Directory.GetFiles(Path.Combine(root,"応答")).ToDictionary(static file=>int.Parse(Path.GetFileName(file)),static file=>(int)new FileInfo(file).Length);
        using var engine=Engines.Open(method,Path.Combine(root,method),false);
        var rows=engine.All().ToDictionary(static row=>row.Id);
        if(point=="random"){
            var text="";
            foreach(var (person,acked) in acks){
                var extra=rows[person].Amount-Row.Of(person,Groups).Amount-acked;
                if(extra is <0 or >1){throw new InvalidDataException($"{method}: {person} 番の人は {acked} 件の応答を受けたのに、差が {extra} です。");}
                text+=$" {acked}+{extra}";
            }
            Console.WriteLine($"合格\t{method}\t{point}\t応答した件数+途中だった1件:{text}");
            return 0;
        }else{
        }
        var model=Enumerable.Range(0,Settled).ToDictionary(static id=>id,static id=>Row.Of(id,Groups));
        for(var j=0;j<acks[0];j++){Step(null,model,j);}
        bool Same()=>rows.Count==model.Count&&rows.All(pair=>model.TryGetValue(pair.Key,out var row)&&row==pair.Value);
        var before=Same();
        Step(null,model,acks[0]);
        var after=Same();
        if(!before&&!after){
            throw new InvalidDataException($"{method} {point}: 応答した変更が消えたか、途中の変更が一部だけ残っています。");
        }else{
        }
        // ディスクへ確定した後に止めたなら、変更は残っていなければならない
        if((point is "after-flush" or "applying")&&!after||(point is "before-write" or "half-write")&&!before){
            throw new InvalidDataException($"{method} {point}: 残り方が違います。");
        }else{
        }
        var kept="途中の変更は残っていない";
        if(after){kept="途中の変更は全部残っている";}
        Console.WriteLine($"合格\t{method}\t{point}\t応答した {acks[0]} 件は全部ある。{kept}");
        return 0;
    }
}
