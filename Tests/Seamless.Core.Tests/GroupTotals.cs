using Seamless.Execution;
using Scope=Seamless.Execution.ExecutionScope;
namespace Execution.Tests;

/// <summary>グループの途中の値の置き場を、System.Linq のグループと照らし合わせる。</summary>
[Collection("HostCpuScheduler")]
public sealed class GroupTotals{
    private static Scope Open(long memoryBytes,int workers=1)=>new(new(){MemoryLimitBytes=memoryBytes,TemporaryStorageLimitBytes=64<<20,MaximumQueryWorkers=workers,TemporaryDirectory=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!});
    /// <summary>順番も確かめられるように、足し方が順番で変わる計算をする。</summary>
    private static long Fold(long total,int value)=>unchecked(total*31+value);
    private static (TKey Key,long Total)[] Run<TKey>(Scope scope,(TKey Key,int Value)[] rows,IEqualityComparer<TKey>? comparer,int workers,out bool hasRest){
        using var totals=new global::Seamless.Linq.GroupTotals<TKey,int,long>(scope,comparer,workers);
        totals.Build(output=>{
            foreach(var (key,value) in rows){
                ref var total=ref output.Find(key,out _);
                if(System.Runtime.CompilerServices.Unsafe.IsNullRef(ref total)){
                    output.AddRest(key,value);
                }else{
                    total=Fold(total,value);
                }
            }
        });
        hasRest=totals.HasRest;
        var result=new List<(TKey,long)>();
        foreach(var group in totals){
            if(group.Rows is {} values){
                result.Add((values.Key,values.Aggregate(0L,Fold)));
            }else{
                result.Add((group.Key,group.Total));
            }
        }
        return [..result];
    }
    private static void Check<TKey>((TKey Key,int Value)[] rows,IEqualityComparer<TKey>? comparer,long memoryBytes,int workers,bool spills){
        using var scope=Open(memoryBytes,workers);
        var expected=rows.GroupBy(static row=>row.Key,static row=>row.Value,comparer).Select(static group=>(group.Key,group.Aggregate(0L,Fold)));
        Assert.Equal(expected,Run(scope,rows,comparer,workers,out var hasRest));
        Assert.Equal(spills,hasRest);
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
    [Theory]
    [InlineData(0,1)]
    [InlineData(1,1)]
    [InlineData(10000,1)]
    [InlineData(10000,7)]
    [InlineData(10000,10000)]
    public void GroupsMatchLinqWithoutStoringRows(int count,int keys)=>Check([..Enumerable.Range(0,count).Select(value=>(value*7919%keys,value))],null,16<<20,1,false);
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void GroupsBeyondTheLimitKeepTheirOrder(int workers){
        if(global::Seamless.Execution.CpuScheduler.Shared.Usage.Capacity<workers){return;}
        // 前半で出たグループにも、後半で行が続く
        Check([..Enumerable.Range(0,40000).Select(static value=>(value%3==0?value%100:value*7919%20000,value))],null,512<<10,workers,true);
    }
    [Fact]
    public void KeysAreComparedLikeLinq(){
        Check<string?>([("a",1),(null,2),("A",3),("a",4),(null,5)],null,16<<20,1,false);
        Check<string?>([("a",1),(null,2),("A",3),("a",4),(null,5)],StringComparer.OrdinalIgnoreCase,16<<20,1,false);
        Check([(1.0m,1),(1.00m,2),(2m,3)],null,16<<20,1,false);
        Check([(double.NaN,1),(0.0,2),(double.NaN,3),(-0.0,4)],null,16<<20,1,false);
        Check<int?>([(null,1),(0,2),(null,3)],null,16<<20,1,false);
        // 文字列のキーは、行を逃がしてもメモリに残るので、途中の値のまま持つ
        Check([..Enumerable.Range(0,20000).Select(static value=>((value*7919%5000).ToString(),value))],null,1<<20,1,false);
    }
    [Fact]
    public void FailuresReleaseEverything(){
        using var scope=Open(512<<10,3);
        foreach(var rows in new[]{10,40000}){
            using(var totals=new global::Seamless.Linq.GroupTotals<int,int,long>(scope,null,3)){
                Assert.Throws<InvalidDataException>(()=>totals.Build(output=>{
                    for(var value=0;value<rows;value++){
                        ref var total=ref output.Find(value,out _);
                        if(System.Runtime.CompilerServices.Unsafe.IsNullRef(ref total)){
                            output.AddRest(value,value);
                        }else{
                            total++;
                        }
                    }
                    throw new InvalidDataException();
                }));
            }
            Assert.Equal(0,scope.Budget.MemoryBytes);
            Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
            Assert.Equal(0,global::Seamless.Execution.CpuScheduler.Shared.Usage.Outstanding);
        }
    }
}
