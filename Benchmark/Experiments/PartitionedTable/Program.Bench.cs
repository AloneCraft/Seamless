// 並行の試験では、保存先を握った処理を Task に渡す必要がある。
#pragma warning disable SDB010
using System.Diagnostics;
using Seamless.Transactions;
namespace PartitionedTable;

internal static partial class Program{
    private static double Median(List<double> values){values.Sort();return values[values.Count/2];}
    /// <summary>変更記録を除いた、表の保存先の大きさ。変更記録は両者で同じ仕組みを使う。</summary>
    private static long DirectoryBytes(string path)=>new DirectoryInfo(path).EnumerateFiles("*",SearchOption.AllDirectories).Where(static file=>file.Extension!=".wal"&&file.Name!="outcomes.snapshot").Sum(static file=>file.Length);
    private static void Report(string name,double value,string unit)=>Console.WriteLine($"{name}\t{value:F3}\t{unit}");
    /// <summary>決まった時間だけ更新を続け、1秒あたりの確定数と、確定までの最も長い時間を返す。</summary>
    private static async Task<(double PerSecond,double WorstMilliseconds,long Conflicts)> UpdateFor(IBackend backend,int rows,int workers,int batch,double seconds,int seed){
        long commits=0,conflicts=0;var worst=new double[workers];var watch=Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0,workers).Select(worker=>Task.Run(async()=>{
            var random=new Random(seed+worker);var keys=new long[batch];
            while(watch.Elapsed.TotalSeconds<seconds){
                for(var index=0;index<batch;index++){keys[index]=random.Next(rows);}var started=Stopwatch.GetTimestamp();
                try{await backend.Update(keys);Interlocked.Increment(ref commits);worst[worker]=Math.Max(worst[worker],Stopwatch.GetElapsedTime(started).TotalMilliseconds);}
                catch(TransactionAbortedException){Interlocked.Increment(ref conflicts);}
            }
        })));
        return(commits/watch.Elapsed.TotalSeconds,worst.Max(),conflicts);
    }
    private static async Task<double> ReadRows(IBackend backend,long[] keys,int workers,int batch){
        var watch=Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0,workers).Select(worker=>Task.Run(async()=>{
            var size=keys.Length/workers;for(var at=worker*size;at<(worker+1)*size;at+=batch){await backend.Read(keys.AsMemory(at,Math.Min(batch,(worker+1)*size-at)));}
        })));
        return watch.Elapsed.TotalNanoseconds/keys.Length;
    }
    private static async Task Bench(string kind,string root,int rows){
        var directory=NewDirectory(root,kind);
        async ValueTask<IBackend> Open()=>kind switch{"partitioned"=>await PartitionedBackend.OpenAsync(directory),"optimistic"=>ProductBackend.Open(directory,TransactionConcurrencyMode.Optimistic,4),"exclusive"=>ProductBackend.Open(directory,TransactionConcurrencyMode.Exclusive,4),_=>throw new ArgumentException("Unknown backend.")};
        var backend=await Open();var keys=new long[rows];for(var id=0;id<rows;id++){keys[id]=id;}new Random(42).Shuffle(keys);
        var watch=Stopwatch.StartNew();for(var at=0;at<rows;at+=2000){await backend.Write(keys.AsSpan(at,Math.Min(2000,rows-at)).ToArray().Select(static id=>NewAccount(id,id)).ToArray(),[]);}Report("投入",rows/watch.Elapsed.TotalSeconds,"行/秒");
        watch.Restart();await backend.Save();Report("投入後の保存",watch.Elapsed.TotalMilliseconds,"ms");Report("保存後の表のディスク",DirectoryBytes(directory)/1048576.0,"MiB");
        // 同じ条件をそれぞれ1回慣らしてから、5回の中央値を採る。
        foreach(var workers in new[]{1,4}){
            var read=new List<double>();for(var turn=0;turn<6;turn++){var time=await ReadRows(backend,keys[..Math.Min(rows,200_000)],workers,100);if(turn>0){read.Add(time);}}Report($"1件読み {workers}並列",Median(read),"ns/件");
            var scan=new List<double>();var sum=new List<double>();var wanted=(long)rows*(rows-1)/2;
            for(var turn=0;turn<6;turn++){
                watch.Restart();var total=await backend.Scan(workers);var time=watch.Elapsed.TotalNanoseconds/rows;if(total.Rows!=rows||total.Balance!=wanted){throw new InvalidDataException("走査の結果が違う");}if(turn>0){scan.Add(time);}
                watch.Restart();if(await backend.SumBalance(workers)!=wanted){throw new InvalidDataException("合計が違う");}time=watch.Elapsed.TotalNanoseconds/rows;if(turn>0){sum.Add(time);}
            }
            Report($"全行の集計 {workers}並列",Median(scan),"ns/行");Report($"残高だけの合計 {workers}並列",Median(sum),"ns/行");
        }
        if(backend is PartitionedBackend own){
            // 取引の調整役を通さない、保存先だけの速さ。
            foreach(var workers in new[]{1,4}){
                var values=new List<double>();
                for(var turn=0;turn<6;turn++){
                    watch.Restart();var sums=new long[workers];await Task.WhenAll(Enumerable.Range(0,workers).Select(worker=>Task.Run(()=>{long sum=0;for(var index=worker;index<rows;index+=workers){own.Database.Store.TryGetValue(keys[index],long.MaxValue-1,out var row);sum+=row.Balance;}sums[worker]=sum;})));
                    if(sums.Sum()!=(long)rows*(rows-1)/2){throw new InvalidDataException("読んだ値の合計が違う");}if(turn>0){values.Add(watch.Elapsed.TotalNanoseconds/rows);}
                }
                Report($"保存先だけの1件読み {workers}並列",Median(values),"ns/件");
            }
        }
        await UpdateFor(backend,rows,4,1,0.5,900);await backend.Save();
        foreach(var(workers,batch) in new[]{(1,1),(4,1),(16,1),(4,100)}){
            var values=new List<double>();long conflicts=0;for(var turn=0;turn<3;turn++){var result=await UpdateFor(backend,rows,workers,batch,1.5,turn*100+workers);values.Add(result.PerSecond);conflicts+=result.Conflicts;await backend.Save();}
            Report($"{batch}行更新 {workers}並列",Median(values),$"確定/秒 (競合 {conflicts})");
        }
        // 保存中の更新がどれだけ待たされるか。
        var quiet=await UpdateFor(backend,rows,4,1,2,5000);Report("保存なしの更新の最長",quiet.WorstMilliseconds,"ms");await backend.Save();
        var updating=UpdateFor(backend,rows,4,1,3,6000);await Task.Delay(300);var saves=new List<double>();var tables=new List<double>();var pauses=new List<double>();
        while(!updating.IsCompleted){
            watch.Restart();await backend.Save();saves.Add(watch.Elapsed.TotalMilliseconds);if(backend is PartitionedBackend part){tables.Add(part.Database.LastSave.Total.TotalMilliseconds);pauses.Add(part.Database.LastSave.Pause.TotalMilliseconds);}
            await Task.Delay(200);
        }
        var busy=await updating;Report("保存を続けた間の更新",busy.PerSecond,"確定/秒");Report("保存を続けた間の更新の最長",busy.WorstMilliseconds,"ms");Report("1回の保存",Median(saves),$"ms ({saves.Count}回)");if(tables.Count!=0){Report("1回の保存のうち表",Median(tables),"ms");Report("保存で反映を止めた時間の最長",pauses.Max(),"ms");}
        // 更新が続く間の全行集計。
        await backend.Save();
        updating=UpdateFor(backend,rows,4,1,2,7000);await Task.Delay(200);var during=new List<double>();while(!updating.IsCompleted){watch.Restart();var total=await backend.Scan(1);during.Add(watch.Elapsed.TotalMilliseconds);if(total.Rows!=rows){throw new InvalidDataException("更新中の走査の件数が違う");}}
        busy=await updating;Report("集計を続けた間の更新",busy.PerSecond,"確定/秒");Report("更新中の全行の集計",Median(during),$"ms ({during.Count}回)");
        await backend.Save();await backend.Save();Report("更新後の表のディスク",DirectoryBytes(directory)/1048576.0,"MiB");
        var before=await backend.Scan(1);
        // 変更記録のファイルは、次に開いてからの保存で消える作りなので、2回開き直して記録を短くしてから測る。
        for(var turn=0;turn<2;turn++){await backend.DisposeAsync();backend=await Open();await backend.Update(keys.AsMemory(0,1));await backend.Save();}
        before=before with{Balance=before.Balance+2};await backend.DisposeAsync();GC.Collect();watch.Restart();backend=await Open();await backend.Read(keys.AsMemory(0,1));Report("開いて最初の1件を読むまで",watch.Elapsed.TotalMilliseconds,"ms");
        var after=await backend.Scan(1);if(after!=before){throw new InvalidDataException("開き直した後の合計が違う");}
        Report("管理メモリ",GC.GetTotalMemory(true)/1048576.0,"MiB");await backend.DisposeAsync();
    }
    /// <summary>三方式を同じプロセスで交互に動かし、機械の揺れを同じように受けさせて比べる。</summary>
    private static async Task Alternate(string root,int rows){
        var backends=new List<(string Name,IBackend Backend)>{
            ("partitioned",await PartitionedBackend.OpenAsync(NewDirectory(root,"partitioned"))),
            ("optimistic",ProductBackend.Open(NewDirectory(root,"optimistic"),TransactionConcurrencyMode.Optimistic,4)),
            ("exclusive",ProductBackend.Open(NewDirectory(root,"exclusive"),TransactionConcurrencyMode.Exclusive,4))};
        var keys=new long[rows];for(var id=0;id<rows;id++){keys[id]=id;}new Random(42).Shuffle(keys);
        foreach(var(_,backend) in backends){
            for(var at=0;at<rows;at+=2000){await backend.Write(keys.AsSpan(at,Math.Min(2000,rows-at)).ToArray().Select(static id=>NewAccount(id,id)).ToArray(),[]);}
            await backend.Save();await UpdateFor(backend,rows,4,1,0.3,1);await ReadRows(backend,keys,1,100);await backend.Scan(1);await backend.Save();
        }
        var results=new Dictionary<(string Work,string Name),List<double>>();void Add(string work,string name,double value){if(!results.TryGetValue((work,name),out var list)){results.Add((work,name),list=[]);}list.Add(value);}
        for(var round=0;round<5;round++){
            for(var turn=0;turn<backends.Count;turn++){
                var(name,backend)=backends[(round+turn)%backends.Count];
                Add("1件読み (ns/件)",name,await ReadRows(backend,keys,1,100));
                var watch=Stopwatch.StartNew();await backend.Scan(1);Add("全行の集計 (ns/行)",name,watch.Elapsed.TotalNanoseconds/rows);
                watch.Restart();await backend.SumBalance(1);Add("残高だけの合計 (ns/行)",name,watch.Elapsed.TotalNanoseconds/rows);
                foreach(var workers in new[]{1,4,16}){Add($"1行更新 {workers}並列 (確定/秒)",name,(await UpdateFor(backend,rows,workers,1,0.8,round*100+workers)).PerSecond);await backend.Save();}
            }
        }
        foreach(var work in results.Keys.Select(static key=>key.Work).Distinct()){
            Console.WriteLine(work+"\t"+string.Join("\t",backends.Select(item=>{var values=results[(work,item.Name)];var middle=Median(values);return $"{item.Name} {middle:F1} [{values[0]:F1}〜{values[^1]:F1}]";})));
        }
        foreach(var(_,backend) in backends){await backend.DisposeAsync();}
    }
}
