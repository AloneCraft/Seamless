using System.Runtime.CompilerServices;
using Seamless.Database;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
namespace PartitionedTable;

/// <summary>同じ負荷を、試作と今の製品の表へ流すための窓口。</summary>
internal interface IBackend:IAsyncDisposable{
    ValueTask Write(IReadOnlyList<Account> rows,IReadOnlyList<long> removed);
    /// <summary>1つの読み取り専用取引で全キーを読み、残高の合計を返す。</summary>
    ValueTask<long> Read(ReadOnlyMemory<long> keys);
    /// <summary>1つの取引で各行を読んで書き直す。</summary>
    ValueTask Update(ReadOnlyMemory<long> keys);
    ValueTask<Total> Scan(int workers);
    ValueTask<long> SumBalance(int workers);
    ValueTask Save();
    ValueTask<Dictionary<long,Account>> Snapshot();
}
internal sealed class PartitionedBackend(PartitionedDatabase database):IBackend{
    internal PartitionedDatabase Database=>database;
    internal static async ValueTask<IBackend> OpenAsync(string directory)=>new PartitionedBackend(await PartitionedDatabase.OpenAsync(directory));
    public async ValueTask Write(IReadOnlyList<Account> rows,IReadOnlyList<long> removed){
        await using var scope=await database.Coordinator.BeginAsync();foreach(var row in rows){database.Accounts.Set(scope,row);}foreach(var id in removed){database.Accounts.Remove(scope,id);}await scope.CommitAsync();
    }
    public async ValueTask<long> Read(ReadOnlyMemory<long> keys){
        await using var scope=await database.Coordinator.BeginReadOnlyAsync();long sum=0;foreach(var key in keys.Span){if(!database.Accounts.TryGetValue(scope,key,out var row)){throw new KeyNotFoundException();}sum+=row.Balance;}return sum;
    }
    public async ValueTask Update(ReadOnlyMemory<long> keys){
        await using var scope=await database.Coordinator.BeginAsync();foreach(var key in keys.Span){if(!database.Accounts.TryGetValue(scope,key,out var row)){throw new KeyNotFoundException();}database.Accounts.Set(scope,row with{Balance=row.Balance+1});}await scope.CommitAsync();
    }
    public async ValueTask<Total> Scan(int workers){await using var scope=await database.Coordinator.BeginReadOnlyAsync();return database.Accounts.IterateParallel(scope,new Total(),workers);}
    public async ValueTask<long> SumBalance(int workers){await using var scope=await database.Coordinator.BeginReadOnlyAsync();return database.Accounts.Sum(scope,AccountLayout.BalanceColumn,workers);}
    public async ValueTask Save()=>await database.SaveAsync();
    public async ValueTask<Dictionary<long,Account>> Snapshot(){await using var scope=await database.Coordinator.BeginReadOnlyAsync();return database.Accounts.Iterate(scope,new Program.Collect{Rows=[]}).Rows;}
    public ValueTask DisposeAsync()=>database.DisposeAsync();
}
internal sealed class ProductBackend(ProductDatabase database):IBackend{
    internal static IBackend Open(string directory,TransactionConcurrencyMode mode,int workers){
        // 索引は行数に対して十分な大きさを最初から与え、行はすべてメモリに載る条件にする。
        var options=new DatabaseContainerOptions{TransactionConcurrency=mode,MaximumQueryWorkers=workers,StorageMode=DatabaseStorageMode.Storage,StorageDirectory=Path.Combine(directory,"database"),TemporaryDirectory=Path.Combine(directory,"temporary"),
            IndexSize=1<<18,PageSize=1<<20,SegmentSize=1<<26,MemorySize=1L<<30,ManagedMemoryLimitBytes=8L<<30,TemporaryStorageLimitBytes=16L<<30,TransactionMemoryLimit=64L<<20};
        if(mode==TransactionConcurrencyMode.Optimistic){options=options with{TransactionHistory=new(){MaxRetainedMemoryBytes=1L<<30,MaxRetainedStorageBytes=8L<<30,MaxMetadataBytes=256L<<20,MaintenanceReserveMemoryBytes=1L<<20,MaintenanceReserveStorageBytes=1L<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(30)}};}
        return new ProductBackend(new(options));
    }
    public async ValueTask Write(IReadOnlyList<Account> rows,IReadOnlyList<long> removed){
        await using var scope=await database.BeginTransactionAsync();var table=scope.Accounts;foreach(var row in rows){DirectWrite<long,Account>.Set(table,row.Id,row);}if(removed.Count!=0){table.DeleteRange(removed);}await scope.CommitAsync();
    }
    public async ValueTask<long> Read(ReadOnlyMemory<long> keys){
        await using var scope=await database.BeginReadOnlyTransactionAsync();var table=scope.Accounts;long sum=0;foreach(var key in keys.Span){if(!table.TryGetValue(key,out var row)){throw new KeyNotFoundException();}sum+=row.Balance;}return sum;
    }
    public async ValueTask Update(ReadOnlyMemory<long> keys){
        await using var scope=await database.BeginTransactionAsync();var table=scope.Accounts;foreach(var key in keys.Span){if(!table.TryGetValue(key,out var row)){throw new KeyNotFoundException();}DirectWrite<long,Account>.Set(table,key,row with{Balance=row.Balance+1});}await scope.CommitAsync();
    }
    public async ValueTask<Total> Scan(int workers){await using var scope=await database.BeginReadOnlyTransactionAsync();var total=new Total();if(workers==1){Rows(scope.Accounts).Iterate(ref total);}else{Rows(scope.Accounts).IterateParallel(ref total);}return total;}
    public async ValueTask<long> SumBalance(int workers)=>(await this.Scan(workers)).Balance;
    public async ValueTask Save()=>await database.CheckpointTransactionsAsync();
    public async ValueTask<Dictionary<long,Account>> Snapshot(){await using var scope=await database.BeginReadOnlyTransactionAsync();var rows=new Program.Collect{Rows=[]};Rows(scope.Accounts).Iterate(ref rows);return rows.Rows;}
    private static TransactionRows<long,Account> Rows(Table<long,Account> table)=>((TransactionCollection<long,Account>)table).Rows;
    public ValueTask DisposeAsync(){database.Dispose();return ValueTask.CompletedTask;}
}
/// <summary>更新の文としての後処理を挟まず、取引の変更集合へ直接書く。保存先の差だけを比べるために使う。</summary>
internal static class DirectWrite<TKey,TRow> where TKey:notnull{
    [UnsafeAccessor(UnsafeAccessorKind.Method,Name="SetStorageRow")]internal static extern void Set(Table<TKey,TRow> table,TKey key,TRow row);
}
