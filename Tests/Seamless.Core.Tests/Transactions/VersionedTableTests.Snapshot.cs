using Seamless.Collections.Tsavorite;
using Seamless.Collections.Iteration;
using Seamless.Execution;
using Seamless.Transactions.Collections;
using Store=Seamless.Execution.Store;
namespace Seamless.Transactions.Tests;

public sealed partial class VersionedTableTests{
    [Fact]
    public async Task EvictedInitialRowsStayVisibleAcrossUpdateDeleteAndReinsert(){
        var root=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var path=Path.Combine(root,"initial-log-"+Guid.NewGuid().ToString("N"));
        using var resources=new ExecutionScope(new(){MemoryLimitBytes=32L<<20,TemporaryStorageLimitBytes=16L<<20,TemporaryDirectory=path});
        using var store=Store.Open(path,new(){MemoryBytes=24L<<20,DiskBytes=16L<<20},parentBudget:resources.Budget);
        var identity=VersionedTransactionalTable<int,(int,long)>.StorageIdentity("initial-log",VersionedRecordEncoding.Canonical);
        var data=store.CreateTsavoriteHistory("rows",TuningForMutableRows(),identity);
        using var table=new VersionedTransactionalTable<int,(int Id,long Balance)>(0,1,"initial-log",data,resources,1024,static row=>row.Id);
        await using var owner=new TransactionCoordinator(null,null,null,new(){Concurrency=TransactionConcurrencyMode.Optimistic,ParentBudget=resources.Budget,
            History=new(){MaxRetainedMemoryBytes=1<<20,MaxRetainedStorageBytes=8<<20,MaxMetadataBytes=256<<10,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=64<<10,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}});
        owner.Register(table);
        var initialRows=new (int Id,long Balance)[]{(1,100),(2,200),(3,300)};
        using(var initial=table.BeginUnpublishedSnapshot()){
            foreach(var row in initialRows){Assert.True(initial.Add(row));}
            Assert.False(initial.Add((1,999)));
            initial.Complete();
        }
        data.Store.Log.FlushAndEvict(true);
        Assert.True(data.Store.Log.HeadAddress>data.Store.Log.BeginAddress);

        await using var old=await owner.BeginReadOnlyAsync();
        var visible=table.For(old);
        using(var profile=QueryProfiler.Begin()){
            Assert.Equal(initialRows,visible.OrderBy(static row=>row.Id));
            var sum=new Sum();visible.Rows.Iterate(ref sum);Assert.Equal(3,sum.Count);Assert.Equal(600,sum.Value);
            var record=Assert.IsType<OptimizationDecisionSnapshot>(profile.Complete().OptimizationDecisions);
            Assert.Equal(0,record.DroppedDecisions);
            Assert.Equal(2,record.Decisions.Length);
            Assert.All(record.Decisions,decision=>VerifyScan(decision,"InitialLog","UniqueInitialLogOnDevice"));
        }

        using(var iterator=visible.GetEnumerator()){
            Assert.True(iterator.MoveNext());
            var installing=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer=OutsideCurrent(async()=>{
                await using var tx=await owner.BeginAsync();
                var rows=table.For(tx);rows[1]=(1,110);Assert.True(rows.Remove(2));Assert.True(rows.Remove(3));
                installing.SetResult();
                await tx.CommitAsync();
            });
            try{await installing.Task.WaitAsync(TimeSpan.FromSeconds(5));Assert.False(writer.IsCompleted);}
            finally{iterator.Dispose();await writer.WaitAsync(TimeSpan.FromSeconds(5));}
        }
        await OutsideCurrent(async()=>{
            await using var tx=await owner.BeginAsync();Assert.True(table.For(tx).Add((2,250)));await tx.CommitAsync();
        });
        using(var profile=QueryProfiler.Begin()){
            Assert.Equal(initialRows,visible.OrderBy(static row=>row.Id));
            var record=Assert.IsType<OptimizationDecisionSnapshot>(profile.Complete().OptimizationDecisions);
            VerifyScan(Assert.Single(record.Decisions),"HashIndex","InitialLogChanged");
        }
        await OutsideCurrent(async()=>{
            await using var current=await owner.BeginReadOnlyAsync();
            Assert.Equal(new (int,long)[]{(1,110),(2,250)},table.For(current).OrderBy(static row=>row.Id));
        });

        void VerifyScan(OptimizationDecision decision,string route,string reason){
            Assert.Equal(("HistoryScan",route,reason),(decision.Kind,decision.ActualRoute,decision.Reason));
            Assert.Equal(0,decision.Partition);
            Assert.Equal(table.TableId,decision.TableId);
            Assert.Equal(1L,decision.ReadVersion);
            Assert.Null(decision.Calibration);
            Assert.Equal(new[]{"InitialLog","HashIndex"},decision.Candidates.Select(candidate=>candidate.Route));
            Assert.Equal(route,Assert.Single(decision.Candidates,candidate=>candidate.Status=="Selected").Route);
        }
    }

    [Theory]
    [InlineData(VersionedRecordEncoding.Canonical)]
    [InlineData(VersionedRecordEncoding.Auto)]
    public async Task QuiescentSnapshotHashMatchesCanonicalRowsAndIgnoresSupersededVersions(VersionedRecordEncoding encoding){
        await using var fixture=new Fixture(encoding:encoding);await fixture.Seed();
        await using(var update=await fixture.Owner.BeginAsync()){var table=fixture.Left.For(update);table.Remove(1);table[2]=(2,250);table.Add((65,300));await update.CommitAsync();}
        Assert.Throws<InvalidOperationException>(()=>((ITransactionParticipant)fixture.Left).GetCommittedSnapshot());
        using var resources=new ExecutionScope(new(){MemoryLimitBytes=1<<20,TemporaryStorageLimitBytes=0,TemporaryDirectory=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!});
        var expected=new TransactionalTable<int,(int Id,long Balance)>(0,1,"left",resources,1024,static _=>throw new NotSupportedException(),static(_,_)=>throw new NotSupportedException(),static _=>throw new NotSupportedException(),static row=>row.Id,Rows);
        fixture.Left.CloseForMaintenance();
        try{var snapshot=((ITransactionParticipant)fixture.Left).GetCommittedSnapshot();Assert.Equal(64,snapshot.RowCount);Assert.Equal(expected.GetCommittedSnapshot(),snapshot);Assert.Equal(snapshot,((ITransactionParticipant)fixture.Left).GetCommittedSnapshot());}
        finally{fixture.Left.ReopenAfterMaintenance();}
        await using var read=await fixture.Owner.BeginReadOnlyAsync();Assert.Equal(250,fixture.Left.For(read)[2].Balance);await read.CommitAsync();
        static IEnumerable<KeyValuePair<int,(int Id,long Balance)>> Rows(){yield return new(65,(65,300));yield return new(2,(2,250));for(var key=64;key>=3;key--){yield return new(key,(key,100));}}
    }
    [Theory]
    [InlineData(VersionedRecordEncoding.Canonical)]
    [InlineData(VersionedRecordEncoding.Auto)]
    public async Task InitialSnapshotUsesOneBaseVersionAndCannotBeReopenedAfterNormalUse(VersionedRecordEncoding encoding){
        await using var fixture=new Fixture(encoding:encoding);
        Assert.Equal(0,fixture.Left.RecoveredVersion);
        using(var initial=fixture.Left.BeginUnpublishedSnapshot()){
            Assert.True(initial.Add((1,100)));Assert.False(initial.Add((1,999)));Assert.Equal(1,initial.RowCount);
            Assert.Throws<InvalidOperationException>(()=>_=fixture.Left.RecoveredVersion);Assert.Throws<InvalidOperationException>(()=>fixture.Left.CloseForMaintenance());
            await Task.Run(()=>Assert.True(initial.Add((2,200))));initial.Complete();Assert.Equal(2,initial.RowCount);Assert.Throws<ObjectDisposedException>(()=>initial.Add((3,300)));
        }
        await using(var read=await fixture.Owner.BeginReadOnlyAsync()){Assert.Equal(new long[]{100,200},fixture.Left.For(read).OrderBy(static row=>row.Id).Select(static row=>row.Balance));Assert.Equal(0,(await read.CommitAsync()).Lsn);}
        Assert.Equal(1,fixture.Left.RecoveredVersion);Assert.Throws<InvalidOperationException>(()=>fixture.Left.BeginUnpublishedSnapshot());
        await using(var update=await fixture.Owner.BeginAsync()){fixture.Left.For(update)[1]=(1,50);await update.CommitAsync();}
        await fixture.Owner.ReclaimHistoryAsync();await using var current=await fixture.Owner.BeginReadOnlyAsync();Assert.Equal(50,fixture.Left.For(current)[1].Balance);Assert.Equal(200,fixture.Left.For(current)[2].Balance);await current.CommitAsync();
    }
    [Fact]
    public async Task EmptyTableIsSealedWhenTheDomainStartsEvenWithoutReadingThatTable(){
        await using var fixture=new Fixture();await using(var read=await fixture.Owner.BeginReadOnlyAsync()){await read.CommitAsync();}
        Assert.Equal(0,fixture.Left.RecoveredVersion);Assert.Throws<InvalidOperationException>(()=>fixture.Left.BeginUnpublishedSnapshot());
    }
    [Fact]
    public async Task AbandonedInitialSnapshotRemainsUnavailableAndCanBeDisposed(){
        var fixture=new Fixture();
        try{
            using(var initial=fixture.Left.BeginUnpublishedSnapshot()){Assert.True(initial.Add((1,100)));}
            Assert.Throws<InvalidOperationException>(()=>_=fixture.Left.RecoveredVersion);Assert.Throws<InvalidOperationException>(()=>fixture.Left.BeginUnpublishedSnapshot());
        }finally{await fixture.DisposeAsync();}
        // 投入済みnativeページも所有者の破棄で返る。writer終了だけで行の保存領域が消える契約にはしない。
        Assert.Equal(0,fixture.MemoryBytes);
    }
    [Fact]
    public void EmptyRecoveredTableCannotAcceptAnInitialSnapshot(){
        var path=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"empty-snapshot-"+Guid.NewGuid().ToString("N"));
        using var resources=new ExecutionScope(new(){MemoryLimitBytes=32<<20,TemporaryStorageLimitBytes=1<<20,TemporaryDirectory=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!});
        var tuning=new TsavoriteTuning{IndexSize=64,PageSize=4096,SegmentSize=65536,LogMemorySize=65536};var identity=VersionedTransactionalTable<int,(int,long)>.StorageIdentity("empty",VersionedRecordEncoding.Canonical);
        using(var store=Store.Open(path,parentBudget:resources.Budget)){var data=store.CreateTsavoriteHistory("empty",tuning,identity);using var table=new VersionedTransactionalTable<int,(int Id,long Balance)>(0,1,"empty",data,resources,1024,static row=>row.Id);table.CloseForMaintenance();store.Save();}
        using(var store=Store.Open(path,parentBudget:resources.Budget)){var data=store.CreateTsavoriteHistory("empty",tuning,identity);Assert.True(data.HasRecoveredCheckpoint);Assert.Equal(0,data.MaximumCommittedVersion);using var table=new VersionedTransactionalTable<int,(int Id,long Balance)>(0,1,"empty",data,resources,1024,static row=>row.Id);Assert.Throws<InvalidOperationException>(()=>table.BeginUnpublishedSnapshot());}
    }
}
