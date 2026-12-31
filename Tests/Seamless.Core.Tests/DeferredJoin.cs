using Seamless.Execution;
using Scope=Seamless.Execution.ExecutionScope;
namespace Execution.Tests;
/// <summary>両方をキーで分けて書く結合が、検索表を1行ずつ引くのと同じ結果を、同じ順番で返すことを確かめる。</summary>
[Collection("HostCpuScheduler")]
public sealed class DeferredJoin{
    private readonly record struct Outer(int Id,decimal Amount);
    private static Scope Create(long memory)=>new(new(){
        MemoryLimitBytes=memory,TemporaryStorageLimitBytes=64<<20,MaximumQueryWorkers=4,TemporaryDirectory=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!
    });
    [Theory]
    [InlineData(1,0,false)]
    [InlineData(4,0,false)]
    [InlineData(1,40_000,false)]
    [InlineData(4,40_000,false)]
    [InlineData(1,0,true)]
    [InlineData(4,0,true)]
    public void GivesTheSameRowsInTheSameOrder(int slots,long limit,bool skewed){
        var random=new Random(3);
        var inner=Enumerable.Range(0,20_000).Select(value=>(Key:KeyOf(random),Value:(long)value)).ToArray();
        var outer=Enumerable.Range(0,5_000).Select(id=>(Key:KeyOf(random),Row:new Outer(id,id/4m))).ToArray();
        var right=inner.ToLookup(row=>row.Key,row=>row.Value);
        var expected=outer.SelectMany(row=>right[row.Key].Select(value=>(row.Row,value)));
        Check(outer,inner,expected.ToArray(),slots,limit,null);
        // 偏りがあるときは、4分の1の行が同じキーになる
        int KeyOf(Random from){
            if(skewed&&from.Next(100)==0){
                return 7;
            }else{
                return from.Next(12_000)*8;
            }
        }
    }
    [Fact]
    public void ComparersAndEmptyKeysKeepTheirMeaning(){
        var inner=Enumerable.Range(0,6_000).Select(i=>(Key:$"Key{i%2_000}",Value:(long)i)).ToArray();
        var outer=Enumerable.Range(0,3_000).Select(i=>(Key:$"kEY{i}",Row:new Outer(i,i))).ToArray();
        var right=inner.ToLookup(row=>row.Key,row=>row.Value,StringComparer.OrdinalIgnoreCase);
        Check(outer,inner,outer.SelectMany(row=>right[row.Key].Select(value=>(row.Row,value))).ToArray(),1,0,StringComparer.OrdinalIgnoreCase);
    }
    private static void Check<TKey>((TKey Key,Outer Row)[] outer,(TKey Key,long Value)[] inner,(Outer,long)[] expected,int slots,long limit,IEqualityComparer<TKey>? comparer){
        using var scope=Create(2<<20);
        using(var lookup=new global::Seamless.Linq.PartitionedLookupBuilder<TKey,long>(scope,comparer,slots)){
            using var deferred=new global::Seamless.Linq.DeferredJoin<TKey,Outer,long>(scope,lookup,comparer,limit);
            lookup.Build(to=>{
                foreach(var (key,value) in inner){
                    to.Add(key,value);
                }
            });
            Assert.True(lookup.IsPartitioned);
            Assert.Equal(inner.Length,lookup.LongCount);
            foreach(var (key,row) in outer){
                Assert.True(deferred.TryAdd(key,row));
            }
            Assert.Equal(expected,deferred.Read());
        }
        CheckReturned(scope);
    }
    private static void CheckReturned(Scope scope){
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        Assert.Equal(0,global::Seamless.Execution.CpuScheduler.Shared.Usage.Outstanding);
    }
    /// <summary>メモリに収まる間と、溢れても小さい間は、検索表のまま使う。</summary>
    [Fact]
    public void SmallLookupsAreNotDeferred(){
        using var scope=Create(1<<20);
        using(var lookup=new global::Seamless.Linq.PartitionedLookupBuilder<int,long>(scope)){
            using var deferred=new global::Seamless.Linq.DeferredJoin<int,Outer,long>(scope,lookup,null);
            lookup.Build(static to=>{
                for(var i=0;i<30_000;i++){
                    to.Add(i,i);
                }
            });
            Assert.True(scope.Budget.TemporaryStorageBytes>0);
            Assert.False(deferred.TryAdd(5,default));
            Assert.Equal([5L],lookup.Match(5));
            Assert.Empty(deferred.Read());
        }
        CheckReturned(scope);
    }
    /// <summary>参照を持つ行は、書いて読み直すと別の物になるので、預からない。</summary>
    [Fact]
    public void RowsWithReferencesAreNotDeferred(){
        using var scope=Create(1<<20);
        using var lookup=new global::Seamless.Linq.PartitionedLookupBuilder<int,long>(scope);
        using var deferred=new global::Seamless.Linq.DeferredJoin<int,string,long>(scope,lookup,null,0);
        lookup.Build(static to=>{
            for(var i=0;i<30_000;i++){
                to.Add(i,i);
            }
        });
        Assert.False(deferred.TryAdd(5,"外側"));
        Assert.Equal([5L],lookup.Match(5));
    }
    /// <summary>途中でやめても、借りたメモリと一時ファイルを返す。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(700)]
    public void StoppingReturnsEveryResource(int count){
        using var scope=Create(1<<20);
        using(var lookup=new global::Seamless.Linq.PartitionedLookupBuilder<int,long>(scope)){
            using var deferred=new global::Seamless.Linq.DeferredJoin<int,Outer,long>(scope,lookup,null,0);
            lookup.Build(static to=>{
                for(var i=0;i<30_000;i++){
                    to.Add(i,i);
                }
            });
            for(var i=0;i<2_000;i++){
                Assert.True(deferred.TryAdd(i*3,new(i,0)));
            }
            Assert.Equal(Enumerable.Range(0,count).Select(static i=>i*3L),deferred.Read().Take(count).Select(static row=>row.Inner));
        }
        CheckReturned(scope);
    }
}
