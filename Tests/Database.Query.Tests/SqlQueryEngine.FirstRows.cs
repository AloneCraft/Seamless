using Seamless.Execution;
using Seamless.Database;
using Seamless.Database.Query;
using Seamless.Database.SqlServer.Functions;
namespace Database.Query.Tests;
/// <summary>先頭の行だけを返す文が、全部を並べて先頭を取ったときと同じ行を返し、全部の行をためないこと。</summary>
public sealed partial class SqlQueryEngine{
    private const string FirstRowsOrder="SELECT Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC";
    [Theory]
    [InlineData("SELECT TOP (0) Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC",0,0)]
    [InlineData("SELECT TOP (7) Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC",0,7)]
    [InlineData("SELECT TOP (9223372036854775807) Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC",0,2000)]
    [InlineData("SELECT Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY",0,5)]
    [InlineData("SELECT Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC OFFSET 40 ROWS FETCH NEXT 9 ROWS ONLY",40,9)]
    [InlineData("SELECT Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC OFFSET 1995 ROWS FETCH NEXT 9 ROWS ONLY",1995,5)]
    [InlineData("SELECT Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC OFFSET 5000 ROWS FETCH NEXT 9 ROWS ONLY",0,0)]
    [InlineData("SELECT Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC OFFSET 9223372036854775807 ROWS FETCH NEXT 9 ROWS ONLY",0,0)]
    [InlineData("SELECT Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC OFFSET 1990 ROWS",1990,10)]
    public void FirstRowsMatchTheFullOrder(string sql,int skip,int count){
        var engine=new Seamless.Database.Query.SqlQueryEngine(new LargeCatalog());
        var expected=engine.Prepare(FirstRowsOrder,"Original DB").Execute().Rows.Select(row=>(int)row[0]!).Skip(skip).Take(count).ToArray();
        foreach(var limit in (int[])[32768,16<<20]){
            foreach(var compiled in (bool[])[false,true]){
                SqlQueryPlan plan;
                if(compiled){
                    plan=engine.PrepareRuntimeCSharp(sql,"Original DB");
                }else{
                    plan=engine.Prepare(sql,"Original DB");
                }
                var budget=new ResourceBudget(limit,16<<20);
                Assert.Equal(expected,plan.Execute(options:new(){ParentBudget=budget,MemoryLimitBytes=limit,TemporaryStorageLimitBytes=16<<20}).Rows.Select(row=>(int)row[0]!));
                Assert.Equal(0,budget.MemoryBytes);
                Assert.Equal(0,budget.TemporaryStorageBytes);
            }
        }
    }
    [Fact]
    public void FirstRowsDoNotKeepTheWholeInput(){
        const string sql="SELECT TOP (7) Id,Clock FROM dbo.Data ORDER BY Clock,Id DESC";
        var engine=new Seamless.Database.Query.SqlQueryEngine(new LargeCatalog());
        foreach(var plan in (SqlQueryPlan[])[engine.Prepare(sql,"Original DB"),engine.PrepareBasic(sql,"Original DB",SqlDialect.SqlServer)]){
            var budget=new ResourceBudget(32768,16<<20);
            var rows=plan.Execute(options:new(){ParentBudget=budget,MemoryLimitBytes=32768,TemporaryStorageLimitBytes=16<<20}).Rows;
            Assert.Equal([1999,1998,1997,1996,1995,1994,1993],rows.Select(static row=>(int)row[0]!));
            Assert.Equal(0,budget.TemporaryWrittenBytes);
        }
    }
    [Theory,InlineData(0),InlineData(1),InlineData(3),InlineData(50),InlineData(1000)]
    public void SqlTopMatchesTheFullOrder(int count){
        var rows=Enumerable.Range(0,300).Select(static i=>(Id:i,Key:i*7%11)).ToArray();
        Assert.Equal(rows.OrderByDescending(static row=>row.Key).Take(count),SqlTop.Take(rows,count,(static row=>row.Key,true,null)));
        Assert.Equal(rows.Take(count),SqlTop.Take(rows,count));
    }
}
