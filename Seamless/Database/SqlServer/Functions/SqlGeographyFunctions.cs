using Microsoft.SqlServer.Types;
namespace Seamless.Database.SqlServer.Functions;
/// <summary>SQL Server の内部形式で保存した geography に対する空間演算。</summary>
public static class SqlGeographyFunctions{
    public static double? Lat(byte[]? value)=>Number(Read(value).Lat);
    public static double? Long(byte[]? value)=>Number(Read(value).Long);
    public static int? STSrid(byte[]? value){
        var srid=Read(value).STSrid;
        return srid.IsNull?null:srid.Value;
    }
    public static double? STDistance(byte[]? left,byte[]? right){
        if(left is null||right is null){return null;}
        return Number(Read(left).STDistance(Read(right)));
    }
    private static double? Number(global::System.Data.SqlTypes.SqlDouble value)=>value.IsNull?null:value.Value;
    private static SqlGeography Read(byte[]? value){
        if(value is null){return SqlGeography.Null;}
        using var stream=new MemoryStream(value,writable:false);
        using var reader=new BinaryReader(stream);
        var location=new SqlGeography();
        location.Read(reader);
        return location;
    }
}
