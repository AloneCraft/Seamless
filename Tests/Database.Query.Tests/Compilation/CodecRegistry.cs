using Seamless.Collections;

namespace Database.Compilation.Tests;

public sealed class CodecRegistry{
    private readonly record struct Row(int Id,FixedText<TextBuffer32>Name,FixedText<TextBuffer32>?Optional);
    private enum DataCode : short { Negative = -123 }
    private readonly record struct StoredRow(byte[] A,DataCode B,int? C,string? D);
    private readonly record struct ScalarRow(int A,long B,decimal C,DateTime D);
    private readonly record struct NestedFields(int Number);
    private readonly record struct NestedRow(NestedFields A,PropertyAnonymousType B);
    [System.Runtime.CompilerServices.CompilerGenerated]
    private readonly struct PropertyAnonymousType(int number){
        public int Number{get;}=number;
    }
    private readonly struct ConstructorRow{
        public static int Calls;
        public readonly int Value;

        public ConstructorRow(){
            Calls++;
            this.Value=42;
        }
    }

    [Fact]public void Get(){
        var registry=new global::Seamless.Execution.CodecRegistry();
        var codec=registry.Get<Row>();
        foreach(var row in new[]{new Row(1,"abcdefghijklmnopqrstuvwxyz日本😀",null),new Row(2,"",new FixedText<TextBuffer32>("a\0b"))}){
            var bytes=new byte[codec.GetEncodedLength(row)];
            codec.Encode(row,bytes);
            Assert.Equal(row,codec.Decode(bytes));
        }
    }

    [Fact]public void CreateList(){
        var path=Path.Combine(Path.GetTempPath(),"SeamlessRoundtripTests",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var file=Path.Combine(path,"strings");
        using(var list=global::Seamless.Collections.Persisted.Store.CreateRandomAccessList<FixedText<TextBuffer32>>(file)){
            list.Add("abcdefghijklmnopqrstuvwxyz日本😀");
            list.Add("");
        }
        using(var list=global::Seamless.Collections.Persisted.Store.CreateRandomAccessList<FixedText<TextBuffer32>>(file)){
            Assert.Equal(2,list.Count);
            Assert.Equal("abcdefghijklmnopqrstuvwxyz日本😀",list[0].ToString());
            Assert.Equal("",list[1].ToString());
        }
    }

    [Theory]
    [InlineData("010102000000012A01FF010185FF0000",null,null)]
    [InlineData("010102000000012A01FF010185FF010107000000010200000061000000",7,"a\0")]
    public void DecodeCanonicalV1ReadOnlyFields(string payload,int? number,string? text){
        const string prefix="seamless-binary-v1:";
        var codec=new global::Seamless.Execution.CodecRegistry().Get<StoredRow>();
        Assert.StartsWith(prefix,codec.FormatId);
        var bytes=Convert.FromHexString(codec.FormatId[prefix.Length..]+payload);

        var decoded=codec.Decode(bytes);

        Assert.Equal(new byte[]{0x2a,0xff},decoded.A);
        Assert.Equal(DataCode.Negative,decoded.B);
        Assert.Equal(number,decoded.C);
        Assert.Equal(text,decoded.D);
        decoded.A[0]=0;
        Assert.Equal(new byte[]{0x2a,0xff},codec.Decode(bytes).A);
    }

    [Fact]
    public void CanonicalValueWithExplicitConstructorKeepsItsEvaluation(){
        const string prefix="seamless-binary-v1:";
        var codec=new global::Seamless.Execution.CodecRegistry().Get<ConstructorRow>();
        var bytes=Convert.FromHexString(codec.FormatId[prefix.Length..]+"010107000000");
        var calls=ConstructorRow.Calls;

        Assert.Equal(7,codec.Decode(bytes).Value);

        Assert.Equal(calls+1,ConstructorRow.Calls);
    }

    [Fact]
    public void DecodeCanonicalV1ScalarFieldsAndRejectInvalidMarkers(){
        const string prefix="seamless-binary-v1:";
        const string payload="01010000008001FEFFFFFFFFFFFF7F01351CDCDF020000000000000000000480013FBF9CD3C138DC0801";
        var codec=new global::Seamless.Execution.CodecRegistry().Get<ScalarRow>();
        Assert.StartsWith(prefix,codec.FormatId);
        var header=codec.FormatId[prefix.Length..];
        var bytes=Convert.FromHexString(header+payload);

        var decoded=codec.Decode(bytes);
        Assert.Equal(int.MinValue,decoded.A);
        Assert.Equal(long.MaxValue-1,decoded.B);
        Assert.Equal(decimal.GetBits(-1234567.8901m),decimal.GetBits(decoded.C));
        Assert.Equal(638447652309876543,decoded.D.Ticks);
        Assert.Equal(DateTimeKind.Utc,decoded.D.Kind);

        var firstFieldMarker=header.Length/2+1;
        bytes[firstFieldMarker]=0;
        Assert.Throws<InvalidDataException>(()=>codec.Decode(bytes));
        bytes[firstFieldMarker]=2;
        Assert.Throws<InvalidDataException>(()=>codec.Decode(bytes));
    }

    [Fact]
    public void CanonicalScalarFieldUsesRegisteredCodec(){
        var registry=new global::Seamless.Execution.CodecRegistry();
        registry.Register<int,global::Seamless.Execution.Codecs.Serializer<int,global::Seamless.Collections.Serializers.Blittable<int>>>(new("int-test-v1"));
        var codec=registry.Get<ScalarRow>();
        var expected=new ScalarRow(335,16,-4.20m,new DateTime(638447652309876543,DateTimeKind.Utc));
        var bytes=new byte[codec.GetEncodedLength(expected)];
        codec.Encode(expected,bytes);
        Assert.Equal(expected,codec.Decode(bytes));
    }

    [Fact]
    public void DecodeCanonicalV1NestedFieldsAndProperties(){
        const string prefix="seamless-binary-v1:";
        const string payload="0101010700000001012A000000";
        var codec=new global::Seamless.Execution.CodecRegistry().Get<NestedRow>();
        Assert.StartsWith(prefix,codec.FormatId);
        var bytes=Convert.FromHexString(codec.FormatId[prefix.Length..]+payload);

        var decoded=codec.Decode(bytes);

        Assert.Equal(7,decoded.A.Number);
        Assert.Equal(42,decoded.B.Number);
        var encoded=new byte[codec.GetEncodedLength(decoded)];
        codec.Encode(decoded,encoded);
        Assert.Equal(bytes,encoded);
    }
}
