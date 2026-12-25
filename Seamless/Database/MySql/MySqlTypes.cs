using System.Globalization;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.MySql;

/// <summary>information_schema.columns が返す列の型。</summary>
/// <param name="Name">DATA_TYPE。</param>
/// <param name="Declared">COLUMN_TYPE。符号の有無は、ここにだけある。</param>
/// <param name="Length">文字の数か、バイトの数。</param>
/// <param name="Digits">日付と時刻の、秒の小数の桁。</param>
internal readonly record struct MySqlColumnType(string Name,string Declared,long? Length=null,int? Precision=null,int? Scale=null,int? Digits=null,string? Collation=null);

/// <summary>MySQL の列の型と既定値を、SeamlessDB の目録の形へ直す。今ある値と比べ方が同じになる型だけを通す。</summary>
internal static class MySqlTypes{
    /// <summary>SeamlessDB の型へ直す。同じにできない型は null を返し、reason に理由を入れる。</summary>
    /// <param name="wider">元の列が断る値も、直した型には入るか。今ある値は、どれも同じになる。</param>
    internal static DatabaseType? Map(MySqlColumnType source,bool nullable,out string? reason,out bool wider){
        string? problem=null;
        var unsigned=source.Declared.Contains(" unsigned",StringComparison.Ordinal);
        wider=source.Name switch{
            "tinyint"=>!unsigned,
            "smallint" or "int" or "bigint" or "decimal"=>unsigned,
            // 全体と小数の桁を書いた float と double は、足すときに丸める。
            "float" or "double"=>unsigned||source.Scale is not null,
            "mediumint" or "year" or "tinytext" or "text" or "mediumtext" or "blob" or "mediumblob"=>true,
            _=>false
        };
        var type=source.Name switch{
            "bit"=>source.Precision==1?Fixed("bit",1,1):Refuse("2ビット以上の bit は、対応する型がありません。"),
            // tinyint(1) も、2 や -1 が入るただの数である。
            "tinyint"=>unsigned?Fixed("tinyint",1,3):Fixed("smallint",2,5),
            "smallint"=>unsigned?Fixed("int",4,10):Fixed("smallint",2,5),
            "year"=>Fixed("smallint",2,5),
            "mediumint"=>Fixed("int",4,10),
            "int"=>unsigned?Fixed("bigint",8,19):Fixed("int",4,10),
            "bigint"=>unsigned?Fixed("decimal",13,20):Fixed("bigint",8,19),
            "decimal" when source.Precision<=28=>Fixed("decimal",(short)(source.Precision<10?5:source.Precision<20?9:13),source.Precision.Value,source.Scale??0),
            "decimal"=>Refuse("C# の decimal では、全部の桁を持てません。"),
            "float"=>Fixed("real",4,24),
            "double"=>Fixed("float",8,53),
            "date"=>Fixed("date",3,10),
            "time"=>Fixed("time",Size(3),Digits()==0?8:9+Digits(),Digits()),
            "datetime"=>Fixed("datetime2",Size(6),Digits()==0?19:20+Digits(),Digits()),
            // 世界共通の時刻で持ち、見る人の時間帯に直して返す型。
            "timestamp"=>Fixed("datetimeoffset",Size(8),Digits()==0?26:27+Digits(),Digits()),
            // 読むと後ろの空白が消えるので、長さの決まっていない文字と同じ値になる。
            "char" or "varchar" or "tinytext"=>Text(source.Length!.Value),
            "text" or "mediumtext" or "longtext"=>Text(-1),
            "binary"=>Bytes("binary"),
            "varbinary" or "tinyblob"=>Bytes("varbinary"),
            "blob" or "mediumblob" or "longblob"=>Fixed("varbinary",-1),
            _=>Refuse("対応する型がありません。")
        };
        reason=problem;
        return type;

        DatabaseType? Refuse(string text){
            problem=text;
            return null;
        }
        DatabaseType Fixed(string name,short size,int precision=0,int scale=0,string? collation=null)=>SqlServerTypeMapper.Map(name,nullable,size,(byte)precision,(byte)scale,collation:collation);
        int Digits()=>source.Digits??0;
        short Size(int smallest)=>(short)(smallest+(Digits()<3?0:Digits()<5?1:2));
        DatabaseType? Text(long length)=>length is 0 or >4000?Refuse("長さが0か、4000 文字を超える長さの上限を保てません。")
            :Collation(source.Collation!) is not{} collation?Refuse(Unmatched(source.Collation!)):Fixed("nvarchar",(short)(length<0?-1:length*2),collation:collation);
        DatabaseType? Bytes(string name)=>source.Length is 0 or >8000?Refuse("長さが0か、8000 バイトを超える長さの上限を保てません。"):Fixed(name,(short)source.Length!.Value);
    }

    /// <summary>等しいと見なす文字の組が同じ、SeamlessDB の照合順序。無ければ null。</summary>
    /// <remarks>U+0020 から U+323AF までの、割り当てのある文字を1文字ずつ比べた。違うのは、MySQL が知らない Unicode 9 より後の文字と、ごくまれな文字だけ。</remarks>
    internal static string? Collation(string name)=>name switch{
        "utf8mb4_0900_ai_ci"=>"Latin1_General_100_CI_AI_NOPAD",
        "utf8mb4_0900_as_ci"=>"Latin1_General_100_CI_AS_NOPAD",
        "utf8mb4_0900_as_cs"=>"Latin1_General_100_CS_AS_KS_WS_NOPAD",
        "utf8mb4_ja_0900_as_cs"=>"Japanese_CS_AS_WS_NOPAD",
        "utf8mb4_0900_bin"=>"Ordinal",
        _ when name.EndsWith("_bin",StringComparison.Ordinal)=>"Latin1_General_BIN2",
        _=>null
    };

    /// <summary>同じ比べ方ができない照合順序の理由。「列 name は、」などの後ろに続ける。</summary>
    internal static string Unmatched(string collation)=>
        $"文字の比べ方(照合順序 {collation})が、取り込んだ後に使える物と違います。"+Example(collation)+"そのまま取り込むと、検索や集計の答えが、エラーも出ずに変わることがあります。";
    // 一番近い比べ方との違いのうち、分かりやすい物を1つ。どれも試験で、実物の答えと比べる。
    private static string Example(string collation)=>collation switch{
        "utf8mb4_general_ci" or "utf8mb3_general_ci"=>"たとえば、元の DB は「は」と「ハ」を別の文字としますが、取り込むと同じ文字とみなされます。",
        "utf8mb4_unicode_ci"=>"たとえば、元の DB は「🍣」と「🍺」を同じ文字としますが、取り込むと別の文字とみなされます。",
        // 0900 の仲間のほかは、後ろの空白を無視する。
        _ when !collation.Contains("_0900_",StringComparison.Ordinal)=>"たとえば、元の DB は「abc」と、後ろに空白の付いた「abc 」を同じとしますが、取り込むと別の値とみなされます。",
        _=>""
    };
    /// <summary>取り込める照合順序のうち、一番近い物。</summary>
    internal static string Nearest(string collation)=>collation.EndsWith("_cs",StringComparison.Ordinal)?"utf8mb4_0900_as_cs":"utf8mb4_0900_ai_ci";

    /// <summary>COLUMN_DEFAULT のうち、どの製品でも同じ値になる物だけを式の木にする。読めなければ null。</summary>
    internal static SqlServerConstraintExpression? Default(string text,DatabaseType type){
        if(type.Kind==DatabaseTypeKind.String){return new(SqlConstraintOperation.String,Literal:text,Unicode:true);}
        if(type.SqlTypeName=="bit"){return text is "b'0'" or "b'1'"?new(SqlConstraintOperation.Int32,Integer:text[2]-'0'):null;}
        if(type.Kind is not(DatabaseTypeKind.Byte or DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal)
            ||!decimal.TryParse(text,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number)){return null;}
        var digits=Math.Abs(number).ToString(CultureInfo.InvariantCulture);
        var value=int.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var small)
            ?new SqlServerConstraintExpression(SqlConstraintOperation.Int32,Integer:small):new(SqlConstraintOperation.Number,Literal:digits);
        return number<0?new(SqlConstraintOperation.Negate,Left:value):value;
    }
}
