using System.Runtime.InteropServices;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using File=global::Seamless.Collections.Partitioned.MappedIndexFile;
/// <summary>メモリマップした索引の置き場。</summary>
[Trait("Category","Unit")]
public class MappedIndexFile{
    [Fact]public void PlacesDoNotOverlapAndStartEmpty(){
        using var store=CommonStore.CreateTemporary(new(){MemoryBytes=1L<<20,DiskBytes=1L<<26});
        using var file=new File(store.GetComponentDirectory("index"),store.Budget.ReserveTemporaryStorage(0));
        var random=new Random(7);
        var places=new List<(nint Place,int Count,long Mark)>();
        for(var turn=1L;turn<=4_000;turn++){
            if(places.Count<40||random.Next(2)==0&&places.Count<120){
                var count=16<<random.Next(12);
                var place=file.Allocate(count*8L);
                Assert.Equal(0,place%64);
                Assert.True(Holds(place,count,0));
                Fill(place,count,turn);
                places.Add((place,count,turn));
            }else{
                var at=random.Next(places.Count);
                var (place,count,mark)=places[at];
                Assert.True(Holds(place,count,mark));
                file.Free(place,count*8L);
                places.RemoveAt(at);
            }
        }
        foreach(var (place,count,mark) in places){
            Assert.True(Holds(place,count,mark));
        }
    }
    [Fact]public void DiskLimitLeavesFileUsable(){
        using var store=CommonStore.CreateTemporary(new(){MemoryBytes=1L<<20,DiskBytes=1L<<19});
        using var file=new File(store.GetComponentDirectory("index"),store.Budget.ReserveTemporaryStorage(0));
        var first=file.Allocate(1L<<18);
        Fill(first,1<<15,1);
        Assert.Throws<ResourceLimitException>(()=>{file.Allocate(1L<<19);});
        Assert.Equal(1L<<18,store.Budget.TemporaryStorageBytes);
        Fill(file.Allocate(1L<<18),1<<15,2);
        Assert.True(Holds(first,1<<15,1));
    }
    private static void Fill(nint place,int count,long mark){
        var values=new long[count];
        Array.Fill(values,mark);
        Marshal.Copy(values,0,place,count);
    }
    private static bool Holds(nint place,int count,long mark){
        var values=new long[count];
        Marshal.Copy(place,values,0,count);
        return !values.ContainsAnyExcept(mark);
    }
}
