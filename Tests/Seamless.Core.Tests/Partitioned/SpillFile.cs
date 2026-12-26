using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using File=global::Seamless.Collections.Partitioned.SpillFile;
/// <summary>溢れた塊のファイル。読んでいる人がいる間は、不要になった場所を使い回さない。</summary>
public class SpillFile{
    [Fact]public void HeldPlaceIsNotReused(){
        using var store=CommonStore.CreateTemporary(new(){MemoryBytes=1L<<20,DiskBytes=1L<<20});
        using var file=new File(store.GetComponentDirectory("spill"),store.Budget.ReserveTemporaryStorage(0));
        var data=new byte[64];
        var first=Write(1);
        file.Hold(first);
        file.Hold(first);
        file.Free(first,64);
        var second=Write(2);
        Assert.NotEqual(first,second);
        file.Release(first);
        var third=Write(3);
        Assert.NotEqual(first,third);
        Assert.Equal(1,Read(first));
        file.Release(first);
        Assert.Equal(first,Write(4));
        Assert.Equal(4,Read(first));
        // 読み終わる前に不要にならなければ、読み終わっても使い回さない
        file.Hold(second);
        file.Release(second);
        Assert.NotEqual(second,Write(5));
        Assert.Equal(2,Read(second));
        long Write(byte value){
            data.AsSpan().Fill(value);
            return file.Write(data,64);
        }
        byte Read(long at){
            file.Read(data,at);
            return data[63];
        }
    }
}
