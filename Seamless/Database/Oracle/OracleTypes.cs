using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Oracle;

/// <summary>all_tab_cols が返す列の型。</summary>
/// <param name="Name">DATA_TYPE。日時の型は、名前の中に桁が入る。</param>
/// <param name="Bytes">DATA_LENGTH。バイトの数。</param>
/// <param name="Characters">CHAR_LENGTH。文字の数。</param>
/// <param name="CountsBytes">長さをバイトで数える文字の列か。</param>
internal readonly record struct OracleColumnType(string Name,int Bytes=0,int? Precision=null,int? Scale=null,int Characters=0,bool CountsBytes=false,string? Collation=null){
    /// <summary>知らせに出す、宣言の形。</summary>
    public override string ToString()=>this.Name switch{
        "NUMBER" when this.Precision is{} precision=>FormattableString.Invariant($"NUMBER({precision},{this.Scale??0})"),
        "NUMBER" when this.Scale==0=>"INTEGER",
        "RAW"=>FormattableString.Invariant($"RAW({this.Bytes})"),
        "CHAR" or "VARCHAR2"=>FormattableString.Invariant($"{this.Name}({(this.CountsBytes?this.Bytes:this.Characters)} {(this.CountsBytes?"BYTE":"CHAR")})"),
        "NCHAR" or "NVARCHAR2"=>FormattableString.Invariant($"{this.Name}({this.Characters})"),
        _=>this.Name
    };
}

/// <summary>Oracle の列の型と既定値を、SeamlessDB の目録の形へ直す。今ある値と比べ方が同じになる型だけを通す。</summary>
internal static partial class OracleTypes{
    // VARCHAR2 は後ろの空白も区別する。CHAR は長さまで空白で埋まり、比べるときは無視する。
    private const string TextCollation="Ordinal";
    private const string PaddedCollation="Latin1_General_BIN2";
    /// <summary>C# の decimal が、どんな値でも正しく持てる桁。</summary>
    internal const int Digits=28;
    /// <summary>桁を書かない数を持つ decimal(38,19) の、整数の桁と小数の桁。bigint と足しても、小数の桁が減らない。</summary>
    internal const int HalfDigits=19;
    /// <summary>桁を書かない数か。書き出しは、それを NUMBER(38,19) の列にする。</summary>
    internal static bool IsOpen(OracleColumnType type)=>type.Name=="NUMBER"&&type is{Precision:null} or{Precision:38,Scale:HalfDigits};
    /// <summary>値を調べないと、C# の decimal に入るか分からない数の列か。</summary>
    internal static bool IsOverwide(OracleColumnType type)=>type.Name=="NUMBER"&&(type.Precision is not{} precision||Math.Max(precision-Math.Min(type.Scale??0,0),type.Scale??0)>Digits);
    [GeneratedRegex(@"\ATIMESTAMP\((?<digits>[0-9])\)(?<zone> WITH (?<local>LOCAL )?TIME ZONE)?\z",RegexOptions.CultureInvariant)]private static partial Regex Timestamp();

    /// <summary>SeamlessDB の型へ直す。同じにできない型は null を返し、reason に理由を入れる。</summary>
    /// <param name="wider">元の列が断る値も、直した型には入るか。今ある値は、どれも同じになる。</param>
    internal static DatabaseType? Map(OracleColumnType source,bool nullable,out string? reason,out bool wider){
        string? problem=null;
        var wide=false;
        DatabaseType? type;
        if(Timestamp().Match(source.Name) is{Success:true} time){
            // 8桁目と9桁目は、0のときだけ同じ値になる。行を読むときに確かめる。
            var digits=Math.Min(int.Parse(time.Groups["digits"].Value,CultureInfo.InvariantCulture),7);
            var size=digits<3?0:digits<5?1:2;
            type=time.Groups["local"].Success?Refuse("見る人の時間帯によって、見える時刻が変わります。")
                :time.Groups["zone"].Success?Fixed("datetimeoffset",8+size,digits==0?26:27+digits,digits):Fixed("datetime2",6+size,digits==0?19:20+digits,digits);
        }else{
            type=source.Name switch{
                "BOOLEAN"=>Fixed("bit",1,1),
                "NUMBER"=>Number(),
                "BINARY_FLOAT"=>Fixed("real",4,24),
                "BINARY_DOUBLE"=>Fixed("float",8,53),
                // 時・分・秒も持つ。
                "DATE"=>Fixed("datetime2",6,19),
                "VARCHAR2" or "NVARCHAR2"=>Text("nvarchar",TextCollation),
                "CHAR" or "NCHAR"=>Text("nchar",PaddedCollation),
                "CLOB" or "NCLOB"=>Fixed("nvarchar",-1,0,0,TextCollation),
                "RAW"=>source.Bytes>8000?Refuse("8000 バイトを超える長さの上限を保てません。"):Fixed("varbinary",source.Bytes),
                "BLOB"=>Fixed("varbinary",-1),
                "FLOAT"=>Refuse("小数の桁の決まりが無く、値がどこまで細かくなるか決まりません。"),
                _=>Refuse("対応する型がありません。")
            };
        }
        reason=problem;
        wider=wide;
        return type;

        DatabaseType? Refuse(string text){
            problem=text;
            return null;
        }
        DatabaseType Fixed(string name,int size,int precision=0,int scale=0,string? collation=null)=>SqlServerTypeMapper.Map(name,nullable,(short)size,(byte)precision,(byte)scale,collation:collation);
        DatabaseType? Number(){
            // 桁を書かない数。整数か、整数19桁と小数19桁までの数として持つ。C# の decimal に入りきらない値は、行を読む前に見つけて止める。
            if(IsOpen(source)||source.Precision is not{} precision){return source.Scale==0?Fixed("decimal",13,Digits):Fixed("decimal",17,38,HalfDigits);}
            var scale=source.Scale??0;
            // NUMBER(5,-2) は、100 の倍数だけが入る7桁の数。NUMBER(2,5) は、小数の先頭の3桁がいつも 0 の数。
            var digits=scale<0?precision-scale:Math.Max(precision,scale);
            wide=scale<0||scale>precision;
            scale=Math.Max(scale,0);
            if(digits>Digits){
                // 宣言は広くても、値は入ることが多い。入らない値があれば、行を読む前に止める。
                if(scale>Digits){return Refuse("C# の decimal では、小数の桁を全部は持てません。");}
                return Fixed("decimal",13,Digits,scale);
            }
            if(scale==0&&digits<=18){
                // 桁の数だけが決まっているので、どれも型の範囲に入る。
                wide=true;
                return digits<=4?Fixed("smallint",2,5):digits<=9?Fixed("int",4,10):Fixed("bigint",8,19);
            }
            return Fixed("decimal",digits<10?5:digits<20?9:13,digits,scale);
        }
        DatabaseType? Text(string name,string collation){
            // 元の DB の比べ方を、列ごとに変えられる。初めの設定では、接続の設定に従う。
            if(source.Collation is not(null or "USING_NLS_COMP" or "BINARY")){return Refuse($"比べ方 {source.Collation} と、同じ比べ方ができません。");}
            var length=source.CountsBytes?source.Bytes:source.Characters;
            if(length is 0 or >4000){return Refuse("4000 文字を超える長さの上限を保てません。");}
            wide=source.CountsBytes;
            return Fixed(name,length*2,0,0,collation);
        }
    }

    [GeneratedRegex(@"\A(?:(?<prefix>[Nn])?'(?<text>(?:[^']|'')*)'|(?<number>[-+]?\s*(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+))|(?<word>[A-Za-z_]+)(?:\s*\(\s*[0-9]\s*\))?)\z",RegexOptions.CultureInvariant)]
    private static partial Regex Constant();
    /// <summary>既定値が無いのと同じか。空の文字列は NULL になる。</summary>
    internal static bool HasDefault(string? sql)=>sql is not null&&Bare(sql) is not("" or "''" or "n''" or "N''")&&!Bare(sql).Equals("NULL",StringComparison.OrdinalIgnoreCase);
    private static string Bare(string sql){
        var text=sql.Trim();
        // 式を囲んだだけではない形も外れるが、外した後が1つの定数にならないので、読まない。
        while(text.StartsWith('(')&&text.EndsWith(')')){text=text[1..^1].Trim();}
        return text;
    }
    /// <summary>書かれたままの既定値のうち、どの製品でも同じ値になる物だけを式の木にする。読めなければ null。</summary>
    internal static SqlServerConstraintExpression? Default(string sql,DatabaseType type){
        if(Constant().Match(Bare(sql)) is not{Success:true} match){return null;}
        if(match.Groups["word"] is{Success:true} word){
            var name=word.Value.ToUpperInvariant();
            return type.SqlTypeName switch{
                "bit" when name is "TRUE" or "FALSE"=>new(SqlConstraintOperation.Int32,Integer:name=="TRUE"?1:0),
                // サーバーの時計の時刻。CURRENT_TIMESTAMP は、つないだ人の時間帯で変わるので読まない。
                "datetime2" when name is "SYSDATE" or "SYSTIMESTAMP"=>new(SqlConstraintOperation.SysDateTime),
                _=>null
            };
        }
        if(type.Kind==DatabaseTypeKind.String){
            return match.Groups["text"] is{Success:true} text?new(SqlConstraintOperation.String,Literal:text.Value.Replace("''","'",StringComparison.Ordinal),Unicode:true):null;
        }
        if(match.Groups["number"] is not{Success:true} written||type.Kind is not(DatabaseTypeKind.Int16 or DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Decimal)
            ||!decimal.TryParse(string.Concat(written.Value.Where(static character=>!char.IsWhiteSpace(character))),NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number)){return null;}
        // 桁の多い既定値は、元の DB では四捨五入してから入る。
        number=decimal.Round(number,type.Scale??0,MidpointRounding.AwayFromZero);
        return Number(number);
    }
    /// <summary>決まった数の式。</summary>
    internal static SqlServerConstraintExpression Number(decimal number){
        var digits=Math.Abs(number).ToString("0.############################",CultureInfo.InvariantCulture);
        var value=int.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var small)?new SqlServerConstraintExpression(SqlConstraintOperation.Int32,Integer:small):new(SqlConstraintOperation.Number,Literal:digits);
        return number<0?new(SqlConstraintOperation.Negate,Left:value):value;
    }
}
