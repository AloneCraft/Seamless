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
