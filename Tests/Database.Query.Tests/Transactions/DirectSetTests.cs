using Seamless.Database;
namespace Seamless.Database.Transactions.Tests;

[MemoryPack.MemoryPackable]public readonly partial record struct AccessLogEntry(int Key,string Text):Seamless.Collections.IRecord<int>;

// 直接使う表(Set<T>)とトランザクションで使う表(Table<T>)を同じコンテナに宣言する。
public sealed partial class DirectSetDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<int,Account> Accounts=>this.Table<int,Account>(static account=>account.Id);
    public Set<string> Tags=>this.Set<string>();
    public Set<int,AccessLogEntry> Logs=>this.Set<int,AccessLogEntry>();
}

// 設計：Document/refactoring-designs/20261112-DBアクセスモデル.md の I1・I6。
public sealed class DirectSetTests{
    private static DatabaseContainerOptions Options(string? directory=null){
        var options=DatabaseContainerOptions.InMemory;
        if(directory is not null){options=DatabaseContainerOptions.OnStorage(directory);}
        return options with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
    }

    [Fact]
    public void DirectSetsAreSharedPerDeclarationAndWrittenWithoutATransaction(){
        using var database=new DirectSetDatabase(Options());
        Assert.True(database.Tags.Add("a"));
        Assert.False(database.Tags.Add("a"));
        Assert.True((object)database.Tags==(object)database.Tags);
        Assert.True(database.Logs.Add(new(1,"first")));
        Assert.False(database.Logs.Add(new(1,"first")));
        var duplicate=DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>database.Logs.Add(new(1,"second")));
        Assert.Equal(1,duplicate.Key);
        Assert.True(database.Logs.TryGetValue(1,out var row));
        Assert.Equal("first",row.Text);
        DatabaseAssertions.Single(database.Tags);
    }

    [Fact]
    public void DirectSetsAreNotReachableFromTransactionsOrReaders(){
        // 混在はコンパイル時に防ぐ：取引・読み込みの入口には直接使う表のメンバーを生成しない。
        foreach(var type in new[]{typeof(DirectSetDatabase.TypedTransaction),typeof(DirectSetDatabase.Reader),typeof(DirectSetDatabase.IReader)}){
            Assert.Null(type.GetProperty("Tags"));
            Assert.Null(type.GetProperty("Logs"));
            Assert.NotNull(type.GetProperty("Accounts"));
        }
    }

    [Fact]
    public async Task DirectSetsSurviveACleanReopenAndStayApartFromTransactionalTables(){
        var path=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"direct-"+Guid.NewGuid().ToString("N"));
        using(var database=new DirectSetDatabase(Options(path))){
            database.Tags.Add("kept");
            database.Logs.Add(new(7,"seven"));
            await using var update=await database.BeginTransactionAsync();
            update.Accounts.Insert(new(1,100));
            await update.CommitAsync();
        }
        Assert.True(Directory.Exists(Path.Combine(path,"direct-v3")));
        using(var database=new DirectSetDatabase(Options(path))){
            Assert.Equal(["kept"],database.Tags.ToArray());
            Assert.True(database.Logs.TryGetValue(7,out var row));
            Assert.Equal("seven",row.Text);
            using var reader=database.BeginRead();
            Assert.Equal(100,reader.Accounts[1].Balance);
        }
    }
    // 11/15 より前の形(表ごとのフォルダ direct/<名前>)は自動では読み替えず、明示の例外にする。
    [Fact]
    public void LegacyDirectSetFoldersAreNotConvertedAutomatically(){
        var path=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"direct-legacy-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(path,"direct","Tags"));
        using var database=new DirectSetDatabase(Options(path));
        var error=DatabaseAssertions.Throws<InvalidOperationException>(()=>database.Tags.Add("x"));
        Assert.Contains("自動では読み替えません",error.Message);
    }

    // 複数のスレッドから同時に書ける。索引を広げながら書いても、行は欠けない。
    [Fact]
    public async Task DirectSetsAcceptConcurrentWritersAndGrowWithoutLosingRows(){
        using var database=new DirectSetDatabase(Options());
        const int threads=4,perThread=20_000;
        var workers=new Task[threads];
        for(var index=0;index<workers.Length;index++){
            var start=index*perThread;
            workers[index]=Task.Run(()=>{
                for(var i=0;i<perThread;i++){var key=start+i;Assert.True(database.Logs.Add(new(key,"v"+key)));}
            });
        }
        await Task.WhenAll(workers);
        Assert.Equal(threads*perThread,database.Logs.LongCount);
        Assert.Equal(threads*perThread,database.Logs.Version);
        for(var key=0;key<threads*perThread;key++){Assert.True(database.Logs.TryGetValue(key,out var row));Assert.Equal("v"+key,row.Text);}
        Assert.Equal(threads*perThread,database.Logs.Count());
    }

    // 走査の中で同じ表を読める(入れ子)。
    [Fact]
    public void DirectSetsCanBeReadInsideTheirOwnEnumeration(){
        using var database=new DirectSetDatabase(Options());
        for(var key=0;key<100;key++){database.Logs.Add(new(key,"x"));}
        var seen=0;
        foreach(var row in database.Logs){Assert.True(database.Logs.ContainsKey(row.Key));seen++;}
        Assert.Equal(100,seen);
        var matchingRows=0;
        foreach(var row in database.Logs){
            if(database.Logs.ContainsKey(row.Key)){matchingRows++;}
        }
        Assert.Equal(100,matchingRows);
    }

    // 表の版は成功した書き込みだけで増える。値が同じなら、その間に書き込みが無かった。
    [Fact]
    public void DirectSetVersionCountsOnlySuccessfulWrites(){
        using var database=new DirectSetDatabase(Options());
        var start=database.Tags.Version;
        Assert.True(database.Tags.Add("a"));Assert.Equal(start+1,database.Tags.Version);
        Assert.False(database.Tags.Add("a"));Assert.Equal(start+1,database.Tags.Version);
        Assert.False(database.Tags.Remove("b"));Assert.Equal(start+1,database.Tags.Version);
        Assert.True(database.Tags.Remove("a"));Assert.Equal(start+2,database.Tags.Version);
        Assert.Equal(0,database.Tags.Count);
    }

    // 列挙は始めた時点の行を返し、列挙を開いたままでも、ほかのスレッドは書き続けられる。
    [Fact]
    public async Task AnOpenEnumerationKeepsItsRowsAndDoesNotStopWriters(){
        using var database=new DirectSetDatabase(Options());
        database.Logs.Add(new(-1,"held"));
        using var opened=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        var holder=Task.Run(()=>{
            using var enumerator=database.Logs.GetEnumerator();
            var seen=0;
            opened.Set();
            release.Wait();
            while(enumerator.MoveNext()){seen++;}
            return seen;
        });
        opened.Wait();
        try{
            for(var key=0;key<10_000;key++){Assert.True(database.Logs.Add(new(key,"while-held")));}
        }finally{release.Set();await holder;}
        Assert.Equal(1,holder.Result);
        Assert.Equal(10_001,database.Logs.LongCount);
    }

    // 列挙の中で、同じ表と別の表へ書ける。
    [Fact]
    public void DirectSetsCanBeWrittenInsideAnEnumeration(){
        using var database=new DirectSetDatabase(Options());
        for(var key=0;key<100;key++){database.Logs.Add(new(key,"x"));}
        foreach(var row in database.Logs){
            Assert.True(database.Logs.RemoveKey(row.Key));
            database.Tags.Add("t"+row.Key);
        }
        Assert.Equal(0,database.Logs.Count);
        Assert.Equal(100,database.Tags.Count);
    }

    [Fact]
    public void DirectSetRemovesARowOnlyWhenTheValuesMatch(){
        using var database=new DirectSetDatabase(Options());
        database.Logs.Add(new(1,"first"));
        Assert.False(database.Logs.Remove(new AccessLogEntry(1,"other")));
        Assert.True(database.Logs.Contains(new AccessLogEntry(1,"first")));
        Assert.True(database.Logs.Remove(new AccessLogEntry(1,"first")));
        Assert.False(database.Logs.ContainsKey(1));
    }
}
