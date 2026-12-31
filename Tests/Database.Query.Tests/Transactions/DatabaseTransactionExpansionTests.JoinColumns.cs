using System.Runtime.Loader;
using Seamless.Collections.Partitioned;
using Seamless.Execution;
using Seamless.Linq;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
using Store=Seamless.Execution.Store;
namespace Seamless.Database.Transactions.Tests;
public sealed partial class DatabaseTransactionExpansionTests{
    /// <summary>使う列だけをしまう結合が、溢れても溢れなくても、System.Linq と同じ結果を同じ順番で返す。</summary>
    [Theory]
    [InlineData(1024,true)]
    [InlineData(16384,false)]
    public async Task NarrowedJoinsMatchLinqWithAndWithoutSpilling(int freeKilobytes,bool spills){
        const string source="""
            using System.Linq;
            using System.Collections.Generic;
            using Seamless.FLinq;
            using Seamless.Transactions.Collections;
            namespace JoinColumnsCase;
            [LinqIntercept(true)]public sealed class Reader{
                public (int,long,int?)[] Numbers(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static other=>other.Group,static(row,other)=>(row.Id,other.Amount*2+other.Amount%3,other.Score)).ToArray();
                public (int,long)[] One(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static other=>other.Group,static(row,other)=>(row.Id,other.Amount)).ToArray();
                public (int,string?,int)[] Names(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static other=>other.Group,static(row,other)=>(row.Id,other.Name,other.Name is null?-1:other.Name.Length)).ToArray();
                public int[] None(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static other=>other.Group,static(row,other)=>row.Id).ToArray();
                public (int,(int Id,int Group,long Amount,int? Score,string? Name))[] Whole(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static other=>other.Group,static(row,other)=>(row.Id,other)).ToArray();
                public (int,long)[] Filtered(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>rows.Where(static row=>row.Id%5!=0).Join(rows.Where(static other=>other.Score.HasValue),static row=>row.Id/2*16,static other=>other.Group,static(row,other)=>(row.Id,other.Amount)).Where(static pair=>pair.Item2%2==0).ToArray();
                public (int Id,long Amount)[] Ordered(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>rows.Join(rows,static row=>row.Id/2*16,static other=>other.Group,static(row,other)=>(row.Id,other.Amount)).OrderBy(static pair=>pair.Item1%100).ToArray();
                public long ByKey(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>rows.Join(rows,static row=>row.Group,static other=>other.Id,static(row,other)=>row.Id*other.Amount).Sum();
            }
            public sealed class Router{
                public (int,long,int?)[] Numbers(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>new Reader().Numbers(rows);
                public (int,long)[] One(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>new Reader().One(rows);
                public (int,string?,int)[] Names(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>new Reader().Names(rows);
                public int[] None(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>new Reader().None(rows);
                public (int,(int Id,int Group,long Amount,int? Score,string? Name))[] Whole(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>new Reader().Whole(rows);
                public (int,long)[] Filtered(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>new Reader().Filtered(rows);
                public (int Id,long Amount)[] Ordered(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>new Reader().Ordered(rows);
                public long ByKey(TransactionRows<int,(int Id,int Group,long Amount,int? Score,string? Name)> rows)=>new Reader().ByKey(rows);
            }
            """;
        var(output,generated)=Generate(source,"JoinColumnsCase");
        foreach(var stored in new[]{"(long Amount,int? Score)","(long Amount,bool __unused1)","(string? Name,bool __unused1)","(bool __unused0,bool __unused1)"}){
            Assert.Contains(generated,text=>text.Contains("PartitionedLookupBuilder<int,"+stored+">",StringComparison.Ordinal));
        }
        using var image=new MemoryStream();
        var emitted=output.Emit(image);
        Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
        image.Position=0;
        var load=new AssemblyLoadContext("join-columns-"+Guid.NewGuid(),isCollectible:true);
        load.Resolving+=static(_,name)=>AssemblyLoadContext.Default.LoadFromAssemblyName(name);
        try{
            var type=load.LoadFromStream(image).GetType("JoinColumnsCase.Router")!;
            var instance=Activator.CreateInstance(type);
            var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"join-columns-"+Guid.NewGuid().ToString("N"));
            using var resources=new ExecutionScope(new(){MemoryLimitBytes=64L<<20,TemporaryStorageLimitBytes=64L<<20,TemporaryDirectory=directory});
            using var store=Store.CreateMemory(new(){MemoryBytes=24L<<20,DiskBytes=0},parentBudget:resources.Budget);
            const string codec="join-columns";
            var data=store.CreatePartitionedHistory("rows",VersionedTransactionalTable<int,(int,int,long,int?,string?)>.StorageIdentity(codec,VersionedRecordEncoding.Canonical));
            using var table=new VersionedTransactionalTable<int,(int Id,int Group,long Amount,int? Score,string? Name)>(0,1,codec,data,resources,64<<10,static row=>row.Id);
            await using var owner=new TransactionCoordinator(null,null,null,new(){Concurrency=TransactionConcurrencyMode.Optimistic,ParentBudget=resources.Budget,
                History=new(){MaxRetainedMemoryBytes=8L<<20,MaxRetainedStorageBytes=0,MaxMetadataBytes=2L<<20,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=0,MaintenanceWaitTimeout=TimeSpan.FromSeconds(5)}});
            owner.Register(table);
            const int count=16384;
            for(var start=0;start<count;start+=256){
                await using var seed=await owner.BeginAsync();
                for(var id=start;id<start+256;id++){
                    int? score=null;
                    string? name=null;
                    if(id%3!=0){
                        score=id%11;
                        name="名前"+id%50;
                    }else{
                    }
                    table.For(seed).Add((id,id/3,id*7L,score,name));
                }
                await seed.CommitAsync();
            }
            await using var read=await owner.BeginReadOnlyAsync();
            var rows=table.For(read).Rows;
            var all=global::System.Linq.Enumerable.ToArray(rows);
            var right=all.ToLookup(static other=>other.Group);
            var expected=all.SelectMany(row=>right[row.Id/2*16].Select(other=>(row,other))).ToArray();
            using var pressure=resources.Budget.ReserveMemory(resources.Budget.AvailableMemoryBytes-((long)freeKilobytes<<10));
            var pressed=pressure.Bytes;
            var baseline=resources.Budget.MemoryBytes;
            var written=resources.Budget.TemporaryWrittenBytes;
            Assert.Equal(expected.Select(static pair=>(pair.row.Id,pair.other.Amount*2+pair.other.Amount%3,pair.other.Score)),((int,long,int?)[])Run("Numbers"));
            Assert.Equal(expected.Select(static pair=>(pair.row.Id,pair.other.Amount)),((int,long)[])Run("One"));
            Assert.Equal(expected.Select(static pair=>pair.row.Id),(int[])Run("None"));
            Assert.Equal(expected.Where(static pair=>pair.row.Id%5!=0&&pair.other.Score.HasValue&&pair.other.Amount%2==0).Select(static pair=>(pair.row.Id,pair.other.Amount)),((int,long)[])Run("Filtered"));
            Assert.Equal(expected.Select(static pair=>(pair.row.Id,pair.other.Amount)).OrderBy(static pair=>pair.Item1%100),((int,long)[])Run("Ordered"));
            var byKey=all.ToDictionary(static other=>other.Id);
            Assert.Equal(all.Sum(row=>row.Id*byKey[row.Group].Amount),(long)Run("ByKey"));
            Assert.Equal(spills,resources.Budget.TemporaryWrittenBytes>written);
            pressure.Dispose();
            // 文字列を持つ列は、ファイルへ逃がせないので、空きを戻してから確かめる
            Assert.Equal(expected.Select(static pair=>(pair.row.Id,pair.other.Name,pair.other.Name is null?-1:pair.other.Name.Length)),((int,string?,int)[])Run("Names"));
            Assert.Equal(expected.Select(static pair=>(pair.row.Id,pair.other)),((int,(int,int,long,int?,string?))[])Run("Whole"));
            Assert.Equal(baseline-pressed,resources.Budget.MemoryBytes);
            Assert.Equal(0,resources.Budget.TemporaryStorageBytes);
            object Run(string name)=>CompiledFixtureCall.Invoke(type.GetMethod(name)!,instance,[rows])!;
        }finally{
            load.Unload();
        }
    }
}
