using Seamless.Collections.Partitioned;
using Store=Seamless.Execution.Store;
using HistoryStore=Seamless.Collections.Partitioned.HistoryStore;
namespace Seamless.Transactions.Tests;
/// <summary>どの取引も見ていない古い版を捨てても、見ている取引は始めた時点を読み続けられる。</summary>
public sealed partial class VersionedTableTests{
    private static async Task Set(Fixture fixture,int id,long balance){
        await using var tx=await fixture.Owner.BeginAsync();fixture.Left.For(tx)[id]=(id,balance);await tx.CommitAsync();
    }
    private static TransactionScope BeginOutside(Fixture fixture,bool readOnly){
        using(ExecutionContext.SuppressFlow()){return Task.Run(async()=>readOnly?await fixture.Owner.BeginReadOnlyAsync():await fixture.Owner.BeginAsync()).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();}
    }
    /// <summary>反映の途中で始まった取引は、反映が終わるのを待たずに始まり、捨てる判断の後でも前の時点を読める。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATransactionStartedDuringInstallationReadsThePreviousVersion(bool readOnly){
        await using var fixture=new Fixture();var between=new OptimisticTransactionTests.Versions(3);fixture.Owner.Register(between);await fixture.Seed();
        for(var round=1;round<=20;round++){
            TransactionScope? started=null;
            // 先に Left の全行を書き換え、次の参加先の反映に入ったところで始める。取引の中身は、まだ公開していない
            between.BeforeInstall=()=>started=BeginOutside(fixture,readOnly);
            await OutsideCurrent(async()=>{
                await using var tx=await fixture.Owner.BeginAsync();var rows=fixture.Left.For(tx);
                foreach(var id in Enumerable.Range(1,64)){rows[id]=(id,round*1000+id);}
                between.Set(tx,1,round);await tx.CommitAsync();
            });
            between.BeforeInstall=null;
            await using var open=started!;
            // 始まった取引が残っている間に、次の更新も重ねる
            await OutsideCurrent(()=>Set(fixture,1,-round));
            var seen=fixture.Left.For(open);
            var old=Enumerable.Range(1,64).Select(id=>round==1?100L:id==1?-(round-1):(round-1)*1000+id).ToArray();
            Assert.Equal(old,Enumerable.Range(1,64).Select(id=>seen[id].Balance));
            Assert.Equal(old.Sum(),seen.Sum(static row=>row.Balance));
        }
        // 読み手がいなくなった後の確定で、残っていた履歴も全部なくなる
        await Set(fixture,2,0);Assert.Equal(0,fixture.Owner.GetDomainDiagnostics().HistoryMemoryBytes);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOpenTransactionKeepsItsVersionThroughLaterUpdates(bool readOnly){
        await using var fixture=new Fixture();await fixture.Seed();
        await Set(fixture,2,150);
        await using var open=readOnly?await fixture.Owner.BeginReadOnlyAsync():await fixture.Owner.BeginAsync();
        for(var turn=0;turn<30;turn++){await OutsideCurrent(async()=>{await Set(fixture,1,1000+turn);await Set(fixture,2,2000+turn);});}
        await OutsideCurrent(async()=>{await using var tx=await fixture.Owner.BeginAsync();Assert.True(fixture.Left.For(tx).Remove(1));await tx.CommitAsync();});
        await OutsideCurrent(()=>Set(fixture,1,7));
        var rows=fixture.Left.For(open);
        Assert.Equal((100L,150L),(rows[1].Balance,rows[2].Balance));
        Assert.Equal(64*100+50,rows.Sum(static row=>row.Balance));
    }
    [Fact]
    public async Task RepeatedUpdatesWithoutReadersLeaveNoHistory(){
        // 前の行を残す方式なら、2回目の更新で履歴の上限に達する
        await using var fixture=new Fixture(512);await fixture.Seed();
        for(var turn=0;turn<200;turn++){await Set(fixture,1,turn);}
        var diagnostics=fixture.Owner.GetDomainDiagnostics();
        Assert.Equal((0L,0L),(diagnostics.HistoryMemoryBytes,diagnostics.Maintenance.Sequence));
    }
    [Fact]
    public async Task RollbackNeedsNoHistory(){
        await using var fixture=new Fixture();await fixture.Seed();
        await using(var tx=await fixture.Owner.BeginAsync()){var rows=fixture.Left.For(tx);rows[1]=(1,5);rows.Remove(2);rows.Add((900,9));}
        Assert.Equal(0,fixture.Owner.GetDomainDiagnostics().HistoryMemoryBytes);
        await using var read=await fixture.Owner.BeginReadOnlyAsync();var seen=fixture.Left.For(read);
        Assert.Equal((100L,100L,false),(seen[1].Balance,seen[2].Balance,seen.ContainsKey(900)));
    }
    [Fact]
    public async Task ConcurrentTransfersAlwaysShowOneTotal(){
        await using var fixture=new Fixture(64<<20);await fixture.Seed();
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(8));long commits=0,reads=0;
        Task Loop(Func<Random,Task> body,int seed)=>OutsideCurrent(async()=>{var random=new Random(seed);while(!stop.IsCancellationRequested){await body(random);}});
        async Task Transfer(Random random){
            try{
                await using var tx=await fixture.Owner.BeginAsync();var rows=fixture.Left.For(tx);
                int from=random.Next(1,33),to=random.Next(33,65);long amount=random.Next(10);
                var a=rows[from];var b=rows[to];
                if(random.Next(4)==0){rows.Remove(from);rows.Add((from,a.Balance-amount));}else{rows[from]=(from,a.Balance-amount);}
                rows[to]=(to,b.Balance+amount);
                if(random.Next(8)!=0){await tx.CommitAsync();Interlocked.Increment(ref commits);}
            }catch(TransactionAbortedException error) when(error.Reason==TransactionAbortReason.Conflict){}
        }
        async Task Read(Random random){
            await using var tx=random.Next(3)==0?await fixture.Owner.BeginAsync():await fixture.Owner.BeginReadOnlyAsync();var rows=fixture.Left.For(tx);
            var first=rows.ToDictionary(static row=>row.Id,static row=>row.Balance);
            Assert.Equal(64,first.Count);Assert.Equal(6400,first.Values.Sum());
            if(random.Next(4)==0){await Task.Delay(random.Next(20));}
            foreach(var id in Enumerable.Range(1,64)){Assert.Equal(first[id],rows[id].Balance);}
            Assert.Equal(6400,rows.Sum(static row=>row.Balance));Interlocked.Increment(ref reads);
        }
        // 書く人が1人になる時間と、複数になる時間の両方を作る
        await Task.WhenAll(Loop(Transfer,1),Loop(async random=>{await Task.Delay(random.Next(30));for(var i=0;i<20;i++){await Transfer(random);}},2),
            Loop(Read,3),Loop(async random=>{await Read(random);await Task.Delay(random.Next(10));},4));
        Assert.Null(fixture.Owner.Failure.Error);
        Assert.True(commits>100&&reads>100,$"確定 {commits} 読み取り {reads}");
    }
    /// <summary>長い読み手が1つ居座っても、同じ行の途中の版はたまらず、履歴の上限に届かない。</summary>
    [Fact]
    public async Task VersionsBetweenAnOpenReaderAndTheLatestDoNotPileUp(){
        await using var fixture=new Fixture(2<<10);await fixture.Seed();
        await using var reader=await fixture.Owner.BeginReadOnlyAsync();Assert.Equal(100,fixture.Left.For(reader)[1].Balance);
        long most=0;
        for(var turn=1;turn<=200;turn++){await OutsideCurrent(()=>Set(fixture,1,turn));most=Math.Max(most,fixture.Owner.GetDomainDiagnostics().HistoryMemoryBytes);}
        var diagnostics=fixture.Owner.GetDomainDiagnostics();
        Assert.Equal((most,0L),(diagnostics.HistoryMemoryBytes,diagnostics.Maintenance.Sequence));Assert.InRange(most,1,2<<10);
        Assert.Equal(100,fixture.Left.For(reader)[1].Balance);Assert.Equal(6400,fixture.Left.For(reader).Sum(static row=>row.Balance));
        await reader.DisposeAsync();await Set(fixture,2,0);Assert.Equal(0,fixture.Owner.GetDomainDiagnostics().HistoryMemoryBytes);
    }
    /// <summary>共通の回収で古い版と履歴の量を空にした後も、捨てる量を二重に引かない。</summary>
    [Fact]
    public async Task ReclamationAndDiscardDoNotReturnTheSameHistoryTwice(){
        await using var fixture=new Fixture();await fixture.Seed();
        for(var round=1;round<=5;round++){
            await using(var reader=await fixture.Owner.BeginReadOnlyAsync()){await OutsideCurrent(()=>Set(fixture,1,round));Assert.InRange(fixture.Owner.GetDomainDiagnostics().HistoryMemoryBytes,1,long.MaxValue);}
            if(round%2==0){await fixture.Owner.ReclaimHistoryAsync();Assert.Equal(0,fixture.Owner.GetDomainDiagnostics().HistoryMemoryBytes);}
            await Set(fixture,1,round+100);Assert.Equal(0,fixture.Owner.GetDomainDiagnostics().HistoryMemoryBytes);
        }
    }
}
public sealed partial class PartitionedHistoryTests{
    /// <summary>読み手が始まり終わる間に、全部捨てる、途中の版を外す、消す、足し直すを混ぜても、どの読み手も始めた時点を読める。</summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void EveryOpenReaderSeesItsVersionWhileUnseenVersionsAreDiscarded(int seed){
        const int keys=8;
        using var store=Store.CreateMemory(new(){MemoryBytes=256L<<20,DiskBytes=0});
        var history=store.CreatePartitionedHistory("rows","test");var random=new Random(seed);
        var model=new System.Collections.Generic.Dictionary<int,byte[]>();
        var readers=new List<(long Version,System.Collections.Generic.Dictionary<int,byte[]> Model,HistorySnapshotCursor Cursor,System.Collections.Generic.Dictionary<int,byte[]> Read)>();
        for(var version=1L;version<=600;version++){
            var older=readers.Where(reader=>reader.Version<version-1).Select(static reader=>reader.Version).DefaultIfEmpty(-1).Max();
            if(older==-1){history.DiscardOld();}
            for(var change=random.Next(1,7);change>0;change--){
                var key=random.Next(keys);var bytes=BitConverter.GetBytes(key);
                if(random.Next(7)==0){
                    history.AppendCommittedVersion(bytes,[],version,true,older);model.Remove(key);
                }else{
                    var row=Change(random,model.GetValueOrDefault(key));history.AppendCommittedVersion(bytes,row,version,false,older);model[key]=row;
                }
            }
            if(random.Next(3)==0){readers.Add((version,new(model),history.OpenSnapshot(version),new()));}
            for(var at=readers.Count-1;at>=0;at--){
                var reader=readers[at];
                if(random.Next(4)==0){var collect=new CollectBytes(reader.Read);reader.Cursor.Read(ref collect);}
                if(random.Next(5)==0){Check(history,reader.Model,keys,reader.Version);}
                if(random.Next(6)==0){
                    var collect=new CollectBytes(reader.Read);while(reader.Cursor.Read(ref collect)){}
                    Assert.Equal(reader.Model.OrderBy(static row=>row.Key),reader.Read.OrderBy(static row=>row.Key));
                    Check(history,reader.Model,keys,reader.Version);reader.Cursor.Dispose();readers.RemoveAt(at);
                }
            }
        }
        foreach(var reader in readers){Check(history,reader.Model,keys,reader.Version);reader.Cursor.Dispose();}
    }
    public static TheoryData<int> Seeds(){var seeds=new TheoryData<int>();for(var seed=0;seed<20;seed++){seeds.Add(seed);}return seeds;}
    /// <summary>始めた時点を読んでいる途中で、その時点と最新の間の版が外れても、最新の行からたどり直して読める。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadersFollowTheChainAgainWhenAVersionBetweenIsRemoved(bool changesLength){
        using var store=Store.CreateMemory(new(){MemoryBytes=256L<<20,DiskBytes=0});var history=store.CreatePartitionedHistory("rows","test");
        var random=new Random(9);var first=new System.Collections.Generic.Dictionary<int,byte[]>();
        for(var key=0;key<Keys;key++){first[key]=new byte[300];random.NextBytes(first[key]);history.AppendCommittedVersion(BitConverter.GetBytes(key),first[key],1,false);}
        var removed=0L;
        var writer=Task.Run(()=>{
            var rows=new System.Collections.Generic.Dictionary<int,byte[]>(first);
            for(var version=2L;version<=300;version++){for(var key=0;key<Keys;key++){
                if(changesLength){rows[key]=Change(random,rows[key]);}else{rows[key]=(byte[])rows[key].Clone();rows[key][random.Next(300)]++;}
                removed+=history.AppendCommittedVersion(BitConverter.GetBytes(key),rows[key],version,false,1);
            }}
        });
        do{Check(history,first,Keys,1);}while(!writer.IsCompleted);
        await writer;Check(history,first,Keys,1);Assert.InRange(removed,1,long.MaxValue);
    }
}
