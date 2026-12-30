using Seamless.Collections.Iteration;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>専用の全件読み。列挙と同じ行を渡し、分けて読むときも、始めた時点の内容になることを確かめる。</summary>
public partial class Iterate{
    [MemoryPack.MemoryPackable]public readonly partial record struct KeyedRow(int Key,int Value):global::Seamless.Collections.IRecord<int>;
    private const int Rows=30_000;
    private struct Sum:IParallelStrategy<Sum,KeyValuePair<int,string>>{
        public long Count;
        public long Keys;
        public long Length;
        public static bool Invoke(ref Sum self,KeyValuePair<int,string> item){
            self.Count++;
            self.Keys+=item.Key;
            self.Length+=item.Value.Length;
            return true;
        }
        public static Sum CreatePartial(in Sum seed)=>default;
        public static void Merge(ref Sum result,in Sum partial){
            result.Count+=partial.Count;
            result.Keys+=partial.Keys;
            result.Length+=partial.Length;
        }
    }
    private struct First:IStrategy<First,KeyValuePair<int,string>>{
        public int Count;
        public static bool Invoke(ref First self,KeyValuePair<int,string> item){
            self.Count++;
            return self.Count<10;
        }
    }
    [Fact]
    public void QueriesOverTheSetsGiveTheSameResults(){
        using var store=Create(1L<<28);
        using var wholeData=store.CreatePartitionedHashSet<int>("whole");
        using var keyedData=store.CreatePartitionedSet<int,KeyedRow>("keyed");
        using var whole=wholeData.Create();
        using var keyed=keyedData.Create();
        var numbers=Enumerable.Range(0,1000).ToArray();
        foreach(var i in numbers){
            whole.Add(i);
            keyed.Add(new(i,i*3));
        }
        CheckQueries(numbers,whole,keyed);
    }
    /// <summary>生成器は、呼び出されるメソッドの中の問い合わせを展開する。</summary>
    private static void CheckQueries(int[] numbers,HashSet<int> whole,Set<int,KeyedRow> keyed){
        Assert.Equal(numbers.Where(x=>x%3==0).Sum(),whole.Where(x=>x%3==0).Sum());
        Assert.Equal(numbers.Count(x=>x>500),whole.Count(x=>x>500));
        var list=whole.Select(x=>x).ToList();
        Assert.Contains(999,list);
        Assert.True(whole.TryGetNonEnumeratedCount(out var count));
        Assert.Equal(1000,count);
        Assert.Equal(numbers.Sum(x=>x*3L),keyed.Sum(x=>(long)x.Value));
        Assert.Equal(10,keyed.Where(x=>x.Value<30).ToArray().Length);
        Assert.True(keyed.Any(x=>x.Key==999));
    }
    private static string ValueOf(int key)=>new('x',key%97+1);
    private static Sum Expected(){
        Sum expected=default;
        for(var i=0;i<Rows;i++){
            Sum.Invoke(ref expected,new(i,ValueOf(i)));
        }
        return expected;
    }
    private static CommonStore Create(long memory)=>CommonStore.CreateTemporary(new(){MemoryBytes=memory,DiskBytes=1L<<30});
    private static void Check<TLock>(long memory) where TLock:struct,ILockStrategy{
        using var store=Create(memory);
        using var data=store.CreatePartitioned<int,string,TLock>("table");
        using(var write=data.BeginWrite()){
            for(var i=0;i<Rows;i++){
                write.Add(i,ValueOf(i));
            }
        }
        var expected=Expected();
        Sum snapshot=default;
        data.Iterate(ref snapshot);
        Assert.Equal(expected,snapshot);
        foreach(var workers in new[]{0,1,3,200}){
            Sum parallel=default;
            data.IterateParallel(ref parallel,workers);
            Assert.Equal(expected,parallel);
        }
        First first=default;
        data.Iterate(ref first);
        Assert.Equal(10,first.Count);
        using(var read=data.BeginRead()){
            Sum inside=default;
            read.Iterate(ref inside);
            Assert.Equal(expected,inside);
            First stopped=default;
            read.Iterate(ref stopped);
            Assert.Equal(10,stopped.Count);
        }
        // 打ち切った後も、表を続けて使える
        using(var write=data.BeginExclusive()){
            write.Add(Rows,"");
            Assert.Equal(Rows+1,write.Count);
        }
    }
    [Theory][InlineData(1L<<28)][InlineData(5L<<19)]
    public void RangeLockedTablesGiveEveryRow(long memory)=>Check<RangeLock>(memory);
    [Theory][InlineData(1L<<28)][InlineData(5L<<19)]
    public void TableLockedTablesGiveEveryRow(long memory)=>Check<TableLock>(memory);
    [Theory][InlineData(1L<<28)][InlineData(5L<<19)]
    public async Task ParallelReadsSeeOneMomentWhileOthersWrite(long memory){
        using var store=Create(memory);
        using var data=store.CreatePartitioned<int,string,RangeLock>("table");
        using(var write=data.BeginWrite()){
            for(var i=0;i<Rows;i++){
                write.Add(i,ValueOf(i));
            }
        }
        var expected=Expected();
        using var stop=new CancellationTokenSource();
        var writer=Task.Run(()=>{
            var random=new Random(1);
            // 1回の使用区間で、キーを1つ抜いて同じ行を別のキーに足す。どの時点でも件数と長さの合計は変わらない。
            var keys=Enumerable.Range(0,Rows).ToArray();
            var next=Rows;
            while(!stop.IsCancellationRequested){
                var at=random.Next(Rows);
                using var write=data.BeginExclusive();
                Assert.True(write.Remove(keys[at],out var value));
                write.Add(next,value);
                keys[at]=next++;
            }
        });
        for(var turn=0;turn<20;turn++){
            Sum parallel=default;
            data.IterateParallel(ref parallel,4);
            Assert.Equal(expected.Count,parallel.Count);
            Assert.Equal(expected.Length,parallel.Length);
        }
        stop.Cancel();
        await writer;
    }
}
