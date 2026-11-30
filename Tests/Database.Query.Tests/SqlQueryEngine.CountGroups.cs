using Seamless.Execution;
using Seamless.Database;
using Seamless.Database.SqlServer.Functions;

namespace Database.Query.Tests;

public sealed partial class SqlQueryEngine{
    [Fact]
    public void CountGroupsRetainsOneStatePerKeyAndAvoidsSortingRows(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new LargeCatalog());
        const int limit=32768;
        const int storage=16<<20;
        var countBudget=new ResourceBudget(limit,storage);
        var detailBudget=new ResourceBudget(limit,storage);
        var counts=engine.Prepare("SELECT Clock,COUNT(*) AS C,COUNT_BIG(*) AS N FROM dbo.Data GROUP BY Clock","Original DB")
            .Execute(options:new(){ParentBudget=countBudget,MemoryLimitBytes=limit,TemporaryStorageLimitBytes=storage}).Rows;
        Assert.Equal(new object?[]{new TimeOnly(12,34,56),2000,2000L},Assert.Single(counts));
        var details=engine.Prepare("SELECT Clock,Id FROM dbo.Data ORDER BY Clock","Original DB")
            .Execute(options:new(){ParentBudget=detailBudget,MemoryLimitBytes=limit,TemporaryStorageLimitBytes=storage}).Rows;
        Assert.Equal(Enumerable.Range(0,2000),details.Select(row=>(int)row[1]!));
        Assert.Equal(0,countBudget.TemporaryWrittenBytes);
        Assert.True(detailBudget.TemporaryWrittenBytes>0);
        Assert.True(countBudget.PeakMemoryBytes<detailBudget.PeakMemoryBytes);
    }

    [Fact]
    public void CountGroupsMergesSpilledPartialCountsWithinTheSharedBudget(){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new LargeCatalog());
        const int limit=65536;
        const int storage=32<<20;
        var budget=new ResourceBudget(limit,storage);
        using var neighbor=budget.ReserveMemory(8192);
        var counts=engine.Prepare("SELECT Day,COUNT_BIG(*) AS N FROM dbo.Data GROUP BY Day","Original DB")
            .Execute(options:new(){ParentBudget=budget,MemoryLimitBytes=limit,TemporaryStorageLimitBytes=storage}).Rows.ToArray();
        Assert.Equal(Enumerable.Range(0,2000),counts.Select(row=>{
            Assert.Equal(1L,row[1]);
            return ((DateOnly)row[0]!).DayNumber-new DateOnly(2020,1,1).DayNumber;
        }));
        Assert.True(budget.TemporaryWrittenBytes>0);
        Assert.True(budget.TemporaryReadBytes>0);
        Assert.Equal(neighbor.Bytes,budget.MemoryBytes);
        Assert.Equal(0,budget.TemporaryStorageBytes);
    }

    [Fact]
    public void RecursiveFrontierCanSpillAndPreservesOccurrencesAcrossIterations(){
        var rows=SqlRecursiveCte.Project(new RecursionInput(Enumerable.Range(0,250)),
            previous=>new RecursionInput(Enumerable.Where(Enumerable.Select(previous,x=>x+250),x=>x<500)),
            result=>Enumerable.Select(result,x=>new object?[]{x}),2);
        using var scope=new ExecutionScope(new(){MemoryLimitBytes=12000,TemporaryStorageLimitBytes=1<<20});
        var actual=((ISqlScopedResultRows)rows).Read(scope).Select(row=>(int)row[0]!).ToArray();
        Assert.Equal(Enumerable.Range(0,500),actual);
        Assert.True(scope.Budget.TemporaryWrittenBytes>0);
        Assert.True(scope.Budget.TemporaryReadBytes>0);
        Assert.Equal(0,scope.Budget.MemoryBytes);
        Assert.Equal(0,scope.Budget.TemporaryStorageBytes);
    }

    private sealed class RecursionInput(IEnumerable<int> items):Seamless.Collections.ISet<int>{
        public int Count=>items.Count();
        public bool Contains(int item)=>items.Contains(item);
        public IEnumerator<int> GetEnumerator()=>items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>this.GetEnumerator();
    }
}
