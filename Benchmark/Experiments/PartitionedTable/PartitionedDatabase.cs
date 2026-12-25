using Seamless.Execution;
using Seamless.Transactions;
namespace PartitionedTable;

/// <summary>試作の表1つを、共通の変更記録と取引の調整役につないだ最小のデータベース。</summary>
internal sealed class PartitionedDatabase:IAsyncDisposable{
    private readonly ExecutionScope resources;
    private readonly TransactionJournal? journal;
    internal PartitionedStore<long,Account,AccountLayout> Store{get;}
    internal PartitionedTransactionalTable<long,Account,AccountLayout> Accounts{get;}
    internal TransactionCoordinator Coordinator{get;}
    private PartitionedDatabase(ExecutionScope resources,TransactionJournal? journal,PartitionedStore<long,Account,AccountLayout> store){
        this.resources=resources;this.journal=journal;this.Store=store;this.Accounts=new(1,store,resources,64L<<20);
        this.Coordinator=new(journal,null,null,new(){Concurrency=TransactionConcurrencyMode.Optimistic,ParentBudget=resources.Budget,
            History=new(){MaxRetainedMemoryBytes=64L<<20,MaxRetainedStorageBytes=0,MaxMetadataBytes=256L<<20,MaintenanceReserveMemoryBytes=1L<<20,MaintenanceReserveStorageBytes=0,MaintenanceWaitTimeout=TimeSpan.FromSeconds(30)}});
    }
    internal static async ValueTask<PartitionedDatabase> OpenAsync(string? directory,StoreSettings? settings=null){
        settings??=new();string? table=null;if(directory is not null){table=Path.Combine(directory,"table");}
        var temporary=Path.Combine(Path.GetTempPath(),"partitioned-table",Guid.NewGuid().ToString("N"));
        var resources=new ExecutionScope(new(){MemoryLimitBytes=2L<<30,TemporaryStorageLimitBytes=16L<<30,TemporaryDirectory=temporary});TransactionJournal? journal=null;PartitionedStore<long,Account,AccountLayout>? store=null;
        try{
            if(directory is not null){Directory.CreateDirectory(directory);journal=new(Path.Combine(directory,"wal"),new(),resources.Budget);}
            store=new(settings with{Directory=table});var result=new PartitionedDatabase(resources,journal,store);
            result.Coordinator.Register(result.Accounts);result.Coordinator.Recover(store.RecoveredLsn);return result;
        }catch{store?.Dispose();if(journal is not null){await journal.DisposeAsync();}resources.Dispose();throw;}
    }
    internal SaveResult LastSave{get;private set;}
    /// <summary>取引を止めずに保存し、確定してから不要になった変更記録を消す。</summary>
    internal async ValueTask<SaveResult> SaveAsync(){
        this.Coordinator.Failure.ThrowIfFailed();
        var result=this.Store.Save(this.Coordinator.GetDomainDiagnostics().PublishedVersion,()=>this.Coordinator.AppliedLsn);this.LastSave=result;
        if(this.journal is not null){await this.journal.CheckpointAndPruneAsync(result.Lsn);ManifestFile.Step?.Invoke("wal-pruned");}
        return result;
    }
    public async ValueTask DisposeAsync(){
        try{await this.Coordinator.DisposeAsync();}finally{try{if(this.journal is not null){await this.journal.DisposeAsync();}}finally{this.Store.Dispose();this.resources.Dispose();}}
    }
}
