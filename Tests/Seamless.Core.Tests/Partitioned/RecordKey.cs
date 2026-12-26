using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Text;
using MemoryPack;
namespace Test.Seamless.Partitioned;
using global::Seamless.Collections.Partitioned;
/// <summary>計算で作るキーを調べるとき、キーの計算に渡す値は、その型として正しい。壊れた decimal を足すと、試験のプロセスごと落ちる。</summary>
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
    /// <summary>計算に使う列は断り、使わない列は更新できる。</summary>
    [Fact,Trait("Category","Unit")]public void ColumnsOfComputedKeys(){
        Check<decimal,decimal,Sum>();
        Check<decimal?,decimal,NullableSum>();
        Check<(int,decimal),decimal,TupleSum>();
        Check<SqlDecimal,double,SqlSum>();
        Check<DateTimeOffset,long,Distance>();
        Check<bool,int,Flags>();
        static void Check<T,TKey,TOf>() where TOf:IKey<T,TKey>{
            Assert.NotNull(Set<TKey,Row<T,TKey,TOf>>.Columns(static row=>row.Number));
            Assert.Throws<NotSupportedException>(static ()=>Set<TKey,Row<T,TKey,TOf>>.Columns(static row=>row.Value));
            Assert.Throws<NotSupportedException>(static ()=>Set<TKey,Row<T,TKey,TOf>>.Columns(static row=>row.Number,static row=>row.Other));
        }
    }
    /// <summary>計算が例外にした値があると、どの列がキーか分からないので、列だけの更新を断る。行の追加と検索はできる。</summary>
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
    // ---- 渡される値 ----
    private struct Buffer{
        internal unsafe fixed bool Flags[5];
    }
    [InlineArray(3)]private struct Prices{
        private decimal first;
    }
    private readonly record struct Nested(byte Kind,decimal Price,(bool,DateTime?) Pair,TimeOnly At);
    /// <summary>渡された値を全部残す。</summary>
    private readonly struct Seen<T>:IKey<T,int>{
        internal static readonly List<T> Values=[];
        public static int Of(T value,T other){
            Values.Add(value);
            Values.Add(other);
            return Values.Count;
        }
    }
    [Fact,Trait("Category","Unit")]public unsafe void KeysReceiveValidValues(){
        Check<bool>(IsFlag);
        Check<bool?>(static value=>IsFlag(value.HasValue)&&IsFlag(value.GetValueOrDefault()));
        Check<decimal>(IsNumber);
        Check<decimal?>(static value=>IsFlag(value.HasValue)&&IsNumber(value.GetValueOrDefault()));
        Check<DateTime>(IsTime);
        Check<DateTimeOffset>(static value=>IsTime(value.UtcDateTime)&&IsTime(value.DateTime)&&value.Offset.Duration()<=TimeSpan.FromHours(14));
        Check<DateOnly>(static value=>value.DayNumber>=0&&value<=DateOnly.MaxValue);
        Check<TimeOnly>(static value=>value.Ticks>=0&&value<=TimeOnly.MaxValue);
        Check<Rune>(static value=>Rune.IsValid(value.Value));
        Check<SqlBoolean>(static value=>value.IsNull||value.ByteValue<=1);
        Check<SqlDecimal>(static value=>value.IsNull||value.Precision<=38&&value.Scale<=value.Precision&&SqlDecimal.Parse(value.ToString()).Equals(value));
        Check<SqlDateTime>(static value=>value.IsNull||IsTime(value.Value));
        Check<SqlInt32>(static value=>IsFlag(value.IsNull));
        Check<Nested>(static value=>IsNumber(value.Price)&&IsFlag(value.Pair.Item1)&&IsFlag(value.Pair.Item2.HasValue)&&IsTime(value.Pair.Item2.GetValueOrDefault())&&value.At<=TimeOnly.MaxValue);
        Check<Prices>(static value=>IsNumber(value[0])&&IsNumber(value[1])&&IsNumber(value[2]));
        Check<Buffer>(static value=>IsFlag(value.Flags[0])&&IsFlag(value.Flags[1])&&IsFlag(value.Flags[4]));
        static void Check<T>(Func<T,bool> isValid){
            // 呼ぶたびに違うキーになるので、どの列もキーの計算に使っていると見なされる
            Assert.Throws<NotSupportedException>(static ()=>Set<int,Row<T,int,Seen<T>>>.Columns(static row=>row.Value));
            Assert.True(Seen<T>.Values.Count>4);
            foreach(var value in Seen<T>.Values){
                Assert.True(isValid(value),typeof(T).ToString());
            }
        }
        static bool IsFlag(bool value)=>Unsafe.As<bool,byte>(ref value)<=1;
        static bool IsTime(DateTime value)=>value.Ticks>=0&&value<=DateTime.MaxValue;
        static bool IsNumber(decimal value){
            // 符号と、0から28の桁のほかのビットは0
            var flags=decimal.GetBits(value)[3];
            return (flags&0x7F00FFFF)==0&&(flags>>16&0xFF)<=28;
        }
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
        Assert.NotNull(Set<decimal,Sale>.Columns(static row=>row.Paid,static row=>row.Name));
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
}
