using Seamless.Database;
using Seamless.Transactions;

namespace Seamless.Database.Transactions.Tests.FullText;

internal static partial class DatabaseGenerator;

[MemoryPack.MemoryPackable]
public readonly partial record struct FullTextArticle(int Id,string? Body);

public sealed partial class FullTextDatabase(DatabaseContainerOptions options,FullTextAnalysis analysis,bool indexed=true):DatabaseContainer(options){
    public const string IndexName="BodyWords";
    public Table<int,FullTextArticle> Articles{
        get{
            var table=this.Table<int,FullTextArticle>(static row=>row.Id);
            if(!indexed){return table;}
            return this.WithFullTextIndex(table,IndexName,static row=>row.Body,analysis);
        }
    }
}

public sealed class FullTextSearch{
    private const string Dictionary="東京都,東京都,トウキョウト,名詞\n東京駅,東京駅,トウキョウエキ,名詞";
    private const string Name=FullTextDatabase.IndexName;

    [Theory,InlineData(false,DatabaseRecordSerialization.Default),InlineData(true,DatabaseRecordSerialization.Default),InlineData(false,DatabaseRecordSerialization.RecordGraphV1)]
    public async Task BuildsAndMaintainsOneIndex(bool versioned,DatabaseRecordSerialization serialization){
        var path=Path.Combine(Path.GetTempPath(),"native-fulltext-"+Guid.NewGuid().ToString("N"));
        var options=Options(path,versioned) with{RecordSerialization=serialization};
        var analyzer=new ObservedAnalysis(new JapaneseFullTextAnalysis(Dictionary));
        using(var database=new FullTextDatabase(options,analyzer,false)){
            await using var tx=await database.BeginTransactionAsync();
            tx.Articles.Add(new(1,"私は東京都に住んでいます。東京都の東京駅です。近くに駅があります。"));
            tx.Articles.Add(new(2,"私は東京都に住んでいます"));
            tx.Articles.Add(new(3,"東京に通っています"));
            tx.Articles.Add(new(4,null));
            tx.Articles.Add(new(5,""));
            for(var id=100;id<164;id++){tx.Articles.Add(new(id,"今日は大阪府にいます"));}
            await tx.CommitAsync();
        }

        using(var database=new FullTextDatabase(options,analyzer)){
            Assert.False(await database.IsFullTextIndexCurrentAsync(database.Articles,Name));
            await DatabaseAssertions.ThrowsAsync<InvalidOperationException>(async()=>{
                await using var reader=await database.BeginReadOnlyTransactionAsync();
                _=reader.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix).ToArray();
            });
            await database.RebuildFullTextIndexAsync(database.Articles,Name);
            Assert.True(await database.IsFullTextIndexCurrentAsync(database.Articles,Name));
            await using(var reader=await database.BeginReadOnlyTransactionAsync()){
                analyzer.Inputs.Clear();
                Equal([3],reader.Articles.SearchFullText(Name,"東京",FullTextMatch.Exact));
                Equal([1,2,3],reader.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
                Equal([1,2],reader.Articles.SearchFullText(Name,"東京都",FullTextMatch.Exact));
                Equal([1],reader.Articles.SearchFullText(Name,"東京 駅",FullTextMatch.Prefix));
                Equal([],reader.Articles.SearchFullText(Name,"京都",FullTextMatch.Prefix));
                Equal([],reader.Articles.SearchFullText(Name,null,FullTextMatch.Prefix));
                Equal([],reader.Articles.SearchFullText(Name,"",FullTextMatch.Exact));
                Assert.Equal(["東京","東京","東京都","東京 駅","京都"],analyzer.Inputs.ToArray());

                var reference=reader.Articles.Where(row=>row.Body is not null&&
                    analyzer.Inner.Analyze(row.Body).Any(term=>term.StartsWith("東京",StringComparison.Ordinal))).Select(row=>row.Id);
                Equal(reference.Order().ToArray(),reader.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
            }
            await using(var tx=await database.BeginTransactionAsync()){
                tx.Articles[2]=new(2,"京都に住んでいます");
                tx.Articles.Remove(3);
                tx.Articles.Add(new(6,"東京都に行きます"));
                Equal([1,6],tx.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
                await tx.RollbackAsync();
            }
            await database.CheckpointTransactionsAsync();
            await using(var tx=await database.BeginTransactionAsync()){
                Equal([1,2,3],tx.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
                tx.Articles[2]=new(2,"京都に住んでいます");
                tx.Articles.Remove(3);
                tx.Articles.Add(new(6,"東京都に行きます"));
                await tx.CommitAsync();
            }
            database.DiscardOnDispose=true;
        }

        using(var database=new FullTextDatabase(options,analyzer)){
            await using var reader=await database.BeginReadOnlyTransactionAsync();
            Equal([1,6],reader.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
            Equal([2],reader.Articles.SearchFullText(Name,"京都",FullTextMatch.Exact));
        }
        using(var database=new FullTextDatabase(options,new JapaneseFullTextAnalysis())){
            Assert.False(await database.IsFullTextIndexCurrentAsync(database.Articles,Name));
            await database.RebuildFullTextIndexAsync(database.Articles,Name);
            await using var reader=await database.BeginReadOnlyTransactionAsync();
            Equal([1,6],reader.Articles.SearchFullText(Name,"東京",FullTextMatch.Exact));
        }
    }

    [Fact]
    public async Task VersionedReadKeepsItsRowsAndIndexDuringWritesAndPublication(){
        var path=Path.Combine(Path.GetTempPath(),"native-fulltext-versioned-"+Guid.NewGuid().ToString("N"));
        var analysis=new ObservedAnalysis(new JapaneseFullTextAnalysis(Dictionary));
        using var database=new FullTextDatabase(Options(path,true),analysis);
        await using(var tx=await database.BeginTransactionAsync()){
            tx.Articles.Add(new(1,"私は東京都に住んでいます"));
            await tx.CommitAsync();
        }
        await database.RebuildFullTextIndexAsync(database.Articles,Name);
        await using(var old=await database.BeginReadOnlyTransactionAsync()){
            Task update;
            using(ExecutionContext.SuppressFlow()){
                update=Task.Run(async()=>{
                    await using(var tx=await database.BeginTransactionAsync()){
                        tx.Articles[1]=new(1,"私は大阪府に住んでいます");
                        await tx.CommitAsync();
                    }
                    await database.RebuildFullTextIndexAsync(database.Articles,Name);
                });
            }
            await update;
            Assert.Contains("東京都",old.Articles[1].Body);
            Equal([1],old.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
            Equal([],old.Articles.SearchFullText(Name,"大阪",FullTextMatch.Prefix));
        }
        await using(var recent=await database.BeginReadOnlyTransactionAsync()){
            Assert.Contains("大阪府",recent.Articles[1].Body);
            Equal([],recent.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
            Equal([1],recent.Articles.SearchFullText(Name,"大阪",FullTextMatch.Prefix));
        }
    }

    [Fact]
    public async Task RebuildWaitsBeforeAdmittingWritersAndPreservesItsPreviousGenerationOnFailure(){
        var path=Path.Combine(Path.GetTempPath(),"native-fulltext-admission-"+Guid.NewGuid().ToString("N"));
        var analysis=new ObservedAnalysis(new JapaneseFullTextAnalysis(Dictionary));
        using var database=new FullTextDatabase(Options(path,true),analysis);
        await using(var tx=await database.BeginTransactionAsync()){
            tx.Articles.Add(new(1,"私は東京都に住んでいます"));
            await tx.CommitAsync();
        }
        await database.RebuildFullTextIndexAsync(database.Articles,Name);
        using var resume=new ManualResetEventSlim(false);
        var scanning=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        analysis.OnInput=text=>{
            if(text!="私は東京都に住んでいます"){return;}
            scanning.TrySetResult();
            if(!resume.Wait(TimeSpan.FromSeconds(15))){throw new TimeoutException("The rebuild scan was not released.");}
            throw new InvalidOperationException("Test failure while rebuilding.");
        };
        var rebuilding=Task.Run(async()=>await database.RebuildFullTextIndexAsync(database.Articles,Name));
        Task? writing=null;
        try{
            await scanning.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var admitted=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            writing=Task.Run(async()=>{
                var pending=database.BeginTransactionAsync();
                admitted.TrySetResult(pending.IsCompleted);
                await using var tx=await pending;
                tx.Articles.Add(new(2,"大阪府に住んでいます"));
                await tx.CommitAsync();
            });
            Assert.False(await admitted.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            await using var reader=await database.BeginReadOnlyTransactionAsync();
            Equal([1],reader.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
        }finally{resume.Set();}
        Exception? rebuildError=null;
        try{await rebuilding;}
        catch(InvalidOperationException error){rebuildError=error;}
        Assert.IsType<InvalidOperationException>(rebuildError);
        if(writing is not null){await writing.WaitAsync(TimeSpan.FromSeconds(15));}
        Assert.True(await database.IsFullTextIndexCurrentAsync(database.Articles,Name));
        await using var current=await database.BeginReadOnlyTransactionAsync();
        Equal([1],current.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
        Equal([2],current.Articles.SearchFullText(Name,"大阪",FullTextMatch.Prefix));
    }

    [Fact]
    public async Task ImplicitWritesAreIndexedAndAnAnalysisErrorAbortsTheWholeWrite(){
        var path=Path.Combine(Path.GetTempPath(),"native-fulltext-write-failure-"+Guid.NewGuid().ToString("N"));
        var analysis=new ObservedAnalysis(new JapaneseFullTextAnalysis(Dictionary));
        using var database=new FullTextDatabase(Options(path,false),analysis);
        await database.RebuildFullTextIndexAsync(database.Articles,Name);
        Assert.True(database.Articles.Add(new(1,"私は東京都に住んでいます")));
        Equal([1],database.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));

        analysis.OnInput=text=>{
            if(text=="解析を中断"){throw new InvalidOperationException("Test failure while applying index changes.");}
        };
        await using(var tx=await database.BeginTransactionAsync()){
            tx.Articles[1]=new(1,"大阪府に住んでいます");
            tx.Articles.Add(new(2,"解析を中断"));
            await DatabaseAssertions.ThrowsAsync<InvalidOperationException>(async()=>await tx.CommitAsync());
        }

        Assert.Equal("私は東京都に住んでいます",database.Articles[1].Body);
        Assert.False(database.Articles.ContainsKey(2));
        Equal([1],database.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
        Equal([],database.Articles.SearchFullText(Name,"大阪",FullTextMatch.Prefix));
        Assert.True(database.Articles.Remove(1));
        Equal([],database.Articles.SearchFullText(Name,"東京",FullTextMatch.Prefix));
    }

    private static DatabaseContainerOptions Options(string path,bool versioned){
        var options=DatabaseContainerOptions.OnStorage(path) with{
            IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,TemporaryDirectory=path+"-temp"
        };
        if(!versioned){return options;}
        return options with{
            TransactionConcurrency=TransactionConcurrencyMode.Optimistic,
            TransactionHistory=new(){
                MaxRetainedMemoryBytes=32L<<20,MaxRetainedStorageBytes=32L<<20,MaxMetadataBytes=32L<<20,
                MaintenanceReserveMemoryBytes=4L<<20,MaintenanceReserveStorageBytes=4L<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(15)
            }
        };
    }

    private static void Equal(int[] expected,IEnumerable<int> result)=>Assert.Equal(expected,result.Order().ToArray());

    private sealed class ObservedAnalysis(FullTextAnalysis inner):FullTextAnalysis{
        internal FullTextAnalysis Inner=>inner;
        internal Action<string>? OnInput{get;set;}
        internal global::System.Collections.Concurrent.ConcurrentQueue<string> Inputs{get;}=new();
        public override string Version=>inner.Version;
        public override IEnumerable<string> Analyze(string text){
            this.Inputs.Enqueue(text);
            this.OnInput?.Invoke(text);
            return inner.Analyze(text);
        }
    }
}
