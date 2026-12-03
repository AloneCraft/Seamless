using Seamless.Linq;
using static Seamless.Linq.WindowBound;

namespace Seamless.Core.Tests;

public sealed class WindowQueryTests {
    [Fact]
    public void SequenceUsesWindowOrderForAggregatesAndInputOrderForResults() {
        (string Customer,int Id,int? Amount)[] source=[("A",4,40),("B",1,null),("A",1,10),("A",3,30),("A",2,20)];
        var expected=new (int Id,int? Total,long Count,double? Average)[]{
            (4,100,4,30),(1,0,1,null),(1,10,1,10),(3,60,3,20),(2,30,2,15)
        };
        Assert.Equal(expected,WindowTotals(source));
        AssertQuery.MatchesSequenceWithZeroFallback(()=>InterceptedWindowTotals(source),expected);
    }

    [Fact]
    public void SetsRemoveEqualResultsAfterAggregation() {
        var source=Seamless.Linq.Set.Of(2).Union(Seamless.Linq.Set.Of(3));
        var definition=Window.PartitionBy((int value)=>0).OrderBy(value=>value);
        var frame=WindowFrame.Rows(UnboundedPreceding,UnboundedFollowing);
        Seamless.Collections.ISet<int> set=source.SelectWindow(definition,frame,(_,window)=>window.Sum(value=>value/2));
        Assert.Equal(new[]{2},set);
        Assert.Equal(new[]{2,2},source.AsEnumerable().SelectWindow(definition,frame,(_,window)=>window.Sum(value=>value/2)));
    }

    [Fact]
    public void RangeIncludesPeersAndRowsUseStableInputOrderForTies() {
        var source=new[]{(Key:1,Value:20),(Key:1,Value:10),(Key:2,Value:40)};
        var definition=Window.PartitionBy(((int Key,int Value) row)=>0).OrderBy(row=>row.Key);
        var result=source.SelectWindow(definition,(WindowFrame.Rows(UnboundedPreceding,CurrentRow),
            WindowFrame.Range(UnboundedPreceding,CurrentRow)),(_,rows,range)=>(rows.Sum(x=>x.Value),range.Sum(x=>x.Value)));
        Assert.Equal(new[]{(20,30),(30,30),(70,70)},result);
    }

    [Fact]
    public void EmptyFramesAndOverflowHaveLinqSemantics() {
        var definition=Window.PartitionBy((int value)=>0).OrderBy(value=>0);
        var empty=new[]{1}.SelectWindow(definition,WindowFrame.Rows(Following(1),Following(2)),
            (_,window)=>(window.Sum(x=>x),window.LongCount(),window.Average(x=>(int?)x)));
        Assert.Equal((0,0L,(double?)null),Assert.Single(empty));
        var overflow=new[]{int.MaxValue,1}.SelectWindow(definition,WindowFrame.Rows(UnboundedPreceding,CurrentRow),
            (_,window)=>window.Sum(x=>x));
        Assert.Throws<OverflowException>(()=>overflow.ToArray());
    }

    private static IEnumerable<(int Id,int? Total,long Count,double? Average)> WindowTotals((string Customer,int Id,int? Amount)[] source)=>
        source.SelectWindow(Window.PartitionBy(((string Customer,int Id,int? Amount) row)=>row.Customer).OrderBy(row=>row.Id),
            (WindowFrame.Rows(UnboundedPreceding,CurrentRow),WindowFrame.Rows(Preceding(2),CurrentRow)),
            (row,all,last3)=>(row.Id,all.Sum(x=>x.Amount),all.LongCount(),last3.Average(x=>x.Amount)));

    [Seamless.FLinq.LinqIntercept(true)]
    private static (int Id,int? Total,long Count,double? Average)[] InterceptedWindowTotals((string Customer,int Id,int? Amount)[] source)=>
        source.SelectWindow(Window.PartitionBy(((string Customer,int Id,int? Amount) row)=>row.Customer).OrderBy(row=>row.Id),
            (WindowFrame.Rows(UnboundedPreceding,CurrentRow),WindowFrame.Rows(Preceding(2),CurrentRow)),
            (row,all,last3)=>(row.Id,all.Sum(x=>x.Amount),all.LongCount(),last3.Average(x=>x.Amount))).ToArray();
}
