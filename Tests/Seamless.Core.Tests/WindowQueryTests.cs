using Seamless.Linq;
using static Seamless.Linq.WindowBound;
using System.Linq;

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

    [Fact]
    public void AllAggregatesMatchTheDefinitionDirectlyAndExpanded() {
        var source=Rows(400);
        var expected=Expected(source);
        Assert.Equal(expected,Direct(source).ToArray());
        AssertQuery.MatchesSequenceWithZeroFallback(()=>Expanded(source),expected);
    }

    [Fact]
    public void MovingEmptyAndRangeFramesMatchTheDefinitionDirectlyAndExpanded() {
        var source=Rows(120);
        foreach(var(first,second) in new[]{
            (WindowFrame.Rows(Preceding(3),CurrentRow),WindowFrame.Range(CurrentRow,UnboundedFollowing)),
            (WindowFrame.Rows(Following(2),Following(4)),WindowFrame.Range(CurrentRow,CurrentRow)),
            (WindowFrame.Rows(UnboundedPreceding,Preceding(1)),WindowFrame.Rows(UnboundedPreceding,UnboundedFollowing))}) {
            var expected=ExpectedFrames(source,first,second);
            Assert.Equal(expected,DirectFrames(source,first,second).ToArray());
            AssertQuery.MatchesSequenceWithZeroFallback(()=>ExpandedFrames(source,first,second),expected);
        }
    }

    [Fact]
    public void CapturedValuesThatChangeForEachRowAreNotReused() {
        var source=new[]{1,2,3,4};
        var definition=Window.PartitionBy((int value)=>0).OrderBy(value=>value);
        var factor=0;
        var result=source.SelectWindow(definition,WindowFrame.Rows(UnboundedPreceding,CurrentRow),(row,window)=>{
            factor=row*10;
            return window.Sum(value=>value*factor);
        });
        Assert.Equal(new[]{10,60,180,400},result);
        AssertQuery.MatchesSequenceWithZeroFallback(()=>ExpandedCaptured(source),new[]{10,60,180,400});
    }

    [Fact]
    public void CumulativeAggregatesCallTheSelectorOncePerRow() {
        var source=System.Linq.Enumerable.Range(1,1000).Select(value=>new CountedRow(value)).ToArray();
        var definition=Window.PartitionBy((CountedRow row)=>0).OrderBy(row=>row.Value);
        var frame=WindowFrame.Rows(UnboundedPreceding,CurrentRow);
        _=source.SelectWindow(definition,frame,(_,window)=>window.Sum(row=>row.Read())).ToArray();
        Assert.All(source,row=>Assert.Equal(1,row.Reads));
        _=ExpandedCounted(source);
        Assert.All(source,row=>Assert.Equal(2,row.Reads));
    }

    [Fact]
    public void AggregatesThrowOnlyForTheRowsWhoseFrameFails() {
        var source=new[]{3,int.MaxValue,1,2};
        var direct=new List<int>();
        var expanded=new List<int>();
        var definition=Window.PartitionBy((int value)=>0).OrderBy(value=>value);
        var rows=source.SelectWindow(definition,WindowFrame.Rows(UnboundedPreceding,CurrentRow),(_,window)=>window.Sum(value=>value));
        Assert.Throws<OverflowException>(()=>{
            foreach(var value in rows) {
                direct.Add(value);
            }
        });
        AssertQuery.ThrowsWithZeroFallback<OverflowException>(()=>ExpandedOverflow(source,expanded));
        // 入力順で返すので、最初の 3 の行(合計 6)は返り、範囲が桁あふれする次の行で止まる。
        Assert.Equal(new[]{6},direct);
        Assert.Equal(direct,expanded);
    }

    [Fact]
    public void RankAndRowNumberIgnoreTheFrame() {
        var source=new[]{(Key:2,Id:1),(Key:1,Id:2),(Key:2,Id:3),(Key:3,Id:4)};
        var definition=Window.PartitionBy(((int Key,int Id) row)=>0).OrderBy(row=>row.Key);
        var expected=new[]{(2,2),(1,1),(2,3),(4,4)};
        Assert.Equal(expected,source.SelectWindow(definition,WindowFrame.Rows(CurrentRow,CurrentRow),(_,window)=>(window.Rank(),window.RowNumber())));
        AssertQuery.MatchesSequenceWithZeroFallback(()=>ExpandedRanks(source),expected);
    }

    [Fact]
    public void SetsAllowPeersOnlyWhenTheFrameDoesNotDependOnRowOrder() {
        var source=Seamless.Linq.Set.Of((Key:1,Value:10)).Union(Seamless.Linq.Set.Of((Key:1,Value:20))).Union(Seamless.Linq.Set.Of((Key:2,Value:40)));
        var range=WindowFrame.Range(UnboundedPreceding,CurrentRow);
        var whole=WindowFrame.Rows(UnboundedPreceding,UnboundedFollowing);
        var running=WindowFrame.Rows(UnboundedPreceding,CurrentRow);
        var expected=new[]{(10,30,70,1),(20,30,70,1),(40,70,70,3)};
        var definition=Window.PartitionBy(((int Key,int Value) row)=>0).OrderBy(row=>row.Key);
        Assert.Equal(expected.Order(),source.SelectWindow(definition,(range,whole),(row,a,b)=>(row.Value,a.Sum(x=>x.Value),b.Sum(x=>x.Value),a.Rank())).Order());
        Assert.Equal(expected.Order(),ExpandedSet(source,range,whole).Order());
        foreach(var(first,second) in new[]{(running,whole),(range,running)}) {
            Assert.Throws<InvalidOperationException>(()=>source.SelectWindow(definition,(first,second),(row,a,b)=>a.Sum(x=>x.Value)+b.Sum(x=>x.Value)).ToArray());
            Assert.Throws<InvalidOperationException>(()=>ExpandedSet(source,first,second));
        }
        Assert.Throws<InvalidOperationException>(()=>source.SelectWindow(definition,range,(_,window)=>window.RowNumber()).ToArray());
        Assert.Throws<InvalidOperationException>(()=>ExpandedSetRowNumber(source));
    }

    private static (string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name)[] Rows(int count) {
        var random=new Random(17);
        return System.Linq.Enumerable.Range(0,count).Select(id=>(
            Customer:"c"+random.Next(4),
            Id:random.Next(count/3),
            Amount:random.Next(5)==0?null:(int?)random.Next(-50,100),
            Large:(long)random.Next(1000),
            Rate:random.Next(100)/8.0,
            Price:random.Next(1000)/4m,
            Name:random.Next(7)==0?null:"n"+random.Next(30))).ToArray();
    }

    // 定義のとおりに、行ごとに区画を並べ直して範囲を切り出す。
    private static (T[] Frame,int Rank,int RowNumber) Slice<T>(T[] source,int index,Func<T,string> partition,Func<T,int> order,WindowFrame frame) {
        var ordered=source.Select((row,position)=>(row,position)).Where(item=>partition(item.row)==partition(source[index]))
            .OrderBy(item=>order(item.row)).ThenBy(item=>item.position).ToList();
        var current=ordered.FindIndex(item=>item.position==index);
        var peerStart=ordered.FindIndex(item=>order(item.row)==order(source[index]));
        var peerEnd=ordered.FindLastIndex(item=>order(item.row)==order(source[index]))+1;
        var(start,end)=Bounds(frame,current,ordered.Count,peerStart,peerEnd);
        return(ordered.Skip(start).Take(end-start).Select(item=>item.row).ToArray(),peerStart+1,current+1);
    }

    private static (int Start,int End) Bounds(WindowFrame frame,int position,int count,int peerStart,int peerEnd) {
        var method=typeof(WindowFrame).GetMethod("Bounds",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!;
        return((int,int))method.Invoke(frame,[position,count,peerStart,peerEnd])!;
    }

    private static (int?,int?,double?,long,int,int?,int?,long,double,decimal,string?,string?,int,int,int?)[] Expected(
        (string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name)[] source)=>
        source.Select((row,index)=>{
            var all=Slice(source,index,x=>x.Customer,x=>x.Id,WindowFrame.Rows(UnboundedPreceding,CurrentRow));
            var range=Slice(source,index,x=>x.Customer,x=>x.Id,WindowFrame.Range(UnboundedPreceding,CurrentRow));
            var f=all.Frame;
            return(f.Sum(x=>x.Amount),range.Frame.Sum(x=>x.Amount),f.Average(x=>x.Amount),f.LongCount(),f.Count(x=>x.Large>500),
                f.Min(x=>x.Amount),f.Max(x=>x.Amount),f.Sum(x=>x.Large),f.Average(x=>x.Rate),f.Sum(x=>x.Price),f.Min(x=>x.Name),range.Frame.Max(x=>x.Name),
                all.Rank,all.RowNumber,(int?)f.Max(x=>x.Id));
        }).ToArray();

    private static IEnumerable<(int?,int?,double?,long,int,int?,int?,long,double,decimal,string?,string?,int,int,int?)> Direct(
        (string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name)[] source)=>
        source.SelectWindow(Window.PartitionBy(((string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name) row)=>row.Customer).OrderBy(row=>row.Id),
            (WindowFrame.Rows(UnboundedPreceding,CurrentRow),WindowFrame.Range(UnboundedPreceding,CurrentRow)),
            (row,all,range)=>(all.Sum(x=>x.Amount),range.Sum(x=>x.Amount),all.Average(x=>x.Amount),all.LongCount(),all.Count(x=>x.Large>500),
                all.Min(x=>x.Amount),all.Max(x=>x.Amount),all.Sum(x=>x.Large),all.Average(x=>x.Rate),all.Sum(x=>x.Price),all.Min(x=>x.Name),range.Max(x=>x.Name),
                all.Rank(),all.RowNumber(),(int?)all.Max(x=>x.Id)));

    [Seamless.FLinq.LinqIntercept(true)]
    private static (int?,int?,double?,long,int,int?,int?,long,double,decimal,string?,string?,int,int,int?)[] Expanded(
        (string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name)[] source)=>
        source.SelectWindow(Window.PartitionBy(((string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name) row)=>row.Customer).OrderBy(row=>row.Id),
            (WindowFrame.Rows(UnboundedPreceding,CurrentRow),WindowFrame.Range(UnboundedPreceding,CurrentRow)),
            (row,all,range)=>(all.Sum(x=>x.Amount),range.Sum(x=>x.Amount),all.Average(x=>x.Amount),all.LongCount(),all.Count(x=>x.Large>500),
                all.Min(x=>x.Amount),all.Max(x=>x.Amount),all.Sum(x=>x.Large),all.Average(x=>x.Rate),all.Sum(x=>x.Price),all.Min(x=>x.Name),range.Max(x=>x.Name),
                all.Rank(),all.RowNumber(),(int?)all.Max(x=>x.Id))).ToArray();

    private static (int?,int,double?,int,float?,decimal?)[] ExpectedFrames(
        (string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name)[] source,WindowFrame first,WindowFrame second)=>
        source.Select((row,index)=>{
            var a=Slice(source,index,x=>x.Customer,x=>x.Id,first).Frame;
            var b=Slice(source,index,x=>x.Customer,x=>x.Id,second).Frame;
            return(a.Sum(x=>x.Amount),b.Count(),a.Average(x=>(long?)x.Large),b.Count(x=>x.Amount>0),a.Sum(x=>(float?)x.Rate),b.Max(x=>(decimal?)x.Price));
        }).ToArray();

    private static IEnumerable<(int?,int,double?,int,float?,decimal?)> DirectFrames(
        (string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name)[] source,WindowFrame first,WindowFrame second)=>
        source.SelectWindow(Window.PartitionBy(((string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name) row)=>row.Customer).OrderBy(row=>row.Id),
            (first,second),(_,a,b)=>(a.Sum(x=>x.Amount),b.Count(),a.Average(x=>(long?)x.Large),b.Count(x=>x.Amount>0),a.Sum(x=>(float?)x.Rate),b.Max(x=>(decimal?)x.Price)));

    [Seamless.FLinq.LinqIntercept(true)]
    private static (int?,int,double?,int,float?,decimal?)[] ExpandedFrames(
        (string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name)[] source,WindowFrame first,WindowFrame second)=>
        source.SelectWindow(Window.PartitionBy(((string Customer,int Id,int? Amount,long Large,double Rate,decimal Price,string? Name) row)=>row.Customer).OrderBy(row=>row.Id),
            (first,second),(_,a,b)=>(a.Sum(x=>x.Amount),b.Count(),a.Average(x=>(long?)x.Large),b.Count(x=>x.Amount>0),a.Sum(x=>(float?)x.Rate),b.Max(x=>(decimal?)x.Price))).ToArray();

    [Seamless.FLinq.LinqIntercept(true)]
    private static int[] ExpandedCaptured(int[] source) {
        var factor=0;
        return source.SelectWindow(Window.PartitionBy((int value)=>0).OrderBy(value=>value),WindowFrame.Rows(UnboundedPreceding,CurrentRow),(row,window)=>{
            factor=row*10;
            return window.Sum(value=>value*factor);
        }).ToArray();
    }

    [Seamless.FLinq.LinqIntercept(true)]
    private static int[] ExpandedCounted(CountedRow[] source)=>
        source.SelectWindow(Window.PartitionBy((CountedRow row)=>0).OrderBy(row=>row.Value),WindowFrame.Rows(UnboundedPreceding,CurrentRow),
            (_,window)=>window.Sum(row=>row.Read())).ToArray();

    [Seamless.FLinq.LinqIntercept(true)]
    private static int[] ExpandedOverflow(int[] source,List<int> results)=>
        source.SelectWindow(Window.PartitionBy((int value)=>0).OrderBy(value=>value),WindowFrame.Rows(UnboundedPreceding,CurrentRow),(_,window)=>{
            var sum=window.Sum(value=>value);
            results.Add(sum);
            return sum;
        }).ToArray();

    [Seamless.FLinq.LinqIntercept(true)]
    private static (int,int)[] ExpandedRanks((int Key,int Id)[] source)=>
        source.SelectWindow(Window.PartitionBy(((int Key,int Id) row)=>0).OrderBy(row=>row.Key),WindowFrame.Rows(CurrentRow,CurrentRow),
            (_,window)=>(window.Rank(),window.RowNumber())).ToArray();

    [Seamless.FLinq.LinqIntercept(true)]
    private static (int,int,int,int)[] ExpandedSet(Seamless.Collections.ISet<(int Key,int Value)> source,WindowFrame first,WindowFrame second)=>
        source.SelectWindow(Window.PartitionBy(((int Key,int Value) row)=>0).OrderBy(row=>row.Key),(first,second),
            (row,a,b)=>(row.Value,a.Sum(x=>x.Value),b.Sum(x=>x.Value),a.Rank())).ToArray();

    [Seamless.FLinq.LinqIntercept(true)]
    private static int[] ExpandedSetRowNumber(Seamless.Collections.ISet<(int Key,int Value)> source)=>
        source.SelectWindow(Window.PartitionBy(((int Key,int Value) row)=>0).OrderBy(row=>row.Key),WindowFrame.Range(UnboundedPreceding,CurrentRow),
            (_,window)=>window.RowNumber()).ToArray();

    [Fact]
    public void EveryNumberTypeAndEmptyFramesMatchTheStandardAggregatesExpanded() {
        var source=new[]{1,2,3,4,5};
        var definition=Window.PartitionBy((int value)=>0).OrderBy(value=>value);
        var frame=WindowFrame.Rows(UnboundedPreceding,CurrentRow);
        var expected=source.Select((_,index)=>{
            var f=source.Take(index+1).ToArray();
            return(f.Sum(x=>x/3f),f.Average(x=>x/3f),f.Average(x=>(float?)x),f.Sum(x=>(double?)x),f.Average(x=>(decimal?)x),f.Sum(x=>(long?)x),f.Average(x=>(long)x),
                f.Average(x=>x/7m),f.LongCount(x=>x>2),f.Max(x=>x.ToString()));
        }).ToArray();
        Assert.Equal(expected,source.SelectWindow(definition,frame,(_,w)=>(w.Sum(x=>x/3f),w.Average(x=>x/3f),w.Average(x=>(float?)x),w.Sum(x=>(double?)x),
            w.Average(x=>(decimal?)x),w.Sum(x=>(long?)x),w.Average(x=>(long)x),w.Average(x=>x/7m),w.LongCount(x=>x>2),w.Max(x=>x.ToString()))));
        AssertQuery.MatchesSequenceWithZeroFallback(()=>ExpandedNumberTypes(source),expected);
        var empty=WindowFrame.Rows(Following(9),Following(9));
        Assert.Throws<InvalidOperationException>(()=>source.SelectWindow(definition,empty,(_,w)=>w.Average(x=>x)).ToArray());
        Assert.Throws<InvalidOperationException>(()=>source.SelectWindow(definition,empty,(_,w)=>w.Min(x=>x)).ToArray());
        AssertQuery.ThrowsWithZeroFallback<InvalidOperationException>(()=>ExpandedEmptyAverage(source,empty));
        AssertQuery.ThrowsWithZeroFallback<InvalidOperationException>(()=>ExpandedEmptyMin(source,empty));
    }

    [Seamless.FLinq.LinqIntercept(true)]
    private static (float,float,float?,double?,decimal?,long?,double,decimal,long,string?)[] ExpandedNumberTypes(int[] source)=>
        source.SelectWindow(Window.PartitionBy((int value)=>0).OrderBy(value=>value),WindowFrame.Rows(UnboundedPreceding,CurrentRow),
            (_,w)=>(w.Sum(x=>x/3f),w.Average(x=>x/3f),w.Average(x=>(float?)x),w.Sum(x=>(double?)x),
                w.Average(x=>(decimal?)x),w.Sum(x=>(long?)x),w.Average(x=>(long)x),w.Average(x=>x/7m),w.LongCount(x=>x>2),w.Max(x=>x.ToString()))).ToArray();

    [Seamless.FLinq.LinqIntercept(true)]
    private static double[] ExpandedEmptyAverage(int[] source,WindowFrame frame)=>
        source.SelectWindow(Window.PartitionBy((int value)=>0).OrderBy(value=>value),frame,(_,w)=>w.Average(x=>x)).ToArray();

    [Seamless.FLinq.LinqIntercept(true)]
    private static int[] ExpandedEmptyMin(int[] source,WindowFrame frame)=>
        source.SelectWindow(Window.PartitionBy((int value)=>0).OrderBy(value=>value),frame,(_,w)=>w.Min(x=>x)).ToArray();

    internal sealed class CountedRow(int value) {
        internal readonly int Value=value;
        internal int Reads;
        public int Read() {
            this.Reads++;
            return this.Value;
        }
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
