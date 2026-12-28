using Seamless.Execution;
using Seamless.Transactions;
using Seamless.Transactions.Collections;
namespace Test.Seamless.Transactions;
/// <summary>取引の中の表。</summary>
public sealed class TransactionalTable{
    /// <summary>保存先がそろっていないキーで行を返しても、変えた行と消した行を全件走査で取り違えない。</summary>
    [Theory,InlineData(1),InlineData(1<<20),Trait("Category","Unit")]public async Task RowsWithKeysNotNormalized(long memoryLimit){
        const int count=128;
        var root=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated test root.");
        using var resources=new ExecutionScope(new(){TemporaryDirectory=Path.Combine(root,"keys-"+Guid.NewGuid().ToString("N")),MemoryLimitBytes=8<<20,TemporaryStorageLimitBytes=32<<20});
        await using var coordinator=new TransactionCoordinator();
        var data=new global::System.Collections.Generic.Dictionary<decimal,(decimal Id,long Value)>();
        for(var i=0;i<count;i++){
            data.Add(i+0.00m,(i+0.00m,i));
        }
        var table=new TransactionalTable<decimal,(decimal Id,long Value)>(0,1,"keys",resources,memoryLimit,key=>{var found=data.TryGetValue(key,out var value);return(found,value);},(key,value)=>data[key]=value,key=>data.Remove(key),static value=>value.Id,()=>data);
        coordinator.Register(table);
        await using(var transaction=await coordinator.BeginAsync()){
            var rows=table.For(transaction);
            for(var i=0;i<count;i+=2){
                rows[i+0.0m]=(i+0.0m,1000+i);
            }
            Assert.True(rows.Remove(1.000m));
            Assert.True(rows.Add((count+0.0m,count)));
            var found=new global::System.Collections.Generic.Dictionary<decimal,long>();
            foreach(var row in rows){
                found.Add(row.Id,row.Value);
            }
            Assert.Equal(count,found.Count);
            Assert.False(found.ContainsKey(1m));
            Assert.Equal(count,found[count]);
            for(var i=0;i<count;i+=2){
                Assert.Equal(1000+i,found[i]);
                Assert.Equal(1000+i,rows[i+0.000m].Value);
            }
            await transaction.CommitAsync();
        }
        Assert.Equal(count,data.Count);
        Assert.Equal(1000,data[0m].Value);
    }
}
