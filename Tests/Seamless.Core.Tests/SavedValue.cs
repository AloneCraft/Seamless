using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using Seamless.Collections.Partitioned;
using Seamless.Collections.Serializers;
using RowShapeType=Seamless.Collections.RowShape;
namespace Test.Seamless;
/// <summary>参照を含まない値を、Seamless が決めた形で書く部品。期待するバイトは、.NET の並びから作らずに文字列で固定する。</summary>
public sealed class SavedValue{
    private static readonly DateTime Time=new(2026,12,26,1,2,3);
    private static readonly DateTimeOffset NewYork=new(Time,TimeSpan.FromHours(-5));
    private static readonly Guid Mark=new("00112233-4455-6677-8899-aabbccddeeff");
    private const string TimeHex="80F758DAEB62DF08";
    private const string NewYorkHex="80FF2EC31563DF08 D4FE 000000000000";
    private const string MarkHex="33221100 5544 7766 8899AABBCCDDEEFF";
    public enum Small:byte{None,One}
    public enum Wide:long{None,Last=-2}
    public readonly record struct Tight(int First,int Second);
    public readonly record struct Gapped(byte First,long Second,short Third);
    public readonly record struct Numbers3(long First,long Second,long Third);
    public readonly record struct Row(byte Flag,DateTimeOffset At,decimal? Price,DateTime Made,int Count);
    public readonly record struct Outer(byte First,Gapped Inner,Small Kind,Tight? Optional,(byte Left,DateTimeOffset Right) Pair);
    public readonly record struct Numbers(short First,Int128 Second);
    public readonly record struct Empty;
    [StructLayout(LayoutKind.Sequential,Pack=1)]public readonly record struct Packed(byte First,int Second,long Third);
    [StructLayout(LayoutKind.Sequential,Size=32)]public readonly record struct Longer(int First);
    [StructLayout(LayoutKind.Explicit)]public record struct Placed{
        [FieldOffset(8)]public int First;
        [FieldOffset(0)]public long Second;
    }
    [StructLayout(LayoutKind.Explicit)]public record struct Overlapped{
        [FieldOffset(0)]public int First;
        [FieldOffset(2)]public short Second;
    }
    public readonly record struct HoldsOverlapped(int First,Overlapped? Second);
    [InlineArray(3)]public struct Three<T>{
        private T first;
    }
    public record struct HoldsThree(byte First,Three<short> Second);
    public unsafe struct Fixed{
        public byte First;
        public fixed int Second[3];
        public fixed char Third[2];
    }
    public readonly record struct HoldsText(int First,string Second);
    public readonly record struct HoldsVector(int First,Vector128<int> Second);
    [Fact,Trait("Category","Unit")]public void Serialize(){
        {
            // 全部の値1つの型
            Same("01",true);
            Same("4230",'あ');
            Same("FE",(byte)0xFE);
            Same("FE",(sbyte)-2);
            Same("FEFF",(short)-2);
            Same("3412",(ushort)0x1234);
            Same("FEFFFFFF",-2);
            Same("78563412",0x12345678U);
            Same("FEFFFFFFFFFFFFFF",-2L);
            Same("EFCDAB8967452301",0x0123456789ABCDEFUL);
            Same("FEFFFFFFFFFFFFFF",(nint)(-2));
            Same("0300000000000000",(nuint)3);
            Same("FEFFFFFFFFFFFFFF FFFFFFFFFFFFFFFF",(Int128)(-2));
            Same("0200000000000000 0100000000000000",new UInt128(1,2));
            Same("003E",(Half)1.5);
            Same("000000C0",-2F);
            Same("000000000000F83F",1.5D);
            Same("00000200 03000000 01000000 02000000",new decimal(1,2,3,false,2));
            Same("00000480 00000000 01000000 00000000",-0.0001M);
            Same("00000000 FFFFFFFF FFFFFFFF FFFFFFFF",decimal.MaxValue);
            Same(MarkHex,Mark);
            Same("00F82917D6FFFFFF",TimeSpan.FromMinutes(-300));
            Same("874A0B00",new DateOnly(2026,12,26));
            Same("80B714AB08000000",new TimeOnly(1,2,3));
            Same("01",Small.One);
            Same("FEFFFFFFFFFFFFFF",Wide.Last);
        }
        {
            // 日時は、時刻と種類
            Same(TimeHex,Time);
            Same("80F758DAEB62DF48",DateTime.SpecifyKind(Time,DateTimeKind.Utc));
            Same("80F758DAEB62DF88",DateTime.SpecifyKind(Time,DateTimeKind.Local));
            Same("0000000000000000",DateTime.MinValue);
            Same("FF3F37F47528CA2B",DateTime.MaxValue);
        }
        {
            // 時差は2バイト。.NET 10 のメモリでは4バイトなので、負の時差でバイトが違う
            Same(NewYorkHex,NewYork,false);
            Same("804F716AA062DF08 1C02 000000000000",new DateTimeOffset(Time,TimeSpan.FromHours(9)),false);
            Same("803D1CFEEB62DF08 FFFF 000000000000",new DateTimeOffset(Time,TimeSpan.FromMinutes(-1)),false);
            Same("0000000000000000 0000 000000000000",DateTimeOffset.MinValue,false);
            Same("FF3F37F47528CA2B 0000 000000000000",DateTimeOffset.MaxValue,false);
        }
        {
            // null になる値。null の見えない中身は0にする
            Same<int?>("01000000 FEFFFFFF",-2);
            Same<int?>("00000000 00000000",null);
            Same<bool?>("0101",true);
            Same<bool?>("0000",null);
            Same<Small?>("0101",Small.One);
            Same<Guid?>("01000000"+MarkHex,Mark);
            Same<DateOnly?>("01000000 874A0B00",new DateOnly(2026,12,26));
            Same<decimal?>("0100000000000000 00000480 00000000 01000000 00000000",-0.0001M);
            Same<DateTimeOffset?>("0100000000000000"+NewYorkHex,NewYork,false);
            Same<DateTimeOffset?>(new string('0',48),null,false);
            SameHidden<long>();
            SameHidden<decimal>();
            SameHidden<DateTime>();
            SameHidden<DateTimeOffset>();
            SameHidden<Outer>();
        }
        {
            // すき間は、中に何があっても0にする
            Same("01000000 02000000",new Tight(1,2));
            Same("0100000000000000 0200000000000000 0300000000000000",new Gapped(1,2,3));
            Same("0100000000000000 0000000000000000 FEFFFFFFFFFFFFFF FFFFFFFFFFFFFFFF",new Numbers(1,-2));
            Same("00",new Empty());
        }
        {
            // 詰めた型、長さや場所を指定した型も、宣言した順に自然な位置合わせで置く
            Same("01000000 02000000 0300000000000000",new Packed(1,2,3),false);
            Same("01000000",new Longer(1),false);
            Same("01000000 00000000 0200000000000000",new Placed{First=1,Second=2},false);
        }
        {
            // 日時や組を持つ型は、.NET が列を並べ替えることがある
            Same("0100000000000000"+NewYorkHex+"0100000000000000 00000480 00000000 01000000 00000000"+TimeHex+"0700000000000000",new Row(1,NewYork,-0.0001M,Time,7),false);
            Same("0100000000000000"+NewYorkHex+"0000000000000000 00000000 00000000 00000000 00000000"+TimeHex+"0700000000000000",new Row(1,NewYork,null,Time,7),false);
            Same("0100000000000000 0200000000000000",((byte)1,2L),false);
            Same("01000000 02000000",new KeyValuePair<byte,int>(1,2));
        }
        {
            // 入れ子の構造体
            Same("0100000000000000 0200000000000000 0300000000000000 0400000000000000 01 000000 01000000 05000000 06000000 0700000000000000"+NewYorkHex,
                new Outer(1,new(2,3,4),Small.One,new(5,6),(7,NewYork)),false);
        }
        {
            // InlineArray。長い列は要素ごとに変換する
            Same("0100 0200 0300",Fill<short>(1,2,3));
            Same("01000100 02000300",new HoldsThree(1,Fill<short>(1,2,3)));
            Same("0100000000000000 0200000000000000 0300000000000000 0400000000000000 0500000000000000 0600000000000000 0700000000000000 0800000000000000 0900000000000000",
                Fill<Gapped>(new(1,2,3),new(4,5,6),new(7,8,9)));
            Same("0101 0000 0100",Fill<bool?>(true,null,false));
            Same(NewYorkHex+"0000000000000000 0000 000000000000"+NewYorkHex,Fill(NewYork,DateTimeOffset.MinValue,NewYork),false);
            Same("0100000000000000 0100000000000000 0100000000000000 0000000000000000 0000000000000000 0000000000000000 0100000000000000 0200000000000000 0200000000000000",
                Fill<Pair?>(new Pair(1,1),null,new Pair(2,2)));
        }
        {
            // 固定長の配列
            var value=new Fixed{First=1};
            unsafe{
                for(var i=0;i<3;i++){
                    value.Second[i]=i+2;
                }
                value.Third[0]='あ';
                value.Third[1]='A';
            }
            Same("01000000 02000000 03000000 04000000 4230 4100",value);
        }
        {
            // 値をそのまま渡せる型では、写しを作らない
            var value=new Tight(1,2);
            var bytes=SavedValue<Tight>.Serialize(ref value);
            Assert.True(Unsafe.AreSame(ref Unsafe.As<Tight,byte>(ref value),ref MemoryMarshal.GetReference(bytes)));
        }
        {
            // 新しく書いた配列は、次に書いても変わらない
            var first=NewYork;
            var second=DateTimeOffset.MinValue;
            var bytes=SavedValue<DateTimeOffset>.Serialize(ref first);
            SavedValue<DateTimeOffset>.Serialize(ref second);
            Assert.Equal(Hex(NewYorkHex),Convert.ToHexString(bytes));
        }
        {
            // 見本の値でも、まとめて写したときと変換したときが同じになる
            SameSamples<Row>();
            SameSamples<Outer>();
            SameSamples<Numbers>();
            SameSamples<Packed>();
            SameSamples<(int,decimal,Guid?,DateOnly,TimeOnly,TimeSpan,Half)>();
            SameSamples<(nint,UInt128,char,sbyte,float?,Wide,DateTime?,double)>();
        }
        {
            // 日時の速い道が、今の .NET で使えること。使えない .NET でも値は同じだが、読むのが遅くなる
            Assert.True(SavedOffset.IsKnown);
            // 時差の両端と、世界標準時の両端
            var limit=TimeSpan.FromHours(14);
            foreach(var at in new[]{DateTimeOffset.MinValue,DateTimeOffset.MaxValue,DateTimeOffset.MinValue.ToOffset(limit),DateTimeOffset.MaxValue.ToOffset(-limit),new(Time,TimeSpan.Zero),new(Time,limit),new(Time,-limit),new(Time,TimeSpan.FromMinutes(-1)),NewYork}){
                SamePaths(at);
                SamePaths<DateTimeOffset?>(at);
                SamePaths(new Row(1,at,-1.50M,Time,-2));
                SamePaths(((byte)1,at,2L,at,3));
                SamePaths(Fill(at,NewYork,at));
            }
        }
    }
    [Fact,Trait("Category","Unit")]public void Deserialize(){
        {
            // 夏時間の終わりに2回ある時刻の印は、公開された入口では見えない。写すときは残り、変換するときは2として読まずに断る
            var bytes=Convert.FromHexString("80F758DAEB62DFC8");
            var value=SavedValue<DateTime>.Deserialize(bytes);
            Assert.Equal(DateTimeKind.Local,value.Kind);
            Assert.Equal(bytes,SavedValue<DateTime>.Serialize(ref value).ToArray());
            Assert.Throws<ArgumentException>(()=>SavedLayout<DateTime,NoCopies>.Deserialize(bytes));
        }
        {
            // 時差が正しくないバイトは、別の値として読まない
            Assert.ThrowsAny<ArgumentException>(static ()=>SavedValue<DateTimeOffset>.Deserialize(Convert.FromHexString(Hex(TimeHex+"FF7F 000000000000"))));
        }
        {
            // 範囲の外の時刻と時差は、速い道でも、公開された入口だけの道でも、同じ例外になる
            var last=DateTime.MaxValue.Ticks;
            foreach(var (ticks,minutes) in new (long,short)[]{(-1,0),(long.MinValue,0),(long.MaxValue,0),(last+1,0),(0,-1),(last,1),(Time.Ticks,841),(Time.Ticks,-841),(Time.Ticks,short.MinValue)}){
                SameFailure<DateTimeOffset>(0,ticks,minutes);
                SameFailure<Row>(8,ticks,minutes);
                SameFailure<(int,DateTimeOffset)>(8,ticks,minutes);
            }
        }
        {
            // 使わない6バイトに何かあっても、2つの道の値は同じ
            var bytes=Convert.FromHexString(Hex(TimeHex+"0000 EEEEEEEEEEEE"));
            SameValue(new DateTimeOffset(Time,TimeSpan.Zero),SavedValue<DateTimeOffset>.Deserialize(bytes));
            SameValue(new DateTimeOffset(Time,TimeSpan.Zero),SavedLayout<DateTimeOffset,NoCopies>.Deserialize(bytes));
        }
        {
            // 選んだ列だけを読むときは、間にある列と、後ろから選んだ列の間に触らない
            var type=typeof(Numbers3);
            var fields=RowSamples.Fields(type).ToArray();
            foreach(var order in new int[][]{[0,2],[2,0]}){
                var plan=SavedPlan.Of(order.Select(i=>new PlacedColumn(fields[i].FieldType,fields[i],i*8,i*8)),24);
                var from=new Numbers3(1,2,3);
                var to=new Numbers3(-1,-2,-3);
                plan.Read(ref Unsafe.As<Numbers3,byte>(ref from),ref Unsafe.As<Numbers3,byte>(ref to));
                Assert.Equal(new(1,-2,3),to);
            }
        }
        {
            // 長さが違えば断る
            foreach(var length in new[]{0,3,5}){
                Assert.Throws<ArgumentException>(()=>SavedValue<int>.Deserialize(new byte[length]));
            }
            foreach(var length in new[]{0,15,17}){
                Assert.Throws<ArgumentException>(()=>SavedValue<DateTimeOffset>.Deserialize(new byte[length]));
            }
        }
    }
    [Fact,Trait("Category","Unit")]public void Columns(){
        {
            // 番号、種類、場所、長さ。利用者の構造体と組は中の列まで開く
            Assert.Equal([
                new(1,"First","System.Byte",0,1),
                new(2,"Inner.First","System.Byte",8,1),
                new(3,"Inner.Second","System.Int64",16,8),
                new(4,"Inner.Third","System.Int16",24,2),
                new(5,"Kind","enum:System.Byte",32,1),
                new(6,"Optional","System.Nullable<{System.Int32,System.Int32}>",36,12),
                new(7,"Pair.Item1","System.Byte",48,1),
                new(8,"Pair.Item2","System.DateTimeOffset",56,16)
            ],SavedLayout<Outer,DetectedCopies>.Columns);
            Assert.Equal(72,SavedLayout<Outer,DetectedCopies>.Length);
        }
        {
            // 同じ型を続けて置く列は、全体で1つ
            Assert.Equal([new(1,"First","System.Byte",0,1),new(2,"Second","System.Int32[3]",4,12),new(3,"Third","System.Char[2]",16,4)],SavedLayout<Fixed,DetectedCopies>.Columns);
            Assert.Equal([new(1,"","{System.Byte,System.Int64,System.Int16}[3]",0,72)],SavedLayout<Three<Gapped>,DetectedCopies>.Columns);
        }
        {
            // 値1つの型
            Assert.Equal([new(1,"","System.DateTimeOffset",0,16)],SavedLayout<DateTimeOffset,DetectedCopies>.Columns);
            Assert.Equal([new(1,"","System.Nullable<System.Decimal>",0,24)],SavedLayout<decimal?,DetectedCopies>.Columns);
        }
    }
    [Fact,Trait("Category","Unit")]public void Refusal(){
        {
            // 重なった列。入れ子と Nullable の中も見つける
            Refused<Overlapped>("重なっている");
            Refused<HoldsOverlapped>("重なっている");
        }
        {
            // 参照を含む型と、.NET が中の持ち方を決める型
            Refused<string>("参照を含む");
            Refused<HoldsText>("参照を含む");
            Refused<HoldsVector>("版で変わりうる");
            Refused<Complex>("版で変わりうる");
            Refused<Rune?>("版で変わりうる");
        }
        {
            // 大きい桁が先の CPU
            Assert.Contains("大きい桁",SavedLayout.Refusal(typeof(int),false));
            Assert.Null(SavedLayout.Refusal(typeof(int),true));
        }
    }
    [Fact,Trait("Category","Unit")]public void RowShape(){
        {
            // 目録に、書き方の名前と、決めた形の場所と長さを書ける
            var shape=RowShapeType.With<int,SavedValue<int>,Row,SavedValue<Row>>();
            Assert.Equal("SavedValue",shape.Row!.Encoding);
            Assert.Equal([
                new("Flag","System.Byte",0,1),new("At","System.DateTimeOffset",8,16),new("Price","System.Nullable<System.Decimal>",24,24),
                new("Made","System.DateTime",48,8),new("Count","System.Int32",56,4)
            ],shape.Row.Columns);
            Assert.All(shape.Row.Samples,static sample=>Assert.True(sample.Reads,sample.Bytes));
            Assert.Null(shape.Difference(shape));
        }
        {
            // 既定の書き方の形は変わらず、決めた形とは違う形とみなす
            var before=RowShapeType.Of<Row>();
            Assert.Equal("Memory",before.Key.Encoding);
            Assert.Contains("書き方が Memory から SavedValue",before.Difference(RowShapeType.KeyWith<Row,SavedValue<Row>>()));
        }
    }
    private readonly record struct Pair(byte First,long Second);
    private static string Hex(string text)=>text.Replace(" ","");
    private static Three<T> Fill<T>(T first,T second,T third){
        var items=new Three<T>();
        items[0]=first;
        items[1]=second;
        items[2]=third;
        return items;
    }
    /// <summary>まとめて写せる列を写しても、全部の列を変換しても、同じバイトと同じ値になること。</summary>
    private static void Same<T>(string text,T value,bool isPlain=true){
        var expected=Hex(text);
        Assert.Equal(isPlain,SavedLayout<T,DetectedCopies>.IsPlain);
        Assert.False(SavedLayout<T,NoCopies>.IsPlain&&expected!="00");
        FillGaps(ref value);
        Assert.Equal(expected,Convert.ToHexString(SavedValue<T>.Serialize(ref value)));
        Assert.Equal(expected,Convert.ToHexString(SavedLayout<T,NoCopies>.Serialize(ref value)));
        var bytes=Convert.FromHexString(expected);
        SameValue(value,SavedValue<T>.Deserialize(bytes));
        SameValue(value,SavedLayout<T,NoCopies>.Deserialize(bytes));
    }
    /// <summary>すき間のほかの、メモリのバイトが全部同じこと。<c>DateTimeOffset</c> の時差や <c>DateTime</c> の種類の違いも見つける。</summary>
    private static void SameValue<T>(T expected,T actual){
        Padding<T>.Clear(ref expected);
        Padding<T>.Clear(ref actual);
        Assert.Equal(Memory(ref expected).ToArray(),Memory(ref actual).ToArray());
    }
    private static Span<byte> Memory<T>(ref T value)=>MemoryMarshal.CreateSpan(ref Unsafe.As<T,byte>(ref value),Unsafe.SizeOf<T>());
    private static void FillGaps<T>(ref T value){
        var mask=new byte[Unsafe.SizeOf<T>()];
        Padding.Mark(typeof(T),mask);
        var bytes=Memory(ref value);
        for(var i=0;i<mask.Length;i++){
            if(mask[i]==0){
                bytes[i]=0xEE;
            }else{
            }
        }
    }
    /// <summary>null の見えない中身がでたらめでも、全部0で書くこと。</summary>
    private static void SameHidden<T>() where T:struct{
        T? value=null;
        Memory(ref value)[1..].Fill(0xEE);
        Assert.Null(value);
        var expected=new string('0',SavedLayout<T?,DetectedCopies>.Length*2);
        Assert.Equal(expected,Convert.ToHexString(SavedValue<T?>.Serialize(ref value)));
        Assert.Equal(expected,Convert.ToHexString(SavedLayout<T?,NoCopies>.Serialize(ref value)));
        Assert.Null(SavedValue<T?>.Deserialize(Convert.FromHexString(expected)));
    }
    private static void SameSamples<T>(){
        for(var i=0;i<RowSamples.Count;i++){
            SamePaths((T)RowSamples.Create(typeof(T),i)!);
        }
    }
    /// <summary>まとめて写すか速い道で変換しても、全部の列を公開された入口で変換しても、同じバイトと同じ値になること。前の中身のある場所へ読んでも同じ。</summary>
    private static void SamePaths<T>(T value){
        FillGaps(ref value);
        var bytes=SavedValue<T>.Serialize(ref value).ToArray();
        Assert.Equal(bytes,SavedLayout<T,NoCopies>.Serialize(ref value).ToArray());
        SameValue(value,SavedValue<T>.Deserialize(bytes));
        SameValue(value,SavedLayout<T,NoCopies>.Deserialize(bytes));
        var target=default(T)!;
        Memory(ref target).Fill(0xEE);
        SavedLayout<T,DetectedCopies>.Read(ref bytes[0],ref target);
        SameValue(value,target);
    }
    private static void SameFailure<T>(int at,long ticks,short minutes){
        var value=(T)RowSamples.Create(typeof(T),2)!;
        var bytes=SavedValue<T>.Serialize(ref value).ToArray();
        MemoryMarshal.Write(bytes.AsSpan(at),in ticks);
        MemoryMarshal.Write(bytes.AsSpan(at+8),in minutes);
        var expected=Assert.ThrowsAny<ArgumentException>(()=>SavedLayout<T,NoCopies>.Deserialize(bytes));
        Assert.IsType(expected.GetType(),Record.Exception(()=>SavedValue<T>.Deserialize(bytes)));
    }
    private static void Refused<T>(string reason){
        Assert.Contains(reason,Assert.Throws<NotSupportedException>(static ()=>{
            var value=default(T)!;
            SavedValue<T>.Serialize(ref value);
        }).Message);
        Assert.Contains(reason,Assert.Throws<NotSupportedException>(static ()=>SavedValue<T>.Deserialize(new byte[16])).Message);
        Assert.Empty(SavedLayout<T,DetectedCopies>.Columns);
    }
}
