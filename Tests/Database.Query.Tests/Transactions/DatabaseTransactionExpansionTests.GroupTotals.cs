using System.Runtime.Loader;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
using Seamless.Linq;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using Store=Seamless.Execution.Store;
namespace Seamless.Database.Transactions.Tests;
public sealed partial class DatabaseTransactionExpansionTests{
    /// <summary>行を貯めない集計が、溢れても溢れなくても、System.Linq と同じ結果を同じ順番で返す。</summary>
    [Theory]
    [InlineData(2048,true)]
    [InlineData(16384,false)]
    public async Task GroupedTotalsMatchLinqWithAndWithoutSpilling(int freeKilobytes,bool spills){
        const string source="""
            using System.Linq;
            using System.Collections.Generic;
            using Seamless.FLinq;
            using Seamless.Transactions.Collections;
            namespace GroupTotalsCase;
            [LinqIntercept(true)]public sealed class Reader{
                public (int,long,int)[] Sums(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>rows.GroupBy(static row=>row.Id*7%9000).Select(static group=>(group.Key,group.Sum(static row=>row.Balance),group.Count())).ToArray();
                public (int,int,long,double,long)[] Many(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>rows.Where(static row=>row.Id%5!=0).GroupBy(row=>row.Id*7%keys,row=>row.Balance+keys).Select(group=>(group.Key,group.Count(value=>value%2==0),group.Min()+keys,group.Average(),group.Max())).Where(static row=>row.Item1%4==0).ToArray();
                public (int,long)[] Selector(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>rows.GroupBy(static row=>row.Id*7%9000,static(key,group)=>new{key,Total=group.Sum(static row=>row.Balance)}).Where(static row=>row.Total%3!=0).Select(static row=>(row.key,row.Total)).ToArray();
                public (int,long)[] Ordered(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>rows.GroupBy(static row=>row.Id*7%9000).Select(static group=>(Key:group.Key,Total:group.Sum(static row=>row.Balance))).OrderBy(static row=>row.Total%100).ToArray();
                public long Total(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>rows.GroupBy(static row=>row.Id*7%9000).Select(static group=>group.Max(static row=>row.Balance)).Sum();
            }
            public sealed class Router{
                public (int,long,int)[] Sums(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>new Reader().Sums(rows,keys);
                public (int,int,long,double,long)[] Many(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>new Reader().Many(rows,keys);
                public (int,long)[] Selector(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>new Reader().Selector(rows,keys);
                public (int,long)[] Ordered(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>new Reader().Ordered(rows,keys);
                public long Total(TransactionRows<int,(int Id,long Balance)> rows,int keys)=>new Reader().Total(rows,keys);
            }
            """;
        var(output,generated)=Generate(source,"GroupTotalsCase");
        Assert.Contains(generated,static text=>text.Contains("Seamless.Linq.GroupTotals<",StringComparison.Ordinal));
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        var load=new AssemblyLoadContext("group-totals-"+Guid.NewGuid(),isCollectible:true);
        load.Resolving+=static(_,name)=>AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        try{
            var type=load.LoadFromStream(image).GetType("GroupTotalsCase.Router")!;
            var instance=Activator.CreateInstance(type);
            var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"group-totals-"+Guid.NewGuid().ToString("N"));
            using var resources=new ExecutionScope(new(){MemoryLimitBytes=32L<<20,TemporaryStorageLimitBytes=64L<<20,TemporaryDirectory=directory});
            using var store=Store.CreateMemory(new(){MemoryBytes=24L<<20,DiskBytes=0},parentBudget:resources.Budget);
            const string codec="group-totals";
            var data=store.CreatePartitionedHistory("rows",VersionedTransactionalTable<int,(int,long)>.StorageIdentity(codec,VersionedRecordEncoding.Canonical));
            using var table=new VersionedTransactionalTable<int,(int Id,long Balance)>(0,1,codec,data,resources,64<<10,static row=>row.Id);
            await using var owner=new TransactionCoordinator(null,null,null,new(){Concurrency=TransactionConcurrencyMode.Optimistic,ParentBudget=resources.Budget,
                History=new(){MaxRetainedMemoryBytes=8L<<20,MaxRetainedStorageBytes=0,MaxMetadataBytes=2L<<20,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=0,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}});
            owner.Register(table);
            const int count=16384;
            for(var start=0;start<count;start+=256){
                await using var seed=await owner.BeginAsync();
                for(var id=start;id<start+256;id++){
                    table.For(seed).Add((id,id));
                }
                await seed.CommitAsync();
            }
            await using var read=await owner.BeginReadOnlyAsync();
            var rows=table.For(read).Rows;
            var all=global::System.Linq.Enumerable.ToArray(rows);
            using var pressure=resources.Budget.ReserveMemory(resources.Budget.AvailableMemoryBytes-((long)freeKilobytes<<10));
            var pressed=pressure.Bytes;
            var baseline=resources.Budget.MemoryBytes;
            var written=resources.Budget.TemporaryWrittenBytes;
            foreach(var keys in new[]{1,50,16000}){
                Assert.Equal(all.Where(static row=>row.Id%5!=0).GroupBy(row=>row.Id*7%keys,row=>row.Balance+keys).Select(group=>(group.Key,group.Count(value=>value%2==0),group.Min()+keys,group.Average(),group.Max())).Where(static row=>row.Item1%4==0),((int,int,long,double,long)[])Run("Many",keys));
            }
            Assert.Equal(all.GroupBy(static row=>row.Id*7%9000).Select(static group=>group.Max(static row=>row.Balance)).Sum(),(long)Run("Total",0));
            Assert.Equal(spills,resources.Budget.TemporaryWrittenBytes>written);
            Assert.Equal(baseline,resources.Budget.MemoryBytes);
            // 残りは結果が大きいので、空きを戻してから確かめる
            pressure.Dispose();
            Assert.Equal(all.GroupBy(static row=>row.Id*7%9000).Select(static group=>(group.Key,group.Sum(static row=>row.Balance),group.Count())),((int,long,int)[])Run("Sums",0));
            var totals=all.GroupBy(static row=>row.Id*7%9000).Select(static group=>(group.Key,Total:group.Sum(static row=>row.Balance))).ToArray();
            Assert.Equal(totals.Where(static row=>row.Total%3!=0),((int,long)[])Run("Selector",0));
            Assert.Equal(totals.OrderBy(static row=>row.Total%100),((int,long)[])Run("Ordered",0));
            Assert.Equal(baseline-pressed,resources.Budget.MemoryBytes);
            Assert.Equal(0,resources.Budget.TemporaryStorageBytes);
            object Run(string name,int keys)=>CompiledFixtureCall.Invoke(type.GetMethod(name)!,instance,[rows,keys])!;
        }finally{
            load.Unload();
        }
    }
}
