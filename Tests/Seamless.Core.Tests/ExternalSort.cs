using Seamless.Execution;
namespace Test.Seamless.Linq;
using global::Seamless.Linq;
using Standard=global::System.Linq.Enumerable;
/// <summary>上限のある並べ替えが、区切りを何段にまとめても、標準の LINQ と同じ順番になること。</summary>
[Trait("Category","Unit")]
public sealed class ExternalSort{
    private const int Rows=6000;
    private static IEnumerable<T> Sort<T,TKey>(ExecutionScope scope,IEnumerable<T> rows,Func<T,TKey> selector,IComparer<TKey>? comparer=null)=>
        ExternalSort<T,TKey>.Sort(scope,rows,selector,comparer??Comparer<TKey>.Default);
    private static IEnumerable<T> SortFirst<T,TKey>(ExecutionScope scope,IEnumerable<T> rows,Func<T,TKey> selector,long first)=>
        ExternalSort<T,TKey>.SortFirst(scope,rows,selector,Comparer<TKey>.Default,first);
    [Theory,InlineData(64<<20),InlineData(256<<10),InlineData(16<<10),InlineData(6<<10)]public void MatchesStandardOrder(int memory){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=memory,TemporaryStorageLimitBytes=64<<20});
        var random=new Random(memory);
        var rows=Standard.ToArray(Standard.Select(Standard.Range(0,Rows),i=>(Key:random.Next(700),Text:"t"+random.Next(50),Number:i)));
        Assert.Equal(Standard.OrderBy(rows,static row=>row.Key),Sort(scope,rows,static row=>row.Key));
        Assert.Equal(memory<1<<20,scope.Budget.PeakTemporaryStorageBytes!=0);
        Assert.Equal(Standard.ThenByDescending(Standard.OrderBy(rows,static row=>row.Text),static row=>row.Key),Sort(scope,rows,static row=>(row.Text,-row.Key)));
        Assert.Equal(Standard.OrderByDescending(rows,static row=>row.Text,StringComparer.Ordinal),Sort(scope,rows,static row=>row.Text,Comparer<string>.Create(static (x,y)=>string.CompareOrdinal(y,x))));
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        Assert.InRange(scope.Budget.PeakMemoryBytes,1,memory);
    }
    /// <summary>先頭だけを取るときも、全部を並べて先頭を取ったときと同じ行になること。</summary>
    [Theory,InlineData(64<<20),InlineData(256<<10),InlineData(16<<10),InlineData(6<<10)]public void MatchesStandardFirstRows(int memory){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=memory,TemporaryStorageLimitBytes=64<<20});
        var random=new Random(memory);
        var rows=Standard.ToArray(Standard.Select(Standard.Range(0,Rows),i=>(Key:random.Next(700),Text:"t"+random.Next(50),Number:i)));
        var sorted=Standard.ToArray(Standard.OrderBy(rows,static row=>row.Key));
        foreach(var count in (int[])[1,2,3,100,2999,3000,3001,5999,6000,6001,int.MaxValue]){
            Assert.Equal(Standard.Take(sorted,count),SortFirst(scope,rows,static row=>row.Key,count));
        }
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        Assert.InRange(scope.Budget.PeakMemoryBytes,1,memory);
    }
    /// <summary>先頭だけを取るなら、入力の全部がメモリに入らなくても、ファイルへ書かない。</summary>
    [Fact]public void KeepsOnlyFirstRows(){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=64<<10,TemporaryStorageLimitBytes=0});
        Assert.Equal(Standard.Range(0,20),SortFirst(scope,Standard.Select(Standard.Range(0,100_000),static i=>99_999-i),static i=>i,20));
        Assert.Equal(0,scope.Budget.MemoryBytes);
    }
    /// <summary>途中でやめても、ディスクの上限に達しても、借りたものを全部返す。</summary>
    [Fact]public void ReturnsEverything(){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=16<<10,TemporaryStorageLimitBytes=200_000});
        Assert.Equal(0,Standard.First(Sort(scope,Standard.Range(0,1000),static i=>i)));
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        var error=Assert.Throws<ResourceLimitException>(()=>Standard.ToArray(Sort(scope,Standard.Range(0,100_000),static i=>i)));
        Assert.Equal(ResourceLimitKind.TemporaryStorage,error.Kind);
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
    /// <summary>メモリの中でも、ファイルへ移っても、並べた行は元の値のまま。RecordGraph の保存形式でも同じ。</summary>
    [Theory,InlineData(64<<20,false),InlineData(8<<10,false),InlineData(64<<20,true),InlineData(32<<10,true)]public void KeepsOriginalValues(int memory,bool graph){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=memory,TemporaryStorageLimitBytes=64<<20});
        if(graph){
            scope.Codecs.UseRecordGraphSerialization(scope.Budget);
        }else{
        }
        var rows=Standard.ToArray(Standard.Select(Standard.Range(0,600),static i=>i+0.00m));
        Assert.Equal(Standard.Select(rows,decimal.GetBits),Standard.Select(Sort(scope,Standard.Reverse(rows),static value=>value),decimal.GetBits));
        Assert.Equal(memory<1<<20,scope.Budget.PeakTemporaryStorageBytes!=0);
    }
}
