using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>書き出した形のままのキーで引く。</summary>
[Trait("Category","Unit")]
public class KeyBytes{
    [Fact]public void ReusingTheHeaderPreservesAllHashBits(){
        var random=new Random(42);
        var sample=new byte[128];
        for(var length=32;length<=sample.Length;length++){
            random.NextBytes(sample);
            var key=sample.AsSpan(0,length);
            var prefix=RowBytes.FoldHeader(key);
            for(var repeat=0;repeat<8;repeat++){
                random.NextBytes(key[32..]);
                Assert.Equal(RowBytes.Hash(key),RowBytes.HashAfterHeader(key,prefix));
            }
        }
    }
    private readonly record struct Gapped(long A,byte B,int C);
    private static CommonStore Create()=>CommonStore.CreateTemporary(new(){MemoryBytes=2L<<20,DiskBytes=1L<<30});
    /// <summary>値のキーで引いたときと、同じ結果になる。溢れた行も含む。</summary>
    [Fact]public void FixedKeys(){
        Same<int,long>(static i=>i*31,static i=>i);
        Same<int,string>(static i=>i*31,static i=>"value"+i);
    }
    [Fact]public void TextKeys(){
        Same<string?,long>(static i=>i==0?null:"key"+i,static i=>i);
        Same<string?,string>(static i=>i==0?null:"キー"+i,static i=>"value"+i);
    }
    /// <summary>メモリの形と、書き出した形が違うキー。</summary>
    [Fact]public void ConvertedKeys(){
        Same<DateTimeOffset,long>(static i=>DateTimeOffset.UnixEpoch.AddSeconds(i),static i=>i);
        Same<(byte,DateTimeOffset),string>(static i=>((byte)i,DateTimeOffset.UnixEpoch.AddSeconds(i)),static i=>"value"+i);
    }
    private static void Same<TKey,TValue>(Func<int,TKey> keyOf,Func<int,TValue> valueOf){
        const int Rows=60_000;
        // 別々に作った表はメモリを譲り合わないので、上限は表ごとに持つ
        using var store=Create();
        using var keyStore=Create();
        using var data=store.CreatePartitioned<TKey,TValue>();
        using var other=keyStore.CreatePartitionedHashSet<TKey>();
        using var target=data.Create();
        using var keys=other.Create();
        for(var i=0;i<Rows;i++){
            target.Add(keyOf(i),valueOf(i));
        }
        Assert.NotEmpty(Directory.EnumerateFiles(store.DirectoryPath!,"spill-*",SearchOption.AllDirectories));
        for(var i=0;i<Rows*2;i+=3){
            var key=keyOf(i);
            var bytes=KeyBytes<TKey>.FromSerialized(SavedForm<TKey>.EncodeKey(ref key).ToArray());
            Assert.Equal(i<Rows,target.ContainsKeyBytes(bytes));
            Assert.Equal(i<Rows,target.TryGetValueByKeyBytes(bytes,out var value));
            if(i<Rows){
                Assert.Equal(valueOf(i),value);
            }else{
            }
            Assert.False(keys.ContainsKeyBytes(bytes));
            Assert.True(keys.AddKeyBytes(bytes));
            Assert.False(keys.AddKeyBytes(bytes));
            Assert.True(keys.Contains(keyOf(i)));
        }
        Assert.Equal(Rows*2/3,keys.Count);
        var left=new System.Collections.Generic.HashSet<TKey>();
        for(var i=0;i<Rows*2;i+=3){
            left.Add(keyOf(i));
        }
        foreach(var key in keys){
            Assert.True(left.Remove(key));
        }
        Assert.Empty(left);
    }
    /// <summary>列のすき間に何が入っていても、同じキーとして引ける。</summary>
    [Fact]public void GapsAreIgnored(){
        Run<long>(1);
        Run<string>("one");
        static void Run<TValue>(TValue value){
            using var store=Create();
            using var data=store.CreatePartitioned<Gapped,TValue>();
            using var target=data.Create();
            var key=new Gapped(1,2,3);
            target.Add(key,value);
            var bytes=new byte[Unsafe.SizeOf<Gapped>()];
            for(var fill=0;fill<256;fill+=85){
                bytes.AsSpan().Fill((byte)fill);
                for(var i=0;i<bytes.Length;i++){
                    // 変えてもキーが同じままなら、すき間
                    var before=(byte)MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref key,1))[i];
                    var clean=new byte[bytes.Length];
                    MemoryMarshal.Write(clean,in key);
                    clean[i]=(byte)~before;
                    if(MemoryMarshal.Read<Gapped>(clean)!=key){
                        bytes[i]=before;
                    }else{
                    }
                }
                Assert.Equal(key,MemoryMarshal.Read<Gapped>(bytes));
                Assert.True(target.ContainsKeyBytes(KeyBytes<Gapped>.FromSerialized(bytes)));
            }
        }
    }
    [Fact]public void WrongBytesAreRefused(){
        Assert.Throws<ArgumentException>(static ()=>KeyBytes<int>.FromSerialized(new byte[3]));
        Assert.Throws<ArgumentException>(static ()=>KeyBytes<DateTimeOffset>.FromSerialized(new byte[15]));
        Assert.Throws<ArgumentException>(static ()=>KeyBytes<string>.FromSerialized(default));
        using var store=Create();
        using var data=store.CreatePartitioned<string,int>();
        using var target=data.Create();
        Assert.Throws<ArgumentException>(()=>target.ContainsKeyBytes(new KeyBytes<string>()));
    }
}
