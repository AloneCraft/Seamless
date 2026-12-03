using System.Buffers.Binary;
using System.IO.Hashing;
using Seamless.Transactions;
namespace Seamless.Transactions.Tests;
public sealed class DurabilityBoundaries{
    private static WalDraft Draft()=>new(Guid.NewGuid(),[0],[new(0,1,WalMutation.Upsert,"i32",[1],[2])],[]);
    [Fact]public async Task PlannedWritesPreserveConflictingWaitOrderAndReleaseCanceledReservations(){
        await using var coordinator=new TransactionCoordinator();
        var first=new DiscardParticipant();
        var second=new DiscardParticipant(2);
        var independent=new DiscardParticipant(3);
        coordinator.Register(first);
        coordinator.Register(second);
        coordinator.Register(independent);
        coordinator.Recover(0);
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var release= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active=HoldFirst();
        try{
            await entered.Task.WaitAsync(deadline.Token);
            var earlier=Write(cancellation.Token,first,second);
            var later=Write(deadline.Token,second);
            await Write(deadline.Token,independent);
            Assert.False(earlier.IsCompleted);
            Assert.False(later.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>earlier);
            await later.WaitAsync(deadline.Token);
            Assert.False(active.IsCompleted);
        }finally{
            release.TrySetResult();
            await active;
        }

        async Task HoldFirst(){
            await using var tx=await coordinator.BeginPlannedAsync(false,new Dictionary<ITransactionParticipant,bool>{{first,true}},deadline.Token);
            entered.SetResult();
            await release.Task.WaitAsync(deadline.Token);
        }
        async Task Write(CancellationToken token,params ITransactionParticipant[] tables){
            await using var tx=await coordinator.BeginPlannedAsync(false,tables.ToDictionary(table=>table,_=>true),token);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreWritePauseDrainsOnlyTheTargetAndResumesAfterCancellation(bool unplannedWriter){
        var path=Path.Combine(Path.GetTempPath(),"Seamless.StoreWritePause",Guid.NewGuid().ToString("N"));
        try{
            await using var journal=new TransactionJournal(path);
            await using var coordinator=new TransactionCoordinator(journal);
            var moved=new DiscardParticipant();
            var other=new DiscardParticipant(2);
            coordinator.Register(moved);
            coordinator.Register(other);
            coordinator.Recover(0);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer=Task.Run(async()=>{
                await using var tx=await (unplannedWriter?coordinator.BeginAsync(deadline.Token):
                    coordinator.BeginPlannedAsync(false,new Dictionary<ITransactionParticipant,bool>{{moved,true}},deadline.Token));
                entered.SetResult();
                await release.Task.WaitAsync(deadline.Token);
            });
            await entered.Task.WaitAsync(deadline.Token);
            try{
                using var cancel=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var canceledTiming=new TransactionCoordinator.StoreWritePauseTiming();
                var canceled=coordinator.PauseStoreWritesAsync(moved,cancel.Token,canceledTiming).AsTask();
                Assert.False(canceled.IsCompleted);
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>canceled);
                Assert.Equal(0,canceledTiming.Started);
                var movedWriter=Enter(moved,true);
                var timing=new TransactionCoordinator.StoreWritePauseTiming();
                var pauseRequest=coordinator.PauseStoreWritesAsync(moved,deadline.Token,timing).AsTask();
                Assert.False(pauseRequest.IsCompleted);
                Assert.Equal(0,timing.Started);
                release.SetResult();
                await writer;
                Assert.True(timing.Started>0);
                using var pause=await pauseRequest;
                var unplanned=EnterUnplanned();
                await Enter(moved,false);
                await Enter(other,true);
                Assert.False(movedWriter.IsCompleted);
                Assert.False(unplanned.IsCompleted);
                pause.Dispose();
                await Task.WhenAll(movedWriter,unplanned).WaitAsync(deadline.Token);
            }finally{
                release.TrySetResult();
                await writer;
            }

            async Task Enter(ITransactionParticipant table,bool write){
                await using var tx=await coordinator.BeginPlannedAsync(!write,new Dictionary<ITransactionParticipant,bool>{{table,write}},deadline.Token);
            }
            async Task EnterUnplanned(){
                await using var tx=await coordinator.BeginAsync(deadline.Token);
            }
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }
    [Fact]public async Task StoreCopyPairsSnapshotWithAppliedWalAndReleasesWriterAdmission(){
        var path=Path.Combine(Path.GetTempPath(),"Seamless.StoreCopy",Guid.NewGuid().ToString("N"));
        try{
            await using var journal=new TransactionJournal(path);
            await using var coordinator=new TransactionCoordinator(journal);
            var table=new DiscardParticipant();
            coordinator.Register(table);
            coordinator.Recover(0);
            await Commit();
            Assert.Throws<IOException>(()=>coordinator.BeginStoreCopy<MemoryStream>(table,()=>throw new IOException("capture failed"),default));
            using var copy=coordinator.BeginStoreCopy(table,()=>new MemoryStream([(byte)coordinator.AppliedLsn]),default);
            Assert.Equal(1,copy.BaselineLsn);
            await Commit();
            Assert.Equal(1,copy.TargetAppliedLsn);
            Assert.Equal(1,copy.Snapshot.ReadByte());
            var (changes,next)=copy.ReadChanges(copy.BaselineLsn);
            Assert.Equal(2,Assert.Single(changes).Lsn);
            Assert.Null(next);
            Assert.Throws<ArgumentOutOfRangeException>(()=>copy.ReadChanges(0));
            copy.Dispose();
            Assert.Throws<ObjectDisposedException>(()=>copy.ReadChanges(copy.BaselineLsn));

            async Task Commit(){
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await using var transaction=await coordinator.BeginAsync(timeout.Token);
                var result=await transaction.CommitAsync(new byte[]{1},timeout.Token);
                Assert.Equal(TransactionCommitKind.Committed,result.Kind);
            }
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }
    [Fact]public async Task CommittedReplayResumesAcrossSegmentsWhileNewTransactionsAppend(){
        var path=Path.Combine(Path.GetTempPath(),"Seamless.CommittedReplay",Guid.NewGuid().ToString("N"));
        var options=new WalOptions{SectorBytes=4096,MaxFrameBytes=1024,SegmentBytes=16384};
        try{
            await using var journal=new TransactionJournal(path,options);
            for(var index=0;index<40;index++){
                await (await journal.AppendAsync(Draft())).Durable;
            }
            var (first,next)=journal.ReadCommittedBatch(8);
            Assert.NotNull(next);
            Assert.InRange(first.Length,1,16);
            Assert.Equal(9,first[0].Lsn);
            await (await journal.AppendAsync(Draft() with{Entries=[new(0,1,WalMutation.Delete,"i32",[1],null)]})).Durable;
            var observed=first.ToList();
            while(next is not null){
                var (batch,position)=journal.ReadCommittedBatch(observed[^1].Lsn,next);
                Assert.NotEmpty(batch);
                observed.AddRange(batch);
                next=position;
            }
            Assert.Equal(Enumerable.Range(9,33).Select(value=>(long)value),observed.Select(record=>record.Lsn));
            Assert.Equal(WalMutation.Delete,Assert.Single(observed[^1].Draft.Entries).Mutation);
            Assert.Empty(journal.ReadCommittedBatch(41).Transactions);
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }
    [Fact]public async Task ReplayRetentionProtectsWalUntilEveryReaderReleasesIt(){
        var path=Path.Combine(Path.GetTempPath(),"Seamless.ReplayRetention",Guid.NewGuid().ToString("N"));
        var options=new WalOptions{SectorBytes=4096,MaxFrameBytes=1024,SegmentBytes=16384};
        try{
            await using(var journal=new TransactionJournal(path,options)){
                for(var index=0;index<12;index++){
                    var receipt=await journal.AppendAsync(Draft());
                    await receipt.Durable;
                }
                await journal.CheckpointAndPruneAsync(12);
            }
            await using(var journal=new TransactionJournal(path,options)){
                using var first=journal.Device.RetainTransactionsAfter(0);
                using var second=journal.Device.RetainTransactionsAfter(0);
                await journal.CheckpointAndPruneAsync(12);
                first.Dispose();
                journal.Device.PruneThrough(12);
                Assert.Equal(Enumerable.Range(1,12).Select(value=>(long)value),journal.ReadTransactions().Select(record=>record.Lsn));
                second.Dispose();
                await journal.CheckpointAndPruneAsync(12);
            }
            await using(var journal=new TransactionJournal(path,options)){
                await journal.CheckpointAndPruneAsync(12);
                Assert.True(journal.Device.FirstAvailableLsn>1);
                Assert.Throws<ArgumentOutOfRangeException>(()=>journal.Device.RetainTransactionsAfter(0));
            }
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }
    [Theory][InlineData(1,4194304,67108864L)][InlineData(256,128,128L)]public async Task FullQueueBackpressuresAndStopDrainsAcceptedRequests(int capacity,int maxFrame,long bytes){
        using var device=new FakeWalDevice();device.BlockSync();await using var writer=new WalWriter(device,new WalOptions{QueueCapacity=capacity,MaxFrameBytes=maxFrame,QueueBytes=bytes,MaxBatch=1});
        var first=await writer.AppendAsync(Draft());Assert.True(device.SyncEntered.Wait(TimeSpan.FromSeconds(5)));
        var second=await writer.AppendAsync(Draft());var waiting=writer.AppendAsync(Draft()).AsTask();Assert.False(waiting.IsCompleted);
        var stop=writer.StopAsync().AsTask();await Assert.ThrowsAsync<ObjectDisposedException>(()=>waiting);Assert.False(stop.IsCompleted);
        device.ReleaseSync();await Task.WhenAll(first.Durable,second.Durable,stop).WaitAsync(TimeSpan.FromSeconds(5));Assert.Equal(2,writer.DurableLsn);
    }
    [Fact]public async Task EncodingFailureTerminatesAcceptedAndFutureRequests(){
        using var device=new FakeWalDevice();device.BlockSync();await using var writer=new WalWriter(device);
        var first=await writer.AppendAsync(Draft());Assert.True(device.SyncEntered.Wait(TimeSpan.FromSeconds(5)));
        var bad=Draft() with{Id=Guid.Empty};await Assert.ThrowsAsync<InvalidDataException>(async()=>await writer.AppendAsync(bad));
        Assert.True(first.Durable.IsCompleted);device.ReleaseSync();await Assert.ThrowsAsync<InvalidDataException>(()=>first.Durable);
        await Assert.ThrowsAsync<InvalidDataException>(async()=>await writer.AppendAsync(Draft()));
    }
    [Fact]public async Task ForgottenOutcomeDoesNotReappearAfterPruneOrInterruptedDeletion(){
        var path=Path.Combine(Path.GetTempPath(),"Seamless.C12.Retention",Guid.NewGuid().ToString("N"));
        var options=new WalOptions{SectorBytes=4096,MaxFrameBytes=1024,SegmentBytes=16384};var ids=new List<Guid>();string obsolete;byte[] obsoleteBytes;
        try{
            await using(var journal=new TransactionJournal(path,options)){
                for(var index=0;index<12;index++){var draft=Draft();ids.Add(draft.Id);var receipt=await journal.AppendAsync(draft);await receipt.Durable;}
                await journal.ForgetThroughAsync(1);await journal.CheckpointAndPruneAsync(12);
                obsolete=Directory.GetFiles(path,"segment-*.wal").Order().First();obsoleteBytes=File.ReadAllBytes(obsolete);
            }
            await using(var journal=new TransactionJournal(path,options)){
                await journal.CheckpointAndPruneAsync(12);Assert.False(File.Exists(obsolete));
            }
            // 保持台帳の置換後・旧ファイル削除前の停止を再現する。
            File.WriteAllBytes(obsolete,obsoleteBytes);
            await using(var journal=new TransactionJournal(path,options)){
                Assert.Equal(TransactionOutcomeKind.Unknown,journal.GetOutcome(ids[0]).Kind);
                Assert.Equal(TransactionOutcomeKind.Committed,journal.GetOutcome(ids[^1]).Kind);
            }
            var snapshot=Path.Combine(path,"outcomes.snapshot");var bytes=File.ReadAllBytes(snapshot);bytes[24]^=1;File.WriteAllBytes(snapshot,bytes);
            Assert.Throws<InvalidDataException>(()=>new TransactionJournal(path,options));
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }
    [Fact]public void HeaderGoldenAndLsnGapAreValidated(){
        var path=Path.Combine(Path.GetTempPath(),"Seamless.C12.Gap",Guid.NewGuid().ToString("N"));
        try{
            var frame=WalFormat.Encode(new(1,Draft()));Assert.Equal(0x32465753U,BinaryPrimitives.ReadUInt32LittleEndian(frame));Assert.Equal(1,BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4)));Assert.Equal(frame.Length,BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(8)));Assert.Equal(1,BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(16)));
            using(var device=new WalFileDevice(path)){device.Write(frame);device.Sync();}
            var file=Directory.GetFiles(path,"segment-*.wal").Single();
            using(var stream=new FileStream(file,FileMode.Open,FileAccess.ReadWrite)){
                var header=new byte[32];stream.Position=4096;stream.ReadExactly(header);BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16),2);BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28),Crc32.HashToUInt32(header.AsSpan(0,28)));stream.Position=4096;stream.Write(header);
            }
            Assert.Throws<InvalidDataException>(()=>new WalFileDevice(path));
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }
    [Fact]public async Task OutcomeSnapshotFailureStopsFurtherCommitsWithoutLosingKnownResult(){
        var path=Path.Combine(Path.GetTempPath(),"Seamless.C12.OutcomeFailure",Guid.NewGuid().ToString("N"));
        try{
            await using var journal=new TransactionJournal(path);var draft=Draft();var receipt=await journal.AppendAsync(draft);await receipt.Durable;
            Directory.CreateDirectory(Path.Combine(path,"outcomes.snapshot.new"));
            await Assert.ThrowsAnyAsync<Exception>(async()=>await journal.CheckpointAndPruneAsync(receipt.Lsn));
            Assert.NotNull(journal.Writer.Failure.Error);Assert.Equal(TransactionOutcomeKind.Committed,journal.GetOutcome(draft.Id).Kind);
            await Assert.ThrowsAnyAsync<Exception>(async()=>await journal.AppendAsync(Draft()));
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }
    [Fact]public async Task PrunedPrefixRequiresACoveredCheckpointAndItsOutcomeCatalog(){
        var path=Path.Combine(Path.GetTempPath(),"Seamless.C12.Coverage",Guid.NewGuid().ToString("N"));
        var options=new WalOptions{SectorBytes=4096,MaxFrameBytes=1024,SegmentBytes=16384};
        try{
            await using(var journal=new TransactionJournal(path,options)){
                for(var index=0;index<12;index++){var receipt=await journal.AppendAsync(Draft());await receipt.Durable;}
                await journal.CheckpointAndPruneAsync(12);
            }
            await using(var journal=new TransactionJournal(path,options)){
                await journal.CheckpointAndPruneAsync(12);Assert.True(journal.Device.FirstAvailableLsn>1);
                await using var coordinator=new TransactionCoordinator(journal);coordinator.Register(new DiscardParticipant());
                Assert.Throws<InvalidDataException>(()=>coordinator.Recover(0));
            }
            File.Delete(Path.Combine(path,"outcomes.snapshot"));Assert.Throws<InvalidDataException>(()=>new TransactionJournal(path,options));
        }finally{if(Directory.Exists(path)){Directory.Delete(path,true);}}
    }
    private sealed class DiscardParticipant(int tableId=1):ITransactionParticipant,ITransactionChanges{
        public int Partition=>0;public int TableId=>tableId;public string CodecIdentity=>"i32";
        public ITransactionChanges CreateChanges()=>this;public void Replay(WalEntry entry){}public IReadOnlyList<WalEntry> Encode()=>[];public void Apply(){}public void Dispose(){}
    }
}
