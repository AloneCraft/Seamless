using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Registry=Seamless.Execution.CodecRegistry;
namespace Execution.Tests;
public sealed class CodecRegistry{
    [Fact]
    public void StaticSerializerAdapter(){
        var registry=new Seamless.Execution.CodecRegistry();
        registry.Register<int,Seamless.Execution.Codecs.Serializer<int,Seamless.Collections.Serializers.Blittable<int>>>(new("int-static-v1"));
        var codec=registry.Get<int>();
        var bytes=new byte[codec.GetEncodedLength(123)];codec.Encode(123,bytes);
        Assert.Equal(123,codec.Decode(bytes));
    }

    [Fact]
    public void DefaultByteArrayKeepsCanonicalMarkersAndOwnership(){
        var codec=new Registry().Get<byte[]?>();
        var header=Convert.FromHexString(codec.FormatId.Split(':')[1]);
        byte[] payload=[0,1,128,255];
        byte[] legacyBody=[1,4,0,0,0,1,0,1,1,1,128,1,255];
        byte[] legacyBytes=[..header,..legacyBody];
        Assert.Equal(legacyBytes,Bytes(codec,payload));
        Assert.Equal([..header,1,0,0,0,0],Bytes(codec,[]));
        Assert.Equal([..header,0],Bytes(codec,null));
        var decoded=codec.Decode(legacyBytes)!;
        Assert.Equal(payload,decoded);
        decoded[0]=42;
        Assert.Equal(payload,codec.Decode(legacyBytes));
    }

    [Fact]
    public void ByteArrayUsesRegisteredElementCodec(){
        var registry=new Registry();
        registry.Register<byte,Seamless.Execution.Codecs.Serializer<byte,Seamless.Collections.Serializers.Blittable<byte>>>(new("byte-static-v1"));
        var codec=registry.Get<byte[]>();
        var header=Convert.FromHexString(codec.FormatId.Split(':')[1]);
        byte[] payload=[0,128,255];
        byte[] customBytes=[..header,1,3,0,0,0,1,0,0,0,0,1,0,0,0,128,1,0,0,0,255];
        Assert.Equal(customBytes,Bytes(codec,payload));
        Assert.Equal(payload,codec.Decode(customBytes));
    }

    [Fact]public void Get(){
        {
            var registry=new Registry();
            var value=new{Number=12,Text="日本語",Nested=new{Flag=true,Values=new[]{2,3,5}}};
            Roundtrip(registry,value);
            Roundtrip(registry,(string?)null);
            Roundtrip(registry,"\uD800x\uDFFF");
            Roundtrip(registry,1.25m);
            Roundtrip(registry,Guid.NewGuid());
            Roundtrip(registry,(int?)42);
            Roundtrip(registry,(int?)null);
            Roundtrip(registry,new DateTime(638000000000000000,DateTimeKind.Utc));
        }
        {
            var registry=new Registry();
            var codec=registry.Get<float>();
            var positive=Bytes(codec,0f);
            var negative=Bytes(codec,BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)));
            Assert.False(positive.SequenceEqual(negative));
            var first=BitConverter.Int32BitsToSingle(0x7FC00001);
            var second=BitConverter.Int32BitsToSingle(0x7FC00002);
            Assert.False(Bytes(codec,first).SequenceEqual(Bytes(codec,second)));
        }
        {
            var registry=new Registry();
            var codec=registry.Get<Padded>();
            var value=new Padded{A=1,B=4};
            var rawA=new byte[]{1,0,0,0,4,0,0,0};
            var rawB=new byte[]{1,255,128,64,4,0,0,0};
            Assert.Equal(Bytes(codec,MemoryMarshal.Read<Padded>(rawA)),Bytes(codec,MemoryMarshal.Read<Padded>(rawB)));
            var encoded=Bytes(codec,value);
            var decoded=codec.Decode(encoded);
            Assert.Equal(value.A,decoded.A);Assert.Equal(value.B,decoded.B);
            encoded[0]^=1;
            Assert.Throws<InvalidDataException>(()=>codec.Decode(encoded));
        }
        {
            Assert.Throws<Seamless.Execution.CodecUnavailableException>(()=>new Registry().Get<object>());
        }
    }
    /// <summary>保存した値を読めなくしないため、バイトの並びそのものを固定の値で確かめる。</summary>
    [Fact,Trait("Category","Unit")]public void Format(){
        {
            //.NET の中の持ち方を使わない型。前に、値があるかの印が1バイトで付く
            Fixed("0180FF2EC31563DF08D4FE",new DateTimeOffset(2026,12,26,1,2,3,TimeSpan.FromHours(-5)));
            Fixed("0100000000000000000000",default(DateTimeOffset));
            Fixed("01FF3F37F47528CA2B0000",DateTimeOffset.MaxValue);
            Fixed("01874A0B00",new DateOnly(2026,12,26));
            Fixed("0180B714AB08000000",new TimeOnly(1,2,3));
            Fixed("01FFFFFFFFFFFFFFFF",TimeSpan.FromTicks(-1));
            Fixed("01003E",(Half)1.5);
            Fixed("01FEFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF",(Int128)(-2));
            Fixed("0102000000000000000100000000000000",new UInt128(1,2));
            Fixed("00",(DateTimeOffset?)null);
        }
        {
            //列は宣言した順。名前の順でもメモリの順でもない
            Fixed("01"+"0103"+"0100000000000000000000"+"0101000000"+"010100000061"+"00"+"00",new Declared(3,default,1,"a",null));
            Fixed("01"+"0101000000"+"0102000000",(1,2));
        }
    }
    /// <summary>書く処理は型ごとに組み立てる。値を1つずつ調べて書く、単純な手本と同じバイトになる。</summary>
    [Fact,Trait("Category","Unit")]public void WritersMatchTheSimpleForm(){
        var numbers=new Numbers(true,1,-2,-3,65535,'\uD800',-4,uint.MaxValue,long.MinValue,ulong.MaxValue,BitConverter.Int32BitsToSingle(0x7FC00001),-0d,(Half)1.5,-5,UInt128.MaxValue);
        var others=new Others(-1.250m,Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"),new(638000000000000000,DateTimeKind.Utc),new(2026,12,26,1,2,3,TimeSpan.FromHours(-5)),
            new(2026,12,26),new(1,2,3),TimeSpan.FromTicks(-1),"日本\uD800",[0,128,255],[1,null,3],["a",null],Color.Blue,Narrow.B);
        var optional=new Optional(true,1,-2,'x',1.5m,Guid.Empty,DateTime.MaxValue,(Half)2,Color.Red,Narrow.A,numbers);
        Same(numbers);Same(others);Same(optional);Same(default(Numbers));Same(default(Others));Same(default(Optional));
        Same((Numbers?)numbers);Same((Numbers?)null);Same(new[]{numbers,default});Same(new Numbers?[]{numbers,null});
        Same(new Pack<Pack<Others>>(new(others)));Same(new Pack<(int,string?,Others,int,int,int,int,long)>((1,null,others,2,3,4,5,6)));
        Same(new{Number=12,Text="日本語",Nested=new{Flag=true,Values=new[]{2,3,5}},Row=others,Color=Color.Blue,Missing=(int?)null});
        Same(new[]{new[]{1,2},[],[3]});Same(Color.Blue);Same((Narrow?)Narrow.B);Same(new After(1,"a"));Same(new Pack<Others[]>([others]));

        //登録した変換は、列でも、NULL を入れられる列でも、配列でも、列挙型の中でも使う
        var registry=new Registry();
        registry.Register<int,Seamless.Execution.Codecs.Serializer<int,Seamless.Collections.Serializers.Blittable<int>>>(new("int-v1"));
        registry.Register<Before,Text>(new());
        var custom=(1,(int?)2,new[]{3,4},Color.Blue,new Before(5,"b"),(Before?)new Before(6,"c"));
        var codec=registry.Get<(int,int?,int[],Color,Before,Before?)>();
        Assert.Equal(Reference(custom.GetType(),custom,registry),Bytes(codec,custom)[32..]);
        var decoded=codec.Decode(Bytes(codec,custom));
        Assert.Equal((custom.Item1,custom.Item2,custom.Item4,custom.Item5,custom.Item6),(decoded.Item1,decoded.Item2,decoded.Item4,decoded.Item5,decoded.Item6));
        Assert.Equal(custom.Item3,decoded.Item3);

        static void Same<T>(T value){
            var codec=new Registry().Get<T>();
            var bytes=Bytes(codec,value);
            Assert.Equal(Convert.ToHexString(Reference(typeof(T),value,null)),Convert.ToHexString(bytes.AsSpan(32)));
            Assert.Equal(bytes,Bytes(codec,codec.Decode(bytes)));
        }
    }
    // 保存の形の手本。1つの値の前に印が1バイト付く。NULL を入れられる型と列挙型は、中の値にも印が付く。
    [Seamless.FLinq.LinqIntercept(false)]private static byte[] Reference(Type type,object? value,Registry? custom){
        if(custom is not null&&type==typeof(int)){return [4,0,0,0,..BitConverter.GetBytes((int)value!)];}
        if(custom is not null&&type==typeof(Before)){var text=System.Text.Encoding.UTF8.GetBytes(Text.Of((Before)value!));return [..BitConverter.GetBytes(text.Length),..text];}
        if(value is null){return [0];}
        if(Nullable.GetUnderlyingType(type) is{} inner){return [1,..Reference(inner,value,custom)];}
        if(type.IsEnum){return [1,..Reference(Enum.GetUnderlyingType(type),Convert.ChangeType(value,Enum.GetUnderlyingType(type)),custom)];}
        IEnumerable<byte> body=value switch{
            bool flag=>[flag?(byte)1:(byte)0],byte number=>[number],sbyte number=>[unchecked((byte)number)],
            short number=>BitConverter.GetBytes(number),ushort number=>BitConverter.GetBytes(number),char character=>BitConverter.GetBytes(character),
            int number=>BitConverter.GetBytes(number),uint number=>BitConverter.GetBytes(number),long number=>BitConverter.GetBytes(number),ulong number=>BitConverter.GetBytes(number),
            float number=>BitConverter.GetBytes(number),double number=>BitConverter.GetBytes(number),Half number=>BitConverter.GetBytes(number),
            Int128 number=>BitConverter.GetBytes(number),UInt128 number=>BitConverter.GetBytes(number),
            decimal number=>decimal.GetBits(number).SelectMany(BitConverter.GetBytes),Guid id=>id.ToByteArray(),
            DateTime time=>[..BitConverter.GetBytes(time.Ticks),(byte)time.Kind],DateTimeOffset time=>[..BitConverter.GetBytes(time.UtcTicks),..BitConverter.GetBytes((short)time.TotalOffsetMinutes)],
            DateOnly day=>BitConverter.GetBytes(day.DayNumber),TimeOnly time=>BitConverter.GetBytes(time.Ticks),TimeSpan span=>BitConverter.GetBytes(span.Ticks),
            string text=>[..BitConverter.GetBytes(text.Length),..text.SelectMany(BitConverter.GetBytes)],
            Array array=>[..BitConverter.GetBytes(array.Length),..array.Cast<object?>().SelectMany(item=>Reference(type.GetElementType()!,item,custom))],
            _ when !type.IsValueType=>type.GetProperties().SelectMany(property=>Reference(property.PropertyType,property.GetValue(value),custom)),
            _=>type.GetFields(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic).OrderBy(static field=>field.MetadataToken)
                .SelectMany(field=>Reference(field.FieldType,field.GetValue(value),custom))
        };
        return [1,..body];
    }
    private enum Color{Red,Blue=7}
    private enum Narrow:byte{A,B=200}
    private readonly record struct Numbers(bool Flag,byte Tiny,sbyte Signed,short Small,ushort Unsigned,char Letter,int Whole,uint Positive,long Large,ulong Huge,float Single,double Double,Half Half,Int128 Wide,UInt128 Widest);
    private readonly record struct Others(decimal Money,Guid Id,DateTime Time,DateTimeOffset At,DateOnly Day,TimeOnly Clock,TimeSpan Span,string? Text,byte[]? Blob,int?[]? Items,string?[]? Names,Color Color,Narrow Narrow);
    private readonly record struct Optional(bool? Flag,byte? Tiny,short? Small,char? Letter,decimal? Money,Guid? Id,DateTime? Time,Half? Half,Color? Color,Narrow? Narrow,Numbers? Numbers);
    private readonly struct Text:Seamless.Execution.Codecs.IStrategy<Text,Before>{
        internal static string Of(Before value)=>value.Id+":"+value.Name;
        public static string FormatId(in Text self)=>"before-v1";
        public static int GetEncodedLength(ref Text self,Before value)=>System.Text.Encoding.UTF8.GetByteCount(Of(value));
        public static void Encode(ref Text self,Before value,Span<byte> destination)=>System.Text.Encoding.UTF8.GetBytes(Of(value),destination);
        public static Before Decode(ref Text self,ReadOnlySpan<byte> source){
            var parts=System.Text.Encoding.UTF8.GetString(source).Split(':');
            return new(int.Parse(parts[0]),parts[1]);
        }
    }
    [Fact,Trait("Category","Unit")]public void FormatId(){
        {
            //列の名前と生成器の名前だけが違う型は、中の構造体としても、同じ形になる
            var before=new Registry().Get<Pack<Before>>();
            var after=new Registry().Get<Pack<After>>();
            Assert.Equal(Bytes(before,new(new Before(1,"a")))[32..],Bytes(after,new(new After(1,"a")))[32..]);
            Assert.StartsWith("seamless-binary-v2:",before.FormatId);
            //型の指紋は、列の番号と型だけから作る
            const string schema="seamless-binary-v2|Seamless.Core.Tests:Execution.Tests.CodecRegistry+Before{1:System.Int32;2:System.String}";
            Assert.Equal("seamless-binary-v2:"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(schema))),new Registry().Get<Before>().FormatId);
        }
        {
            //中の持ち方を Seamless が決めていない .NET の型は、勝手に開かない
            Assert.Throws<Seamless.Execution.CodecUnavailableException>(()=>new Registry().Get<System.Numerics.Complex>());
            Assert.Throws<Seamless.Execution.CodecUnavailableException>(()=>new Registry().Get<Pack<System.Text.Rune>>());
            Assert.False(new Registry().CanUseParallelCodec<System.Numerics.Complex>());
            Assert.True(new Registry().CanUseParallelCodec<(DateTimeOffset,Int128)>());
        }
        {
            //[InlineArray] は、先頭の要素しか見えないので断る。中に持つ型も同じ
            var error=Assert.Throws<Seamless.Execution.CodecUnavailableException>(()=>new Registry().Get<Inline>());
            Assert.Contains("[InlineArray]",error.Message);
            Assert.Throws<Seamless.Execution.CodecUnavailableException>(()=>new Registry().Get<Pack<Inline?>>());
            Assert.Throws<Seamless.Execution.CodecUnavailableException>(()=>new Registry().Get<Inline[]>());
            Assert.False(new Registry().CanEncode<Pack<Inline>>());
            Assert.False(new Registry().CanUseParallelCodec<Pack<Inline>>());
        }
        {
            //固定長バッファーも、先頭の要素しか見えないので断る。中に持つ型も同じ
            var error=Assert.Throws<Seamless.Execution.CodecUnavailableException>(()=>new Registry().Get<FixedBuffer>());
            Assert.Contains(nameof(FixedBuffer.Data),error.Message);
            Assert.Throws<Seamless.Execution.CodecUnavailableException>(()=>new Registry().Get<Pack<FixedBuffer>>());
            Assert.False(new Registry().CanEncode<FixedBuffer>());
            Assert.False(new Registry().CanUseParallelCodec<Pack<FixedBuffer>>());
        }
        {
            //利用者が全要素を書く変換を登録した型は、そのまま使える
            var registry=new Registry();
            registry.Register<Inline,Seamless.Execution.Codecs.Serializer<Inline,Seamless.Collections.Serializers.Blittable<Inline>>>(new("inline-v1"));
            var value=new Inline();
            value[0]=1;
            value[1]=2;
            value[2]=3;
            var codec=registry.Get<Pack<Inline>>();
            var decoded=codec.Decode(Bytes(codec,new(value))).Value;
            Assert.Equal((1,2,3),(decoded[0],decoded[1],decoded[2]));
        }
    }
    [Fact,Trait("Category","Unit")]public void Decode(){
        {
            //時差と、範囲の端
            foreach(var value in new[]{DateTimeOffset.MinValue,DateTimeOffset.MaxValue,new DateTimeOffset(DateTime.MinValue.AddHours(14),TimeSpan.FromHours(14)),new DateTimeOffset(DateTime.MaxValue.AddHours(-14),TimeSpan.FromHours(-14)),new DateTimeOffset(1900,1,1,0,0,0,TimeSpan.FromMinutes(-1))}){
                var codec=new Registry().Get<(DateTimeOffset,DateTimeOffset?)>();
                var decoded=codec.Decode(Bytes(codec,(value,value)));
                Assert.True(value.EqualsExact(decoded.Item1)&&value.EqualsExact(decoded.Item2!.Value));
            }
            var times=new Registry().Get<(DateOnly,TimeOnly,TimeSpan,Half,Int128,UInt128)>();
            foreach(var value in new[]{(DateOnly.MinValue,TimeOnly.MinValue,TimeSpan.MinValue,Half.MinValue,Int128.MinValue,UInt128.MinValue),(DateOnly.MaxValue,TimeOnly.MaxValue,TimeSpan.MaxValue,Half.MaxValue,Int128.MaxValue,UInt128.MaxValue)}){
                Assert.Equal(value,times.Decode(Bytes(times,value)));
            }
        }
        {
            //範囲を外れた値
            Refuse<DateTimeOffset>("01FFFFFFFFFFFFFFFF0000");
            Refuse<DateTimeOffset>("0100000000000000004903");
            Refuse<DateTimeOffset>("010000000000000000FFFF");
            Refuse<DateOnly>("01FFFFFFFF");
            Refuse<TimeOnly>("0100C0692AC9000000");
        }
    }
    private static void Refuse<T>(string body){
        var codec=new Registry().Get<T>();
        Assert.Throws<InvalidDataException>(()=>codec.Decode([..Convert.FromHexString(codec.FormatId.Split(':')[1]),..Convert.FromHexString(body)]));
    }
    private static void Fixed<T>(string body,T value){
        var codec=new Registry().Get<T>();
        var bytes=Bytes(codec,value);
        Assert.Equal(codec.FormatId.Split(':')[1]+body,Convert.ToHexString(bytes));
        Assert.Equal(value,codec.Decode(bytes));
    }
    private readonly record struct Declared(byte Zone,DateTimeOffset At,int Amount,string Text,DateOnly? Day);
    private readonly record struct Before(int Id,string Name);
    private readonly struct After(int number,string title){
        private readonly int _number=number;
        private readonly string _title=title;
        public override string ToString()=>this._number+this._title;
    }
    private readonly record struct Pack<T>(T Value);
    [InlineArray(3)]private struct Inline{private int first;}
    private unsafe struct FixedBuffer{public fixed int Data[3];}
    private static void Roundtrip<T>(Registry registry,T value){
        var codec=registry.Get<T>();
        var bytes=Bytes(codec,value);
        Assert.Equal(bytes,Bytes(codec,codec.Decode(bytes)));
    }
    private static byte[] Bytes<T>(global::Seamless.Execution.Codecs.IAdapter<T> codec,T value){
        var bytes=new byte[codec.GetEncodedLength(value)];codec.Encode(value,bytes);return bytes;
    }
    [StructLayout(LayoutKind.Sequential)]private struct Padded{public byte A;public int B;}
}
