using System.Data.SqlTypes;
using System.Runtime.InteropServices;
using MemoryPack;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>行の列をそのまま渡すキーと、計算で作るキー。</summary>
public sealed partial class RecordKey{
    /// <summary>キーの計算を外から渡す行。</summary>
    private interface IKey<T,TKey>{
        static abstract TKey Of(T value,T other);
    }
    private readonly record struct Row<T,TKey,TOf>(int Number,T Value,T Other):IRecord<TKey> where TOf:IKey<T,TKey>{
        public TKey Key{get=>TOf.Of(this.Value,this.Other);init=>throw new NotSupportedException();}
    }
    private readonly struct Sum:IKey<decimal,decimal>{
        public static decimal Of(decimal value,decimal other)=>value+other;
    }
    private readonly struct NullableSum:IKey<decimal?,decimal>{
        public static decimal Of(decimal? value,decimal? other)=>value.GetValueOrDefault()+other.GetValueOrDefault();
    }
    private readonly struct TupleSum:IKey<(int,decimal),decimal>{
        public static decimal Of((int,decimal) value,(int,decimal) other)=>value.Item2+other.Item2;
    }
    private readonly struct SqlSum:IKey<SqlDecimal,double>{
        public static double Of(SqlDecimal value,SqlDecimal other){
            if(value.IsNull||other.IsNull){
                return 0;
            }else{
                return (value+other).ToDouble();
            }
        }
    }
    private readonly struct Distance:IKey<DateTimeOffset,long>{
        public static long Of(DateTimeOffset value,DateTimeOffset other)=>value.ToOffset(TimeSpan.FromHours(9)).Ticks-other.ToUniversalTime().Ticks;
    }
    private readonly struct Flags:IKey<bool,int>{
        public static int Of(bool value,bool other)=>new[]{0,1}[Convert.ToByte(value)]*2+new[]{0,1}[Convert.ToByte(other)];
    }
    /// <summary>決めた曜日のほかは受け付けない。</summary>
    private readonly struct Days:IKey<DayOfWeek,int>{
        public static int Of(DayOfWeek value,DayOfWeek other)=>Number(value)*7+Number(other);
        private static int Number(DayOfWeek day){
            if(Enum.IsDefined(day)){
                return (int)day;
            }else{
                throw new ArgumentOutOfRangeException(nameof(day));
            }
        }
    }
    /// <summary>計算で作るキーでは、計算に使わない列も断る。まれな値のときだけ使う列を、確かに見分けられないため。</summary>
    [Fact,Trait("Category","Unit")]public void ColumnsOfComputedKeys(){
        Check<decimal,decimal,Sum>();
        Check<decimal?,decimal,NullableSum>();
        Check<(int,decimal),decimal,TupleSum>();
        Check<SqlDecimal,double,SqlSum>();
        Check<DateTimeOffset,long,Distance>();
        Check<bool,int,Flags>();
        static void Check<T,TKey,TOf>() where TOf:IKey<T,TKey>{
            Assert.Throws<NotSupportedException>(static ()=>Set<TKey,Row<T,TKey,TOf>>.Columns(static row=>row.Number));
            Assert.Throws<NotSupportedException>(static ()=>Set<TKey,Row<T,TKey,TOf>>.Columns(static row=>row.Value));
            Assert.Throws<NotSupportedException>(static ()=>Set<TKey,Row<T,TKey,TOf>>.Columns(static row=>row.Number,static row=>row.Other));
        }
    }
    /// <summary>ある値を断る計算のキーでも、行の追加と検索はできる。列だけの更新は断る。</summary>
    [Fact,Trait("Category","Unit")]public void ColumnsAreRefusedWhenTheKeyThrows(){
        Assert.Throws<NotSupportedException>(static ()=>Set<int,Row<DayOfWeek,int,Days>>.Columns(static row=>row.Number));
        using var store=StoreExtensions.Create();
        using var data=store.CreatePartitionedSet<int,Row<DayOfWeek,int,Days>>();
        using var target=data.Create();
        var given=new Row<DayOfWeek,int,Days>(1,DayOfWeek.Friday,DayOfWeek.Monday);
        Assert.True(target.Add(given));
        Assert.True(target.TryGetValue(36,out var found));
        Assert.Equal(given,found);
    }
    // ---- 可変長の行 ----
    [MemoryPackable]internal readonly partial record struct Sale(string Name,decimal Net,decimal? Tax,bool Paid):IRecord<decimal>{
        [MemoryPackIgnore]public decimal Key{get=>this.Net+this.Tax.GetValueOrDefault();init=>throw new NotSupportedException();}
    }
    /// <summary>キーの1つの列は行の列のまま、もう1つの列は計算で作る。</summary>
    [MemoryPackable]internal readonly partial record struct SaleKey(DateTime Day,decimal Net,bool Odd);
    [MemoryPackable]internal readonly partial record struct DailySale(string? Note,DateTime At,decimal Net,bool A,bool B,bool C):IRecord<SaleKey>{
        [MemoryPackIgnore]public SaleKey Key{get=>new(this.At.Date,this.Net,this.A^this.B^this.C);init=>throw new NotSupportedException();}
    }
    /// <summary>絶対値と丸めた値。</summary>
    [MemoryPackable]internal readonly partial record struct Amount(string Name,decimal Value):IRecord<decimal>{
        [MemoryPackIgnore]public decimal Key{get=>Math.Abs(this.Value);init=>throw new NotSupportedException();}
    }
    [MemoryPackable]internal readonly partial record struct Rounded(string Name,decimal Value):IRecord<decimal>{
        [MemoryPackIgnore]public decimal Key{get=>decimal.Round(this.Value,2);init=>throw new NotSupportedException();}
    }
    /// <summary>長さの変わる行でも、足した行がそのまま戻る。</summary>
    [Fact,Trait("Category","Unit")]public void VariableRows(){
        Follow<decimal,Sale>(static i=>new("n"+i,i+0.5m,Tax(i),i%2==0));
        Follow<SaleKey,DailySale>(static i=>new(null,StoreExtensions.Start.AddHours(i),i+0.25m,(i&1)!=0,(i&2)!=0,(i&4)!=0));
        Follow<decimal,Amount>(static i=>new("n"+i,-i-0.5m));
        Follow<decimal,Rounded>(static i=>new("n"+i,i+0.123m));
        Assert.Throws<NotSupportedException>(static ()=>Set<decimal,Sale>.Columns(static row=>row.Tax));
        Assert.Throws<NotSupportedException>(static ()=>Set<decimal,Sale>.Columns(static row=>row.Paid,static row=>row.Name));
        static decimal? Tax(int i){
            if(i%3==0){
                return null;
            }else{
                return 0.25m;
            }
        }
        static void Follow<TKey,TRecord>(Func<int,TRecord> create) where TRecord:IRecord<TKey>{
            const int Count=1000;
            using var store=StoreExtensions.Create();
            using var data=store.CreatePartitionedSet<TKey,TRecord>();
            using var target=data.Create();
            for(var i=0;i<Count;i++){
                Assert.True(target.Add(create(i)));
            }
            for(var i=0;i<Count;i++){
                Assert.True(target.TryGetValue(create(i).Key,out var found));
                Assert.Equal(create(i),found);
            }
            Assert.Equal(Count,target.Select(static row=>row).ToHashSet().Count);
            for(var i=0;i<Count;i+=2){
                Assert.True(target.RemoveKey(create(i).Key));
            }
            Assert.Equal(Count/2,target.Count);
        }
    }
    // ---- 列とふだん同じ値になる計算のキー ----
    [MemoryPackable]internal readonly partial record struct Distinct(string Name,int Value):IRecord<int>{
        [MemoryPackIgnore]public int Key{get=>Math.Abs(this.Value);init=>throw new NotSupportedException();}
    }
    [MemoryPackable]internal readonly partial record struct Member(string? Nick,string Name,int Number):IRecord<string>{
        [MemoryPackIgnore]public string Key{get=>this.Nick??this.Name;init=>throw new NotSupportedException();}
    }
    /// <summary>1つの値だけを別のキーに変える。見本の値を何通り試しても見つからない。</summary>
    [MemoryPackable]internal readonly partial record struct Rarely(string Name,int Value):IRecord<int>{
        [MemoryPackIgnore]public int Key{
            get{
                if(this.Value==1_234_567){
                    return 0;
                }else{
                    return this.Value;
                }
            }
            init=>throw new NotSupportedException();
        }
    }
    /// <summary>1つの値のときだけ、別の列をキーにする。固定長の行と可変長の行。</summary>
    private readonly record struct Switched(int Id,int Quantity):IRecord<int>{
        public int Key{get=>KeyOf(this.Id,this.Quantity);init=>throw new NotSupportedException();}
        internal static int KeyOf(int id,int quantity){
            if(id==1_234_567){
                return quantity;
            }else{
                return id;
            }
        }
    }
    [MemoryPackable]internal readonly partial record struct SwitchedText(string Name,int Id,int Quantity):IRecord<int>{
        [MemoryPackIgnore]public int Key{get=>Switched.KeyOf(this.Id,this.Quantity);init=>throw new NotSupportedException();}
    }
    [MemoryPackable]internal readonly partial record struct PairKey(string Name,int Number);
    /// <summary>キーの1つの列は行の列のまま、もう1つは計算で作る。</summary>
    [MemoryPackable]internal readonly partial record struct Half(string Name,int Number):IRecord<PairKey>{
        [MemoryPackIgnore]public PairKey Key{get=>new(this.Name,Math.Abs(this.Number));init=>throw new NotSupportedException();}
    }
    /// <summary>受け取った値を変えて持つキー。</summary>
    [MemoryPackable]internal readonly partial struct Folded:IEquatable<Folded>{
        public string Name{get;}
        public Folded(string name)=>this.Name=name.ToLowerInvariant();
        public bool Equals(Folded other)=>this.Name==other.Name;
        public override bool Equals(object? other)=>other is Folded folded&&this.Equals(folded);
        public override int GetHashCode()=>this.Name.GetHashCode();
    }
    [MemoryPackable]internal readonly partial record struct Titled(string Name,int Number):IRecord<Folded>{
        [MemoryPackIgnore]public Folded Key{get=>new(this.Name);init=>throw new NotSupportedException();}
    }
    /// <summary>書き出すと一部が消えるキー。</summary>
    [MemoryPackable]internal readonly partial record struct LossyKey(string Name,[property:MemoryPackIgnore]int Number){
        [MemoryPackConstructor]public LossyKey(string name):this(name,0){
        }
    }
    [MemoryPackable]internal readonly partial record struct Lossy(string Name,int Number):IRecord<LossyKey>{
        [MemoryPackIgnore]public LossyKey Key{get=>new(this.Name,this.Number);init=>throw new NotSupportedException();}
    }
    /// <summary>行からはそのまま作り、読み戻すときに値を変えるキー。</summary>
    [MemoryPackable]internal readonly partial record struct ReshapedKey{
        public string Name{get;}
        public int Number{get;}
        public ReshapedKey(int number,string name){
            this.Name=name;
            this.Number=number;
        }
        [MemoryPackConstructor]public ReshapedKey(string name,int number){
            this.Name=name.Trim();
            this.Number=number;
        }
    }
    [MemoryPackable]internal readonly partial record struct Reshaped(string Name,int Number):IRecord<ReshapedKey>{
        [MemoryPackIgnore]public ReshapedKey Key{get=>new(this.Number,this.Name);init=>throw new NotSupportedException();}
    }
    /// <summary>列の場所が重なっていて、片方の値しか残らないキー。</summary>
    [StructLayout(LayoutKind.Explicit)]internal readonly record struct OverlappedKey{
        [FieldOffset(0)]private readonly int first;
        [FieldOffset(0)]private readonly int second;
        public OverlappedKey(int first,int second){
            this.first=first;
            this.second=second;
        }
    }
    [MemoryPackable]internal readonly partial record struct Overlapped(string Name,int A,int B):IRecord<OverlappedKey>{
        [MemoryPackIgnore]public OverlappedKey Key{get=>new(this.A,this.B);init=>throw new NotSupportedException();}
    }
    /// <summary>行の全体がキーで、読み戻すときに値を変える。</summary>
    [MemoryPackable]internal readonly partial record struct Rebuilt:IRecord<Rebuilt>{
        public string Name{get;}
        [MemoryPackConstructor]public Rebuilt(string name)=>this.Name=name.Trim();
        public Rebuilt(string name,int count)=>this.Name=name+new string(' ',count);
        [MemoryPackIgnore]public Rebuilt Key{get=>this;init=>throw new NotSupportedException();}
    }
    /// <summary>行を足すと、キーと違う値の列も、足したとおりに戻る。</summary>
    [Fact,Trait("Category","Unit")]public void ComputedKeysKeepEveryColumn(){
        Check<int,Distinct>(new("a",-5),new("b",5),new("c",int.MinValue+1),new("d",0));
        Check<string,Member>(new(null,"name",1),new("nick","name",2),new("nick",null!,3),new("","name",4));
        Check<int,Rarely>(new("a",1_234_567),new("b",1),new("c",0));
        Check<PairKey,Half>(new("a",-5),new("b",5));
        Check<Folded,Titled>(new("ABC",1),new("abc",2),new("Def",3));
        Check<LossyKey,Lossy>(new("a",5),new("b",0));
        Check<ReshapedKey,Reshaped>(new(" a ",1),new("b",2));
        // 列の重なったキーは、どの列の値を書けばよいか決まらないので、作るときに断る
        using(var refusing=StoreExtensions.Create()){
            Assert.Contains("重なっている",Assert.Throws<NotSupportedException>(()=>refusing.CreatePartitionedSet<OverlappedKey,Overlapped>()).Message);
        }
        Check<Rebuilt,Rebuilt>(new Rebuilt("a",2),new Rebuilt("b"));
        // 計算で作るキーでは、列だけの更新はキーを変えてしまうことがあるので断る
        Assert.Throws<NotSupportedException>(static ()=>Set<int,Distinct>.Columns(static row=>row.Value));
        Assert.Throws<NotSupportedException>(static ()=>Set<string,Member>.Columns(static row=>row.Nick));
        Assert.Throws<NotSupportedException>(static ()=>Set<string,Member>.Columns(static row=>row.Name));
        Assert.Throws<NotSupportedException>(static ()=>Set<PairKey,Half>.Columns(static row=>row.Name));
        Assert.Throws<NotSupportedException>(static ()=>Set<string,Member>.Columns(static row=>row.Number));
        Assert.Throws<NotSupportedException>(static ()=>Set<PairKey,Half>.Columns(static row=>row.Number));
        // まれな値のときだけ使う列。許すと、更新した後の行のキーが、置いてある場所のキーと食い違う
        Assert.Throws<NotSupportedException>(static ()=>Set<int,Switched>.Columns(static row=>row.Quantity));
        Assert.Throws<NotSupportedException>(static ()=>Set<int,SwitchedText>.Columns(static row=>row.Quantity));
        static void Check<TKey,TRecord>(params TRecord[] rows) where TRecord:IRecord<TKey>{
            using var store=StoreExtensions.Create();
            using var data=store.CreatePartitionedSet<TKey,TRecord>();
            using var target=data.Create();
            foreach(var row in rows){
                target.Clear();
                Assert.True(target.Add(row));
                Assert.True(target.TryGetValue(row.Key,out var found));
                Assert.Equal(row,found);
                Assert.Equal(row,Assert.Single(target));
            }
        }
    }
    // ---- 列そのもののキー ----
    [MemoryPackable]internal readonly partial record struct Direct(string Key,int Value):IRecord<string>;
    [MemoryPackable]internal readonly partial record struct Block(string Name,int Value):IRecord<string>{
        [MemoryPackIgnore]public string Key{
            get{
                var name=this.Name;
                return name;
            }
            init=>throw new NotSupportedException();
        }
    }
    [MemoryPackable]internal readonly partial record struct Composite(int Value,string Name,int Number):IRecord<PairKey>{
        [MemoryPackIgnore]public PairKey Key{get=>new(this.Name,this.Number);init=>throw new NotSupportedException();}
    }
    [MemoryPackable]internal readonly partial record struct Tuple(int Value,string Name,int Number):IRecord<(string,int)>{
        [MemoryPackIgnore]public (string,int) Key{get=>(this.Name,this.Number);init=>throw new NotSupportedException();}
    }
    [MemoryPackable]internal readonly partial record struct Generic<T>(int Value,T Item):IRecord<T>{
        [MemoryPackIgnore]public T Key{get=>this.Item;init=>throw new NotSupportedException();}
    }
    [MemoryPackable]internal readonly partial record struct Everything(string Name,int Number):IRecord<Everything>{
        [MemoryPackIgnore]public Everything Key{get=>this;init=>throw new NotSupportedException();}
    }
    /// <summary>キーに同じ値がある列は、2度書かない。</summary>
    [Fact,Trait("Category","Unit")]public void PlainKeysAreStoredOnce(){
        // 可変長の列は、中身の前に8バイトの場所と長さを置く
        Check<string,Direct>(new("name",1),4);
        Check<string,Block>(new("name",1),4);
        Check<PairKey,Composite>(new(1,"name",2),4);
        Check<(string,int),Tuple>(new(1,"name",2),4);
        Check<string,Generic<string>>(new(1,"name"),4);
        Check<Everything,Everything>(new("name",2),0);
        // 計算で作るキーでは、全部の列を書く
        Check<int,Distinct>(new("name",-1),4+8+4);
        Check<PairKey,Half>(new("name",-1),4+8+4);
        Check<LossyKey,Lossy>(new("name",-1),4+8+4);
        static void Check<TKey,TRecord>(TRecord row,int restBytes) where TRecord:IRecord<TKey>{
            using var store=StoreExtensions.Create();
            using var data=store.CreatePartitionedSet<TKey,TRecord>();
            using var target=data.Create();
            Assert.True(target.Add(row));
            var stored=Set<TKey,TRecord>.CreateStoredRow();
            Assert.True(target.TryReadStoredRow(row.Key,stored));
            Assert.Equal(row,stored.ToItem());
            Assert.True(restBytes==stored.Bytes.Length-stored.Key.Bytes.Length,typeof(TRecord)+" "+(stored.Bytes.Length-stored.Key.Bytes.Length));
        }
    }
}
