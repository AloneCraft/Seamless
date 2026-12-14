namespace Seamless.Database.Client;

internal static class NativeColumnSqlTypes{
    private static readonly Dictionary<Type,string> Types=new(){
        [typeof(int)]="int",[typeof(long)]="bigint",[typeof(short)]="smallint",[typeof(byte)]="tinyint",
        [typeof(bool)]="bit",[typeof(Guid)]="uniqueidentifier",[typeof(DateOnly)]="date",[typeof(TimeOnly)]="time",
        [typeof(TimeSpan)]="time",[typeof(DateTimeOffset)]="datetimeoffset",[typeof(string)]="nvarchar",
        [typeof(DateTime)]="datetime2",[typeof(double)]="float",[typeof(float)]="real",[typeof(decimal)]="decimal",
        [typeof(byte[])]="varbinary"
    };
    private static readonly Dictionary<string,string> Names=Types.ToDictionary(pair=>pair.Key.FullName!,pair=>pair.Value,StringComparer.Ordinal);

    internal static string? Find(Type type)=>UdtName(type.FullName)??Types.GetValueOrDefault(type);
    internal static string? Find(string typeName){
        if(typeName=="Seamless.Database.SqlServer.Types.Bit"){return Find(typeof(bool));}
        return UdtName(typeName)??Names.GetValueOrDefault(typeName);
    }
    private static string? UdtName(string? typeName)=>typeName switch{
        "Microsoft.SqlServer.Types.SqlHierarchyId"=>"hierarchyid",
        "Microsoft.SqlServer.Types.SqlGeometry"=>"geometry",
        "Microsoft.SqlServer.Types.SqlGeography"=>"geography",
        "Seamless.Database.SqlXmlValue"=>"xml",
        "Seamless.Database.SqlServer.Types.Money"=>"money",
        "Seamless.Database.SqlServer.Types.SmallMoney"=>"smallmoney",
        _=>null
    };
}
