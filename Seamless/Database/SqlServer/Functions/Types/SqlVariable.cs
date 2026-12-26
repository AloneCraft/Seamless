using Seamless.Database.Query;
namespace Seamless.Database.SqlServer.Functions;

/// <summary>
/// 手続きの引数と変数へ入れる値を、宣言した型に合わせる。文字と2進は長さで黙って切り、数と日時は桁に丸める。
/// C# の型だけでは決まらない長さと桁を、この呼び出しが表す。長さ -1 は max。
/// </summary>
public static class SqlVariable{
    /// <summary>nvarchar(length)。</summary>
    public static string? NVarChar(string? value,int length)=>ConversionFunctions.Truncate(value,length);
    /// <summary>varchar(length)。</summary>
    public static string? VarChar(string? value,int length)=>ConversionFunctions.Truncate(value,length);
    /// <summary>nchar(length)。短ければ空白で埋める。</summary>
    public static string? NChar(string? value,int length)=>ConversionFunctions.FixedUnicode(value,length);
    /// <summary>char(length)。短ければ空白で埋める。</summary>
    public static string? Char(string? value,int length)=>ConversionFunctions.FixedAnsi(value,length);
    /// <summary>varbinary(length)。</summary>
    public static byte[]? VarBinary(byte[]? value,int length)=>value is null||length<0||value.Length<=length?value:value[..length];
    /// <summary>binary(length)。短ければ 0 で埋める。</summary>
    public static byte[]? Binary(byte[]? value,int length){
        if(value is null||value.Length==length){return value;}
        var result=new byte[length];
        value.AsSpan(0,Math.Min(value.Length,length)).CopyTo(result);
        return result;
    }
    /// <summary>xml。</summary>
    public static string? Xml(string? value)=>value;
    /// <summary>decimal(precision,scale)。</summary>
    public static decimal? Decimal(decimal? value,byte precision,byte scale)=>SqlArithmetic.Fit(value,precision,scale);
    /// <summary>money。</summary>
    public static decimal? Money(decimal? value)=>ConversionFunctions.ToMoney(value,false);
    /// <summary>smallmoney。</summary>
    public static decimal? SmallMoney(decimal? value)=>ConversionFunctions.ToMoney(value,true);
    /// <summary>datetime。</summary>
    public static global::System.DateTime? DateTime(global::System.DateTime? value)=>SqlTemporal.ToDateTime(value);
    /// <summary>smalldatetime。</summary>
    public static global::System.DateTime? SmallDateTime(global::System.DateTime? value)=>SqlTemporal.ToSmallDateTime(value);
    /// <summary>datetime2(scale)。</summary>
    public static global::System.DateTime? DateTime2(global::System.DateTime? value,byte scale)=>SqlTemporal.ToDateTime2(value,scale);
    /// <summary>time(scale)。</summary>
    public static TimeOnly? Time(TimeOnly? value,byte scale)=>SqlTemporal.ToTime(value,scale);
}
