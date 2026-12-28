// 並行の試験では、保存先を握った処理を Task に渡す必要がある。
#pragma warning disable SDB010
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Seamless.Transactions;
namespace PartitionedTable;

internal static partial class Program{
    private const int CrashWorkers=4,CrashKeys=400;
    private static readonly string[] crashSteps=["","data-written","data-synced","manifest-written","manifest-renamed","saved","wal-pruned"];
    /// <summary>担当と番号だけで決まる変更。復旧後に同じ手順をなぞれば、あるべき中身が分かる。</summary>
    private static IEnumerable<(long Id,Account? Row)> CrashChanges(int worker,long sequence){
        var random=new Random(Stable(worker,sequence));var start=(worker+1)*1_000_000L;
        for(var index=0;index<1+random.Next(6);index++){
            var id=start+random.Next(CrashKeys);
            if(random.Next(4)==0){yield return(id,null);}else{yield return(id,NewCrashRow(id,worker,sequence));}
        }
        yield return(worker,NewCrashRow(worker,worker,sequence));
    }
    // HashCode はプロセスごとに変わるので使わない。
    private static int Stable(int worker,long sequence)=>unchecked((int)(sequence*31+worker*7919));
    private static Account NewCrashRow(long id,int worker,long sequence)=>new(id,sequence*3+worker,worker,sequence,sequence/8m,DateTime.UnixEpoch.AddSeconds(sequence),worker,new string((char)('a'+sequence%26),(int)(sequence%60)));
    private static async Task CrashChild(string directory,string step,int seed){
        await using var database=await PartitionedDatabase.OpenAsync(directory,new(){Partitions=4,ColumnCacheBytes=256L<<10});var random=new Random(seed);var after=random.Next(1,4);var seen=0;
        if(step!="-"){ManifestFile.Step=name=>{if(name==step&&Interlocked.Increment(ref seen)==after){Process.GetCurrentProcess().Kill();}};}
        var output=Console.OpenStandardOutput();var gate=new Lock();
        var workers=Enumerable.Range(0,CrashWorkers).Select(worker=>Task.Run(async()=>{
            long sequence=0;await using(var scope=await database.Coordinator.BeginReadOnlyAsync()){if(database.Accounts.TryGetValue(scope,worker,out var row)){sequence=row.Sequence;}}
            while(true){
                sequence++;await using(var scope=await database.Coordinator.BeginAsync()){
                    foreach(var(id,row) in CrashChanges(worker,sequence)){if(row is{} value){database.Accounts.Set(scope,value);}else{database.Accounts.Remove(scope,id);}}
                    await scope.CommitAsync();
                }
                // 確定の応答を受け取った番号だけを親へ伝える。
                lock(gate){output.Write(System.Text.Encoding.ASCII.GetBytes(worker+" "+sequence+"\n"));output.Flush();}
            }
        })).ToArray();
        while(true){await Task.Delay(random.Next(5,40));foreach(var worker in workers){if(worker.IsCompleted){await worker;}}await database.SaveAsync();}
    }
    private static async Task<int> Crash(string root,int rounds,int seed){
        var directory=NewDirectory(root,"crash-"+seed);var random=new Random(seed);var acknowledged=new long[CrashWorkers];var models=Enumerable.Range(0,CrashWorkers).Select(static _=>new Dictionary<long,Account>()).ToArray();var applied=new long[CrashWorkers];long lost=0,extra=0;var steps=new Dictionary<string,int>();
        for(var round=0;round<rounds;round++){
            var step=crashSteps[round%crashSteps.Length];var label=step;if(step.Length==0){step="-";label="時刻は乱数";}
            using var child=Process.Start(new ProcessStartInfo(Environment.ProcessPath!){ArgumentList={typeof(Program).Assembly.Location,"crash-child",directory,step,random.Next().ToString(CultureInfo.InvariantCulture)},RedirectStandardOutput=true,RedirectStandardError=true})!;
            var errors=child.StandardError.ReadToEndAsync();var reading=Task.Run(async()=>{while(await child.StandardOutput.ReadLineAsync() is{} line){var parts=line.Split(' ');if(parts.Length==2&&long.TryParse(parts[1],out var sequence)){acknowledged[int.Parse(parts[0],CultureInfo.InvariantCulture)]=sequence;}}});
            if(step=="-"){await Task.Delay(random.Next(500,1500));if(child.HasExited){throw new InvalidOperationException("子プロセスが先に終わった: "+await errors);}child.Kill();}
            else if(!child.WaitForExit(20_000)){child.Kill();throw new InvalidOperationException("止める段階に届かない: "+step);}
            await child.WaitForExitAsync();await reading;var message=await errors;if(message.Length!=0){throw new InvalidOperationException("子プロセスの失敗: "+message);}
            steps[label]=steps.GetValueOrDefault(label)+1;
            await using var database=await PartitionedDatabase.OpenAsync(directory,new(){Partitions=4});await using var scope=await database.Coordinator.BeginReadOnlyAsync();var actual=database.Accounts.Iterate(scope,new Collect{Rows=[]}).Rows;var count=0;
            for(var worker=0;worker<CrashWorkers;worker++){
                long sequence=0;if(actual.TryGetValue(worker,out var ledger)){sequence=ledger.Sequence;}
                if(sequence<acknowledged[worker]){lost+=acknowledged[worker]-sequence;}
                if(sequence>acknowledged[worker]+1){throw new InvalidOperationException("応答していない取引が2件以上残った");}
                if(sequence==acknowledged[worker]+1){extra++;acknowledged[worker]=sequence;}
                while(applied[worker]<sequence){applied[worker]++;foreach(var(id,row) in CrashChanges(worker,applied[worker])){if(row is{} value){models[worker][id]=value;}else{models[worker].Remove(id);}}}
                foreach(var pair in models[worker]){Require(actual.TryGetValue(pair.Key,out var row)&&row==pair.Value,$"{round}回目の復旧後の行 {pair.Key}");count++;}
            }
            Require(lost==0,"応答済みの取引が消えた "+lost);Require(count==actual.Count,"復旧後に余分な行がある");
        }
        Console.WriteLine($"合格: 強制終了 {rounds} 回、応答済みの取引 {acknowledged.Sum()} 件、失われた取引 {lost} 件、応答前に確定していた取引 {extra} 件");
        Console.WriteLine("  止めた段階: "+string.Join("、",steps.Select(static pair=>pair.Key+" "+pair.Value)));return 0;
    }
}
