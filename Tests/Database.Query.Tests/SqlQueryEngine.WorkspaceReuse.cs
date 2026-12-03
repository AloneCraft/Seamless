using Seamless.Database.Query;
using Seamless.Execution;
namespace Database.Query.Tests;

public sealed partial class SqlQueryEngine{
    private const string SequentialWorkSql="""
        WITH A AS (SELECT Id FROM dbo.Data ORDER BY Id DESC OFFSET 0 ROWS),
             B AS (SELECT Id FROM dbo.Data ORDER BY Id OFFSET 0 ROWS)
        SELECT Id FROM A UNION ALL SELECT Id FROM B
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SequentialUnionReusesClosedSortFile(bool compile){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new LargeCatalog());
        var plan=compile?engine.PrepareRuntimeCSharp(SequentialWorkSql,"Original DB")
            :engine.Prepare(SequentialWorkSql,"Original DB");
        var root=Path.Combine(Path.GetTempPath(),"union-work-"+Guid.NewGuid().ToString("N"));
        const int memory=32768,storage=16<<20;
        var budget=new ResourceBudget(memory,storage);
        var options=new ExecutionOptions(){ParentBudget=budget,MemoryLimitBytes=memory,
            TemporaryStorageLimitBytes=storage,TemporaryDirectory=root};
        try{
            using(var probe=QueryProfiler.Begin()){
                var rows=plan.Execute(options:options).Rows.Select(row=>(int)row[0]!).ToArray();
                Assert.Equal(Enumerable.Range(0,2000).Reverse().Concat(Enumerable.Range(0,2000)),rows);
                Assert.True(budget.PeakTemporaryStorageBytes>0);
                Assert.Contains(probe.Complete().OptimizationDecisions?.Decisions??[],
                    item=>item.Kind=="SequentialTemporaryFile"&&item.ActualRoute=="ReusedFile");
            }
            using(var probe=QueryProfiler.Begin()){
                using(var rows=plan.Execute(options:options).Rows.GetEnumerator()){
                    Assert.True(rows.MoveNext());
                    Assert.Equal(1999,rows.Current[0]);
                }
                Assert.DoesNotContain(probe.Complete().OptimizationDecisions?.Decisions??[],
                    item=>item.Kind=="SequentialTemporaryFile");
            }
            using(var cancellation=new CancellationTokenSource()){
                using var rows=plan.Execute(options:options with{CancellationToken=cancellation.Token}).Rows.GetEnumerator();
                Assert.True(rows.MoveNext());
                cancellation.Cancel();
                Assert.Throws<OperationCanceledException>(()=>rows.MoveNext());
            }
            Assert.Equal(0,budget.MemoryBytes);
            Assert.Equal(0,budget.TemporaryStorageBytes);
            Assert.True(!Directory.Exists(root)||!Directory.EnumerateFileSystemEntries(root).Any());
        }finally{
            if(Directory.Exists(root)){Directory.Delete(root);}
        }
    }
}
