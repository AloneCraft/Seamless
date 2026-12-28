using Seamless.Execution;
namespace Test.Seamless.Linq;
using global::Seamless.Linq;
using Standard=global::System.Linq.Enumerable;
/// <summary>上限のある並べ替えが、区切りを何段にまとめても、標準の LINQ と同じ順番になること。</summary>
[Trait("Category","Unit")]
public sealed class ExternalSort{
    private const int Rows=6000;
    [Theory,InlineData(64<<20),InlineData(256<<10),InlineData(16<<10),InlineData(6<<10)]public void MatchesStandardOrder(int memory){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=memory,TemporaryStorageLimitBytes=64<<20});
        var random=new Random(memory);
        var rows=Standard.ToArray(Standard.Select(Standard.Range(0,Rows),i=>(Key:random.Next(700),Text:"t"+random.Next(50),Number:i)));
        Assert.Equal(Standard.OrderBy(rows,static row=>row.Key),scope.Query(rows).OrderBy(static row=>row.Key));
        Assert.Equal(memory<1<<20,scope.Budget.PeakTemporaryStorageBytes!=0);
        Assert.Equal(Standard.ThenByDescending(Standard.OrderBy(rows,static row=>row.Text),static row=>row.Key),scope.Query(rows).OrderBy(static row=>row.Text).ThenByDescending(static row=>row.Key));
        Assert.Equal(Standard.OrderByDescending(rows,static row=>row.Text,StringComparer.Ordinal),scope.Query(rows).OrderByDescending(static row=>row.Text,StringComparer.Ordinal));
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
        var ordered=scope.Query(rows).OrderBy(static row=>row.Key);
        foreach(var count in (int[])[-1,0,1,2,3,100,2999,3000,3001,5999,6000,6001,int.MaxValue]){
            Assert.Equal(Standard.Take(sorted,count),ordered.Take(count));
            Assert.Equal(Standard.Take(Standard.Skip(sorted,5),count),ordered.Skip(5).Take(count));
            Assert.Equal(Standard.Take(Standard.Skip(sorted,count),5),ordered.Skip(count).Take(5));
            Assert.Equal(Standard.Take(Standard.Take(sorted,count),7),ordered.Take(count).Take(7));
        }
        Assert.Equal(Standard.Take(Standard.Select(Standard.Skip(sorted,3),static row=>row.Number),10),ordered.Skip(3).Select(static row=>row.Number).Take(10));
        Assert.Equal(Standard.Take(Standard.Where(sorted,static row=>row.Number%9==0),10),ordered.Where(static row=>row.Number%9==0).Take(10));
        Assert.Equal(Standard.Take(Standard.ThenByDescending(Standard.OrderByDescending(rows,static row=>row.Text),static row=>row.Key),40),
            scope.Query(rows).OrderByDescending(static row=>row.Text).ThenByDescending(static row=>row.Key).Take(40));
        Assert.Equal(sorted[0],ordered.First());
        Assert.True(ordered.Any());
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        Assert.InRange(scope.Budget.PeakMemoryBytes,1,memory);
    }
    /// <summary>先頭だけを取るなら、入力の全部がメモリに入らなくても、ファイルへ書かない。</summary>
    [Fact]public void KeepsOnlyFirstRows(){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=64<<10,TemporaryStorageLimitBytes=0});
        Assert.Equal(Standard.Range(0,20),scope.Query(Standard.Select(Standard.Range(0,100_000),static i=>99_999-i)).OrderBy(static i=>i).Take(20));
        Assert.Equal(0,scope.Budget.MemoryBytes);
    }
    /// <summary>途中でやめても、ディスクの上限に達しても、借りたものを全部返す。</summary>
    [Fact]public void ReturnsEverything(){
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=16<<10,TemporaryStorageLimitBytes=200_000});
        Assert.Equal(0,Standard.First(scope.Query(Standard.Range(0,1000)).OrderBy(static i=>i)));
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
        var error=Assert.Throws<ResourceLimitException>(()=>scope.Query(Standard.Range(0,100_000)).OrderBy(static i=>i).ToArray());
        Assert.Equal(ResourceLimitKind.TemporaryStorage,error.Kind);
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }
}
