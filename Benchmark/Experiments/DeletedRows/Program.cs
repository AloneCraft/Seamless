using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DeletedRows;
using Seamless.Database;
using Seamless.FLinq;
using Seamless.Transactions;
[assembly:LinqIntercept(false)]

// 版付き方式の削除を、変更前と変更後の同じプログラムで測る。流し方と結果は README.md。
if(args is ["measure",var root,var storage,var rows,var text,var updated]){
    var setting=new Setting(Enum.Parse<DatabaseStorageMode>(storage),int.Parse(rows,CultureInfo.InvariantCulture),int.Parse(text,CultureInfo.InvariantCulture),bool.Parse(updated));
    // 同じ流れを小さい量で2回通して、機械語の作り直しを済ませる
    for(var warm=0;warm<2;warm++){
        await Scenario.Run(Path.Combine(root,"warm-"+warm),setting with{Rows=20000});
    }
    await Task.Delay(200);
    Console.WriteLine(JsonSerializer.Serialize(await Scenario.Run(Path.Combine(root,"run"),setting)));
}else if(args is ["crash-write",var writeRoot]){
    await Crash.Write(writeRoot);
}else if(args is ["crash-read",var readRoot,var acknowledged]){
    await Crash.Read(readRoot,int.Parse(acknowledged,CultureInfo.InvariantCulture));
}else{
    throw new ArgumentException("measure <root> <Memory|Storage> <rows> <text length> <updated>, crash-write <root> or crash-read <root> <acknowledged>");
}

namespace DeletedRows{
    internal static partial class DatabaseGenerator;
    [MemoryPack.MemoryPackable]
    public readonly partial record struct Row(int Id,long Balance,string Text):global::Seamless.Collections.IRecord<int>{
        int global::Seamless.Collections.IRecord<int>.Key{
            get=>this.Id;
            init=>this.Id=value;
        }
    }
    public sealed partial class Database(DatabaseContainerOptions options):DatabaseContainer(options){
        public Table<int,Row> Rows=>this.Table<int,Row>(static row=>row.Id);
    }
    internal sealed record Setting(DatabaseStorageMode Storage,int Rows,int Text,bool Updated);
    internal static class Scenario{
        internal static DatabaseContainerOptions Options(string root,DatabaseStorageMode storage)=>new(){
            TransactionConcurrency=TransactionConcurrencyMode.Optimistic,StorageMode=storage,StorageDirectory=Path.Combine(root,"database"),TemporaryDirectory=Path.Combine(root,"temporary"),
            ManagedMemoryLimitBytes=2L<<30,TransactionMemoryLimit=512L<<20,MaximumQueryWorkers=1,
            TransactionHistory=new(){MaxRetainedMemoryBytes=768L<<20,MaxRetainedStorageBytes=2L<<30,MaxMetadataBytes=128L<<20,MaintenanceReserveMemoryBytes=4L<<20,MaintenanceReserveStorageBytes=4L<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(30)},
        };
        internal static async Task<Dictionary<string,double>> Run(string root,Setting setting){
            if(Directory.Exists(root)){
                Directory.Delete(root,true);
            }
            Directory.CreateDirectory(root);
            var options=Options(root,setting.Storage);
            var result=new Dictionary<string,double>();
            var model=new Dictionary<int,Row>();
            using(var db=new Database(options)){
                // 1つの取引で記録に書ける量には上限があるので、分けて入れる
                foreach(var part in Enumerable.Range(0,setting.Rows).Chunk(1000)){
                    await Put(db,model,true,part.Select(id=>Make(id,1,setting.Text)));
                }
                await db.CheckpointTransactionsAsync();
                if(setting.Updated){
                    foreach(var part in Enumerable.Range(0,setting.Rows).Chunk(1000)){
                        await Put(db,model,false,part.Select(id=>Make(id,2,setting.Text)));
                    }
                }
                var before=new Dictionary<int,Row>(model);
                // この読み手がいる間、消す前の行は捨てられない
                await using(var reader=await Task.Run(async()=>await db.BeginReadOnlyTransactionAsync())){
                    Check(reader,before);
                    Collect();
                    var memory=db.ResourceUsage.MemoryBytes;
                    var allocated=GC.GetTotalAllocatedBytes(true);
                    var cpu=Process.GetCurrentProcess().TotalProcessorTime;
                    var pause=GC.GetTotalPauseDuration();
                    var singles=await Delete(db,model,0,1000,1);
                    var thousands=await Delete(db,model,1000,10000,1000);
                    var bulk=await Delete(db,model,11000,setting.Rows-12000,5000);
                    result["bulk.rows"]=setting.Rows-12000;
                    // GC で止まった時間は、たまたま当たった区間に乗る。別に出して、処理の時間と分ける
                    result["gc.delete"]=(GC.GetTotalPauseDuration()-pause).TotalMilliseconds;
                    result["cpu"]=(Process.GetCurrentProcess().TotalProcessorTime-cpu).TotalMilliseconds;
                    result["allocated"]=GC.GetTotalAllocatedBytes(true)-allocated;
                    result["memory"]=db.ResourceUsage.MemoryBytes-memory;
                    result["single.p50"]=Percentile(singles,.5);
                    result["single.p99"]=Percentile(singles,.99);
                    result["thousand.p50"]=Percentile(thousands,.5);
                    result["bulk.stage"]=bulk.Sum(static time=>time.Stage);
                    result["bulk.commit"]=bulk.Sum(static time=>time.Commit);
                    // 変えていない処理。前後で差が出なければ、計測の揺れの幅が分かる
                    pause=GC.GetTotalPauseDuration();
                    var watch=Stopwatch.StartNew();
                    await Put(db,model,false,Enumerable.Range(setting.Rows-1000,1000).Select(id=>Make(id,3,setting.Text)));
                    result["update1000"]=watch.Elapsed.TotalMilliseconds;
                    result["gc.update1000"]=(GC.GetTotalPauseDuration()-pause).TotalMilliseconds;
                    Collect();
                    result["scan.old"]=Check(reader,before);
                    await using(var current=await db.BeginReadOnlyTransactionAsync()){
                        Check(current,model);
                        Collect();
                        result["scan.current"]=Check(current,model);
                        await current.CommitAsync();
                    }
                    watch.Restart();
                    foreach(var part in Enumerable.Range(0,10000).Chunk(1000)){
                        await Put(db,model,true,part.Select(id=>Make(id,4,setting.Text)));
                    }
                    result["reinsert10000"]=watch.Elapsed.TotalMilliseconds;
                    Check(reader,before);
                    await reader.CommitAsync();
                }
                if(setting.Storage==DatabaseStorageMode.Storage){
                    result["bytes.beforeCheckpoint"]=Size(root);
                }
                var checkpoint=Stopwatch.StartNew();
                await db.CheckpointTransactionsAsync();
                result["checkpoint"]=checkpoint.Elapsed.TotalMilliseconds;
                await using(var last=await db.BeginReadOnlyTransactionAsync()){
                    Check(last,model);
                    await last.CommitAsync();
                }
            }
            if(setting.Storage==DatabaseStorageMode.Storage){
                result["bytes.closed"]=Size(root);
                using var reopened=new Database(options);
                await using var tx=await reopened.BeginReadOnlyTransactionAsync();
                Check(tx,model);
                await tx.CommitAsync();
            }
            Directory.Delete(root,true);
            return result;
        }
        internal static Row Make(int id,int version,int text)=>new(id,id*10L+version,new((char)('a'+(id+version)%26),text));
        internal static async Task Put(Database db,Dictionary<int,Row> model,bool insert,IEnumerable<Row> rows){
            await using var tx=await db.BeginTransactionAsync();
            if(insert){
                var added=rows.ToArray();
                if(tx.Rows.InsertRange(added)!=added.Length){
                    throw new InvalidDataException("Some rows were not added.");
                }
                foreach(var row in added){
                    model.Add(row.Id,row);
                }
            }else{
                var changed=rows.ToDictionary(static row=>row.Id);
                if(tx.Rows.UpdateRange(changed.Keys,row=>changed[row.Id])!=changed.Count){
                    throw new InvalidDataException("Some rows were not updated.");
                }
                foreach(var row in changed.Values){
                    model[row.Id]=row;
                }
            }
            await tx.CommitAsync();
        }
        private static async Task<(double Stage,double Commit)[]> Delete(Database db,Dictionary<int,Row> model,int start,int count,int each){
            var times=new List<(double,double)>();
            for(var from=start;from<start+count;from+=Math.Min(each,count)){
                var to=(int)Math.Min((long)start+count,(long)from+each);
                var begin=Stopwatch.GetTimestamp();
                await using var tx=await db.BeginTransactionAsync();
                if(tx.Rows.DeleteRange(Enumerable.Range(from,to-from))!=to-from){
                    throw new InvalidDataException("A row to delete was not found.");
                }
                var staged=Stopwatch.GetTimestamp();
                await tx.CommitAsync();
                times.Add((Stopwatch.GetElapsedTime(begin,staged).TotalMilliseconds,Stopwatch.GetElapsedTime(staged).TotalMilliseconds));
                for(var id=from;id<to;id++){
                    model.Remove(id);
                }
            }
            return times.ToArray();
        }
        /// <summary>全件を1件ずつ照らし合わせる。返すのは、合計だけを取る全件読みの時間。</summary>
        internal static double Check(Database.TypedTransaction tx,Dictionary<int,Row> model){
            var watch=Stopwatch.StartNew();
            var count=0L;
            var sum=0L;
            foreach(var row in tx.Rows){
                count++;
                sum+=row.Balance;
            }
            var elapsed=watch.Elapsed.TotalMilliseconds;
            if(count!=model.Count||sum!=model.Values.Sum(static row=>row.Balance)){
                throw new InvalidDataException("The table and the model differ.");
            }
            foreach(var row in tx.Rows){
                if(!model.TryGetValue(row.Id,out var expected)||expected!=row){
                    throw new InvalidDataException("A row and the model differ: "+row.Id);
                }
            }
            return elapsed;
        }
        private static double Percentile((double Stage,double Commit)[] times,double fraction){
            var sorted=times.Select(static time=>time.Stage+time.Commit).Order().ToArray();
            return sorted[Math.Min(sorted.Length-1,(int)Math.Ceiling(sorted.Length*fraction)-1)];
        }
        private static void Collect(){
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        private static long Size(string root)=>new DirectoryInfo(root).EnumerateFiles("*",SearchOption.AllDirectories).Sum(static file=>file.Length);
    }
    /// <summary>確定した番号を1つずつ出力する。外から強制終了された後に開き直し、出力した確定が残り、途中の確定が混ざらないことを確かめる。</summary>
    internal static class Crash{
        private const int Keys=50;
        /// <summary>確定ごとの操作は番号だけから決まるので、開き直した側で同じ中身を作れる。</summary>
        private static IEnumerable<(int Id,Row? Row)> Changes(int step){
            var random=new Random(step*7919+13);
            foreach(var id in Enumerable.Range(0,Keys).OrderBy(_=>random.Next()).Take(12)){
                if(random.Next(2)==0){
                    yield return (id,null);
                }else{
                    yield return (id,Scenario.Make(id,step,40));
                }
            }
            yield return (Keys,new(Keys,step,""));
        }
        internal static async Task Write(string root){
            using var db=new Database(Scenario.Options(root,DatabaseStorageMode.Storage));
            for(var step=1;;step++){
                await using var tx=await db.BeginTransactionAsync();
                foreach(var (id,row) in Changes(step)){
                    tx.Rows.DeleteRange([id]);
                    if(row is {} own){
                        tx.Rows.InsertRange([own]);
                    }
                }
                await tx.CommitAsync();
                Console.WriteLine(step);
                if(step%97==0){
                    await db.CheckpointTransactionsAsync();
                }
            }
        }
        internal static async Task Read(string root,int acknowledged){
            using var db=new Database(Scenario.Options(root,DatabaseStorageMode.Storage));
            await using var tx=await db.BeginReadOnlyTransactionAsync();
            var steps=(int)tx.Rows[Keys].Balance;
            if(steps<acknowledged||steps>acknowledged+1){
                throw new InvalidDataException($"Recovered {steps} commits, but {acknowledged} were acknowledged.");
            }
            var model=new Dictionary<int,Row>();
            for(var step=1;step<=steps;step++){
                foreach(var (id,row) in Changes(step)){
                    if(row is {} own){
                        model[id]=own;
                    }else{
                        model.Remove(id);
                    }
                }
            }
            Scenario.Check(tx,model);
            await tx.CommitAsync();
            Console.WriteLine($"ok acknowledged={acknowledged} recovered={steps}");
        }
    }
}
