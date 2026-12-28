using MemoryPack;
using Seamless.Database;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>独自の保存先の、キーを含む行の集合。</summary>
public partial class Set{
    private static StoreLimits Limits(long memory)=>new(){MemoryBytes=memory,DiskBytes=1L<<30};
    private static void Follow<TKey,TRecord>(long memory,int count,Func<int,int,TRecord> create,bool spills) where TRecord:IRecord<TKey> where TKey:notnull{
        var random=new Random(99);
        using var store=CommonStore.CreateTemporary(Limits(memory));
        using var data=store.CreatePartitionedSet<TKey,TRecord>();
        using var target=data.Create();
        var model=new global::System.Collections.Generic.Dictionary<TKey,TRecord>();
        for(var turn=0;turn<count*3;turn++){
            var i=random.Next(count);
            var record=create(i,turn);
            var key=record.Key;
            if(random.Next(3)==0){
                Assert.Equal(model.Remove(key,out var expected),target.Remove(key,out var actual));
                Assert.Equal(expected,actual);
            }else if(model.TryGetValue(key,out var existing)){
                Assert.False(target.Add(existing));
                Assert.Throws<PrimaryKeyViolationException>(()=>target.Add(record));
                Assert.False(target.Contains(record));
                Assert.False(target.Remove(record));
                Assert.True(target.Contains(existing));
                Assert.True(target.TryGetValue(key,out var actual));
                Assert.Equal(existing,actual);
            }else{
                Assert.True(target.Add(record));
                model.Add(key,record);
            }
        }
        Assert.Equal(model.Count,target.Count);
        Assert.True(new global::System.Collections.Generic.HashSet<TRecord>(model.Values).SetEquals(target));
        Assert.Equal(spills,store.Budget.TemporaryStorageBytes>0);
    }
    [Fact,Trait("Category","Unit")]public void FixedRows(){
        Follow<int,Plain>(64L<<20,3_000,static (i,turn)=>new(i,turn),false);
        Follow<Pair,PairRow>(3L<<20,120_000,static (i,turn)=>new(new(i,-i),turn),true);
        Follow<int,KeyLast>(3L<<20,120_000,static (i,turn)=>new(turn,i),true);
    }
    [Fact,Trait("Category","Unit")]public void TextRows(){
        Follow<int,Named>(64L<<20,3_000,static (i,turn)=>new(i,"name"+turn),false);
        Follow<string,Texts>(1L<<20,10_000,static (i,turn)=>new("key"+i,new string('t',turn%50)+turn),true);
    }
    [Fact,Trait("Category","Unit")]public void Results(){
        using var store=CommonStore.CreateTemporary(Limits(64L<<20));
        using var leftData=store.CreatePartitionedSet<int,Plain>();
        using var rightData=store.CreatePartitionedSet<int,Plain>();
        using var keyData=store.CreatePartitionedHashSet<int>();
        using var left=leftData.Create();
        using var right=rightData.Create();
        using var keys=keyData.Create();
        foreach(var i in new[]{1,2,3}){
            left.Add(new(i,i));
        }
        foreach(var i in new[]{2,3,4}){
            right.Add(new(i,i));
            keys.Add(i);
        }
        Rows(left.Except(right),[1]);
        Rows(left.Intersect(right),[2,3]);
        Rows(left.SymmetricExcept(right),[1,4]);
        Rows(left.Union(right),[1,2,3,4]);
        Keys(left.Except(keys),[1]);
        Keys(left.Intersect(keys),[2,3]);
        Keys(left.SymmetricExcept(keys),[1,4]);
        Keys(left.Union(keys),[1,2,3,4]);
        Assert.True(left.Overlaps(right));
        Assert.False(left.IsSubsetOf(right));
        left.IntersectWith(right);
        Assert.True(left.IsProperSubsetOf(right));
        Assert.True(right.IsProperSupersetOf(left));
        left.UnionWith(right);
        Assert.True(left.SetEquals(right));
        left.SymmetricExceptWith(right);
        Assert.Empty(left);
        left.Add(new(4,5));
        Assert.Throws<PrimaryKeyViolationException>(()=>left.UnionWith(right));
        Assert.Throws<PrimaryKeyViolationException>(()=>left.Union(right));
        static void Rows(Set<int,Plain> result,int[] expected){
            using(result){
                Assert.Equal(expected.Select(static i=>new Plain(i,i)),result.OrderBy(static row=>row.Key));
            }
        }
        static void Keys(HashSet<int> result,int[] expected){
            using(result){
                Assert.Equal(expected,result.Order());
            }
        }
    }
    private readonly record struct Pair(int A,int B);
    private readonly record struct Plain(int Key,long Value):IRecord<int>;
    private readonly record struct PairRow(Pair Key,int Value):IRecord<Pair>;
    private readonly record struct KeyLast(long Value,int Key):IRecord<int>;
    [MemoryPackable]internal readonly partial record struct Named(int Key,string Name):IRecord<int>;
    [MemoryPackable]internal readonly partial record struct Texts(string Key,string Text):IRecord<string>;
}
