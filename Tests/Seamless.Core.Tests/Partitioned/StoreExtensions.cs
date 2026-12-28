using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MemoryPack;
using Seamless.Execution;
using CommonStore=global::Seamless.Execution.Store;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>独自の保存先は、等しい値を同じバイトで書き、そろっていない値でも見つける。</summary>
public sealed partial class StoreExtensions{
    internal const int Rows=30_000;
    internal static readonly DateTime Start=new(2026,12,26,9,0,0,DateTimeKind.Unspecified);
    internal static CommonStore Create(long memory=64L<<20)=>CommonStore.CreateTemporary(new(){MemoryBytes=memory,DiskBytes=1L<<30});
    internal static bool HasSpilled(CommonStore store)=>Directory.EnumerateFiles(store.DirectoryPath!,"spill-*",SearchOption.AllDirectories).Any();
    internal readonly record struct Gapped(byte Flag,long Number,double Amount);
    [MemoryPackable]internal readonly partial record struct Text(double Amount,decimal Price,string Name);
    [MemoryPackable]internal sealed partial record Item(decimal Price,string Name);
    /// <summary>行の中にも、行の外で作るキーにも、同じ型の値を置く。</summary>
    internal readonly record struct Row<T>(T Value,int Number,T Key):IRecord<T>;
    /// <summary>キーは、列を足して作る。1.5+1.5 は 3.0 になり、列がそろっていてもキーはそろわない。</summary>
    internal readonly record struct Computed(int Number,decimal Net,decimal Tax):IRecord<decimal>{
        public decimal Key{get=>this.Net+this.Tax;init=>throw new NotSupportedException();}
    }
    /// <summary>キーは、時差を付けて作る。</summary>
    [MemoryPackable]internal readonly partial record struct ComputedText(string Name,DateTimeOffset At):IRecord<DateTimeOffset>{
        [MemoryPackIgnore]public DateTimeOffset Key{get=>this.At.ToOffset(TimeSpan.FromHours(9));init=>throw new NotSupportedException();}
    }
    /// <summary>桁も見て作るキー。そろえる前の行から作ると、違うキーになる。</summary>
    [MemoryPackable]internal readonly partial record struct Shown(decimal Price):IRecord<string>{
        [MemoryPackIgnore]public string Key{get=>this.Price.ToString(System.Globalization.CultureInfo.InvariantCulture);init=>throw new NotSupportedException();}
    }
    /// <summary>桁まで比べる小数。</summary>
    internal readonly record struct Exact(decimal Price){
        public bool Equals(Exact other)=>decimal.GetBits(this.Price).AsSpan().SequenceEqual(decimal.GetBits(other.Price));
        public override int GetHashCode()=>0;
    }
    /// <summary>桁まで比べる行。</summary>
    [MemoryPackable]internal readonly partial record struct ExactRow(decimal Key,string Name):IRecord<decimal>{
        public bool Equals(ExactRow other)=>decimal.GetBits(this.Key).AsSpan().SequenceEqual(decimal.GetBits(other.Key))&&this.Name==other.Name;
        public override int GetHashCode()=>0;
    }
    [MemoryPackable]internal readonly partial record struct ItemRow(Item Key,int Number):IRecord<Item>;
    [StructLayout(LayoutKind.Explicit)]internal struct Union{
        [FieldOffset(0)]internal long Whole;
        [FieldOffset(0)]internal double Rate;
    }
    internal readonly record struct UnionRow(int Key,Union Value):IRecord<int>;
    /// <summary><paramref name="given"/> はそろっていない値、<paramref name="equal"/> は等しくてそろった値を、番号ごとに作る。</summary>
    internal sealed class Cases<T>(Func<int,T> given,Func<int,T> equal,Func<T,bool> isNormalized) where T:notnull{
        internal void Check(){
            Assert.Equal(equal(1),given(1));
            Assert.False(isNormalized(given(1)));
            Follow(Create(),1,false);
            Follow(Create(2L<<20),Rows*3,true);
            void Follow(CommonStore owned,int count,bool spills){
                using var store=owned;
                {
                    using var data=store.CreatePartitioned<T,T>("dictionary");
                    using var target=data.Create();
                    for(var i=0;i<count;i++){
                        target.Add(given(i),given(i));
                    }
                    Assert.Equal(spills,HasSpilled(store));
                    Assert.Throws<ArgumentException>(()=>target.Add(equal(0),equal(0)));
                    Assert.Equal(TryAddResult.KeyAlreadyExists,target.TryAdd(given(0),given(0)));
                    target[given(0)]=given(0);
                    Assert.Equal(TryAddResult.Success,target.TryAdd(given(count),given(count)));
                    target[given(count)]=given(count);
                    Assert.True(target.Remove(equal(count),out var removed)&&isNormalized(removed));
                    foreach(var form in new[]{given,equal}){
                        for(var i=0;i<count;i+=7){
                            Assert.True(target.ContainsKey(form(i)));
                            Assert.True(target.TryGetValue(form(i),out var found)&&isNormalized(found));
                            Assert.True(target.Contains(new KeyValuePair<T,T>(form(i),form(i))));
                        }
                        foreach(var method in Enum.GetValues<LookupMethod>()){
                            // 先頭だけ、表にないキーにする
                            var keys=new T[Math.Min(count,1000)+1];
                            keys[0]=form(count);
                            for(var i=1;i<keys.Length;i++){
                                keys[i]=form(i-1);
                            }
                            var values=new T[keys.Length];
                            var hits=new bool[keys.Length];
                            Assert.Equal(keys.Length-1,target.TryGetValues(keys,values,hits,method));
                            Assert.False(hits[0]);
                            foreach(var value in values.AsSpan(1)){
                                Assert.True(isNormalized(value));
                            }
                        }
                    }
                    Assert.Equal(count,target.Count);
                    Assert.All(target,pair=>Assert.True(isNormalized(pair.Key)&&isNormalized(pair.Value)));
                    Assert.True(target.Remove(given(0)));
                    Assert.False(target.ContainsKey(equal(0)));
                }
                {
                    using var data=store.CreatePartitionedHashSet<T>("set");
                    using var target=data.Create();
                    for(var i=0;i<count;i++){
                        Assert.True(target.Add(given(i)));
                    }
                    Assert.False(target.Add(equal(0)));
                    Assert.False(target.Add(given(0)));
                    for(var i=0;i<count;i+=7){
                        Assert.True(target.Contains(given(i))&&target.Contains(equal(i)));
                    }
                    Assert.False(target.Contains(given(count)));
                    Assert.Equal(count,target.Count);
                    Assert.All(target,value=>Assert.True(isNormalized(value)));
                    Assert.True(target.Remove(given(0)));
                    Assert.False(target.Contains(equal(0)));
                }
                if(!RuntimeHelpers.IsReferenceOrContainsReferences<T>()){
                    using var data=store.CreatePartitionedSet<T,Row<T>>("rows");
                    using var target=data.Create();
                    for(var i=0;i<count;i++){
                        Assert.True(target.Add(new(given(i),i,given(i))));
                    }
                    Assert.False(target.Add(new(equal(0),0,equal(0))));
                    Assert.Throws<global::Seamless.Database.PrimaryKeyViolationException>(()=>target.Add(new(equal(0),1,equal(0))));
                    for(var i=0;i<count;i+=7){
                        Assert.True(target.Contains(new(given(i),i,given(i)))&&target.Contains(new(equal(i),i,equal(i))));
                        Assert.True(target.TryGetValue(given(i),out var found)&&found.Number==i&&isNormalized(found.Key)&&isNormalized(found.Value));
                        Assert.True(target.ContainsKey(equal(i)));
                    }
                    var columns=Set<T,Row<T>>.Columns(static row=>row.Value,static row=>row.Number);
                    Assert.True(target.Update(new(given(0),5,given(0)),columns));
                    Assert.True(target.TryGetValue(equal(0),out var updated)&&updated.Number==5&&isNormalized(updated.Value));
                    Assert.All(target,row=>Assert.True(isNormalized(row.Key)&&isNormalized(row.Value)));
                    Assert.Equal(count,target.Count);
                    Assert.True(target.Remove(new Row<T>(given(0),5,given(0))));
                    Assert.False(target.ContainsKey(equal(0)));
                }else{
                }
                {
                    using var data=store.CreatePartitioned<T,T,RangeLock>("ranges");
                    using(var target=data.BeginWrite()){
                        for(var i=0;i<count;i++){
                            target.Add(given(i),given(i));
                        }
                        target[equal(0)]=given(0);
                        Assert.Equal(TryAddResult.KeyAlreadyExists,target.TryAdd(equal(0),equal(0)));
                    }
                    using(var target=data.BeginRead()){
                        Assert.True(target.TryGetValue(given(0),out var found)&&isNormalized(found));
                        Assert.True(target.ContainsKey(equal(0)));
                    }
                    Assert.All(data.ReadSnapshot(),pair=>Assert.True(isNormalized(pair.Key)&&isNormalized(pair.Value)));
                }
            }
        }
    }
    internal static bool IsPositiveZeroOrOther(double value)=>value!=0||BitConverter.DoubleToInt64Bits(value)==0;
    internal static decimal Wide(int number)=>number+0.00m;
    [Fact,Trait("Category","Unit")]public void Double(){
        // 0 だけが2つの形を持つので、0 から作った組をキーにする
        new Cases<(int,double)>(static i=>(i,-0.0),static i=>(i,0.0),static value=>IsPositiveZeroOrOther(value.Item2)).Check();
        // NaN は、どのバイトでも同じキー
        new Cases<(int,double)>(static i=>(i,BitConverter.Int64BitsToDouble(0x7ff8000000000123)),static i=>(i,double.NaN),static value=>BitConverter.DoubleToInt64Bits(value.Item2)==BitConverter.DoubleToInt64Bits(global::Seamless.Collections.ScalarNormalization.Normalize(double.NaN))).Check();
    }
    [Fact,Trait("Category","Unit")]public void Decimal()=>new Cases<decimal>(Wide,static i=>(decimal)i,static value=>value.Scale==0).Check();
    [Fact,Trait("Category","Unit")]public void Optional()=>new Cases<ValueTuple<decimal?>>(static i=>new(Wide(i)),static i=>new((decimal?)i),static value=>value.Item1!.Value.Scale==0).Check();
    [Fact,Trait("Category","Unit")]public void Time()=>new Cases<DateTime>(static i=>DateTime.SpecifyKind(Start.AddMinutes(i),DateTimeKind.Local),static i=>DateTime.SpecifyKind(Start.AddMinutes(i),DateTimeKind.Utc),static value=>value.Kind==DateTimeKind.Utc&&value>=Start).Check();
    [Fact,Trait("Category","Unit")]public void TimeWithOffset()=>new Cases<DateTimeOffset>(static i=>new DateTimeOffset(Start.AddMinutes(i),TimeSpan.FromHours(9)),static i=>new DateTimeOffset(Start.AddMinutes(i),TimeSpan.FromHours(9)).ToUniversalTime(),static value=>value.Offset==TimeSpan.Zero).Check();
    [Fact,Trait("Category","Unit")]public void Struct()=>new Cases<Gapped>(static i=>new Gapped(1,i,-0.0),static i=>new Gapped(1,i,0.0),static value=>IsPositiveZeroOrOther(value.Amount)).Check();
    [Fact,Trait("Category","Unit")]public void StructWithText()=>new Cases<Text>(static i=>new Text(-0.0,Wide(i),"名前"),static i=>new Text(0.0,i,"名前"),static value=>IsPositiveZeroOrOther(value.Amount)&&value.Price.Scale==0).Check();
    [Fact,Trait("Category","Unit")]public void Class()=>new Cases<Item>(static i=>new Item(Wide(i),"名前"),static i=>new Item(i,"名前"),static value=>value.Price.Scale==0).Check();
    [Fact,Trait("Category","Unit")]public void GivenObjectIsNotChanged(){
        using var store=Create();
        using var data=store.CreatePartitioned<Item,Item>();
        using var target=data.Create();
        var item=new Item(1.00m,"a");
        target.Add(item,item);
        Assert.Equal(2,item.Price.Scale);
        Assert.True(target.TryGetValue(item,out var found));
        Assert.Equal(0,found.Price.Scale);
    }
    /// <summary>列がそろっていても、計算したキーはそろわない。表が広がって行からキーを作り直した後も、行を失わない。</summary>
    [Fact,Trait("Category","Unit")]public void ComputedKeys(){
        Assert.Equal(1,new Computed(1,1.5m,1.5m).Key.Scale);
        Follow(64L<<20,static i=>new Computed(i,i+0.5m,0.5m),static i=>i+1.00m,static row=>row.Number,false);
        Follow(2L<<20,static i=>new Computed(i,i+0.5m,0.5m),static i=>i+1m,static row=>row.Number,true);
        Follow(2L<<20,static i=>new Computed(i,i+0.50m,0.500m),static i=>i+1.0m,static row=>row.Number,true);
        Follow(2L<<20,static i=>new ComputedText("n"+i,new(Start.AddMinutes(i),TimeSpan.FromHours(-5))),static i=>new DateTimeOffset(Start.AddMinutes(i),TimeSpan.FromHours(-5)),static row=>int.Parse(row.Name.AsSpan(1)),true);
        static void Follow<TKey,TRecord>(long memory,Func<int,TRecord> create,Func<int,TKey> keyOf,Func<TRecord,int> numberOf,bool spills) where TRecord:IRecord<TKey>{
            using var store=Create(memory);
            using var data=store.CreatePartitionedSet<TKey,TRecord>();
            using var target=data.Create();
            for(var i=0;i<Rows;i++){
                Assert.True(target.Add(create(i)));
            }
            Assert.Equal(spills,HasSpilled(store));
            Assert.Equal(Rows,target.Count);
            for(var i=0;i<Rows;i++){
                Assert.True(target.ContainsKey(keyOf(i)));
                Assert.True(target.TryGetValue(create(i).Key,out var found));
                Assert.Equal(i,numberOf(found));
                Assert.False(target.Add(create(i)));
            }
            foreach(var row in target.ReadStoredRows()){
                Assert.True(target.ContainsKeyBytes(row.Key));
            }
            for(var i=0;i<Rows;i+=2){
                Assert.True(target.RemoveKey(keyOf(i)));
            }
            var left=new global::System.Collections.Generic.HashSet<int>();
            foreach(var row in target){
                Assert.True(left.Add(numberOf(row)));
                Assert.Equal(1,numberOf(row)%2);
            }
            Assert.Equal(Rows/2,left.Count);
        }
    }
    /// <summary>キーは、そろえた行から作る。桁を見るキーでも、足した行を同じ行で見つけられる。</summary>
    [Fact,Trait("Category","Unit")]public void KeyComesFromNormalizedRow(){
        using var store=Create();
        using var data=store.CreatePartitionedSet<string,Shown>();
        using var target=data.Create();
        Assert.True(target.Add(new(1.00m)));
        Assert.True(target.ContainsKey("1"));
        Assert.False(target.ContainsKey("1.00"));
        Assert.True(target.Contains(new(1.0m)));
        Assert.False(target.Add(new(1.000m)));
        Assert.True(target.Remove(new Shown(1.00m)));
        Assert.Empty(target);
    }
    [Fact,Trait("Category","Unit")]public void OwnEqualityIsKept(){
        using var store=Create();
        {
            // 桁まで比べる型は、違うキーのまま
            using var data=store.CreatePartitionedHashSet<Exact>();
            using var target=data.Create();
            Assert.True(target.Add(new(1m)));
            Assert.True(target.Add(new(1.0m)));
            Assert.False(target.Contains(new(1.00m)));
            Assert.Equal([0,1],target.Select(static row=>(int)row.Price.Scale).Order());
        }
        {
            // 行が桁まで比べるなら、行の列は元の値のまま。キーだけをそろえて引く
            using var data=store.CreatePartitionedSet<decimal,ExactRow>();
            using var target=data.Create();
            Assert.True(target.Add(new(1.00m,"a")));
            Assert.False(target.Add(new(1.00m,"a")));
            Assert.Throws<global::Seamless.Database.PrimaryKeyViolationException>(()=>target.Add(new(1.0m,"a")));
            Assert.True(target.TryGetValue(1m,out var found));
            Assert.Equal(2,found.Key.Scale);
        }
        {
            // 行から参照しているクラスの中も、元の値のまま
            using var data=store.CreatePartitionedSet<Item,ItemRow>();
            using var target=data.Create();
            Assert.True(target.Add(new(new(1.00m,"a"),1)));
            Assert.True(target.TryGetValue(new(1m,"a"),out var found));
            Assert.Equal(2,found.Key.Price.Scale);
        }
    }
    [Fact,Trait("Category","Unit")]public void OverlappingColumnsAreRefused(){
        using var store=Create();
        Assert.Contains("overlapping",Assert.Throws<NotSupportedException>(()=>store.CreatePartitionedHashSet<Union>()).Message);
        Assert.Throws<NotSupportedException>(()=>store.CreatePartitioned<Union,int>());
        Assert.Throws<NotSupportedException>(()=>store.CreatePartitioned<int,Union>());
        Assert.Throws<NotSupportedException>(()=>store.CreatePartitionedSet<int,UnionRow>());
        Assert.Throws<NotSupportedException>(()=>store.CreatePartitioned<int,Union,RangeLock>("shared"));
    }
}
