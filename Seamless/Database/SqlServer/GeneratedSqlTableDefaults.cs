using System.ComponentModel;
using System.Data.SqlTypes;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlServer.Types;

namespace Seamless.Database.SqlServer;

/// <summary>取り込んだ表の生成済み追加入口が、公開済みの型付き既定値を省略列に適用する。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedSqlTableDefaults<TRow>{
    private static readonly IReadOnlyDictionary<string,(SqlServerConstraintExpression Expression,SqlColumnDefinition? Column)> Defaults=ReadDefaults();

    public static T Read<T>(string column){
        if(!Defaults.TryGetValue(column,out var rule)){
            throw new InvalidOperationException($"{typeof(TRow).Name}.{column} の SQL 既定値が公開定義にありません。");
        }
        var (expression,source)=rule;
        var type=Nullable.GetUnderlyingType(typeof(T))??typeof(T);
        if(expression.Operation==SqlConstraintOperation.Null&&(type!=typeof(T)||!typeof(T).IsValueType)){return default!;}
        if(expression.Operation==SqlConstraintOperation.NewId&&type==typeof(Guid)){return (T)(object)SystemFunctions.NewId();}
        if(type==typeof(DateTime)){
            switch(expression.Operation){
                case SqlConstraintOperation.GetDate:
                    return (T)(object)DateAndTimeFunctions.GetDate(SqlSession.ForCurrentStatement());
                case SqlConstraintOperation.GetUtcDate:
                    return (T)(object)DateAndTimeFunctions.GetUtcDate(SqlSession.ForCurrentStatement());
                case SqlConstraintOperation.SysDateTime:
                    return (T)(object)DateAndTimeFunctions.SysDateTime(SqlSession.ForCurrentStatement());
                case SqlConstraintOperation.SysUtcDateTime:
                    return (T)(object)DateAndTimeFunctions.SysUtcDateTime(SqlSession.ForCurrentStatement());
            }
        }
        if(type==typeof(Bit)&&expression.TryExactDecimal(out var bit)){
            return (T)(object)new Bit(bit==0?0:1);
        }
        if(type==typeof(decimal)&&source is not null&&
            SqlServerImportedDefaults.TryDecimal(expression,source.SqlTypeName,source.Precision,source.Scale,out var amount)){
            return (T)(object)amount;
        }
        if(SqlServerImportedDefaults.TryInteger(expression,out var value)&&SqlServerImportedDefaults.Fits(value,type)){
            return (T)Convert.ChangeType(value,type,CultureInfo.InvariantCulture);
        }
        throw new InvalidOperationException($"{typeof(TRow).Name}.{column} の SQL 既定値は C# の挿入では実行できません。");
    }

    private static IReadOnlyDictionary<string,(SqlServerConstraintExpression,SqlColumnDefinition?)> ReadDefaults(){
        var defaults=new Dictionary<string,(SqlServerConstraintExpression,SqlColumnDefinition?)>(StringComparer.Ordinal);
        if(SqlTableDeclarations.Read(typeof(TRow)) is not{} features){return defaults;}
        var columns=DatabaseDefinitionSchema.ReadRowColumns("","",typeof(TRow)).Select(item=>item.Member).OfType<PropertyInfo>()
            .ToDictionary(static property=>DatabaseNames.Of(property),static property=>SqlColumnDeclarations.Read(property),StringComparer.Ordinal);
        using var document=JsonDocument.Parse(features);
        foreach(var item in document.RootElement.EnumerateArray()){
            if(item.GetProperty("Kind").GetString()=="DefaultExpression"&&item.GetProperty("Expression").Deserialize<SqlServerConstraintExpression>() is{} expression){
                var name=item.GetProperty("Name").GetString()!;
                defaults.Add(name,(expression,columns.GetValueOrDefault(name)));
            }
        }
        return defaults;
    }
}

internal static class SqlServerImportedDefaults{
    internal static bool CanApply(ColumnCatalog column){
        if(column.IsIdentity||column.ComputedDefinition is not null||column.DefaultDefinition is not{} sql){return false;}
        var expression=column.DefaultExpression??SqlServerConstraintExpression.Parse(sql,check:false);
        if(expression is null){return false;}
        if(column.Type.RuntimeType==typeof(Bit)&&column.Type.SqlTypeName=="bit"){
            return expression.Operation==SqlConstraintOperation.Null&&column.Type.IsNullable||expression.TryExactDecimal(out _);
        }
        if(column.Type.RuntimeType is{} runtime&&runtime!=typeof(SmallMoney)){return false;}
        if(expression.Operation==SqlConstraintOperation.Null){return column.Type.IsNullable;}
        if(expression.Operation==SqlConstraintOperation.NewId){return column.Type.Kind==DatabaseTypeKind.Guid;}
        if(expression.Operation is SqlConstraintOperation.GetDate or SqlConstraintOperation.GetUtcDate){return column.Type is{Kind:DatabaseTypeKind.DateTime,SqlTypeName:"datetime"};}
        if(expression.Operation is SqlConstraintOperation.SysDateTime or SqlConstraintOperation.SysUtcDateTime){
            return column.Type is{Kind:DatabaseTypeKind.DateTime,SqlTypeName:"datetime2",Scale:null or 7};
        }
        if(column.Type.Kind==DatabaseTypeKind.Decimal){
            return TryDecimal(expression,column.Type.SqlTypeName,column.Type.Precision??-1,column.Type.Scale??-1,out _);
        }
        var type=column.Type.Kind switch{
            DatabaseTypeKind.Byte=>typeof(byte),DatabaseTypeKind.Int16=>typeof(short),DatabaseTypeKind.Int32=>typeof(int),
            DatabaseTypeKind.Int64=>typeof(long),_=>null
        };
        return type is not null&&TryInteger(expression,out var value)&&Fits(value,type);
    }

    internal static bool TryDecimal(SqlServerConstraintExpression expression,string? type,int precision,int scale,out decimal value){
        value=default;
        if(!expression.TryExactDecimal(out var literal)){return false;}
        if(type is "money" or "smallmoney"){
            value=decimal.Round(literal,4,MidpointRounding.AwayFromZero);
            if(type=="smallmoney"){return value is >=-214748.3648m and <=214748.3647m;}
            return value is >=-922337203685477.5808m and <=922337203685477.5807m;
        }
        if(type is not ("decimal" or "numeric")||precision is <1 or >38||scale<0||scale>precision){return false;}
        try{
            value=SqlDecimal.ConvertToPrecScale(new(literal),precision,scale).Value;
            return true;
        }catch(OverflowException){
            return false;
        }catch(SqlTypeException){
            return false;
        }
    }

    internal static bool TryInteger(SqlServerConstraintExpression expression,out long value){
        switch(expression){
            case {Operation:SqlConstraintOperation.Int32,Integer:{} integer}:
                value=integer;
                return true;
            case {Operation:SqlConstraintOperation.Number,Literal:{} literal}:
                return long.TryParse(literal,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out value);
            case {Operation:SqlConstraintOperation.Negate,Left:{} operand} when TryInteger(operand,out var positive)&&positive!=long.MinValue:
                value=-positive;
                return true;
            default:
                value=0;
                return false;
        }
    }

    internal static bool Fits(long value,Type type)=>type==typeof(long)||type==typeof(int)&&value is >=int.MinValue and <=int.MaxValue
        ||type==typeof(short)&&value is >=short.MinValue and <=short.MaxValue||type==typeof(byte)&&value is >=byte.MinValue and <=byte.MaxValue;
}
