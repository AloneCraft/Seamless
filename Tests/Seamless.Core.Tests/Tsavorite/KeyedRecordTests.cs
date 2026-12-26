using MemoryPack;
using Seamless.Collections.Serializers;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Tsavorite;
/// <summary>行からキーを省いて保存し、キーとつないで元の行に戻す形式の仕様。</summary>
public class KeyedRecordTests{
    private static void AssertRoundTrip<TKey,TRecord>(TRecord record,int savedBytes) where TRecord:IRecord<TKey>{
        var key=record.Key;
        var keyBytes=Auto<TKey>.Serialize(ref key).ToArray();
        var saved=KeyedRecord<TKey,TRecord>.Serialize(keyBytes,ref record).ToArray();
        Assert.Equal(savedBytes,saved.Length);
        Assert.Equal(record,KeyedRecord<TKey,TRecord>.Deserialize(keyBytes,saved));
    }
    [Fact,Trait("Category","Unit")]public void KeyIsSavedOnce(){
        //数値だけの行: 先頭のキーを省く
        AssertRoundTrip<int,Plain>(new(7,99),12);
        AssertRoundTrip<Pair,PairRow>(new(new(1,2),3),4);
        //行の全体がキー: 値は空
        AssertRoundTrip<int,KeyOnly>(new(7),0);
        //キーが先頭に無い行: 行の全体を書く
        AssertRoundTrip<int,KeyLast>(new(99,7),16);
        //キーが行の中身と違う値になる行: 行の全体を書く。元の値を失わない
        AssertRoundTrip<int,Folded>(new(-5,1),8);
        AssertRoundTrip<int,Folded>(new(5,1),4);
        //文字列のある行: 項目数の後ろのキーを省く
        AssertRoundTrip<int,Named>(new(7,"abc"),1+MemoryPackSerializer.Serialize(new Named(7,"abc")).Length-4);
        AssertRoundTrip<string,Texts>(new("key","abc"),1+MemoryPackSerializer.Serialize(new Texts("key","abc")).Length-MemoryPackSerializer.Serialize("key").Length);
        AssertRoundTrip<string,Texts>(new(new string('k',2000),new string('v',3000)),1+MemoryPackSerializer.Serialize(new Texts(new string('k',2000),new string('v',3000))).Length-MemoryPackSerializer.Serialize(new string('k',2000)).Length);
        //文字列のある行で、キーが先頭に無い
        AssertRoundTrip<int,NamedLast>(new("abc",7),1+MemoryPackSerializer.Serialize(new NamedLast("abc",7)).Length);
    }
    [Fact,Trait("Category","Unit")]public void DamagedValueIsRejected(){
        var key=BitConverter.GetBytes(7);
        Assert.Throws<InvalidDataException>(()=>KeyedRecord<int,Plain>.Deserialize(key,new byte[5]));
        Assert.Throws<InvalidDataException>(()=>KeyedRecord<int,Named>.Deserialize(key,[]));
        Assert.Throws<InvalidDataException>(()=>KeyedRecord<int,Named>.Deserialize(key,[9,1,2]));
        Assert.Throws<InvalidDataException>(()=>KeyedRecord<int,Named>.Deserialize(key,[2]));
        Assert.Throws<NotSupportedException>(()=>KeyedRecord<int,Plain>.Deserialize(new byte[16]));
    }
    [Fact,Trait("Category","Unit")]public void StoreRebuildsRecords(){
        var root=Path.Combine(Path.GetTempPath(),"seamless-keyed-record-tests",Guid.NewGuid().ToString("N"));
        // 小さなログでディスクへ追い出し、追い出した行の読み取りも通す。
        var small=new TsavoriteTuning{PageSize=1L<<12,SegmentSize=1L<<16,LogMemorySize=1L<<14,IndexSize=1L<<12};
        try{
            Check<int,KeyOnly>("key-only",static i=>new(i));
            Check<Pair,PairRow>("pair",static i=>new(new(i,-i),i*2));
            Check<int,Folded>("folded",static i=>new(-i,i));
            Check<int,Named>("named",static i=>new(i,"name"+i));
            Check<string,Texts>("texts",static i=>new("key"+i,new string('v',i%700)));
        }finally{Directory.Delete(root,true);}
        void Check<TKey,TRecord>(string name,Func<int,TRecord> create) where TRecord:IRecord<TKey>{
            const int count=3000;
            var directory=Path.Combine(root,name);
            var expected=Enumerable.Range(0,count).Select(create).ToHashSet();
            using(var store=CommonStore.Open(directory)){
                using var data=store.CreateTsavoriteSet<TKey,TRecord>("rows",small);
                using(var set=data.Create()){
                    foreach(var row in expected){Assert.True(set.Add(row));}
                    Verify(set);
                    Assert.False(set.Add(create(1)));
                    Assert.True(set.Remove(create(1)));
                    Assert.False(set.TryGetValue(create(1).Key,out _));
                    Assert.True(set.Add(create(1)));
                }
                store.Save();
            }
            using(var store=CommonStore.Open(directory)){
                using var data=store.CreateTsavoriteSet<TKey,TRecord>("rows",small);
                using(var set=data.Create()){Verify(set);}
                using var region=data.BeginParallel();
                using var parallel=region.Create();
                Assert.True(expected.SetEquals(parallel));
                Assert.True(parallel.Contains(create(2)));
            }
            void Verify(global::Seamless.Collections.Tsavorite.Set<TKey,TRecord> set){
                Assert.Equal(count,set.Count);
                Assert.True(expected.SetEquals(set));
                for(var i=0;i<count;i+=97){
                    Assert.True(set.TryGetValue(create(i).Key,out var found));
                    Assert.Equal(create(i),found);
                }
            }
        }
    }
    [Fact,Trait("Category","Unit")]public void OtherSavedFormatIsRejected(){
        var root=Path.Combine(Path.GetTempPath(),"seamless-keyed-record-tests",Guid.NewGuid().ToString("N"));
        try{
            // 形式の名前が無い保存(行全体を書いていた頃と同じ状態)を、キーを省く集合として開く。
            using(var store=CommonStore.Open(root)){
                using var data=store.CreateTsavorite<int,Plain>("rows");
                using(var dictionary=data.Create()){dictionary.Add(1,new(1,2));}
                store.Save();
            }
            using(var store=CommonStore.Open(root)){
                Assert.Throws<InvalidDataException>(()=>store.CreateTsavoriteSet<int,Plain>("rows"));
            }
        }finally{Directory.Delete(root,true);}
    }
}
public readonly record struct Pair(int A,int B);
public readonly record struct Plain(int Key,long Value):IRecord<int>;
public readonly record struct PairRow(Pair Key,int Value):IRecord<Pair>;
public readonly record struct KeyOnly(int Key):IRecord<int>;
public readonly record struct KeyLast(long Value,int Key):IRecord<int>;
public readonly record struct Folded(int Raw,int Value):IRecord<int>{
    public int Key{get=>Math.Abs(this.Raw);init=>this.Raw=value;}
}
[MemoryPackable]public readonly partial record struct Named(int Key,string Name):IRecord<int>;
[MemoryPackable]public readonly partial record struct Texts(string Key,string Value):IRecord<string>;
[MemoryPackable]public readonly partial record struct NamedLast(string Name,int Key):IRecord<int>;
