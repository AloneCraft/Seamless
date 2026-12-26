using System.Runtime.InteropServices;
using MemoryPack;
using Seamless.Execution;
using Seamless.Collections.Persisted;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Persisted.Collections;
/// <summary>Persisted のコレクションは、等しい値を同じバイトで書き、そろっていない値でも見つける。</summary>
public sealed partial class StoreExtensions{
    internal static readonly DateTime Start=new(2026,12,26,9,0,0,DateTimeKind.Unspecified);
    internal readonly record struct Gapped(byte Flag,long Number,double Amount);
    [MemoryPackable]internal readonly partial record struct Text(double Amount,decimal Price,string Name);
    [MemoryPackable]internal sealed partial record Item(decimal Price,string Name);
    internal readonly record struct Exact(decimal Price){
        public bool Equals(Exact other)=>decimal.GetBits(this.Price).AsSpan().SequenceEqual(decimal.GetBits(other.Price));
        public override int GetHashCode()=>0;
    }
    [StructLayout(LayoutKind.Explicit)]internal struct Union{
        [FieldOffset(0)]internal long Whole;
        [FieldOffset(0)]internal double Rate;
    }
    /// <summary>利用者が渡した、どちらの値も元の形のまま見る比べ方。</summary>
    internal sealed class ByScale:IEqualityComparer<decimal>{
        public bool Equals(decimal left,decimal right)=>left==right&&left.Scale==right.Scale;
        public int GetHashCode(decimal value)=>value.GetHashCode();
    }
    [Fact,Trait("Category","Integration")]public void Normalize(){
        var root=TestPath.Directory(typeof(StoreExtensions),Guid.NewGuid().ToString("N"));
        try{
            Check("double",-0.0,0.0,1.0,static value=>BitConverter.DoubleToInt64Bits(value) is 0 or 0x3ff0000000000000);
            Check("decimal",1.00m,1m,2.0m,static value=>value.Scale==0);
            Check<ValueTuple<decimal?>>("optional",new(1.00m),new(1m),new(2.0m),static value=>value.Item1!.Value.Scale==0);
            Check("time",DateTime.SpecifyKind(Start,DateTimeKind.Local),DateTime.SpecifyKind(Start,DateTimeKind.Utc),Start.AddHours(1),static value=>value.Kind==DateTimeKind.Utc&&(value==Start||value==Start.AddHours(1)));
            Check("offset",new DateTimeOffset(Start,TimeSpan.FromHours(9)),new(Start.AddHours(-9),TimeSpan.Zero),new(Start,TimeSpan.Zero),static value=>value.Offset==TimeSpan.Zero);
            Check("gapped",new Gapped(1,2,-0.0),new(1,2,0.0),new(1,3,-0.0),static value=>BitConverter.DoubleToInt64Bits(value.Amount)==0);
            Check("text",new Text(-0.0,1.00m,"a"),new(0.0,1m,"a"),new(-0.0,1.0m,"b"),static value=>value.Price.Scale==0&&BitConverter.DoubleToInt64Bits(value.Amount)==0);
            Check("item",new Item(1.00m,"a"),new(1m,"a"),new(1.0m,"b"),static value=>value.Price.Scale==0);
        }finally{
            Directory.Delete(root,true);
        }
        void Check<T>(string name,T given,T equal,T other,Func<T,bool> isNormalized) where T:notnull{
            Assert.Equal(equal,given);
            Assert.False(isNormalized(given));
            var directory=Path.Combine(root,name);
            var isSorted=typeof(IComparable<T>).IsAssignableFrom(typeof(T));
            using(var store=CommonStore.Open(directory)){
                using var all=new Opened<T>(store,isSorted);
                all.Set.Append(given);
                all.Dictionary.Set(given,given);
                all.List.Add(given);
                Assert.True(all.Hash.Add(given));
                Assert.False(all.Hash.Add(equal));
                all.SortedSet?.Add(given);
                all.SortedList?.Add(given);
                all.Sorted?.Set(given,given);
                all.SortedSet?.CompleteAdding();
                all.SortedList?.CompleteAdding();
                all.Sorted?.CompleteAdding();
                Verify(all,1);
                store.Save();
            }
            using(var store=CommonStore.Open(directory)){
                using(var all=new Opened<T>(store,isSorted)){
                    Verify(all,1);
                    //開き直した後に、等しい値で書き直す
                    Assert.False(all.Hash.Add(given));
                    all.Set.Append(equal);
                    all.Set.CompactSave();
                    all.Dictionary.Set(equal,given);
                    all.Dictionary.CompactSave();
                    all.SortedSet?.Add(equal);
                    all.SortedSet?.CompleteAdding();
                    all.Sorted?.Set(given,given);
                    all.Sorted?.CompleteAdding();
                    Verify(all,1);
                    all.Set.Append(other);
                    all.Dictionary.Set(other,other);
                    all.List.Add(other);
                    Assert.True(all.Hash.Add(other));
                    Verify(all,2);
                }
            }
            {
                //単独で使うファイル
                var path=Path.Combine(root,name+".rows");
                using(var rows=new SequentialList<T>(path)){
                    rows.Append(given);
                    Assert.True(isNormalized(Assert.Single(rows)));
                }
                using(var rows=new SequentialList<T>(path)){Assert.True(isNormalized(Assert.Single(rows)));}
            }
            void Verify(Opened<T> all,int count){
                foreach(var form in new[]{given,equal}){
                    Assert.True(all.Set.Contains(form));
                    Assert.True(all.Set.IsSupersetOf([form])&&all.Set.Overlaps([form]));
                    Assert.True(all.Dictionary.ContainsKey(form));
                    Assert.True(all.Dictionary.TryGetValue(form,out var found)&&isNormalized(found));
                    Assert.True(all.Hash.Contains(form));
                    if(isSorted){
                        Assert.True(all.SortedSet!.Contains(form));
                        Assert.Equal(0,all.SortedList!.IndexOf(form));
                        Assert.True(all.Sorted!.TryGetValue(form,out found)&&isNormalized(found));
                    }else{
                    }
                }
                Assert.Equal((count,count,count,count),(all.Set.Count,all.Dictionary.Count,(int)all.List.Count,all.Hash.Count));
                Assert.All(all.Set,item=>Assert.True(isNormalized(item)));
                Assert.All(all.Dictionary,pair=>Assert.True(isNormalized(pair.Key)&&isNormalized(pair.Value)));
                Assert.All(all.List,item=>Assert.True(isNormalized(item)));
                Assert.All(all.Hash,item=>Assert.True(isNormalized(item)));
                Assert.All(all.SortedSet??Enumerable.Empty<T>(),item=>Assert.True(isNormalized(item)));
                Assert.All(all.SortedList??Enumerable.Empty<T>(),item=>Assert.True(isNormalized(item)));
                Assert.All(all.Sorted??Enumerable.Empty<KeyValuePair<T,T>>(),pair=>Assert.True(isNormalized(pair.Key)&&isNormalized(pair.Value)));
            }
        }
    }
    /// <summary>1つのストアに開いた、Persisted の全種類。</summary>
    internal sealed class Opened<T>(CommonStore store,bool isSorted):IDisposable where T:notnull{
        internal readonly global::Seamless.Collections.Persisted.Set<T> Set=store.CreatePersistedSet<T>("set");
        internal readonly HashDictionary<T,T> Dictionary=store.CreatePersistedDictionary<T,T>("dictionary");
        internal readonly RandomAccessList<T> List=store.CreatePersistedRandomAccessList<T>("list");
        internal readonly global::Seamless.Collections.Persisted.HashSet<T> Hash=store.CreatePersistedHashSet<T>("hash");
        internal readonly global::Seamless.Collections.Persisted.SortedSet<T>? SortedSet=isSorted?store.CreatePersistedSortedSet<T>("sorted-set"):null;
        internal readonly global::Seamless.Collections.Persisted.SortedList<T>? SortedList=isSorted?store.CreatePersistedSortedList<T>("sorted-list"):null;
        internal readonly global::Seamless.Collections.Persisted.SortedDictionary<T,T>? Sorted=isSorted?store.CreatePersistedSortedDictionary<T,T>("sorted-dictionary"):null;
        public void Dispose(){
            this.Set.Dispose();
            this.Dictionary.Dispose();
            this.List.Dispose();
            this.Hash.Dispose();
            this.SortedSet?.Dispose();
            this.SortedList?.Dispose();
            this.Sorted?.Dispose();
        }
    }
    [Fact,Trait("Category","Unit")]public void OwnEqualityIsKept(){
        using var store=CommonStore.CreateTemporary();
        using var set=store.CreatePersistedSet<Exact>("set");
        set.Append(new(1.00m));
        Assert.False(set.Contains(new(1m)));
        Assert.Equal(2,Assert.Single(set).Price.Scale);
    }
    [Fact,Trait("Category","Unit")]public void StoredValuesAreNormalizedForGivenComparer(){
        //比べ方を渡しても、保存する値はそろえる
        using var store=CommonStore.CreateTemporary();
        using var set=store.CreatePersistedHashSet<decimal>("set",new ByScale(),"by-scale");
        Assert.True(set.Add(1.00m));
        Assert.False(set.Add(1m));
        Assert.True(set.Contains(1.0m));
    }
    [Fact,Trait("Category","Unit")]public void AddAsIs(){
        //SQL の途中の行は、元の値のまま読める
        using var store=CommonStore.CreateTemporary();
        using var fixedRows=store.CreatePersistedRandomAccessList<decimal>("fixed");
        fixedRows.AddAsIs(1.00m);
        Assert.Equal(2,fixedRows[0].Scale);
        using var rows=store.CreatePersistedRandomAccessList<Text>("text");
        rows.AddAsIs(new(-0.0,1.00m,"a"));
        Assert.Equal(2,rows[0].Price.Scale);
        using var keys=store.CreatePersistedHashSet<decimal>("keys");
        Assert.True(keys.AddAsIs(1.00m));
        Assert.False(keys.AddAsIs(1m));
        Assert.Equal(2,Assert.Single(keys).Scale);
        Assert.Throws<NotSupportedException>(()=>new InMemoryList<decimal>().AddAsIs(1m));
    }
    [Fact,Trait("Category","Unit")]public void OverlappingColumnsAreRefused(){
        var root=TestPath.Directory(typeof(StoreExtensions),Guid.NewGuid().ToString("N"));
        try{
            using var store=CommonStore.CreateTemporary();
            Refused(()=>store.CreatePersistedSet<Union>("a"));
            Refused(()=>store.CreatePersistedDictionary<int,Union>("b"));
            Refused(()=>store.CreatePersistedDictionary<Union,string>("c"));
            Refused(()=>store.CreatePersistedRandomAccessList<Union>("d"));
            Refused(()=>store.CreatePersistedHashSet<Union>("e"));
            Refused(()=>store.CreatePersistedSortedSet<Union>("f"));
            var path=Path.Combine(root,"rows");
            Refused(()=>new SequentialList<Union>(path));
            Refused(()=>new BlittableList<Union>(path));
            Refused(()=>new global::Seamless.Collections.Persisted.Set<Union>(path));
            Assert.False(Directory.Exists(root)&&Directory.EnumerateFiles(root).Any());
        }finally{
            if(Directory.Exists(root)){
                Directory.Delete(root,true);
            }else{
            }
        }
        static void Refused(Action create)=>Assert.Contains("overlapping",Assert.Throws<NotSupportedException>(create).Message);
    }
}
