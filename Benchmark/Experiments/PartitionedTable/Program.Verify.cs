// 並行の試験では、保存先を握った処理を Task に渡す必要がある。
#pragma warning disable SDB010
using Seamless.Collections.Iteration;
using Seamless.Transactions;
namespace PartitionedTable;

internal static partial class Program{
    internal struct Collect:IStrategy<Collect,Account>{
        internal Dictionary<long,Account> Rows;
        public static bool Invoke(ref Collect self,Account item){if(!self.Rows.TryAdd(item.Id,item)){throw new InvalidOperationException("検証に失敗: 走査で同じ行が2回出た "+item.Id);}return true;}
    }
    /// <summary>ある時点の版を開いたままにする読み手。取引は処理の流れごとに1つなので、別の流れで持つ。</summary>
    private sealed class HeldReader{
        private readonly TaskCompletionSource<string> release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task done;
        private HeldReader(PartitionedDatabase database,Dictionary<long,Account> rows,long keys,TaskCompletionSource opened){
            this.done=Task.Run(async()=>{
                try{
                    await using var scope=await database.Coordinator.BeginReadOnlyAsync();database.Accounts.TryGetValue(scope,0,out _);opened.SetResult();
                    Check(database,scope,rows,keys,await this.release.Task);
                }catch(Exception error){opened.TrySetException(error);throw;}
            });
        }
        internal static async Task<HeldReader> OpenAsync(PartitionedDatabase database,Dictionary<long,Account> rows,long keys){
            var opened=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var reader=new HeldReader(database,new(rows),keys,opened);await opened.Task;return reader;
        }
        internal Task CheckAsync(string stage){this.release.TrySetResult(stage);return this.done;}
    }
    private static void Check(PartitionedDatabase database,TransactionScope scope,Dictionary<long,Account> expected,long keys,string stage){
        var actual=database.Accounts.Iterate(scope,new Collect{Rows=[]}).Rows;Require(actual.Count==expected.Count,stage+": 件数 "+actual.Count+" / "+expected.Count);
        foreach(var pair in expected){Require(actual.TryGetValue(pair.Key,out var row)&&row==pair.Value,stage+": 走査の行 "+pair.Key);}
        for(long id=0;id<keys;id++){var found=database.Accounts.TryGetValue(scope,id,out var row);Require(found==expected.TryGetValue(id,out var want)&&(!found||row==want),stage+": 検索の行 "+id);}
        // 欄だけの合計は、確定前の変更を持たない取引で使う。
        if(!scope.IsReadOnly){return;}
        Require(database.Accounts.Sum(scope,AccountLayout.BalanceColumn,2)==expected.Values.Sum(static row=>row.Balance),stage+": 欄の合計");
    }
    private static async Task Verify(string root){
        await VerifyModel(null,64L<<20,1);Console.WriteLine("合格: メモリだけの表と手本の一致");
        // 上限を小さくして、保存済みの欄を読み直す経路も通す。
        await VerifyModel(NewDirectory(root,"model"),64L<<10,2);Console.WriteLine("合格: 保存と開き直しを挟んだ表と手本の一致");
        await VerifyConcurrent(NewDirectory(root,"concurrent"));Console.WriteLine("合格: 更新・走査・保存の同時実行");
        await VerifyDamage(NewDirectory(root,"damage"));Console.WriteLine("合格: 壊れたファイルの検出");
        await VerifyFailedSave(NewDirectory(root,"failed-save"));Console.WriteLine("合格: 保存の途中の失敗");
    }
    /// <summary>追加・更新・削除・再追加・取り消し・保存点・競合を乱数で行い、手本の辞書と、古い版を開いたままの取引を照合する。</summary>
    private static async Task VerifyModel(string? directory,long cache,int seed){
        const int keys=6000;var random=new Random(seed);var model=new Dictionary<long,Account>();var settings=new StoreSettings{Partitions=4,ColumnCacheBytes=cache};var database=await PartitionedDatabase.OpenAsync(directory,settings);
        var old=new List<HeldReader>();long next=1;
        try{
            for(var round=0;round<600;round++){
                // 1,000件を超える変更、同じ数件への集中、少数の変更を混ぜる。
                var writes=random.Next(1,30);var range=keys;if(round%50==0){writes=2500;}else if(round%3==0){range=8;}
                await using(var scope=await database.Coordinator.BeginAsync()){
                    var draft=new Dictionary<long,Account>(model);Dictionary<long,Account>? point=null;
                    for(var index=0;index<writes;index++){
                        if(index==writes/2&&round%7==0){scope.CreateSavepoint("half");point=new(draft);}
                        var id=random.Next(range);
                        if(random.Next(4)==0){Require(database.Accounts.Remove(scope,id)==draft.Remove(id),"削除の戻り値");}
                        else{var row=NewAccount(id,next++);if(random.Next(2000)==0){row=row with{Note=new string('長',400_000)};}database.Accounts.Set(scope,row);draft[id]=row;}
                    }
                    if(point is not null){scope.RollbackToSavepoint("half");draft=point;}
                    if(round%40==1){Check(database,scope,draft,keys,"確定前");}
                    if(round%11==0){await scope.RollbackAsync();}else{await scope.CommitAsync();model=draft;}
                }
                if(round%60==5){old.Add(await HeldReader.OpenAsync(database,model,keys));}
                if(round%9==0){await database.SaveAsync();}
                if(old.Count>3){var reader=old[0];old.RemoveAt(0);await reader.CheckAsync("古い版");}
                if(directory is not null&&round%150==149){
                    foreach(var reader in old){await reader.CheckAsync("開き直す前の古い版");}old.Clear();
                    await database.DisposeAsync();database=await PartitionedDatabase.OpenAsync(directory,settings);
                    await using var after=await database.Coordinator.BeginReadOnlyAsync();Check(database,after,model,keys,"開き直した後");Require(database.Store.Count==model.Count,"開き直した後の件数");
                }
            }
            foreach(var reader in old){await reader.CheckAsync("最後の古い版");}old.Clear();
            await using(var final=await database.Coordinator.BeginReadOnlyAsync()){Check(database,final,model,keys,"最後");}
            // 同じ行を読んで書く2つの取引は、後から確定する方を中止する。
            Task second;
            using(ExecutionContext.SuppressFlow()){second=Task.Run(async()=>{await Task.Delay(200);await using var scope=await database.Coordinator.BeginAsync();database.Accounts.TryGetValue(scope,1,out _);database.Accounts.Set(scope,NewAccount(1,2));await scope.CommitAsync();});}
            await using var first=await database.Coordinator.BeginAsync();database.Accounts.TryGetValue(first,1,out _);database.Accounts.Set(first,NewAccount(1,1));await second;
            var conflicted=false;try{await first.CommitAsync();}catch(TransactionAbortedException error){conflicted=error.Reason==TransactionAbortReason.Conflict;}Require(conflicted,"競合の検出");
        }finally{await database.DisposeAsync();}
    }
    /// <summary>残高を移し替え、行を消して作り直しながら、走査では常に合計と件数が変わらないことを確かめる。</summary>
    private static async Task VerifyConcurrent(string directory){
        const int keys=20_000;var settings=new StoreSettings{Partitions=8,ColumnCacheBytes=1L<<20};var database=await PartitionedDatabase.OpenAsync(directory,settings);var expected=keys*1000L;
        await using(var scope=await database.Coordinator.BeginAsync()){for(long id=0;id<keys;id++){database.Accounts.Set(scope,NewAccount(id,1000));}await scope.CommitAsync();}
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(8));long commits=0,scans=0,saves=0,removals=0;
        var tasks=new List<Task>();
        for(var worker=0;worker<4;worker++){
            var number=worker;tasks.Add(Task.Run(async()=>{
                var random=new Random(100+number);
                while(!stop.IsCancellationRequested){
                    try{
                        long from=random.Next(keys),to=random.Next(keys);if(from==to){continue;}
                        if(random.Next(3)==0){
                            // 別のキーへ引っ越し、次の取引で戻す。引っ越し先は負の番号を使う。
                            if(await MoveRow(database,from,-from-1)&&await MoveRow(database,-from-1,from)){Interlocked.Increment(ref removals);}
                            continue;
                        }
                        await using var scope=await database.Coordinator.BeginAsync();if(!database.Accounts.TryGetValue(scope,from,out var source)||!database.Accounts.TryGetValue(scope,to,out var target)){continue;}
                        var amount=random.Next(100);database.Accounts.Set(scope,NewAccount(from,source.Balance-amount));database.Accounts.Set(scope,NewAccount(to,target.Balance+amount));await scope.CommitAsync();Interlocked.Increment(ref commits);
                    }catch(TransactionAbortedException){}
                }
            }));
        }
        for(var reader=0;reader<2;reader++){
            var parallel=reader+1;tasks.Add(Task.Run(async()=>{
                while(!stop.IsCancellationRequested){
                    try{
                        await using var scope=await database.Coordinator.BeginReadOnlyAsync();var first=database.Accounts.IterateParallel(scope,new Total(),parallel);var column=database.Accounts.Sum(scope,AccountLayout.BalanceColumn,parallel);var again=database.Accounts.Iterate(scope,new Total());
                        Require(first.Rows==keys&&first.Balance==expected&&column==expected&&again.Rows==keys&&again.Balance==expected&&again.Characters==first.Characters,$"同時実行中の走査 {first.Rows}/{first.Balance}/{column}/{again.Rows}/{again.Balance}");Interlocked.Increment(ref scans);
                    }catch(TransactionAbortedException error) when(error.Reason==TransactionAbortReason.HistoryPressure){}
                }
            }));
        }
        tasks.Add(Task.Run(async()=>{while(!stop.IsCancellationRequested){await database.SaveAsync();saves++;}}));
        await Task.WhenAll(tasks);await database.DisposeAsync();
        database=await PartitionedDatabase.OpenAsync(directory,settings);await using(var scope=await database.Coordinator.BeginReadOnlyAsync()){var total=database.Accounts.Iterate(scope,new Total());Require(total.Rows==keys&&total.Balance==expected,"同時実行後の開き直し");}
        await database.DisposeAsync();Require(commits>100&&scans>20&&saves>5&&removals>20,$"実行回数が足りない commits={commits} scans={scans} saves={saves} removals={removals}");
        Console.WriteLine($"  移し替え {commits}、引っ越し {removals}、走査 {scans}、保存 {saves}");
    }
    private static async Task<bool> MoveRow(PartitionedDatabase database,long from,long to){
        await using var scope=await database.Coordinator.BeginAsync();if(!database.Accounts.TryGetValue(scope,from,out var row)){return false;}
        Require(database.Accounts.Remove(scope,from),"引っ越し元の削除");database.Accounts.Set(scope,NewAccount(to,row.Balance));await scope.CommitAsync();return true;
    }
    /// <summary>保存したファイルの1バイトを変え、開くときか読むときに必ず止まり、違う値を返さないことを確かめる。</summary>
    private static async Task VerifyDamage(string directory){
        const int keys=3000;var settings=new StoreSettings{Partitions=2};var database=await PartitionedDatabase.OpenAsync(directory,settings);
        await using(var scope=await database.Coordinator.BeginAsync()){for(long id=0;id<keys;id++){database.Accounts.Set(scope,NewAccount(id,id));}await scope.CommitAsync();}
        await database.SaveAsync();await using(var scope=await database.Coordinator.BeginAsync()){for(long id=0;id<300;id++){database.Accounts.Remove(scope,id);}await scope.CommitAsync();}
        await database.SaveAsync();await database.DisposeAsync();var random=new Random(5);var detected=0;
        foreach(var file in Directory.GetFiles(Path.Combine(directory,"table")).Where(static path=>!path.EndsWith(".lock",StringComparison.Ordinal))){
            var original=await File.ReadAllBytesAsync(file);var positions=Enumerable.Range(0,40).Select(_=>random.Next(original.Length)).Append(0).Append(original.Length-1);
            foreach(var position in positions){
                var damaged=(byte[])original.Clone();damaged[position]^=(byte)(1<<random.Next(8));await File.WriteAllBytesAsync(file,damaged);var stopped=false;
                try{using var store=new PartitionedStore<long,Account,AccountLayout>(settings with{Directory=Path.Combine(directory,"table")});var rows=new Collect{Rows=[]};store.Iterate(ref rows,store.RecoveredVersion);}
                catch(InvalidDataException){stopped=true;}
                Require(stopped,"壊れた位置を見逃した "+Path.GetFileName(file)+" "+position);detected++;
            }
            await File.WriteAllBytesAsync(file,original);
            await File.WriteAllBytesAsync(file,original[..^1]);var cut=false;try{using var store=new PartitionedStore<long,Account,AccountLayout>(settings with{Directory=Path.Combine(directory,"table")});}catch(InvalidDataException){cut=true;}Require(cut,"短くなったファイルを見逃した");await File.WriteAllBytesAsync(file,original);
        }
        database=await PartitionedDatabase.OpenAsync(directory,settings);await using(var scope=await database.Coordinator.BeginReadOnlyAsync()){Check(database,scope,Enumerable.Range(300,keys-300).ToDictionary(static id=>(long)id,static id=>NewAccount(id,id)),keys,"元に戻した後");}
        await database.DisposeAsync();Console.WriteLine($"  変えた {detected} か所をすべて検出");
    }
    /// <summary>保存の各段階で例外を起こし、確定済みの行が残ることと、一覧の確定前なら同じ保存先で保存をやり直せることを確かめる。</summary>
    private static async Task VerifyFailedSave(string root){
        foreach(var step in new[]{"data-written","data-synced","manifest-written","manifest-renamed","saved"}){
            var directory=Path.Combine(root,step);var database=await PartitionedDatabase.OpenAsync(directory,new(){Partitions=2});var model=new Dictionary<long,Account>();
            async Task Add(int from,int count){await using var scope=await database.Coordinator.BeginAsync();for(long id=from;id<from+count;id++){var row=NewAccount(id,id+7);database.Accounts.Set(scope,row);model[id]=row;}await scope.CommitAsync();}
            await Add(0,500);await database.SaveAsync();await Add(400,500);var failed=false;ManifestFile.Step=name=>{if(name==step){throw new IOException("試験で起こした失敗");}};
            try{await database.SaveAsync();}catch(IOException){failed=true;}finally{ManifestFile.Step=null;}
            Require(failed,step+": 失敗が伝わらない");await Add(900,10);
            await using(var scope=await database.Coordinator.BeginReadOnlyAsync()){Check(database,scope,model,1000,step+": 失敗の後");}
            if(step is "data-written" or "data-synced"){await database.SaveAsync();}
            else if(step!="saved"){var refused=false;try{await database.SaveAsync();}catch(InvalidOperationException){refused=true;}Require(refused,step+": 失敗した保存先が保存を続けた");}
            await database.DisposeAsync();database=await PartitionedDatabase.OpenAsync(directory);
            await using(var scope=await database.Coordinator.BeginReadOnlyAsync()){Check(database,scope,model,1000,step+": 開き直し");}
            await database.SaveAsync();await database.DisposeAsync();
        }
    }
}
