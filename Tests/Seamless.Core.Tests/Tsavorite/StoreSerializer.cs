using System.Runtime.CompilerServices;
using MemoryPack;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Tsavorite;
/// <summary>Tsavorite の保存先は、直接使っても、等しい値を同じバイトで書き、そろっていない値でも見つける。</summary>
public sealed partial class StoreSerializer{
    private readonly record struct Gapped(byte Flag,long Number,double Amount);
    [MemoryPackable]private readonly partial record struct Text(double Amount,decimal Price,string Name);
    [MemoryPackable]private sealed partial record Item(double Amount,string Name);
    public readonly record struct Keyed(double Key,decimal Price):IRecord<double>;
    private readonly record struct Exact(decimal Price){
        public bool Equals(Exact other)=>decimal.GetBits(this.Price).AsSpan().SequenceEqual(decimal.GetBits(other.Price));
        public override int GetHashCode()=>0;
    }
    [InlineArray(3),MemoryPackable]public partial struct Names{public string First;}
    [InlineArray(3)]public struct Numbers{public int First;}
    [MemoryPackable]public readonly partial record struct HasNames(int Key,List<Names> Values):IRecord<int>;
    [MemoryPackable]public readonly partial record struct SkipsNames([property:MemoryPackIgnore]Names Skipped,int Key,Numbers Numbers,string Name):IRecord<int>{
        [MemoryPackConstructor]public SkipsNames(int key,Numbers numbers,string name):this(default,key,numbers,name){}
    }
    [Fact,Trait("Category","Integration")]public void Serialize(){
        var root=TestPath.Directory(typeof(StoreSerializer),Guid.NewGuid().ToString("N"));
        try{
            Check("double",-0.0,0.0,1.0,static value=>BitConverter.DoubleToInt64Bits(value)==0);
            Check("decimal",1.00m,1m,2m,static value=>value.Scale==0);
            Check("time",new DateTimeOffset(2026,12,26,9,0,0,TimeSpan.FromHours(9)),new(2026,12,26,0,0,0,TimeSpan.Zero),new(2026,12,27,0,0,0,TimeSpan.Zero),static value=>value.Offset==TimeSpan.Zero);
            Check("gapped",new Gapped(1,2,-0.0),new(1,2,0.0),new(1,3,0),static value=>BitConverter.DoubleToInt64Bits(value.Amount)==0);
            Check("text",new Text(-0.0,1.00m,"a"),new(0.0,1m,"a"),new(0.0,1m,"b"),static value=>value.Price.Scale==0);
            Check("item",new Item(-0.0,"a"),new(0.0,"a"),new(0.0,"b"),static value=>BitConverter.DoubleToInt64Bits(value.Amount)==0);
            CheckExact();
            CheckKeyed();
        }finally{
            Directory.Delete(root,true);
        }
        void Check<T>(string name,T given,T equal,T other,Func<T,bool> isNormalized){
            Assert.Equal(equal,given);
            var directory=Path.Combine(root,name);
            using(var store=CommonStore.Open(directory)){
                using(var rows=store.CreateTsavorite<T,T>("rows").Create()){
                    Assert.True(rows.TryAdd(given,given) is TryAddResult.Success);
                    Assert.True(rows.TryAdd(equal,equal) is TryAddResult.KeyAlreadyExists);
                    rows[given]=given;
                    rows[other]=other;
                    Assert.True(rows.Remove(other));
                    Verify(rows);
                }
                using(var set=store.CreateTsavoriteHashSet<T>("set").Create()){
                    Assert.True(set.Add(given));
                    Assert.False(set.Add(equal));
                    Assert.True(set.Contains(given)&&set.Contains(equal)&&!set.Contains(other));
                    Assert.True(isNormalized(Assert.Single(set)));
                    Assert.True(set.Remove(equal));
                    Assert.True(set.Add(given));
                }
                store.Save();
            }
            using(var store=CommonStore.Open(directory)){
                using(var rows=store.CreateTsavorite<T,T>("rows").Create()){Verify(rows);}
                using(var set=store.CreateTsavoriteHashSet<T>("set").Create()){Assert.True(set.Contains(given)&&set.Contains(equal));}
                using var region=store.CreateTsavorite<T,T>("parallel").BeginParallel();
                using var parallel=region.Create();
                Assert.True(parallel.TryAdd(given,given) is TryAddResult.Success);
                Assert.True(parallel.TryAdd(equal,equal) is TryAddResult.KeyAlreadyExists);
                Assert.True(parallel.TryGetValue(equal,out var found)&&isNormalized(found));
                Assert.True(parallel.Remove(given));
            }
            void Verify(global::Seamless.Collections.Tsavorite.IDictionary<T,T> rows){
                foreach(var key in new[]{given,equal}){
                    Assert.True(rows.TryGetValue(key,out var found)&&isNormalized(found));
                    Assert.True(rows.ContainsKey(key));
                }
                var row=Assert.Single(rows);
                Assert.True(isNormalized(row.Key)&&isNormalized(row.Value));
            }
        }
        void CheckExact(){
            //比べ方を自分で書いた型は、違う値のまま
            using var store=CommonStore.Open(Path.Combine(root,"exact"));
            using var set=store.CreateTsavoriteHashSet<Exact>("set").Create();
            Assert.True(set.Add(new(1m)));
            Assert.True(set.Add(new(1.0m)));
            Assert.Equal([0,1],set.Select(static row=>(int)row.Price.Scale).Order());
        }
        void CheckKeyed(){
            using var store=CommonStore.Open(Path.Combine(root,"keyed"));
            using var set=store.CreateTsavoriteSet<double,Keyed>("set").Create();
            Assert.True(set.Add(new(-0.0,1.00m)));
            Assert.False(set.Add(new(0.0,1m)));
            Assert.True(set.TryGetValue(-0.0,out var found));
            Assert.Equal((0L,0),(BitConverter.DoubleToInt64Bits(found.Key),(int)found.Price.Scale));
            Assert.True(set.RemoveKey(-0.0));
            Assert.Equal(0,set.Count);
        }
    }
    [Fact,Trait("Category","Unit")]public void RefuseInlineArray(){
        using var store=CommonStore.CreateMemory();
        Refused(()=>store.CreateTsavoriteHashSet<Names>());
        Refused(()=>store.CreateTsavoriteHashSet<Names?[]>());
        Refused(()=>store.CreateTsavoriteSet<int,HasNames>());
        Refused(()=>store.CreateTsavorite<int,HasNames>().Create());
        Refused(()=>store.CreateTsavorite<Names,int>().BeginParallel());
        var path=Path.Combine(TestPath.Directory(typeof(StoreSerializer),Guid.NewGuid().ToString("N")),"refused");
        Refused(()=>new global::Seamless.Collections.SerializedList<HasNames>(path));
        Refused(()=>new global::Seamless.Collections.Persisted.SequentialList<HasNames>(path));
        Refused(()=>global::Seamless.Collections.Persisted.HashDictionary<int,HasNames>.CreateWithSerializers<global::Seamless.Collections.Serializers.Auto<int>,global::Seamless.Collections.Serializers.Auto<HasNames>>(path));
        //書かない列と、メモリのまま全部書く列は断らない
        using var data=store.CreateTsavoriteSet<int,SkipsNames>();
        using var rows=data.Create();
        var numbers=new Numbers();
        numbers[0]=1;
        numbers[2]=3;
        Assert.True(rows.Add(new(default,7,numbers,"a")));
        Assert.True(rows.TryGetValue(7,out var found));
        Assert.Equal((1,3),(found.Numbers[0],found.Numbers[2]));
        //型を自分で書く書き方なら使える
        Assert.NotNull(store.CreateTsavorite<int,Names>().Create<global::Seamless.Collections.Serializers.Auto<int>,Custom>());
        static void Refused(Action create){
            var error=Assert.Throws<CodecUnavailableException>(create);
            Assert.Equal(typeof(Names),error.ValueType);
            Assert.Contains("先頭の要素しか保存されない",error.Message);
        }
    }
    private readonly struct Custom:global::Seamless.Collections.Serializers.IStrategy<Names>{
        public static ReadOnlySpan<byte> Serialize(ref Names value)=>MemoryPackSerializer.Serialize(((ReadOnlySpan<string>)value).ToArray());
        public static Names Deserialize(ReadOnlySpan<byte> bytes){
            var names=new Names();
            MemoryPackSerializer.Deserialize<string[]>(bytes)!.CopyTo((Span<string>)names);
            return names;
        }
    }
}
