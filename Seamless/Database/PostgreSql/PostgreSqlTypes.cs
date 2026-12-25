using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.PostgreSql;

/// <summary>PostgreSQL の列の型と既定値を、SeamlessDB の目録の形へ直す。値と比べ方が同じになる型だけを通す。</summary>
internal static partial class PostgreSqlTypes{
    // 文字の列の比べ方。text と varchar は後ろの空白も区別し、character(n) は無視する。
    internal const string TextCollation="Ordinal";
    /// <summary>文字の列が、どれも PostgreSQL から取り込んだ時の比べ方か。文字の列が無ければ、分からないので null。</summary>
    internal static bool? UsesOwnText(DatabaseCatalog catalog){
        var used=catalog.Schemas.SelectMany(static schema=>schema.Tables).SelectMany(static table=>table.Columns).Select(static column=>column.Type.Collation).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return used.Count==0?null:used.Contains(TextCollation)&&used.All(static name=>name.Equals(TextCollation,StringComparison.OrdinalIgnoreCase)||name.Equals(PgType.PaddedCollation,StringComparison.OrdinalIgnoreCase));
    }
    private const string PaddedCollation="Latin1_General_BIN2";

    /// <summary>pg_catalog の型を、SeamlessDB の型へ直す。同じにできない型は null を返し、reason に理由を入れる。</summary>
    /// <param name="modifier">pg_attribute.atttypmod。長さと桁を1つの数にした物。指定が無ければ -1。</param>
    internal static DatabaseType? Map(string name,int modifier,bool nullable,out string? reason){
        reason=null;
        switch(name){
            case "bool":return Fixed("bit",1,1);
            case "int2":return Fixed("smallint",2,5);
            case "int4":return Fixed("int",4,10);
            case "int8":return Fixed("bigint",8,19);
            case "float4":return Fixed("real",4,24);
            case "float8":return Fixed("float",8,53);
            case "uuid":return Fixed("uniqueidentifier",16,0);
            case "date":return Fixed("date",3,10);
            case "xml":return Fixed("xml",-1,0);
            case "bytea":return Fixed("varbinary",-1,0);
            case "text":return Fixed("nvarchar",-1,0,0,TextCollation);
            case "varchar":{
                if(modifier<0){return Fixed("nvarchar",-1,0,0,TextCollation);}
                var length=modifier-4;
                if(length>4000){
                    reason="4000 文字を超える長さの上限を保てません。";
                    return null;
                }
                return Fixed("nvarchar",(short)(length*2),0,0,TextCollation);
            }
            case "bpchar":{
                if(modifier<0||modifier-4>4000){
                    reason="長さの指定が無いか、4000 文字を超えています。";
                    return null;
                }
                return Fixed("nchar",(short)((modifier-4)*2),0,0,PaddedCollation);
            }
            case "numeric":{
                if(modifier<0){
                    reason="桁の決まりが無く、値がどこまで大きくなるか決まりません。";
                    return null;
                }
                var precision=modifier-4>>16&0xffff;
                // 小数の桁は、符号の付いた11ビットの数。
                var scale=(modifier-4&0x7ff^0x400)-0x400;
                if(precision>28||scale<0||scale>precision){
                    reason="C# の decimal では、全部の桁を持てません。";
                    return null;
                }
                return Fixed("decimal",(short)(precision<10?5:precision<20?9:13),precision,scale);
            }
            case "time":return Fixed("time",Size(3),Scale()==0?8:9+Scale(),Scale());
            case "timestamp":return Fixed("datetime2",Size(6),Scale()==0?19:20+Scale(),Scale());
            case "timestamptz":return Fixed("datetimeoffset",Size(8),Scale()==0?26:27+Scale(),Scale());
            default:
                reason="対応する型がありません。";
                return null;
        }

        DatabaseType Fixed(string type,short size,int precision,int scale=0,string? collation=null)=>SqlServerTypeMapper.Map(type,nullable,size,(byte)precision,(byte)scale,collation:collation);
        // 桁の指定が無い時刻は、6桁。
        int Scale()=>modifier<0?6:modifier;
        short Size(int smallest)=>(short)(smallest+(Scale()<3?0:Scale()<5?1:2));
    }

    [GeneratedRegex(@"\A\(?(?:'(?<text>(?:[^']|'')*)'|(?<number>-?[0-9]+(?:\.[0-9]+)?)|(?<word>true|false|NULL))\)?(?:::[a-z0-9 (),]+)?\z",RegexOptions.CultureInvariant)]
    private static partial Regex Constant();
    /// <summary>今の日時の既定値。元の DB は取引の始まりの時刻、取り込んだ後は文の始まりの時刻になる。読めなければ null。</summary>
    internal static SqlServerConstraintExpression? Clock(string sql,DatabaseType type)=>(type.SqlTypeName,sql) switch{
        ("datetime2","now()" or "CURRENT_TIMESTAMP" or "LOCALTIMESTAMP")=>new(SqlConstraintOperation.SysDateTime),
        ("datetime2","(now() AT TIME ZONE 'utc'::text)" or "(now() AT TIME ZONE 'UTC'::text)" or "(CURRENT_TIMESTAMP AT TIME ZONE 'utc'::text)" or "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC'::text)")=>new(SqlConstraintOperation.SysUtcDateTime),
        ("date","CURRENT_DATE" or "now()")=>new(SqlConstraintOperation.GetDate),
        _=>null
    };
    /// <summary>pg_get_expr が返した既定値のうち、どの製品でも同じ値になる物だけを式の木にする。読めなければ null。</summary>
    internal static SqlServerConstraintExpression? Default(string sql,DatabaseType type){
        if(sql is "gen_random_uuid()"&&type.Kind==DatabaseTypeKind.Guid){return new(SqlConstraintOperation.NewId);}
        if(Constant().Match(sql) is not{Success:true} match){return null;}
        if(match.Groups["word"] is{Success:true} word){
            if(word.Value=="NULL"){return new(SqlConstraintOperation.Null);}
            return type.SqlTypeName=="bit"?new(SqlConstraintOperation.Int32,Integer:word.Value=="true"?1:0):null;
        }
        var quoted=match.Groups["text"];
        if(type.Kind==DatabaseTypeKind.String){return quoted.Success?new(SqlConstraintOperation.String,Literal:quoted.Value.Replace("''","'",StringComparison.Ordinal),Unicode:true):null;}
        if(type.SqlTypeName is "date" or "time" or "datetime2" or "datetimeoffset"){return quoted.Success&&Moment(quoted.Value,type) is{} moment?new(SqlConstraintOperation.String,Literal:moment):null;}
        var number=quoted.Success?quoted.Value:match.Groups["number"].Value;
        if(type.Kind is DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64){
            // PostgreSQL は小数を四捨五入してから整数の列へ入れる。整数だけを通す。
            if(!long.TryParse(number,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out _)){return null;}
        }else if(type.Kind!=DatabaseTypeKind.Decimal||!decimal.TryParse(number,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out _)){return null;}
        return PgRules.Numeric(number);
    }
    /// <summary>日時の定数を、どの製品も同じ値に読む書き方へ直す。infinity、紀元前、24:00:00、列に入りきらない細かい桁は null。</summary>
    /// <remarks>接続の DateStyle は ISO、TimeZone は UTC に決めてあるので、時差付きの値は必ず +00 で返る。</remarks>
    internal static string? Moment(string text,DatabaseType type){
        var zoned=type.SqlTypeName=="datetimeoffset";
        if(zoned){
            if(!text.EndsWith("+00",StringComparison.Ordinal)){return null;}
            text=text[..^3];
        }
        var point=text.IndexOf('.',StringComparison.Ordinal);
        if(point>=0&&text.Length-point-1>(type.Scale??7)){return null;}
        string[] forms=type.SqlTypeName switch{
            "date"=>["yyyy-MM-dd"],
            "time"=>["HH:mm:ss","HH:mm:ss.FFFFFFF"],
            // 日付の定数を日時の列へ書くと、その日の0時になる。
            "datetime2"=>["yyyy-MM-dd","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFFF"],
            _=>["yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFFF"]
        };
        if(!DateTime.TryParseExact(text,forms,CultureInfo.InvariantCulture,DateTimeStyles.NoCurrentDateDefault,out var value)){return null;}
        return value.ToString(type.SqlTypeName switch{"date"=>"yyyy-MM-dd","time"=>"HH:mm:ss.FFFFFFF",_=>"yyyy-MM-dd HH:mm:ss.FFFFFFF"},CultureInfo.InvariantCulture)+(zoned?" +00:00":"");
    }
}
