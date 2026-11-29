using Seamless.Database.Rdbms;

namespace Seamless.Database.Query;

internal static class DatabaseSqlType{
    internal static SqlType ToSqlType(DatabaseType type){
        var declaredName=type.ResultSqlTypeName??type.SqlTypeName;
        if(type.Kind==DatabaseTypeKind.Object&&(type.RuntimeType is null||type.RuntimeType==typeof(object))
            &&string.Equals(declaredName,"sql_variant",StringComparison.OrdinalIgnoreCase)){
            return new("sql_variant",typeof(object));
        }
        var runtime=type.RuntimeType??type.Kind switch{DatabaseTypeKind.Boolean=>typeof(bool),DatabaseTypeKind.Byte=>typeof(byte),DatabaseTypeKind.Int16=>typeof(short),DatabaseTypeKind.Int32=>typeof(int),DatabaseTypeKind.Int64=>typeof(long),DatabaseTypeKind.Decimal=>typeof(decimal),DatabaseTypeKind.Single=>typeof(float),DatabaseTypeKind.Double=>typeof(double),DatabaseTypeKind.Binary=>typeof(byte[]),DatabaseTypeKind.Guid=>typeof(Guid),DatabaseTypeKind.Date=>typeof(DateOnly),DatabaseTypeKind.Time=>typeof(TimeOnly),DatabaseTypeKind.DateTime=>typeof(DateTime),DatabaseTypeKind.DateTimeOffset=>typeof(DateTimeOffset),DatabaseTypeKind.String or DatabaseTypeKind.Xml=>typeof(string),_=>throw new NotSupportedException($"Database type '{type.Kind}' is not supported.")};
        if(runtime.FullName=="Seamless.Database.SqlServer.Types.Bit"){runtime=typeof(bool);}
        var name=declaredName??DefaultSqlTypeName(type.Kind,runtime);
        return new(name,runtime,type.ResultMaximumLength??type.MaximumLength,type.Precision,type.Scale,type.Collation);
    }
    private static string DefaultSqlTypeName(DatabaseTypeKind kind,Type runtime){
        if(kind==DatabaseTypeKind.Object||!Enum.IsDefined(kind)){throw new NotSupportedException($"Database type '{kind}'/'{runtime}' is not supported.");}
        if(kind==DatabaseTypeKind.Xml&&runtime==typeof(string)){return "xml";}
        if(runtime==typeof(bool)){return "bit";}if(runtime==typeof(byte)){return "tinyint";}if(runtime==typeof(short)){return "smallint";}if(runtime==typeof(int)){return "int";}if(runtime==typeof(long)){return "bigint";}
        if(runtime==typeof(decimal)){return "decimal";}if(runtime==typeof(float)){return "real";}if(runtime==typeof(double)){return "float";}if(runtime==typeof(string)){return "nvarchar";}if(runtime==typeof(byte[])){return "varbinary";}
        if(runtime==typeof(Guid)){return "uniqueidentifier";}if(runtime==typeof(DateOnly)){return "date";}if(runtime==typeof(TimeOnly)||runtime==typeof(TimeSpan)){return "time";}if(runtime==typeof(DateTime)){return "datetime2";}if(runtime==typeof(DateTimeOffset)){return "datetimeoffset";}
        throw new NotSupportedException($"Database type '{kind}'/'{runtime}' is not supported.");
    }
}
