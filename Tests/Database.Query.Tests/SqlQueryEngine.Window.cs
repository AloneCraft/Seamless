using Seamless.Execution;

namespace Database.Query.Tests;

public sealed partial class SqlQueryEngine {
    [Fact]
    public void WindowAggregatesUseNamedFramesAndSqlNullSemantics() {
        const string sql="""
            SELECT Id,SUM(Amount) OVER cumulative AS Total,COUNT_BIG(*) OVER cumulative AS N,
                   AVG(Amount) OVER recent AS Recent
            FROM dbo.Data
            WINDOW cumulative AS (ORDER BY Id ROWS UNBOUNDED PRECEDING),
                   recent AS (ORDER BY Id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW)
            ORDER BY Id
            """;
        var engine=new Seamless.Database.Query.SqlQueryEngine(new Catalog());
        var rows=engine.Prepare(sql,"Original DB").Execute().Rows.ToArray();
        Assert.Equal(new object?[]{1,1m,1L,1m},rows[0]);
        Assert.Equal(new object?[]{2,3m,2L,1.5m},rows[1]);
        Assert.Equal(new object?[]{3,6m,3L,2.5m},rows[2]);
        Assert.Equal(new object?[]{4,6m,4L,3m},rows[3]);
    }

    [Fact]
    public void WindowDefaultRangeIncludesOrderPeersAndPartitionsKeepNullSums() {
        const string sql="""
            SELECT Id, SUM(Amount) OVER (ORDER BY Id%2) AS PeerSum,
                   SUM(Amount) OVER (PARTITION BY Id) AS PartitionSum
            FROM dbo.Data ORDER BY Id
            """;
        var engine=new Seamless.Database.Query.SqlQueryEngine(new Catalog());
        var rows=engine.Prepare(sql,"Original DB").Execute().Rows.ToArray();
        Assert.Equal(new object?[]{1,6m,1m},rows[0]);
        Assert.Equal(new object?[]{2,2m,2m},rows[1]);
        Assert.Equal(new object?[]{3,6m,3m},rows[2]);
        Assert.Equal(new object?[]{4,2m,null},rows[3]);
    }

    [Fact]
    public void WindowPartitionSpillsAndReleasesItsReservationWhenEnumerationStops() {
        var budget=new ResourceBudget(16384,16*1024*1024);
        var engine=new Seamless.Database.Query.SqlQueryEngine(new LargeCatalog());
        var rows=engine.Prepare("SELECT COUNT_BIG(*) OVER () FROM dbo.Data","Original DB").Execute(
            options:new(){ParentBudget=budget,MemoryLimitBytes=16384,TemporaryStorageLimitBytes=16*1024*1024}).Rows;
        Assert.Equal(2000L,rows.First()[0]);
        Assert.True(budget.PeakTemporaryStorageBytes>0);
        Assert.Equal(0,budget.TemporaryStorageBytes);
        Assert.Equal(0,budget.MemoryBytes);
    }

    [Fact]
    public void WindowFiltersItsInputBeforeAggregationWithBothProjectionModes() {
        const string sql="""
            SELECT Id,COUNT(*) OVER(ORDER BY Id ROWS UNBOUNDED PRECEDING) AS N
            FROM dbo.Data WHERE Id>1 ORDER BY Id
            """;
        var engine=new Seamless.Database.Query.SqlQueryEngine(new Catalog());
        var interpreted=engine.Prepare(sql,"Original DB").Execute().Rows.ToArray();
        var compiled=engine.PrepareRuntimeCSharp(sql,"Original DB").Execute().Rows.ToArray();
        Assert.Equal(new[]{(2,1),(3,2),(4,3)},interpreted.Select(row=>((int)row[0]!, (int)row[1]!)));
        Assert.Equal(interpreted.Select(row=>((int)row[0]!, (int)row[1]!)),compiled.Select(row=>((int)row[0]!, (int)row[1]!)));
    }
}
