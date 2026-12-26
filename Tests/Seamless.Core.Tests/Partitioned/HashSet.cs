using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>独自の保存先の、行の全体がキーの集合。Tsavorite 版と標準の集合を手本にする。</summary>
public class HashSet{
    private static StoreLimits Limits(long memory)=>new(){MemoryBytes=memory,DiskBytes=1L<<30};
    private static void Follow<T>(long memory,int keys,Func<int,T> create,bool spills){
        var random=new Random(777);
        using var store=CommonStore.CreateTemporary(Limits(memory));
        using var data=store.CreatePartitionedHashSet<T>();
        using var target=data.Create();
        var model=new global::System.Collections.Generic.HashSet<T>();
        for(var i=0;i<keys*4;i++){
            var item=create(random.Next(keys));
            if(random.Next(4)!=0){
                Assert.Equal(model.Add(item),target.Add(item));
            }else{
                Assert.Equal(model.Remove(item),target.Remove(item));
            }
            var other=create(random.Next(keys*2));
            Assert.Equal(model.Contains(other),target.Contains(other));
        }
        Assert.Equal(model.Count,target.Count);
        Assert.Equal(model.Count,target.GetLongCount());
        Assert.True(model.SetEquals(target));
        Assert.True(target.SetEquals(model));
        Assert.Equal(spills,store.Budget.TemporaryStorageBytes>0);
        // 列挙しながら消しても、始めた時点の全件が返る
        var seen=0;
        foreach(var item in target){
            Assert.True(target.Remove(item));
            seen++;
        }
        Assert.Equal(model.Count,seen);
        Assert.Empty(target);
    }
    [Fact,Trait("Category","Unit")]public void Numbers(){
        Follow(64L<<20,40_000,static i=>i,false);
        Follow(6L<<20,300_000,static i=>(long)i*i,true);
        Follow(2L<<20,60_000,static i=>new Guid(i,(short)(i%7),0,1,2,3,4,5,6,7,8),true);
    }
    [Fact,Trait("Category","Unit")]public void Texts(){
        Follow(64L<<20,20_000,static i=>"text"+i,false);
        Follow(2L<<20,60_000,static i=>"text"+i+new string('z',i%60),true);
    }
    /// <summary>集合どうしの演算を、相手の種類ごとに、標準の集合と Tsavorite 版の両方と比べる。</summary>
    [Fact,Trait("Category","Unit")]public void Operations(){
        int[][] sides=[[],[1,2,3],[2,3],[1,2,3,4,5],[7,8],[3,9,10]];
        foreach(var left in sides){
            foreach(var right in sides){
                using var store=CommonStore.CreateTemporary(Limits(64L<<20));
                using var rightData=store.CreatePartitionedHashSet<int>();
                using var rightSet=rightData.Create();
                rightSet.UnionWith(right);
                using var tsavoriteData=global::Seamless.Collections.Tsavorite.StoreExtensions.CreateTsavoriteHashSet<int>(store);
                using var tsavorite=tsavoriteData.Create();
                tsavorite.UnionWith(right);
                Compare(static (set,other)=>set.UnionWith(other),static (set,other)=>set.UnionWith(other),static (set,other)=>set.UnionWith(other));
                Compare(static (set,other)=>set.ExceptWith(other),static (set,other)=>set.ExceptWith(other),static (set,other)=>set.ExceptWith(other));
                Compare(static (set,other)=>set.IntersectWith(other),static (set,other)=>set.IntersectWith(other),static (set,other)=>set.IntersectWith(other));
                Compare(static (set,other)=>set.SymmetricExceptWith(other),static (set,other)=>set.SymmetricExceptWith(other),static (set,other)=>set.SymmetricExceptWith(other));
                Ask(static (set,other)=>set.IsSubsetOf(other),static (set,other)=>set.IsSubsetOf(other),static (set,other)=>set.IsSubsetOf(other));
                Ask(static (set,other)=>set.IsSupersetOf(other),static (set,other)=>set.IsSupersetOf(other),static (set,other)=>set.IsSupersetOf(other));
                Ask(static (set,other)=>set.IsProperSubsetOf(other),static (set,other)=>set.IsProperSubsetOf(other),static (set,other)=>set.IsProperSubsetOf(other));
                Ask(static (set,other)=>set.IsProperSupersetOf(other),static (set,other)=>set.IsProperSupersetOf(other),static (set,other)=>set.IsProperSupersetOf(other));
                Ask(static (set,other)=>set.Overlaps(other),static (set,other)=>set.Overlaps(other),static (set,other)=>set.Overlaps(other));
                Ask(static (set,other)=>set.SetEquals(other),static (set,other)=>set.SetEquals(other),static (set,other)=>set.SetEquals(other));
                void Compare(Action<global::System.Collections.Generic.HashSet<int>,IEnumerable<int>> expected,Action<HashSet<int>,global::Seamless.Collections.ISet<int>> set,Action<HashSet<int>,IEnumerable<int>> sequence){
                    var model=new global::System.Collections.Generic.HashSet<int>(left);
                    expected(model,right);
                    With(target=>set(target,rightSet));
                    With(target=>set(target,tsavorite));
                    With(target=>sequence(target,right.Concat(right)));
                    void With(Action<HashSet<int>> action){
                        using var data=store.CreatePartitionedHashSet<int>();
                        using var target=data.Create();
                        target.UnionWith(left);
                        action(target);
                        Assert.Equal(model.Order(),target.Order());
                    }
                }
                void Ask(Func<global::System.Collections.Generic.HashSet<int>,IEnumerable<int>,bool> expected,Func<HashSet<int>,global::Seamless.Collections.ISet<int>,bool> set,Func<HashSet<int>,IEnumerable<int>,bool> sequence){
                    var answer=expected(new(left),right);
                    using var data=store.CreatePartitionedHashSet<int>();
                    using var target=data.Create();
                    target.UnionWith(left);
                    Assert.Equal(answer,set(target,rightSet));
                    Assert.Equal(answer,set(target,tsavorite));
                    Assert.Equal(answer,sequence(target,right.Concat(right)));
                }
            }
        }
    }
    /// <summary>列のすき間のバイトが違っても、同じ値は同じキーとして扱う。</summary>
    [Fact,Trait("Category","Unit")]public void GapsAreIgnored(){
        Check<Gapped>(static i=>new(i,(byte)i,i));
        Check<(byte,long)>(static i=>((byte)i,i));
        Check<int?>(static i=>i!);
        Check<(Gapped,short)>(static i=>(new(i,1,i),(short)i));
        void Check<T>(Func<int,T> create){
            using var store=CommonStore.CreateTemporary(Limits(64L<<20));
            using var setData=store.CreatePartitionedHashSet<T>();
            using var set=setData.Create();
            using var textData=store.CreatePartitioned<T,string>();
            using var texts=textData.Create();
            using var rowData=store.CreatePartitionedSet<T,Row<T>>();
            using var rows=rowData.Create();
            for(var i=0;i<100;i++){
                var first=Dirty(create(i),0x11);
                var second=Dirty(create(i),0xEE);
                Assert.True(set.Add(first));
                Assert.False(set.Add(second));
                Assert.True(set.Contains(second));
                texts[first]="a";
                texts[second]="b";
                Assert.True(rows.Add(new(){Key=first,Value=i}));
                Assert.True(rows.ContainsKey(second));
            }
            Assert.Equal(100,texts.Count);
            Assert.All(texts,static pair=>Assert.Equal("b",pair.Value));
            Assert.Equal(Enumerable.Range(0,100).Select(create).ToHashSet(),set.ToHashSet());
        }
        // 変えても値が変わらないバイトだけを汚す。どの型も先頭は列なので飛ばす（int? の先頭の印は、0でなければどれも同じ値に見える）
        static T Dirty<T>(T value,byte fill){
            var clean=new T[1];
            var bytes=System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref System.Runtime.CompilerServices.Unsafe.As<T,byte>(ref clean[0]),System.Runtime.CompilerServices.Unsafe.SizeOf<T>());
            clean[0]=value;
            for(var i=1;i<bytes.Length;i++){
                var before=bytes[i];
                bytes[i]=fill;
                if(!EqualityComparer<T>.Default.Equals(clean[0],value)||before==fill){
                    bytes[i]=before;
                }
            }
            Assert.Equal(value,clean[0]);
            return clean[0];
        }
    }
    private readonly record struct Gapped(long A,byte B,int C);
    private record struct Row<T>:IRecord<T>{
        public T Key{get;init;}
        public int Value{get;init;}
    }
    [Fact,Trait("Category","Unit")]public void WithItself(){
        using var store=CommonStore.CreateTemporary(Limits(64L<<20));
        using var data=store.CreatePartitionedHashSet<int>();
        using var target=data.CreateSet();
        target.UnionWith(Enumerable.Range(0,1000));
        target.UnionWith(target);
        target.IntersectWith(target);
        Assert.Equal(1000,target.Count);
        target.SymmetricExceptWith(target);
        Assert.Empty(target);
        target.Add(1);
        target.ExceptWith(target);
        Assert.Empty(target);
    }
}
