using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
using Placement=global::Seamless.Collections.Partitioned.IndexPlacement;
/// <summary>索引の置き場所。最初からファイルに置く方法と、メモリが足りなくなってから移す方法。</summary>
[Trait("Category","Unit")]
public class IndexPlacement{
    private const int Rows=300_000;
    private static CommonStore Create(long memory,long disk=1L<<30)=>CommonStore.CreateTemporary(new(){MemoryBytes=memory,DiskBytes=disk});
    /// <summary>索引が上限に入らない件数でも、ファイルに置けば続けられる。</summary>
    [Fact]public void IndexLargerThanMemory(){
        Assert.Throws<ResourceLimitException>(()=>Run(Placement.Memory));
        // 64区画の索引は、どれも8,192枠の64 KB
        Assert.Equal(64L<<16,Run(Placement.Mapped));
        // 上限の半分までは、メモリに残す
        Assert.InRange(Run(Placement.MoveWhenFull),(64L<<16)-(1L<<20),(64L<<16)-1);
        static long Run(Placement placement){
            using var store=Create(2L<<20);
            using var data=store.CreatePartitioned<long,long>(index:placement);
            using var target=data.Create();
            for(var i=0L;i<Rows;i++){
                target.Add(i,~i);
            }
            for(var i=0L;i<Rows;i+=7){
                Assert.Equal(~i,target[i]);
                Assert.False(target.ContainsKey(i+Rows));
            }
            Assert.True(store.Budget.PeakMemoryBytes<=2L<<20);
            return data.MappedIndexBytes;
        }
    }
    /// <summary>メモリに収まる間は、ファイルを1つも作らない。足りなくなっても、全部は移さない。</summary>
    [Fact]public void MovesOnlyWhatDoesNotFit(){
        using var store=Create(5L<<20);
        using var data=store.CreatePartitionedHashSet<long>(index:Placement.MoveWhenFull);
        using var target=data.Create();
        for(var i=0L;i<50_000;i++){
            Assert.True(target.Add(i));
        }
        Assert.Equal(0,data.MappedIndexBytes);
        Assert.Empty(Directory.EnumerateFiles(store.DirectoryPath!,"index-*",SearchOption.AllDirectories));
        for(var i=50_000L;i<Rows;i++){
            Assert.True(target.Add(i));
        }
        Assert.InRange(data.MappedIndexBytes,1,(64L<<16)-1);
        Assert.NotEmpty(Directory.EnumerateFiles(store.DirectoryPath!,"index-*",SearchOption.AllDirectories));
        for(var i=0L;i<Rows;i++){
            Assert.False(target.Add(i));
        }
    }
    /// <summary>件数の見込みを渡して、索引を先に作るとき。</summary>
    [Theory,InlineData(Placement.Mapped),InlineData(Placement.MoveWhenFull)]public void ExpectedCount(Placement placement){
        using var store=Create(2L<<20);
        using var data=store.CreatePartitionedHashSet<long>(Rows,index:placement);
        using var target=data.Create();
        for(var i=0L;i<Rows;i++){
            Assert.True(target.Add(i));
        }
        for(var i=0L;i<Rows;i++){
            Assert.True(target.Contains(i));
        }
    }
    /// <summary>ディスクの上限に達したら例外になり、入った分はそのまま読める。</summary>
    [Theory,InlineData(Placement.Mapped),InlineData(Placement.MoveWhenFull)]public void StopsAtDiskLimit(Placement placement){
        using var store=Create(2L<<20,3L<<20);
        using var data=store.CreatePartitionedHashSet<long>(index:placement);
        using var target=data.Create();
        var count=0L;
        Assert.Throws<ResourceLimitException>(()=>{
            for(;count<Rows*10;count++){
                target.Add(count);
            }
        });
        Assert.Equal(count,target.Count);
        var left=new System.Collections.Generic.HashSet<long>();
        for(var i=0L;i<count;i++){
            left.Add(i);
        }
        foreach(var item in target){
            Assert.True(left.Remove(item));
        }
        Assert.Empty(left);
    }
    /// <summary>全件を消すと索引の場所は空き、入れ直しても使う量は増えない。破棄するとファイルは残らない。</summary>
    [Theory,InlineData(Placement.Mapped),InlineData(Placement.MoveWhenFull)]public void ClearReusesFile(Placement placement){
        using var store=Create(2L<<20);
        var data=store.CreatePartitionedHashSet<long>(index:placement);
        var target=data.Create();
        long first=0;
        for(var turn=0;turn<6;turn++){
            for(var i=0L;i<Rows;i++){
                Assert.True(target.Add(i*4+turn));
            }
            // 2回目までは、返された場所の大きさがまだそろわない
            if(turn<2){
                first=store.Budget.TemporaryStorageBytes;
            }else{
                Assert.InRange(store.Budget.TemporaryStorageBytes,1,first*5/4);
            }
            target.Clear();
            Assert.Equal(0,data.MappedIndexBytes);
        }
        target.Dispose();
        data.Dispose();
        Assert.Equal(0,store.Budget.MemoryBytes);
        Assert.Equal(0,store.Budget.TemporaryStorageBytes);
        Assert.Empty(Directory.EnumerateFiles(store.DirectoryPath!,"index-*",SearchOption.AllDirectories));
    }
    /// <summary>置けない組み合わせは、作るときに断る。</summary>
    [Fact]public void UnsupportedStoresAreRefused(){
        using var memory=CommonStore.CreateMemory();
        Assert.Throws<NotSupportedException>(()=>memory.CreatePartitionedHashSet<int>(index:Placement.Mapped));
        Assert.Throws<NotSupportedException>(()=>memory.CreatePartitionedHashSet<int>(index:Placement.MoveWhenFull));
        using var store=Create(2L<<20);
        Assert.Throws<ArgumentOutOfRangeException>(()=>store.CreatePartitionedHashSet<int>(index:(Placement)9));
    }
}
