using System.Globalization;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

/// <summary>式の中での PostgreSQL の型。名前は pg_type.typname と同じ。</summary>
/// <param name="Length">varchar と character の長さ。無ければ -1。</param>
/// <param name="Precision">numeric の全部の桁の上限。大きすぎて分からなければ 38。</param>
/// <param name="Scale">numeric の小数の桁。値ごとに変わるときは -1。</param>
/// <param name="Varies">Scale は上限で、表示の桁が値ごとに変わるか。桁の違う numeric を CASE や COALESCE で混ぜると、値は自分の桁のまま残る。</param>
internal sealed record PgType(string Name,int Length=-1,int Precision=-1,int Scale=-1,bool Varies=false){
    // 桁の決まりが無い numeric の、目録での書き方。表の列は28桁までなので、混ざらない。
    internal const int OpenPrecision=38,OpenScale=20;
    internal const string PaddedCollation="Latin1_General_BIN2";
    internal static readonly PgType Bool=new("bool"),Int2=new("int2"),Int4=new("int4"),Int8=new("int8"),Float4=new("float4"),Float8=new("float8"),Text=new("text"),
        Date=new("date"),Time=new("time"),Timestamp=new("timestamp"),TimestampTz=new("timestamptz"),Uuid=new("uuid"),Bytea=new("bytea"),Unknown=new("unknown");
    internal static readonly PgType Open=new("numeric",-1,OpenPrecision);
    internal static PgType Numeric(int precision,int scale)=>scale>28?Open:new("numeric",-1,Math.Min(Math.Max(precision,1),OpenPrecision),scale);

    internal bool IsInteger=>this.Name is "int2" or "int4" or "int8";
    internal bool IsNumeric=>this.Name=="numeric";
    internal bool IsFloat=>this.Name is "float4" or "float8";
    internal bool IsNumber=>this.IsInteger||this.IsNumeric||this.IsFloat;
    internal bool IsText=>this.Name is "text" or "varchar" or "bpchar";
    internal bool IsUnknown=>this.Name=="unknown";
    /// <summary>数の型の、広い方の順。</summary>
    internal int Rank=>this.Name switch{"int2"=>1,"int4"=>2,"int8"=>3,"numeric"=>4,"float4"=>5,"float8"=>6,_=>0};
    /// <summary>整数を numeric として見たときの桁。numeric はそのまま。</summary>
    internal PgType AsNumeric()=>this.Name switch{"int2"=>Numeric(5,0),"int4"=>Numeric(10,0),"int8"=>Numeric(19,0),_=>this};
    /// <summary>decimal の普通の計算で、桁が落ちないことが分かっているか。</summary>
    internal bool FitsDecimal=>this.Scale>=0&&this.Precision<=28;

    /// <summary>割り算の答えの桁が、割られる数の表示の桁で変わりうるか。答えの整数の部分が大きいときだけ、表示の桁が効く。</summary>
    internal bool AffectsQuotient(PgType divisor)=>(this.Varies||divisor.Varies)
        &&4*((this.Precision-this.Scale+3)/4-1+(divisor.Scale+3)/4)>16-Math.Max(this.Scale,divisor.Scale);

    /// <summary>C# を書く部品に渡す型。</summary>
    internal SqlTypeDescriptor Descriptor=>this.Name switch{
        "bool"=>SqlTypeRules.Bit,
        "int2"=>new("smallint"),
        "int4"=>SqlTypeRules.Int,
        "int8"=>SqlTypeRules.BigInt,
        "numeric"=>SqlTypeRules.Decimal(this.Precision,this.Scale<0?OpenScale:this.Scale),
        "float4"=>new("real"),
        "float8"=>SqlTypeRules.Float,
        "text"=>SqlTypeRules.NVarChar(-1,PostgreSqlTypes.TextCollation),
        "varchar"=>SqlTypeRules.NVarChar(this.Length is>0 and<=4000?this.Length:-1,PostgreSqlTypes.TextCollation),
        "bpchar"=>new("nchar",this.Length is>0 and<=4000?this.Length:4000,null,null,PaddedCollation),
        "date"=>SqlTypeRules.Date,
        "time"=>new("time",null,null,6),
        "timestamp"=>new("datetime2",null,null,6),
        "timestamptz"=>new("datetimeoffset",null,null,6),
        "uuid"=>SqlTypeRules.UniqueIdentifier,
        "bytea"=>new("varbinary",-1),
        _=>SqlTypeRules.Null
    };
    /// <summary>目録の列の型から作る。式の中で使えない型は null。</summary>
    internal static PgType? Of(SqlTypeDescriptor type)=>type.Name switch{
        "bit"=>Bool,
        // 書き出した側が付けた、0から255だけを入れる smallint。
        "tinyint" or "smallint"=>Int2,
        "int"=>Int4,
        "bigint"=>Int8,
        "decimal" when type.Precision==OpenPrecision=>Open,
        "decimal"=>Numeric(type.Precision??18,type.Scale??0),
        "real"=>Float4,
        "float"=>Float8,
        "nvarchar"=>type.Length is>0 and var length?new("varchar",length):Text,
        "nchar"=>new("bpchar",type.Length??-1),
        "date"=>Date,
        "time"=>Time,
        "datetime2"=>Timestamp,
        "datetimeoffset"=>TimestampTz,
        "uniqueidentifier"=>Uuid,
        "varbinary"=>Bytea,
        _=>null
    };
    /// <summary>利用者に見せる名前。</summary>
    public override string ToString()=>this.Name switch{
        "bool"=>"boolean","int2"=>"smallint","int4"=>"integer","int8"=>"bigint","float4"=>"real","float8"=>"double precision",
        "varchar" when this.Length>0=>string.Create(CultureInfo.InvariantCulture,$"varchar({this.Length})"),"bpchar"=>"character","timestamptz"=>"timestamp with time zone",_=>this.Name
    };
}
