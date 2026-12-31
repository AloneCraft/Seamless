// SDB010 は、DB へ触れる手段を外の API へ渡すのを止める規則。渡す先は、この測定用のメソッドだけなので止める。
#pragma warning disable SDB010
using Seamless.Database;
using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
namespace WritePath;
/// <summary>比べる相手。どれも、メソッドから戻った時点で変更が確定している。</summary>
internal interface IEngine:IDisposable{
    void Add(Row row);
    bool Update(int key,int amount);
    bool Remove(int key);
    void AddRange(IEnumerable<Row> rows);
    long UpdateRange(IEnumerable<int> keys,int amount);
    long RemoveRange(IEnumerable<int> keys);
    bool TryGet(int key,out Row row);
    /// <summary>1つの読み取りの中で、続けて引く。</summary>
    long Sum(ReadOnlySpan<int> keys);
    /// <summary>全件を読む。</summary>
    long Scan();
    Row[] All();
    void Save();
    /// <summary>保存せずに閉じる。次に開くときは、記録から直す。</summary>
    void Abandon();
    long Retries{get;}
    double WaitedMilliseconds{get;}
}
internal static class Settings{
    internal static DatabaseContainerOptions Of(string root,bool optimistic,bool memory,long limit=256L<<20){
        var options=new DatabaseContainerOptions{StorageDirectory=Path.Combine(root,"data"),TemporaryDirectory=Path.Combine(root,"temporary"),ManagedMemoryLimitBytes=limit,MaximumQueryWorkers=8};
        if(limit<128L<<20){
            // 取引の上限は、全体の上限より大きくできない
            options=options with{TransactionMemoryLimit=limit/4};
        }else{
        }
        if(memory){
            options=options with{StorageMode=DatabaseStorageMode.Memory};
        }else{
            options=options with{StorageMode=DatabaseStorageMode.Storage};
        }
        if(optimistic){
            return options with{TransactionConcurrency=TransactionConcurrencyMode.Optimistic,
                TransactionHistory=new(){MaxRetainedMemoryBytes=32L<<20,MaxRetainedStorageBytes=1L<<30,MaxMetadataBytes=64L<<20,MaintenanceReserveMemoryBytes=2L<<20,MaintenanceReserveStorageBytes=2L<<20,MaintenanceWaitTimeout=TimeSpan.FromSeconds(15)}};
        }else{
            return options;
        }
    }
}
/// <summary>古い版の置き場がいっぱいで断られた回数。</summary>
internal static class Pressures{
    internal static long Count;
}
internal static class Opened{
    /// <summary>読み取り専用の取引を始める。外からは呼べない入口なので、直接つなぐ。</summary>
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method,Name="BeginReadOnlyTransactionScopeAsync")]
    private static extern ValueTask<TransactionScope> Begin(DatabaseContainer database,CancellationToken cancellationToken);
    internal static ValueTask<TransactionScope> Read(DatabaseContainer database)=>Begin(database,default);
}
internal interface IProduct{
    DatabaseContainer Database{get;}
    /// <summary>取引を書かずに、DB の表から直接引く。</summary>
    bool TryGetDirect(int key,out Row row);
}
/// <summary>製品。1つの操作を、明示した1つの取引で行う。</summary>
internal sealed class Product<TRow>(DatabaseContainer database,Table<int,TRow> rows,Func<Row,TRow> to,Func<TRow,Row> from,Func<TRow,int,TRow> change):IEngine,IProduct where TRow:struct{
    public DatabaseContainer Database=>database;
    public bool TryGetDirect(int key,out Row row){
        if(rows.TryGetValue(key,out var value)){
            row=from(value);
            return true;
        }else{
            row=default;
            return false;
        }
    }
    private long retries;
    private long waited;
    public long Retries=>Volatile.Read(ref this.retries);
    public double WaitedMilliseconds=>System.Diagnostics.Stopwatch.GetElapsedTime(0,Volatile.Read(ref this.waited)).TotalMilliseconds;
    private T Commit<T>(Func<TransactionCollection<int,TRow>,T> action){
        while(true){
            try{
                var began=System.Diagnostics.Stopwatch.GetTimestamp();
                var scope=database.BeginTransactionScopeAsync().AsTask().GetAwaiter().GetResult();
                Interlocked.Add(ref this.waited,System.Diagnostics.Stopwatch.GetTimestamp()-began);
                try{
                    var result=action(database.GetTransactionCollection(scope,rows));
                    scope.CommitAsync().AsTask().GetAwaiter().GetResult();
                    return result;
                }finally{
                    scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }catch(TransactionAbortedException e) when(e.Reason==TransactionAbortReason.Conflict){
                Interlocked.Increment(ref this.retries);
            }catch(TransactionAbortedException e) when(e.Reason==TransactionAbortReason.HistoryPressure){
                // 古い版の置き場がいっぱいのときの、決まりどおりの断り。片付けの後にやり直せる。競合とは分けて数える
                Interlocked.Increment(ref Pressures.Count);
            }
        }
    }
    private T Read<T>(Func<TransactionCollection<int,TRow>,T> action){
        var began=System.Diagnostics.Stopwatch.GetTimestamp();
        var scope=Opened.Read(database).AsTask().GetAwaiter().GetResult();
        Interlocked.Add(ref this.waited,System.Diagnostics.Stopwatch.GetTimestamp()-began);
        try{
            return action(database.GetTransactionCollection(scope,rows));
        }finally{
            scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
    public void Add(Row row)=>this.Commit(table=>table.InsertRange([to(row)]));
    public bool Update(int key,int amount)=>this.Commit(table=>table.UpdateRange([key],row=>change(row,amount)))==1;
    public bool Remove(int key)=>this.Commit(table=>table.DeleteRange([key]))==1;
    public void AddRange(IEnumerable<Row> added)=>this.Commit(table=>table.InsertRange(added.Select(to)));
    public long UpdateRange(IEnumerable<int> keys,int amount)=>this.Commit(table=>table.UpdateRange(keys,row=>change(row,amount)));
    public long RemoveRange(IEnumerable<int> keys)=>this.Commit(table=>table.DeleteRange(keys));
    public bool TryGet(int key,out Row row){
        var (found,value)=this.Read(table=>(table.TryGetValue(key,out var one),one));
        row=from(value);
        return found;
    }
    public long Sum(ReadOnlySpan<int> keys){
        var all=keys.ToArray();
        return this.Read(table=>{
            var sum=0L;
            foreach(var key in all){
                if(table.TryGetValue(key,out var one)){
                    sum+=from(one).Amount;
                }else{
                }
            }
            return sum;
        });
    }
    public long Scan()=>this.Read(table=>{
        var sum=0L;
        foreach(var one in table){sum+=from(one).Amount;}
        return sum;
    });
    public Row[] All()=>this.Read(table=>{
        var all=new List<Row>();
        foreach(var one in table){all.Add(from(one));}
        return all.ToArray();
    });
    public void Save()=>database.CheckpointTransactionsAsync().AsTask().GetAwaiter().GetResult();
    public void Abandon(){
        database.DiscardOnDispose=true;
        database.Dispose();
    }
    public void Dispose()=>database.Dispose();
}
internal static class Engines{
    /// <summary>版付き。削除の番号だけを付けるかは、表を作るときに決まる。</summary>
    private static IEngine Numbered(string root,bool memory,long limit,bool numbers){
        var before=Trial.NumbersDeletions;
        Trial.NumbersDeletions=numbers;
        try{
            var engine=Plain(root,true,memory,limit);
            engine.TryGet(-1,out _);
            return engine;
        }finally{
            Trial.NumbersDeletions=before;
        }
    }
    internal static IEngine Open(string name,string root,bool memory,long limit=256L<<20)=>name switch{
        "今"=>Plain(root,false,memory,limit),
        "版付き"=>Numbered(root,memory,limit,false),
        "版付き1"=>Numbered(root,memory,limit,true),
        "索引1"=>Index1(root,memory,limit),
        "索引3"=>Index3(root,memory,limit),
        "手書きA"=>new Manual(root,false,0,memory,limit),
        "手書きB"=>new Manual(root,true,0,memory,limit),
        "手書きB索引1"=>new Manual(root,true,1,memory,limit),
        "手書きB索引3"=>new Manual(root,true,3,memory,limit),
        _=>throw new ArgumentException(name)
    };
    private static Product<Row> Plain(string root,bool optimistic,bool memory,long limit){
        var db=new WritePath.Plain.Database(Settings.Of(root,optimistic,memory,limit));
        return new(db,db.Rows,static row=>row,static row=>row,static(row,amount)=>row with{Amount=Change.Of(row.Amount,amount)});
    }
    private static Product<Index1.Indexed> Index1(string root,bool memory,long limit){
        var db=new Index1.Database(Settings.Of(root,false,memory,limit));
        return new(db,db.Rows,static row=>new(row.Id,row.Group,row.Kind,row.Amount,row.A,row.B,row.C,row.D,row.E,row.F),static row=>new(row.Id,row.Group,row.Kind,row.Amount,row.A,row.B,row.C,row.D,row.E,row.F),static(row,amount)=>row with{Amount=Change.Of(row.Amount,amount)});
    }
    private static Product<Index3.Indexed> Index3(string root,bool memory,long limit){
        var db=new Index3.Database(Settings.Of(root,false,memory,limit));
        return new(db,db.Rows,static row=>new(row.Id,row.Group,row.Kind,row.Amount,row.A,row.B,row.C,row.D,row.E,row.F),static row=>new(row.Id,row.Group,row.Kind,row.Amount,row.A,row.B,row.C,row.D,row.E,row.F),static(row,amount)=>row with{Amount=Change.Of(row.Amount,amount)});
    }
}
internal static class Change{
    /// <summary>この値を渡すと、今の値に1を足す。同じ行へ同時に書いたとき、消えた変更がないかを数えるため。</summary>
    internal const int Increment=int.MinValue;
    internal static int Of(int now,int amount){
        if(amount==Increment){
            return now+1;
        }else{
            return amount;
        }
    }
}
