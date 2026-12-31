using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
using Placement=global::Seamless.Collections.Partitioned.IndexPlacement;
/// <summary>行を消した後に、索引が小さくなること。縮めた後も、残した行だけが見えること。</summary>
[Trait("Category","Unit")]
public class IndexShrink{
    private const int Rows=300_000;
    private const int Left=1_000;
    // 64区画の索引は、どれも8,192枠の64 KB
    private const long FullIndex=64L<<16;
    private static CommonStore Create(long memory=1L<<28)=>CommonStore.CreateTemporary(new(){MemoryBytes=memory,DiskBytes=1L<<30});
    private static bool IsLeft(long key)=>key%(Rows/Left)==0;
    /// <summary>メモリの索引は、返した分だけ使う量が減る。全部消したら、ほとんど残らない。</summary>
    [Fact]public void MemoryIsReturned(){
        using var store=Create();
        using var data=store.CreatePartitionedHashSet<long>();
        using var target=data.Create();
        for(var turn=0;turn<3;turn++){
            for(var i=0L;i<Rows;i++){
                target.Add(i);
            }
            Assert.True(store.Budget.MemoryBytes>FullIndex);
            for(var i=0L;i<Rows;i++){
                Assert.Equal(!IsLeft(i),!IsLeft(i)&&target.Remove(i));
            }
            // 詰め直しは区画ごとに64 KBまで待つので、行の塊は残ってよい。索引の分は残らない
            Assert.InRange(store.Budget.MemoryBytes,1,64L*(3L<<16)-FullIndex);
            for(var i=0L;i<Rows;i++){
                Assert.Equal(IsLeft(i),target.Contains(i));
            }
            Assert.Equal(Left,target.Count);
            Assert.Equal(Left,target.LongCount());
            for(var i=0L;i<Rows;i++){
                target.Remove(i);
            }
            Assert.Equal(0,target.Count);
            Assert.InRange(store.Budget.MemoryBytes,0,1L<<20);
        }
    }
    /// <summary>ファイルに置いた索引も小さくなる。行がメモリから溢れていても、残した行は変わらない。</summary>
    [Theory,InlineData(Placement.Mapped),InlineData(Placement.MoveWhenFull)]public void FileIndexShrinks(Placement placement){
        using var store=Create(2L<<20);
        using var data=store.CreatePartitioned<long,long>(index:placement);
        using var target=data.Create();
        for(var i=0L;i<Rows;i++){
            target.Add(i,~i);
        }
        var full=data.MappedIndexBytes;
        Assert.True(full>FullIndex/2);
        for(var i=0L;i<Rows;i++){
            if(!IsLeft(i)){
                Assert.True(target.Remove(i));
            }else{
            }
        }
        // 1区画は15行ほどで、128枠なら16行から縮めなくてよい。途中で移した索引は、メモリへ戻る物もある
        Assert.InRange(data.MappedIndexBytes,0,64L*128*8);
        for(var i=0L;i<Rows;i++){
            Assert.Equal(IsLeft(i),target.TryGetValue(i,out var value));
            if(IsLeft(i)){
                Assert.Equal(~i,value);
            }else{
            }
        }
        for(var i=0L;i<Rows;i++){
            target[i]=i;
        }
        Assert.Equal(Rows,target.Count);
        for(var i=0L;i<Rows;i+=11){
            Assert.Equal(i,target[i]);
        }
        Assert.True(store.Budget.PeakMemoryBytes<=2L<<20);
    }
    /// <summary>列挙が開いている間に消しても、列挙は開いた時点の行を返す。閉じた後に縮む。</summary>
    [Fact]public void ShrinksAfterEnumerationCloses(){
        using var store=Create();
        using var data=store.CreatePartitionedHashSet<long>(index:Placement.Mapped);
        using var target=data.Create();
        for(var i=0L;i<Rows;i++){
            target.Add(i);
        }
        var seen=new global::System.Collections.Generic.HashSet<long>();
        using(var reader=((IEnumerable<long>)target).GetEnumerator()){
            for(var i=0;i<Rows/2;i++){
                Assert.True(reader.MoveNext());
                Assert.True(seen.Add(reader.Current));
            }
            for(var i=0L;i<Rows;i++){
                target.Remove(i);
            }
            Assert.Equal(FullIndex,data.MappedIndexBytes);
            while(reader.MoveNext()){
                Assert.True(seen.Add(reader.Current));
            }
        }
        Assert.Equal(Rows,seen.Count);
        Assert.Equal(0,data.MappedIndexBytes);
        Assert.Empty(target);
        Assert.True(target.Add(1));
        Assert.True(target.Contains(1));
    }
    /// <summary>件数の見込みを渡して作った索引は、行が少なくても縮めない。</summary>
    [Fact]public void ExpectedCountIsKept(){
        using var store=Create();
        using var data=store.CreatePartitionedHashSet<long>(Rows,index:Placement.Mapped);
        using var target=data.Create();
        var first=data.MappedIndexBytes;
        for(var i=0L;i<Left;i++){
            target.Add(i);
        }
        for(var i=0L;i<Left;i++){
            Assert.True(target.Remove(i));
        }
        Assert.Equal(first,data.MappedIndexBytes);
    }
    /// <summary>複数のスレッドが、別々のキーを消しながら、残す行を引き続ける。</summary>
    [Fact]public void TableLock()=>Shared<TableLock>();
    /// <inheritdoc cref="TableLock"/>
    [Fact]public void RangeLock()=>Shared<RangeLock>();
    private static void Shared<TLock>() where TLock:struct,ILockStrategy{
        const int threads=4;
        using var store=Create();
        using var data=store.CreatePartitionedHashSet<long,TLock>("table");
        for(var turn=0;turn<3;turn++){
            Run(thread=>{
                for(var i=(long)thread;i<Rows;){
                    using var write=data.BeginWrite();
                    for(var n=0;n<500&&i<Rows;n++,i+=threads){
                        Assert.True(write.Add(i));
                    }
                }
            });
            var full=store.Budget.MemoryBytes;
            Run(thread=>{
                for(var i=(long)thread;i<Rows;){
                    using(var write=data.BeginWrite()){
                        for(var n=0;n<500&&i<Rows;n++,i+=threads){
                            Assert.Equal(!IsLeft(i),!IsLeft(i)&&write.Remove(i));
                        }
                    }
                    using var read=data.BeginRead();
                    for(var kept=(long)thread*(Rows/Left);kept<Rows;kept+=Rows/Left*97L){
                        Assert.True(read.Contains(kept));
                    }
                }
            });
            using(var read=data.BeginRead()){
                Assert.Equal(Left,read.Count);
                for(var i=0L;i<Rows;i++){
                    Assert.Equal(IsLeft(i),read.Contains(i));
                }
            }
            Assert.InRange(store.Budget.MemoryBytes,1,full-FullIndex*3/4);
            Run(thread=>{
                using var write=data.BeginWrite();
                for(var i=(long)thread;i<Rows;i+=threads){
                    write.Remove(i);
                }
            });
            using var last=data.BeginRead();
            Assert.Equal(0,last.Count);
        }
        static void Run(Action<int> body){
            var tasks=new Task[threads];
            for(var i=0;i<threads;i++){
                var thread=i;
                tasks[i]=Task.Factory.StartNew(()=>body(thread),TaskCreationOptions.LongRunning);
            }
            Task.WaitAll(tasks);
        }
    }
}
