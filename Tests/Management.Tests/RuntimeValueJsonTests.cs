using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
/// <summary>F5 と運用用の Server では、行の型が普通に読み込まれている。取り外せる型と同じ結果になることを確かめる。</summary>
public sealed class RuntimeValueJsonTests{
    public readonly struct Row(int id,string name,int? points){
        public int Id{get;}=id;
        public string Name{get;}=name;
        public int? Points{get;}=points;
    }
    private static T Read<T>(string json)=>(T)RuntimeValueJson.Deserialize(JsonSerializer.Deserialize<JsonElement>(json),typeof(T))!;
    [Fact]public void ReadOnlyColumnsKeepTheirValues(){
        Assert.False(typeof(Row).IsCollectible);
        Assert.Equal(new Row(7,"青木",null),Read<Row>("""{"id":7,"name":"青木","points":null}"""));
        Assert.Equal(new Row(8,"井上",3),RuntimeValueJson.Deserialize(RuntimeValueJson.Serialize(new Row(8,"井上",3)),typeof(Row)));
        Assert.Null(Read<Row?>("null"));
        Assert.Equal([new Row(1,"a",1),new Row(2,"b",2)],Read<IReadOnlyList<Row>>("""[{"id":1,"name":"a","points":1},{"id":2,"name":"b","points":2}]"""));
        Assert.Equal(new Row(5,"c",5),Read<Dictionary<string,Row>>("""{"x":{"id":5,"name":"c","points":5}}""")["x"]);
    }
    public readonly struct Wide(long id,decimal price,ulong? mark){
        public long Id{get;}=id;
        public decimal Price{get;}=price;
        public ulong? Mark{get;}=mark;
    }
    /// <summary>画面の数値では桁が変わる値も、画面を往復して同じ値に戻る。</summary>
    [Fact]public void NumbersThatJavaScriptCannotHoldTravelAsText(){
        var row=new Wide(9007199254740993,1.50m,ulong.MaxValue);
        var sent=JsonSerializer.Serialize(RuntimeValueJson.Serialize(row),ExactNumberJson.Options);
        Assert.Equal("""{"id":"9007199254740993","price":"1.50","mark":"18446744073709551615"}""",sent);
        var back=Read<Wide>(sent);
        Assert.Equal(row,back);
        Assert.Equal("1.50",back.Price.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("""{"id":9007199254740991,"price":1.5,"mark":null}""",JsonSerializer.Serialize(RuntimeValueJson.Serialize(new Wide(9007199254740991,1.5m,null)),ExactNumberJson.Options));
        Assert.Equal("""[0.1,-3,"0.12345678901234567890",{"a":true,"b":"x"}]""",JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>("""[0.1,-3,0.12345678901234567890,{"a":true,"b":"x"}]"""),ExactNumberJson.Options));
    }
    [Theory]
    [InlineData("""{"id":"abc","name":"a","points":1}""","id")]
    [InlineData("""{"id":1.5,"name":"a","points":1}""","id")]
    [InlineData("""{"id":99999999999,"name":"a","points":1}""","id")]
    [InlineData("""{"name":"a","points":1}""","id")]
    [InlineData("""{"id":1,"name":"a","points":1,"extra":2}""","extra")]
    public void UnusableColumnIsNamed(string json,string column){
        var error=Assert.Throws<ManagementException>(()=>Read<Row>(json));
        Assert.Equal("Validation",error.Code);
        Assert.Contains(column,error.Message);
    }
    [Fact]public void UnusableArgumentIsNamed(){
        var error=Assert.Throws<ManagementException>(()=>RuntimeValueJson.ReadArgument("points",JsonSerializer.Deserialize<JsonElement>("\"あ\""),typeof(int)));
        Assert.Equal("Validation",error.Code);
        Assert.Contains("引数「points」",error.Message);
    }
    [Fact]public void OrdinaryValuesStillUseTheStandardReader(){
        Assert.Equal(3,Read<int>("3"));
        Assert.Equal((1,"a"),Read<(int,string)>("""{"item1":1,"item2":"a"}"""));
        Assert.Equal([1,2],Read<HashSet<int>>("[1,2]").Order());
        Assert.Equal(new DateOnly(2026,12,23),Read<DateOnly>("\"2026-12-23\""));
        Assert.Equal([1,2,3],Read<byte[]>("\"AQID\""));
    }
}
