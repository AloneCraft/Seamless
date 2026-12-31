using System.Runtime.CompilerServices;
using MemoryPack;
using Seamless.Collections.Partitioned;
using Seamless.Database;
using Seamless.Execution;
using Seamless.TestKit;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
/// <summary>コレクションの使い方の決まり。保存先の作りに関係なく守る。</summary>
public partial class CollectionContract{
    private static readonly StoreLimits Limits=new(){MemoryBytes=64L<<20,DiskBytes=1L<<30};
    private readonly record struct Pair(int Key,int Value):global::Seamless.Collections.IRecord<int>;
    /// <summary>行の集合どうしの演算は、キーで比べる。同じキーで中身が違う行は、まとめられない。</summary>
    [Fact,Trait("Category","Unit")]public void SetResults(){
        using var store=CommonStore.CreateTemporary(Limits);
        using var data=store.CreatePartitionedSet<int,Pair>();
        using var set=data.Create();
        using var otherData=store.CreatePartitionedSet<int,Pair>();
        using var other=otherData.Create();
        using var keyData=store.CreatePartitionedHashSet<int>();
        using var keys=keyData.Create();
        foreach(var row in new Pair[]{new(1,10),new(2,20)}){set.Add(row);}
        foreach(var row in new Pair[]{new(2,99),new(3,30)}){other.Add(row);}
        keys.UnionWith([2,3]);
        Assert.Equal(2,Assert.Throws<PrimaryKeyViolationException>(()=>set.Union(other)).Key);
        Assert.Equal(2,Assert.Throws<PrimaryKeyViolationException>(()=>set.Add(new(2,99))).Key);
        using(var result=set.Intersect(other)){Assert.Equal([new(2,20)],result);}
        using(var result=set.Except(other)){Assert.Equal([new(1,10)],result);}
        using(var result=set.SymmetricExcept(other)){Assert.Equal([new(1,10),new(3,30)],result.OrderBy(static row=>row.Key));}
        using(var result=set.Union(keys)){Assert.Equal([1,2,3],result.Order());}
        using(var result=set.Intersect(keys)){Assert.Equal([2],result);}
        using(var result=set.Except(keys)){Assert.Equal([1],result);}
        using(var result=set.SymmetricExcept(keys)){Assert.Equal([1,3],result.Order());}
        Assert.Equal([new(1,10),new(2,20)],set.OrderBy(static row=>row.Key));
        Assert.Equal([new(2,99),new(3,30)],other.OrderBy(static row=>row.Key));
    }
    [Fact,Trait("Category","Unit")]public void CopyAndReadOnlyViews(){
        using var store=CommonStore.CreateTemporary(Limits);
        using var data=store.CreatePartitioned<int,string>();
        using var rows=data.Create();
        for(var i=0;i<3;i++){
            rows.Add(i,"v"+i);
        }
        var array=new KeyValuePair<int,string>[5];
        rows.CopyTo(array,1);
        Assert.Null(array[0].Value);
        Assert.Null(array[4].Value);
        Assert.Equal(["v0","v1","v2"],array[1..4].Select(static row=>row.Value).Order());
        Assert.Throws<ArgumentNullException>(()=>rows.CopyTo(null!,0));
        Assert.Throws<ArgumentOutOfRangeException>(()=>rows.CopyTo(array,-1));
        Assert.Throws<ArgumentException>(()=>rows.CopyTo(array,3));
        using var reader=rows.GetEnumerator();
        while(reader.MoveNext()){}
        // 終わりまで読んだ後は、何度呼んでも終わりのまま
        Assert.False(reader.MoveNext());
        Assert.False(reader.MoveNext());
    }
    /// <summary>まとめて足す途中でメモリの上限に達しても、前からあった要素と件数が残る。</summary>
    [Theory,InlineData(false),InlineData(true),Trait("Category","Unit")]public void FullStoreKeepsElements(bool symmetric){
        using var store=CommonStore.CreateMemory(new(){MemoryBytes=6L<<20});
        using var data=store.CreatePartitionedHashSet<long>();
        using var set=data.Create();
        for(long i=0;i<500;i++){
            set.Add(i);
        }
        using var otherStore=CommonStore.CreateMemory();
        using var otherData=otherStore.CreatePartitionedHashSet<long>();
        using var other=otherData.Create();
        for(long i=1_000_000;i<2_000_000;i++){
            other.Add(i);
        }
        Assert.Throws<ResourceLimitException>(()=>{
            if(symmetric){
                set.SymmetricExceptWith(other);
            }else{
                set.UnionWith(other);
            }
        });
        for(long i=0;i<500;i++){
            Assert.True(set.Contains(i));
        }
        Assert.Equal(set.AsEnumerable().LongCount(),set.GetLongCount());
        Assert.True(store.Budget.MemoryBytes<=store.Budget.MemoryLimitBytes);
    }
    /// <summary>Windows の260文字の上限の手前、境目、超えた長さの場所でも、保存、全削除、開き直しができる。</summary>
    [Fact,Trait("Category","Integration")]public void LongPath(){
        foreach(var length in new[]{240,249,250,262,320}){
            var root=TestPath.Directory(typeof(CollectionContract),Guid.NewGuid().ToString("N"));
            try{
                var directory=root;
                var target=length-Path.Combine("data","long","rows-0000000000000001.dat").Length-1;
                while(target-directory.Length>1){
                    directory=Path.Combine(directory,new string('d',Math.Min(100,target-directory.Length-1)));
                }
                using(var store=CommonStore.Open(directory)){
                    using var data=store.CreatePartitioned<int,string>("long");
                    using var rows=data.Create();
                    rows.Add(1,"消える");
                    store.Save();
                    rows.Clear();
                    for(var i=0;i<1000;i++){
                        rows.Add(i,"v"+i);
                    }
                    store.Save();
                }
                using(var store=CommonStore.Open(directory)){
                    using var data=store.CreatePartitioned<int,string>("long");
                    using var rows=data.Create();
                    Assert.Equal(1000,rows.Count);
                    Assert.Equal("v1",rows[1]);
                }
            }finally{
                Directory.Delete(root,true);
            }
        }
    }
    [InlineArray(3),MemoryPackable]public partial struct Names{public string First;}
    [InlineArray(3)]public struct Numbers{public int First;}
    [MemoryPackable]public readonly partial record struct HasNames(int Key,List<Names> Values):global::Seamless.Collections.IRecord<int>;
    [MemoryPackable]public readonly partial record struct SkipsNames([property:MemoryPackIgnore]Names Skipped,int Key,Numbers Numbers,string Name):global::Seamless.Collections.IRecord<int>{
        [MemoryPackConstructor]public SkipsNames(int key,Numbers numbers,string name):this(default,key,numbers,name){}
    }
    /// <summary>参照を持つ固定長の配列は、先頭しか保存されないので、作るときに断る。書かない列と、メモリのまま全部書く列は断らない。</summary>
    [Fact,Trait("Category","Unit")]public void InlineArraysOfReferencesAreRefused(){
        using var store=CommonStore.CreateTemporary(Limits);
        Refused(()=>store.CreatePartitionedHashSet<Names>());
        Refused(()=>store.CreatePartitionedHashSet<Names?[]>());
        Refused(()=>store.CreatePartitionedSet<int,HasNames>());
        Refused(()=>store.CreatePartitioned<int,HasNames>());
        Refused(()=>store.CreatePartitioned<Names,int>());
        var path=Path.Combine(TestPath.Directory(typeof(CollectionContract),Guid.NewGuid().ToString("N")),"refused");
        Refused(()=>new global::Seamless.Collections.SerializedList<HasNames>(path));
        Refused(()=>new global::Seamless.Collections.Persisted.SequentialList<HasNames>(path));
        using var data=store.CreatePartitionedSet<int,SkipsNames>();
        using var rows=data.Create();
        var numbers=new Numbers();
        numbers[0]=1;
        numbers[2]=3;
        Assert.True(rows.Add(new(default,7,numbers,"a")));
        Assert.True(rows.TryGetValue(7,out var found));
        Assert.Equal((1,3),(found.Numbers[0],found.Numbers[2]));
        static void Refused(Action create){
            var error=Assert.Throws<CodecUnavailableException>(create);
            Assert.Equal(typeof(Names),error.ValueType);
            Assert.Contains("先頭の要素しか保存されない",error.Message);
        }
    }
}
