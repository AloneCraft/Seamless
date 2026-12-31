using System.Runtime.Loader;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
using Seamless.Linq;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using Store=Seamless.Execution.Store;
namespace Seamless.Database.Transactions.Tests;
public sealed partial class DatabaseTransactionExpansionTests{
    /// <summary>生成した結合が、相手の行を1行ずつ引くときと、両方をキーで分けて書くときとで、同じ結果を同じ順番で返す。</summary>
    [Theory]
    [InlineData(2048)]
    [InlineData(2304)]
    [InlineData(3072)]
    public async Task LargeJoinsGiveTheSameRowsAfterTheyAreDeferred(int freeKilobytes){
        const string source="""
            using System.Linq;
            using System.Collections.Generic;
            using Seamless.FLinq;
            using Seamless.Transactions.Collections;
            namespace DeferredJoinCase;
            [LinqIntercept(true)]public sealed class Reader{
                public (int,int)[] Joined(TransactionRows<int,(int Id,long Balance)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static row=>row.Id/3,static(left,right)=>(left.Id,right.Id)).ToArray();
                public (int,int)[] Filtered(TransactionRows<int,(int Id,long Balance)> rows)=>rows.Where(static row=>row.Id%5!=0).Join(rows,static row=>row.Id/2*16,static row=>row.Id/3,static(left,right)=>(left.Id,right.Id)).Where(static pair=>pair.Item2%2==0).ToArray();
                public (int,int)[] Some(TransactionRows<int,(int Id,long Balance)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static row=>row.Id/3,static(left,right)=>(left.Id,right.Id)).Take(1000).ToArray();
                public (int,int)[] Ordered(TransactionRows<int,(int Id,long Balance)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static row=>row.Id/3,static(left,right)=>(left.Id,right.Id)).OrderBy(static pair=>pair.Item1%100).ToArray();
            }
            public sealed class Router{
                public (int,int)[] Joined(TransactionRows<int,(int Id,long Balance)> rows)=>new Reader().Joined(rows);
                public (int,int)[] Filtered(TransactionRows<int,(int Id,long Balance)> rows)=>new Reader().Filtered(rows);
                public (int,int)[] Some(TransactionRows<int,(int Id,long Balance)> rows)=>new Reader().Some(rows);
                public (int,int)[] Ordered(TransactionRows<int,(int Id,long Balance)> rows)=>new Reader().Ordered(rows);
            }
            """;
        var(output,generated)=Generate(source,"DeferredJoinCase");
        Assert.Contains(generated,static text=>text.Contains("Seamless.Linq.DeferredJoin<",StringComparison.Ordinal));
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        var load=new AssemblyLoadContext("deferred-join-"+Guid.NewGuid(),isCollectible:true);
        load.Resolving+=static(_,name)=>AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        try{
            var type=load.LoadFromStream(image).GetType("DeferredJoinCase.Router")!;
            var instance=Activator.CreateInstance(type);
            var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"deferred-join-"+Guid.NewGuid().ToString("N"));
            using var resources=new ExecutionScope(new(){MemoryLimitBytes=32L<<20,TemporaryStorageLimitBytes=64L<<20,TemporaryDirectory=directory});
            using var store=Store.CreateMemory(new(){MemoryBytes=24L<<20,DiskBytes=0},parentBudget:resources.Budget);
            const string codec="deferred-join";
            var data=store.CreatePartitionedHistory("rows",VersionedTransactionalTable<int,(int,long)>.StorageIdentity(codec,VersionedRecordEncoding.Canonical));
            using var table=new VersionedTransactionalTable<int,(int Id,long Balance)>(0,1,codec,data,resources,64<<10,static row=>row.Id);
            await using var owner=new TransactionCoordinator(null,null,null,new(){Concurrency=TransactionConcurrencyMode.Optimistic,ParentBudget=resources.Budget,
                History=new(){MaxRetainedMemoryBytes=8L<<20,MaxRetainedStorageBytes=0,MaxMetadataBytes=2L<<20,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=0,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}});
            owner.Register(table);
            const int count=49152;
            for(var start=0;start<count;start+=256){
                await using var seed=await owner.BeginAsync();
                for(var id=start;id<start+256;id++){
                    table.For(seed).Add((id,id));
                }
                await seed.CommitAsync();
            }
            await using var read=await owner.BeginReadOnlyAsync();
            var rows=table.For(read).Rows;
            var ids=global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.Select(rows,static row=>row.Id));
            var right=ids.ToLookup(static id=>id/3);
            var expected=ids.SelectMany(id=>right[id/2*16].Select(other=>(id,other))).ToArray();
            // 検索表が一時ファイルへ移るように、空きを減らす
            using var pressure=resources.Budget.ReserveMemory(resources.Budget.AvailableMemoryBytes-((long)freeKilobytes<<10));
            var baseline=resources.Budget.MemoryBytes;
            foreach(var limit in new long?[]{null,0}){
                DeferredJoinLimit.ForTest=limit;
                try{
                    var written=resources.Budget.TemporaryWrittenBytes;
                    Assert.Equal(expected,Run("Joined"));
                    Assert.True(resources.Budget.TemporaryWrittenBytes>written);
                    Assert.Equal(expected.Where(static pair=>pair.id%5!=0&&pair.other%2==0),Run("Filtered"));
                    Assert.Equal(expected.Take(1000),Run("Some"));
                    Assert.Equal(expected.OrderBy(static pair=>pair.id%100),Run("Ordered"));
                }finally{
                    DeferredJoinLimit.ForTest=null;
                }
                Assert.Equal(baseline,resources.Budget.MemoryBytes);
                Assert.Equal(0,resources.Budget.TemporaryStorageBytes);
            }
            (int,int)[] Run(string name)=>((int,int)[])CompiledFixtureCall.Invoke(type.GetMethod(name)!,instance,[rows])!;
        }finally{
            load.Unload();
        }
    }
}
