using MemoryPack;
using Seamless.Execution;
using Seamless.Transactions;

namespace Seamless.Database.Transactions.Tests;

[MemoryPackable]
public readonly partial record struct SharedWalBytesRow(int Id,string Payload);

public sealed partial class SharedWalBytesDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
    public Table<int,SharedWalBytesRow> Rows=>this.Table<int,SharedWalBytesRow>(static row=>row.Id);
}

public sealed class SharedWalBytesTests{
    private static string Root()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated test root."),"wal-bytes-"+Guid.NewGuid().ToString("N"));

    private static DatabaseContainerOptions Options(string root)=>DatabaseContainerOptions.OnStorage(root) with{
        RecordSerialization=DatabaseRecordSerialization.CanonicalV1,IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdatesAndDeletesReopenThroughTheLegacyTransaction(bool prepared){
        var options=Options(Root()) with{PreparedTransactionWal=prepared};
        using(var database=new SharedWalBytesDatabase(options)){
            using(var transaction=((DatabaseContainer)database).BeginTransaction()){
                database.Rows.InsertRange([new(1,"old"),new(2,"delete")]);
                transaction.Commit();
            }
            using(var transaction=((DatabaseContainer)database).BeginTransaction()){
                database.Rows[1]=new(1,"新しい\0値");
                database.Rows.DeleteRange([2]);
                transaction.Commit();
            }
            using(var transaction=((DatabaseContainer)database).BeginTransaction()){
                database.Rows.InsertRange([new(3,"aborted")]);
                transaction.Rollback();
            }
        }
        using var reopened=new SharedWalBytesDatabase(options);
        var rows=reopened.Rows.ToArray();
        Assert.Equal(new SharedWalBytesRow(1,"新しい\0値"),Assert.Single(rows));
    }

    [Fact]
    public async Task CurrentValueGatewayChecksPageBoundsReleasesCanceledEncodingAndReplaysBytes(){
        var root=Root();var profile=new GatewayDatabaseProfile(Guid.NewGuid(),9);
        var budget=new ResourceBudget(64<<20,64<<20);
        var options=Options(Path.Combine(root,"source")) with{GatewayProfile=profile,ParentBudget=budget};
        using var database=new SharedWalBytesDatabase(options);
        database.CompleteGatewayRecovery();

        var owner=new GatewayTransactionOwner(Guid.NewGuid(),1);
        WalEntry[] committed;
        using(var transaction=database.BeginGatewayTransaction(owner)){
            database.Rows.InsertRange([new(1,"α\0β"),new(2,"delete")]);
            committed=transaction.PrepareGatewayCommit(owner).ToArray();
            transaction.ApplyGatewayCommit(owner,1);
            transaction.Commit();
        }

        var canceledOwner=new GatewayTransactionOwner(Guid.NewGuid(),1);
        await using var cancelJournal=new PreparedTransactionJournal(Path.Combine(root,"cancel-journal"));
        cancelJournal.Replay(static(_,_,_,_)=>{});
        using(var transaction=database.BeginGatewayTransaction(canceledOwner)){
            database.Rows.InsertRange([new(3,"a"),new(4,"b"),new(5,"c")]);
            var pending=transaction.PrepareGatewayCommit(canceledOwner);
            var before=budget.MemoryBytes;
            using var cancellation=new CancellationTokenSource();
            var rejected=await Assert.ThrowsAsync<TransactionCommitException>(()=>cancelJournal.CommitAsync(
                canceledOwner.TransactionId,CancelAfterSecondEntry(),cancellationToken:cancellation.Token).AsTask());
            Assert.Equal(TransactionOutcomeKind.Aborted,rejected.Outcome);
            Assert.IsAssignableFrom<OperationCanceledException>(rejected.GetBaseException());
            Assert.Equal(before,budget.MemoryBytes);
            cancelJournal.Replay(static(_,_,_,_)=>throw new InvalidOperationException("A canceled commit was replayed."));
            transaction.Rollback();

            IEnumerable<WalEntry> CancelAfterSecondEntry(){
                var seen=0;
                foreach(var entry in pending){
                    Assert.True(budget.MemoryBytes>before);
                    if(++seen==2){cancellation.Cancel();}
                    yield return entry;
                }
            }
        }
        Assert.Equal(2,database.Rows.Count());

        var oversizedOwner=new GatewayTransactionOwner(Guid.NewGuid(),1);
        using(var transaction=database.BeginGatewayTransaction(oversizedOwner)){
            database.Rows.InsertRange([new(6,new string('x',5000))]);
            var pending=transaction.PrepareGatewayCommit(oversizedOwner);
            var before=budget.MemoryBytes;
            Assert.Throws<GatewayRecordPageSizeException>(()=>pending.ToArray());
            Assert.Equal(before,budget.MemoryBytes);
            transaction.Rollback();
        }

        var deleteOwner=new GatewayTransactionOwner(Guid.NewGuid(),1);
        WalEntry delete;
        using(var transaction=database.BeginGatewayTransaction(deleteOwner)){
            database.Rows.DeleteRange([2]);
            var entries=transaction.PrepareGatewayCommit(deleteOwner).ToArray();
            delete=Assert.Single(entries);
            transaction.ApplyGatewayCommit(deleteOwner,2);
            transaction.Commit();
        }
        Assert.Equal(WalMutation.Delete,delete.Mutation);
        Assert.Null(delete.Row);

        using var reopened=new SharedWalBytesDatabase(Options(Path.Combine(root,"replay")) with{GatewayProfile=profile});
        foreach(var original in new[]{new WalTransaction(1,new(owner.TransactionId,[profile.DatabaseId],committed,[])),new WalTransaction(2,new(deleteOwner.TransactionId,[profile.DatabaseId],[delete],[]))}){
            var frame=WalFormat.Encode(original);
            var decoded=WalFormat.Decode(frame);
            Assert.Equal(frame,WalFormat.Encode(decoded));
            foreach(var entry in decoded.Draft.Entries){reopened.ReplayGatewayEntry(entry,decoded.Lsn);}
        }
        reopened.CompleteGatewayRecovery();
        var rows=reopened.Rows.ToArray();
        Assert.Equal(new SharedWalBytesRow(1,"α\0β"),Assert.Single(rows));
    }
}
