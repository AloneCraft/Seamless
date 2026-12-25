using System.Globalization;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Oracle;

internal enum OracleKind{Null,Number,Double,Text,Date,Timestamp,Zoned,Bytes,Boolean}

/// <summary>
/// 訳した式。文字の式は、Oracle の NULL を NULL で持つ。空の文字列にはならない。
/// </summary>
/// <param name="SqlType">T-SQL の側の型。</param>
internal sealed record OracleValue(string Sql,OracleKind Kind,string SqlType){
    /// <summary>数の全部の桁。値は、この桁に必ず収まる。</summary>
    internal int Precision{get;init;}
    /// <summary>小数の桁。日時では、秒の小数の桁。</summary>
    internal int Scale{get;init;}
    /// <summary>T-SQL が計算の型を決めるときに数える桁。</summary>
    internal int Written{get;init;}
    /// <summary>これより小さくならない整数。決まらなければ null。</summary>
    internal long? Least{get;init;}
    /// <summary>まだ割っていない割り算。桁を決めてからでないと使えない。</summary>
    internal OracleRatio? Ratio{get;init;}
    /// <summary>真偽の条件。値として使うときは bit にする。</summary>
    internal bool IsCondition{get;init;}
    internal bool NotNull{get;init;}
    /// <summary>空の結果を、NULL ではなく空の文字列で返す式。つなぐときに使う。</summary>
    internal string? Open{get;init;}
    internal int? Length{get;init;}
    /// <summary>CHAR の列。長さまで空白で埋めてある。</summary>
    internal bool Padded{get;init;}
    /// <summary>CHAR と比べるときに、後ろの空白を無視する決まり(定数など)か。決まらなければ null。</summary>
    internal bool? IsChar{get;init;}=false;
    /// <summary>後ろに空白が無いことが、式から分かるか。</summary>
    internal bool Trimmed{get;init;}
    /// <summary>国際文字(NVARCHAR2)。文字を C# と同じ UTF-16 で数える。</summary>
    internal bool National{get;init;}
    /// <summary>絵文字など、C# では2と数える文字が入りうるか。</summary>
    internal bool IsWide{get;init;}
    /// <summary>1日の始めの日時だけになるか。</summary>
    internal bool WholeDay{get;init;}
    /// <summary>決まった文字。</summary>
    internal string? Word{get;init;}
    /// <summary>決まった数。</summary>
    internal decimal? Constant{get;init;}
    /// <summary>桁を書かない数。値の桁が分からないので、C# の decimal の28桁で計算する。</summary>
    internal bool IsUnsized{get;init;}
    /// <summary>桁を書かない数から作った値。28桁を超える計算も断らず、C# の decimal に任せる。</summary>
    internal bool FromUnsized{get;init;}
    internal bool IsRough=>this.IsUnsized||this.FromUnsized;
    /// <summary>PL/SQL の PLS_INTEGER。PLS_INTEGER どうしは、32ビットの整数で計算する。</summary>
    internal bool IsBinary{get;init;}
    /// <summary>列か変数の文字を AL32UTF8 で書いたときの、一番長いバイト数。</summary>
    internal int? Bytes{get;init;}
    internal int Whole=>this.Precision-this.Scale;
    internal string TypeText=>this.SqlType switch{
        "decimal"=>string.Create(CultureInfo.InvariantCulture,$"decimal({this.Precision},{this.Scale})"),
        "nvarchar"=>this.Length is <=4000 and >0?string.Create(CultureInfo.InvariantCulture,$"nvarchar({this.Length})"):"nvarchar(max)",
        "nchar"=>string.Create(CultureInfo.InvariantCulture,$"nchar({this.Length})"),
        "datetime2" or "datetimeoffset"=>string.Create(CultureInfo.InvariantCulture,$"{this.SqlType}({this.Scale})"),
        _=>this.SqlType
    };
}
/// <summary>割り算の、割られる数と割る数。</summary>
/// <param name="Whole">商の、整数の桁。</param>
/// <param name="Average">AVG の式。同じ値を、T-SQL の関数で書いた物。</param>
/// <param name="AverageScale">AVG の式の、小数の桁。</param>
internal sealed record OracleRatio(OracleValue Left,OracleValue Right,int Whole,string? Average=null,int AverageScale=0);
internal sealed record OracleColumn(string Name,OracleColumnType Type,bool Nullable,bool Marked){
    /// <summary>番号を自動で付ける列。</summary>
    internal bool Automatic{get;init;}
    /// <summary>取り込んだ既定値があるか。</summary>
    internal bool Filled{get;init;}
    /// <summary>取り込めなかった既定値か、番号の決まりがあるか。</summary>
    internal bool Unfilled{get;init;}
    /// <summary>SELECT * に出ない列。</summary>
    internal bool Hidden{get;init;}
}
/// <summary>読める表やビュー。</summary>
internal sealed record OracleRelation(string Name,IReadOnlyList<OracleColumn> Columns,bool IsView){
    /// <summary>主キーと一意の決まりの、列の名前。</summary>
    internal IReadOnlyList<string[]> Keys{get;init;}=[];
}
/// <summary>訳すときに見る、DB の全体。</summary>
internal sealed record OracleContext(string Owner,Func<string,OracleRelation?> Relation){
    /// <summary>取り込む関数。無ければ null。</summary>
    internal Func<string,OracleSignature?> Function{get;init;}=static _=>null;
    /// <summary>取り込む手続き。無ければ null。</summary>
    internal Func<string,OracleSignature?> Procedure{get;init;}=static _=>null;
    /// <summary>PL/SQL の宣言で、VARCHAR2 の長さをバイトで数えるか。</summary>
    internal bool CountsBytes{get;init;}
}

/// <summary>
/// Oracle の式と問い合わせを、同じ値になる T-SQL へ直す。直した T-SQL は、SQL Server から取り込むときと同じ部品が C# へ訳す。
/// 同じ値にできない形は、理由を付けて <see cref="NotSupportedException"/> にする。
/// </summary>
internal sealed partial class OracleReader(OracleContext context){
    // C# の decimal が、どの値も丸めずに持てる桁。
    private const int digits=28;
    // 共通の部品は、ビューのこの名前の列を、行の型と読む側で違う名前にする。
    private static readonly global::System.Collections.Frozen.FrozenSet<string> misnamed=global::System.Collections.Frozen.FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "Key","_Key","_C","_S","C","S","Create","Strategy","Equals","GetHashCode","IdentityColumns","ForeignKeyRules","PrimaryKeyRule","UniqueKeyRules","IndexRules","DefaultRules","CheckRules","AfterTriggerRules","TriggerRules");
    /// <summary>訳せても、元の DB と違う所。</summary>
    internal SortedDictionary<string,string> Notes{get;}=new(StringComparer.Ordinal);
    private Scope? scope;
    // (+) を、結合の条件として読んでいるか。
    private bool joining;
    private static NotSupportedException Refuse(string reason)=>new(reason);
    private static NotSupportedException Unrounded()=>Refuse("割り算か平均の結果を、桁を決めずに使っています。元の DB は約40桁で計算し、C# の桁に入りません。先に ROUND、TRUNC、CAST のどれかで桁を決めてください。");
    private static string Text(int value)=>value.ToString(CultureInfo.InvariantCulture);
    internal static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
    private static string Literal(string text)=>"N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
    private static readonly OracleValue Null=new("NULL",OracleKind.Null,"");

    // ---- 型 ----
    /// <summary>列の型から、値の形を作る。</summary>
    internal static OracleValue Shape(OracleColumnType type){
        if(OracleTypes.Map(type,true,out var reason,out _) is not{} mapped){throw Refuse($"型 {type}: {reason}");}
        var name=mapped.SqlTypeName!;
        switch(type.Name){
            case "NUMBER":{
                var (precision,scale)=(type.Precision!.Value,type.Scale??0);
                return Number("",scale<0?precision-scale:Math.Max(precision,scale),Math.Max(scale,0)) with{SqlType=name,Written=name switch{"smallint"=>5,"int"=>10,"bigint"=>19,_=>mapped.Precision!.Value}};
            }
            case "BOOLEAN":return new("",OracleKind.Boolean,name);
            case "BINARY_FLOAT" or "BINARY_DOUBLE":return new("",OracleKind.Double,name);
            case "DATE":return new("",OracleKind.Date,name);
            case "RAW" or "BLOB":return new("",OracleKind.Bytes,name);
            case "CHAR" or "NCHAR" or "VARCHAR2" or "NVARCHAR2" or "CLOB" or "NCLOB":{
                var padded=type.Name is "CHAR" or "NCHAR";
                // CLOB は UTF-16 で数える。
                return new("",OracleKind.Text,name){Length=mapped.MaximumLength,Padded=padded,IsChar=padded,National=type.Name is "NCHAR" or "NVARCHAR2",IsWide=type.Name is "CHAR" or "VARCHAR2",Bytes=type is{Bytes:>0,Name:"CHAR" or "VARCHAR2"}?type.Bytes:null};
            }
        }
        return new("",mapped.SqlTypeName=="datetimeoffset"?OracleKind.Zoned:OracleKind.Timestamp,name){Scale=mapped.Scale??0};
    }
    /// <summary>この桁の数を、桁あふれせずに持てる型の値にする。</summary>
    private static OracleValue Number(string sql,int precision,int scale){
        precision=Math.Max(precision,Math.Max(scale,1));
        if(precision>digits){throw Refuse($"計算の途中か結果が、C# の decimal が正しく持てる {digits} 桁を超えることがあります。CAST で桁を決めてください。");}
        var type=scale>0||precision>18?"decimal":precision>9?"bigint":"int";
        return new(sql,OracleKind.Number,type){Precision=precision,Scale=scale,Written=type switch{"int"=>10,"bigint"=>19,_=>precision}};
    }
    private static int Rank(string type)=>type switch{"smallint"=>0,"int"=>1,"bigint"=>2,_=>3};
    /// <summary>T-SQL が、決まった型で計算するようにする。</summary>
    private static OracleValue Typed(OracleValue value,string type)=>value.SqlType==type?value
        :type=="decimal"?value with{Sql=$"CAST({value.Sql} AS decimal({Text(value.Precision)},{Text(value.Scale)}))",SqlType=type,Written=value.Precision}:value with{Sql=$"CAST({value.Sql} AS {type})",SqlType=type,Written=type=="bigint"?19:10};
    private static OracleValue Fixed(decimal value){
        var text=Math.Abs(value).ToString("0.############################",CultureInfo.InvariantCulture);
        var point=text.IndexOf('.',StringComparison.Ordinal);
        var scale=point<0?0:text.Length-1-point;
        var result=Number(text,(point<0?text.Length:point)-(text.StartsWith('0')?1:0)+scale,scale);
        if(result.SqlType=="bigint"){result=Typed(result,"bigint") with{Sql=$"CAST({text} AS bigint)"};}
        return result with{Sql=value<0?"(-"+result.Sql+")":result.Sql,NotNull=true,Constant=value,Least=scale==0&&value>=long.MinValue&&value<=long.MaxValue?(long)value:null};
    }

    // ---- 名前の見える範囲 ----
    private sealed class Row(string alias,OracleRelation? table){
        internal string Alias=>alias;
        internal OracleRelation? Table=>table;
        internal List<(string Name,OracleValue Value)> Columns{get;}=[];
    }
    private sealed class Scope(Scope? outer){
        internal Scope? Outer=>outer;
        internal List<Row> Rows{get;}=[];
        internal Dictionary<string,OracleValue> Merged{get;}=new(StringComparer.Ordinal);
        internal Dictionary<string,OracleOutput> Tables{get;}=new(StringComparer.Ordinal);
        internal HashSet<string>? Keys{get;set;}
        /// <summary>集計の外で使った列。</summary>
        internal List<(string Column,string Sql)> Uses{get;}=[];
        internal int Aggregates{get;set;}
        /// <summary>集計の関数があるか。</summary>
        internal bool Aggregated{get;set;}
    }
    private OracleValue? Find(OracleName name){
        var column=name.Parts[^1];
        if(name.Parts.Length>3||name.Parts.Length==3&&name.Parts[0]!=context.Owner){throw Refuse($"別の利用者の {name} を読みます。");}
        for(var at=this.scope;at is not null;at=at.Outer){
            if(name.Parts.Length==1&&at.Merged.TryGetValue(column,out var merged)){return merged;}
            var rows=name.Parts.Length==1?at.Rows:at.Rows.Where(row=>row.Alias==name.Parts[^2]).ToList();
            var found=rows.SelectMany(row=>row.Columns.Where(item=>item.Name==column).Select(item=>(row,item))).Take(2).ToArray();
            if(found.Length>1){throw Refuse($"列 {name} が、どの表の物か決まりません。");}
            if(found is [var only]){
                if(only.row.Table is{IsView:true}&&misnamed.Contains(column)){throw Refuse($"ビュー {only.row.Table.Name} の列 {column} は、作る C# の部品と名前が重なるため、ほかのビューから読めません。");}
                if(at.Keys is not null&&at.Aggregates==0){at.Uses.Add((column,only.item.Value.Sql));}
                return only.item.Value;
            }
            if(rows.Count!=0&&name.Parts.Length>1){break;}
        }
        return null;
    }

    // ---- 式 ----
    private string Condition(OracleExpression expression)=>AsCondition(this.Translate(expression)).Sql;
    private OracleValue Translate(OracleExpression expression){
        var at=this.scope;
        var uses=at?.Uses.Count??0;
        var value=this.Expression(expression);
        // GROUP BY に書いた式そのものなら、中の列は、まとめた後の値である。つなぐときも、まとめた式を使う。
        if(at?.Keys?.Contains(value.Sql)==true){
            at.Uses.RemoveRange(uses,at.Uses.Count-uses);
            value=value with{Open=null};
        }
        return value;
    }
    private OracleValue Value(OracleExpression expression)=>AsValue(this.Translate(expression));
    private OracleValue Expression(OracleExpression expression)=>expression switch{
        OracleLiteral literal=>LiteralOf(literal),
        OracleName{Optional:true} when !this.joining=>throw Refuse("(+) のこの使い方は、変換できません。"),
        OracleName name=>this.Find(name)??this.Local(name)??this.Nameless(name),
        OracleNot not=>Negated(AsCondition(this.Translate(not.Operand))),
        OracleMinus minus=>Negative(this.Value(minus.Operand)),
        OracleBinary{Operator:"AND" or "OR"} logical=>Truth($"({this.Condition(logical.Left)} {logical.Operator} {this.Condition(logical.Right)})"),
        OracleBinary{Operator:"=" or "<>" or "<" or "<=" or ">" or ">="} comparison=>this.Compare(comparison.Operator,this.Value(comparison.Left),this.Value(comparison.Right)),
        OracleBinary{Operator:"||"} join=>this.Concat(this.Value(join.Left),this.Value(join.Right)),
        OracleBinary binary=>this.Arithmetic(binary.Operator,binary.Left is OracleInterval?this.Interval((OracleInterval)binary.Left):this.Value(binary.Left),binary.Right is OracleInterval interval?this.Interval(interval):this.Value(binary.Right)),
        OracleIsNull test=>this.Value(test.Operand) is var value&&value.Kind==OracleKind.Null?Truth(test.Not?"1=0":"1=1"):Truth($"{Whole(value).Sql} IS {(test.Not?"NOT ":"")}NULL"),
        OracleBetween between=>this.Between(between),
        OracleInList list=>this.InList(list),
        OracleInQuery query=>this.InQuery(query),
        OracleLike like=>this.Like(like),
        OracleExists exists=>Truth("EXISTS("+this.Query(exists.Query,null).Sql+")"),
        OracleScalarQuery query=>this.Query(query.Query,null) is{Columns:[var column]} result?column.Value with{Sql="("+result.Sql+")",NotNull=false,Open=null,Word=null,Constant=null}:throw Refuse("値として使う問い合わせの列が、1つではありません。"),
        OracleCase choice=>this.Case(choice),
        OracleCast cast=>this.Cast(cast),
        OracleCall call=>this.Call(call),
        OracleInterval=>throw Refuse("INTERVAL は、日付に足すか引く形だけを変換できます。"),
        _=>throw Refuse("この式は読めません。")
    };
    private static OracleValue LiteralOf(OracleLiteral literal)=>literal.Kind switch{
        OracleLiteralKind.Null=>Null,
        OracleLiteralKind.True or OracleLiteralKind.False=>new($"CAST({(literal.Kind==OracleLiteralKind.True?"1":"0")} AS bit)",OracleKind.Boolean,"bit"){NotNull=true},
        OracleLiteralKind.Number=>decimal.TryParse(literal.Text,NumberStyles.AllowDecimalPoint|NumberStyles.AllowExponent,CultureInfo.InvariantCulture,out var number)
            &&literal.Text.Count(char.IsAsciiDigit)<=digits?Fixed(number):throw Refuse($"数 {literal.Text} は、桁が多すぎます。"),
        OracleLiteralKind.Double=>throw Refuse("浮動小数の定数は、まだ変換できません。"),
        OracleLiteralKind.Text=>Words(literal.Text),
        OracleLiteralKind.Date=>Moment(literal.Text,"yyyy-M-d",0)??throw Refuse($"日付 '{literal.Text}' を読めません。"),
        _=>Moment(literal.Text,"yyyy-M-d H:m:s",literal.Text.Contains('.',StringComparison.Ordinal)?literal.Text.Length-1-literal.Text.IndexOf('.',StringComparison.Ordinal):0) is{} moment
            ?moment with{Kind=OracleKind.Timestamp}:throw Refuse($"日時 '{literal.Text}' を読めません。")
    };
    private static OracleValue Words(string text)=>new(Literal(text),OracleKind.Text,"nvarchar"){NotNull=true,Word=text,Length=text.Length,IsChar=true,Trimmed=!text.EndsWith(' '),IsWide=text.Any(char.IsSurrogate)};
    /// <summary>書かれた日時。はっきり1通りに読める形だけを通す。</summary>
    private static OracleValue? Moment(string text,string format,int fraction)=>
        fraction<=7&&DateTime.TryParseExact(text.Trim(),fraction==0?format:format+"."+new string('f',fraction),CultureInfo.InvariantCulture,DateTimeStyles.None,out var value)?At(value,fraction):null;
    private static OracleValue At(DateTime value,int fraction=0)=>new($"CAST('{value.ToString("yyyy-MM-dd'T'HH:mm:ss"+(fraction==0?"":"."+new string('f',fraction)),CultureInfo.InvariantCulture)}' AS datetime2({Text(fraction)}))",OracleKind.Date,"datetime2"){
        Scale=fraction,NotNull=true,WholeDay=value.TimeOfDay==TimeSpan.Zero
    };

    // ---- 真偽 ----
    private static OracleValue Truth(string sql)=>new(sql,OracleKind.Boolean,"bit"){IsCondition=true};
    private static OracleValue Negated(OracleValue value)=>Truth("NOT("+value.Sql+")");
    private static OracleValue AsCondition(OracleValue value)=>value switch{
        {IsCondition:true}=>value,
        {Kind:OracleKind.Boolean}=>Truth(value.Sql+"=1"),
        {Kind:OracleKind.Null}=>Truth("1=NULL"),
        _=>throw Refuse("真偽でない値を、そのまま条件に使っています。")
    };
    private static OracleValue AsValue(OracleValue value)=>value.IsCondition?value with{Sql=$"CAST(CASE WHEN {value.Sql} THEN 1 WHEN NOT({value.Sql}) THEN 0 END AS bit)",IsCondition=false}:value;
    /// <summary>まだ割っていない割り算でないこと。</summary>
    private static OracleValue Whole(OracleValue value)=>value.Ratio is null?value:throw Unrounded();

    // ---- 比較 ----
    private OracleValue Compare(string operation,OracleValue left,OracleValue right){
        if(left.Kind==OracleKind.Null||right.Kind==OracleKind.Null){return Truth("1=NULL");}
        (left,right)=this.Comparable(operation,left,right);
        return Truth(left.Sql+operation+right.Sql);
    }
    /// <summary>Oracle が比べるときの決まりと、同じ答えになる形にする。</summary>
    private (OracleValue Left,OracleValue Right) Comparable(string operation,OracleValue left,OracleValue right){
        (left,right)=(Whole(left),Whole(right));
        if(left.Kind==OracleKind.Null||right.Kind==OracleKind.Null){return (left,right);}
        if(left.Kind==OracleKind.Number&&right.Kind==OracleKind.Text){right=Read(right);}
        else if(right.Kind==OracleKind.Number&&left.Kind==OracleKind.Text){left=Read(left);}
        switch(left.Kind,right.Kind){
            case (OracleKind.Number,OracleKind.Number) or (OracleKind.Date or OracleKind.Timestamp,OracleKind.Date or OracleKind.Timestamp):return (left,right);
            case (OracleKind.Boolean,OracleKind.Boolean) when operation is "=" or "<>":return (left,right);
            case (OracleKind.Text,OracleKind.Text):break;
            case (OracleKind.Text,_) or (_,OracleKind.Text) when left.Kind is OracleKind.Date or OracleKind.Timestamp||right.Kind is OracleKind.Date or OracleKind.Timestamp:
                throw Refuse("文字と日付の比較は、つないだ人の日付の書き方の設定で結果が変わるため、変換できません。TO_DATE で日付にしてください。");
            default:throw Refuse(left.Kind==OracleKind.Double||right.Kind==OracleKind.Double?"浮動小数の比較は、まだ変換できません。":left.Kind==OracleKind.Bytes||right.Kind==OracleKind.Bytes?"バイト列の比較は、まだ変換できません。":"種類の違う値の比較は、変換できません。");
        }
        if(left.Padded||right.Padded){
            // 後ろの空白を無視する比べ方は、CHAR の列の照合順序が持っている。
            if(left.IsChar!=true||right.IsChar!=true){throw Refuse("CHAR の列と VARCHAR2 の値を比べています。元の DB は、埋めた空白も区別します。取り込んだ後は、空白の数が違うことがあります。RTRIM で空白を消してから比べてください。");}
            return operation is "=" or "<>"?(left,right):throw Refuse("CHAR の列の大小の比較は、まだ変換できません。RTRIM で空白を消してから比べてください。");
        }
        if(left.IsChar==true&&right.IsChar==true){
            // 決まった文字どうしは、短い方に空白を足して比べる。
            if(Trails(left)||Trails(right)){throw Refuse("後ろに空白のある定数どうしの比較は、変換できません。");}
        }else if(left.IsChar is null&&Trails(right)||right.IsChar is null&&Trails(left)){throw Refuse("後ろの空白を区別するかどうかが、値の型から決まりません。");}
        // VARCHAR2 は、文字の番号の順に並ぶ。C# は UTF-16 の順で、絵文字などと U+E000 より後ろの文字の順だけが違う。
        if(operation is not("=" or "<>")&&!(left.National&&right.National)&&!Plain(left)&&!Plain(right)){
            throw Refuse("VARCHAR2 の値どうしの大小の比較は、絵文字などの順が C# と違うため、変換できません。決まった文字との比較と、NVARCHAR2 どうしの比較は変換できます。");
        }
        return (left,right);

        static bool Trails(OracleValue value)=>value.IsChar==true&&!value.Trimmed;
        static bool Plain(OracleValue value)=>value.Word?.All(static character=>character<'\uD800')==true;
        static OracleValue Read(OracleValue text)=>text.Word is{} word&&decimal.TryParse(word.Trim(),NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number)&&word.Count(char.IsAsciiDigit)<=digits
            ?Fixed(number):throw Refuse("文字と数の比較は、数に直せない文字があるとエラーになる決まりが違うため、変換できません。TO_CHAR で両方を文字にしてください。");
    }
    private OracleValue Between(OracleBetween between){
        var value=this.Value(between.Operand);
        var result=Truth($"({this.Compare(">=",value,this.Value(between.Low)).Sql} AND {this.Compare("<=",value,this.Value(between.High)).Sql})");
        return between.Not?Negated(result):result;
    }
    private OracleValue InList(OracleInList list){
        var value=this.Value(list.Operand);
        if(value.Kind==OracleKind.Null){return Truth("1=NULL");}
        var pairs=list.Items.Select(item=>this.Comparable("=",value,this.Value(item))).ToArray();
        var result=Truth($"{pairs[0].Left.Sql} IN ({string.Join(",",pairs.Select(pair=>pair.Left.Sql==pairs[0].Left.Sql?pair.Right.Sql:throw Refuse("IN の値の種類が混ざっています。")))})");
        return list.Not?Negated(result):result;
    }
    private OracleValue InQuery(OracleInQuery query){
        var value=this.Value(query.Operand);
        var other=this.Query(query.Query,null);
        if(other.Columns is not [var column]){throw Refuse("IN の問い合わせの列が、1つではありません。");}
        if(value.Kind==OracleKind.Null){throw Refuse("決まった NULL を IN の問い合わせと比べています。");}
        if(column.Value.Kind!=OracleKind.Null&&value.Kind!=column.Value.Kind){throw Refuse("IN の問い合わせの列と、比べる値の種類が違います。");}
        this.Comparable("=",value,column.Value with{Word=null,Constant=null});
        var result=Truth(value.Sql+" IN ("+other.Sql+")");
        return query.Not?Negated(result):result;
    }
    private OracleValue Like(OracleLike like){
        var (value,pattern)=(this.AsText(this.Value(like.Operand)),this.AsText(this.Value(like.Pattern)));
        if(value.Kind==OracleKind.Null||pattern.Kind==OracleKind.Null){return Truth("1=NULL");}
        string sql;
        if(pattern.Word is{} word){sql=Literal(Pattern(word,like.Escape,()=>this.NoteHalves(value)));}
        else{
            if(like.Escape is not null){throw Refuse("LIKE の ESCAPE は、決まった文字の並びと一緒のときだけ変換できます。");}
            // T-SQL では [ に特別な意味がある。文字の [ にする。
            sql=$"REPLACE({pattern.Sql},N'[',N'[[]')";
            this.NoteHalves(value);
        }
        var result=Truth($"{value.Sql} LIKE {sql}");
        return like.Not?Negated(result):result;
    }

    // NVARCHAR2 と CLOB の _ は、絵文字の半分に合う。VARCHAR2 の _ は、取り込んだ後と同じで、全体に合う。
    private void NoteHalves(OracleValue value){
        if(value.National||!value.IsWide||value.Length is null){this.Notes["LIKE_LETTER"]="NVARCHAR2 と CLOB の LIKE の _ を、元の DB は絵文字の半分に、取り込んだ後は絵文字の全体に合わせます。ほかの文字だけなら同じです。";}
    }
    /// <summary>LIKE の決まった型を、T-SQL の書き方にする。T-SQL では [ に特別な意味がある。</summary>
    /// <param name="counted">どれか1文字に合う _ があったときに呼ぶ。</param>
    internal static string Pattern(string word,OracleExpression? mark,Action counted){
        char? escape=mark is null?null:mark is OracleLiteral{Kind:OracleLiteralKind.Text,Text:[var written]}?written:throw Refuse("LIKE の ESCAPE は、決まった1文字だけを変換できます。");
        var text=new global::System.Text.StringBuilder();
        for(var index=0;index<word.Length;index++){
            var character=word[index];
            if(character==escape){
                if(index+1==word.Length||word[index+1] is not('%' or '_')&&word[index+1]!=escape){throw Refuse("LIKE の ESCAPE の文字の後ろに、% と _ と ESCAPE の文字のほかの文字があります。元の DB ではエラーになります。");}
                character=word[++index];
                text.Append(character is '%' or '_' or '['?"["+character+"]":character);
                continue;
            }
            if(character=='_'){counted();}
            text.Append(character=='['?"[[]":character);
        }
        return text.ToString();
    }

    // ---- 計算 ----
    private static OracleValue Negative(OracleValue value)=>value switch{
        {Kind:OracleKind.Null}=>value,
        {Constant:{} number}=>Fixed(-number),
        {Kind:OracleKind.Number,Ratio:{} ratio}=>value with{Ratio=ratio with{Left=Negative(ratio.Left),Average=null}},
        {Kind:OracleKind.Number}=>value with{Sql="(-"+(value.SqlType=="smallint"?Typed(value,"int"):value).Sql+")",SqlType=value.SqlType=="smallint"?"int":value.SqlType,Written=value.SqlType=="smallint"?10:value.Written,Least=null},
        _=>throw Mixed(value)
    };
    private static NotSupportedException Mixed(params ReadOnlySpan<OracleValue> values){
        foreach(var value in values){
            if(value.Kind==OracleKind.Double){return Refuse("浮動小数の計算は、まだ変換できません。");}
            if(value.Kind==OracleKind.Text){return Refuse("文字を数として計算しています。数に直せない文字があるとエラーになる決まりが違うため、変換できません。");}
            if(value.Kind is OracleKind.Timestamp or OracleKind.Zoned){return Refuse("TIMESTAMP の計算は、まだ変換できません。");}
        }
        return Refuse("この種類の値の計算は、変換できません。");
    }
    private OracleValue Arithmetic(string operation,OracleValue left,OracleValue right){
        if(left.Kind==OracleKind.Null||right.Kind==OracleKind.Null){return Null;}
        if(left.Kind==OracleKind.Date||right.Kind==OracleKind.Date){return this.Move(operation,left,right);}
        if(left.Kind!=OracleKind.Number||right.Kind!=OracleKind.Number){throw Mixed(left,right);}
        if(left.Constant is{} first&&right.Constant is{} second&&operation!="/"&&Folded(operation,first,second) is{} folded){return Fixed(folded);}
        if(operation=="/"){return this.Divide(left,right);}
        if(this.procedural&&this.scope is null&&IsBinary(left)&&IsBinary(right)){return Binary(operation,left,right);}
        if(left.Ratio is not null||right.Ratio is not null){return Spread(operation,left,right);}
        var scale=operation=="*"?left.Scale+right.Scale:Math.Max(left.Scale,right.Scale);
        // 決まった数を足すか引くときは、桁が増える所まで正しく数える。
        var whole=operation=="*"?left.Whole+right.Whole:Math.Max(left.Whole,right.Whole)+1;
        if(left.IsUnsized||right.IsUnsized||(left.FromUnsized||right.FromUnsized)&&whole+scale>digits){return this.Rough(operation,left,right);}
        var result=Number("",whole+scale,scale);
        var type=new[]{left.SqlType,right.SqlType,result.SqlType}.MaxBy(Rank)!;
        // 整数どうしは、結果の型で計算する。小数があれば、T-SQL が小数で計算する。
        if(type=="decimal"){
            if(left.SqlType!="decimal"&&right.SqlType!="decimal"){left=Typed(left,type);}
        }else if(Rank(left.SqlType)<Rank(type)&&Rank(right.SqlType)<Rank(type)){left=Typed(left,type);}
        var written=Written(operation,left,right);
        if(written>38){
            // T-SQL は、38桁を超えると小数の桁を減らす。実際の桁まで狭めてから計算する。
            (left,right)=(Typed(left with{SqlType=""},"decimal"),Typed(right with{SqlType=""},"decimal"));
            written=Written(operation,left,right);
        }
        return result with{
            Sql=$"({left.Sql}{operation}{right.Sql})",SqlType=type,Written=type=="decimal"?written:type=="bigint"?19:10,NotNull=left.NotNull&&right.NotNull,FromUnsized=left.FromUnsized||right.FromUnsized,
            Least=scale!=0||left.Least is not{} low?null:operation=="+"&&right.Least is{} other&&Math.Abs(low)<int.MaxValue&&Math.Abs(other)<int.MaxValue?low+other:operation=="-"&&right.Constant is{} less&&Math.Abs(low)<int.MaxValue&&Math.Abs(less)<int.MaxValue?low-(long)less:null
        };

        static int Written(string operation,OracleValue left,OracleValue right)=>operation=="*"?left.Written+right.Written+1:Math.Max(left.Written-left.Scale,right.Written-right.Scale)+Math.Max(left.Scale,right.Scale)+1;
        static decimal? Folded(string operation,decimal left,decimal right){
            if(new[]{left,right}.Any(static number=>Math.Abs(number)>=1_000_000_000m||number.Scale>9)){return null;}
            return operation switch{"+"=>left+right,"-"=>left-right,_=>left*right};
        }
    }
    // 桁を書かない数を持つ型 decimal(38,19) の、整数の桁と小数の桁。bigint と足しても、小数の桁が減らない。
    private const int half=19;
    /// <summary>桁を書かない数との計算。T-SQL が小数の桁を減らさない型にそろえ、C# の decimal でそのまま計算する。</summary>
    private OracleValue Rough(string operation,OracleValue left,OracleValue right){
        this.Notes["NUMBER_CALCULATION"]="桁を書かない NUMBER の計算は、C# の decimal(28桁)で行います。元の DB は約38桁まで計算するので、28桁を超える値では、端の桁が変わるか、エラーになります。";
        var whole=left.Scale==0&&right.Scale==0;
        var notNull=left.NotNull&&right.NotNull;
        if(operation=="*"&&!whole){
            (left,right)=(Halved(left),Halved(right));
            var (places,scale)=(left.Whole+right.Whole,left.Scale+right.Scale);
            if(left.IsUnsized||right.IsUnsized||places+scale>=38||scale>half){throw Refuse("桁を書かない数(NUMBER)を掛けています。途中の小数の桁が減って、答えが変わることがあります。ROUND で桁を決めるか、桁を書いた変数(NUMBER(9,2) など)に入れるか、引数の型を 表.列%TYPE にしてください。");}
            if(left.SqlType!="decimal"&&right.SqlType!="decimal"){left=Typed(left,"decimal");}
            return Unsized(false) with{Sql=$"CAST(({left.Sql}*{right.Sql}) AS decimal(38,19))",NotNull=notNull};
        }
        if(!whole){(left,right)=(Halved(left),Halved(right));}
        // 片方を広い型にすると、結果も広い型になる。
        if(!left.IsUnsized&&!right.IsUnsized){left=Widened(left,whole);}
        return Unsized(whole) with{Sql=$"({left.Sql}{operation}{right.Sql})",NotNull=notNull};
    }
    private static OracleValue Widened(OracleValue value,bool whole)=>value.IsUnsized&&(whole||value.Scale!=0)?value:Unsized(whole) with{Sql=$"CAST({value.Sql} AS decimal(38,{(whole?"0":"19")}))",NotNull=value.NotNull};
    /// <summary>小数のある数との計算で、小数の桁が減らない型にする。</summary>
    private static OracleValue Halved(OracleValue value){
        if(value.IsUnsized){return value.Scale!=0?value:Number($"CAST({value.Sql} AS decimal(19,0))",half,0) with{SqlType="decimal",Written=half,NotNull=value.NotNull,FromUnsized=true};}
        if(value.FromUnsized&&value.Whole>half){return Widened(value,false);}
        if(value.Whole>half||value.Scale>half){throw Refuse("整数か小数が19桁を超える数と、桁を書かない数(NUMBER)を計算しています。CAST で桁を決めてください。");}
        return value.SqlType=="decimal"&&value.Written-value.Scale>half?Typed(value with{SqlType=""},"decimal"):value;
    }
    // PL/SQL の文の中の PLS_INTEGER と、その範囲の整数の定数。
    private static bool IsBinary(OracleValue value)=>value.IsBinary||value is{Constant:{} number,Scale:0}&&Math.Abs(number)<=int.MaxValue;
    /// <summary>PLS_INTEGER の計算。32ビットの範囲を超えると、どちらの DB でもエラーになる。</summary>
    private static OracleValue Binary(string operation,OracleValue left,OracleValue right){
        if(left.Constant is{} first&&right.Constant is{} second){
            var value=operation switch{"+"=>first+second,"-"=>first-second,_=>first*second};
            return value is >=int.MinValue and <=int.MaxValue?Fixed(value):throw Refuse("整数の定数の計算が、2147483647 を超えます。元の DB ではエラーになります。");
        }
        return new($"({Written(left)}{operation}{Written(right)})",OracleKind.Number,"int"){Precision=10,Written=10,IsBinary=true,NotNull=left.NotNull&&right.NotNull,Least=operation=="+"&&left.Least+right.Least is{} least?least:null};

        static string Written(OracleValue value)=>value.Constant is{} number?number<0?"("+number.ToString(CultureInfo.InvariantCulture)+")":number.ToString(CultureInfo.InvariantCulture):value.Sql;
    }
    /// <summary>2と5だけを掛けた数か。この数で割ると、必ず割り切れる。</summary>
    private static decimal? Inverse(decimal? number){
        if(number is not{} value||value==0||Math.Abs(value)>1_000_000_000m||value.Scale>9){return null;}
        var rest=Math.Abs(value);
        while(rest!=decimal.Truncate(rest)){rest*=10;}
        while(rest%2==0){rest/=2;}
        while(rest%5==0){rest/=5;}
        return rest==1?1/value:null;
    }
    private OracleValue Divide(OracleValue left,OracleValue right){
        if(right.Ratio is not null){throw Unrounded();}
        if(right.Constant==0){throw Refuse("0 で割っています。");}
        // 割り切れる整数で割った値は、小数19桁までなら変わらない。
        if(left.IsUnsized&&right is{Constant:not null,Scale:0}&&Inverse(right.Constant) is not null){return this.Rough("/",Widened(left,false),right);}
        if(Inverse(right.Constant) is{} inverse){return left.Constant is{} number&&number.Scale<=9&&Math.Abs(number)<1_000_000_000m?Fixed(number*inverse):this.Arithmetic("*",left,Fixed(inverse));}
        if(left.Ratio is{} ratio){
            // 整数でもう1度割るときは、割る数を先に掛けても、ちょうど半分になる所が変わらない。
            return right.Constant is{} divisor&&divisor==decimal.Truncate(divisor)?left with{Ratio=ratio with{Right=this.Arithmetic("*",ratio.Right,right),Average=null}}:throw Unrounded();
        }
        return new("",OracleKind.Number,"decimal"){NotNull=left.NotNull&&right.NotNull,Ratio=new(left,right,left.Whole+right.Scale)};
    }
    /// <summary>割り算の結果との計算を、割られる数との計算に直す。ちょうど半分の値の丸め方が変わらない形だけを通す。</summary>
    private OracleValue Spread(string operation,OracleValue left,OracleValue right){
        if(left.Ratio is not null&&right.Ratio is not null){throw Unrounded();}
        var (ratio,other)=left.Ratio is not null?(left.Ratio,right):(right.Ratio!,left);
        var value=left.Ratio is not null?left:right;
        if(operation=="*"){
            // 1/3*3 は、元の DB では 0.999… になる。10 の何乗かなど、割り切れる数を掛けるときだけ、先に掛けても同じになる。
            if(Inverse(other.Constant) is null){
                throw ratio.Right.Constant==86400?Refuse("日時の差を、24倍や1440倍しています。元の DB の答えは、計算の誤差で、正しい時間や分とずれることがあり、同じ値を作れません。日数のまま ROUND か TRUNC で丸めてください。"):Unrounded();
            }
            var multiplied=this.Arithmetic("*",ratio.Left,other);
            return value with{Ratio=new(multiplied,ratio.Right,ratio.Whole+other.Whole)};
        }
        var moved=this.Arithmetic("*",other,ratio.Right);
        return value with{NotNull=left.NotNull&&right.NotNull,Ratio=new(left.Ratio is not null?this.Arithmetic(operation,ratio.Left,moved):this.Arithmetic(operation,moved,ratio.Left),ratio.Right,Math.Max(ratio.Whole,other.Whole)+1)};
    }
    /// <summary>小数の桁を決める。割り算は、ここで初めて割る。</summary>
    /// <param name="truncate">四捨五入ではなく、切り捨てる。</param>
    private static OracleValue Round(OracleValue value,int scale,bool truncate){
        if(value.Ratio is not{} ratio){
            if(value.Scale<=scale&&scale>=0){return value;}
            if(value.Constant is{} number&&scale>=0){return Fixed(truncate?decimal.Truncate(number*Power(scale))/Power(scale):decimal.Round(number,scale,MidpointRounding.AwayFromZero));}
            // 桁を書かない数は、持てる桁のまま丸める。
            if(value.IsUnsized&&(scale<0||half+scale>digits)){return value with{Sql=$"ROUND({value.Sql},{Text(scale)}{(truncate?",1":"")})"};}
            var whole=value.IsUnsized?half:Math.Max(value.Whole+(truncate?0:1),1);
            if(scale<0){
                var wide=Typed(Number(value.Sql,whole+value.Scale,value.Scale) with{SqlType="",NotNull=value.NotNull},"decimal");
                var rounded=wide with{Sql=$"ROUND({wide.Sql},{Text(scale)}{(truncate?",1":"")})"};
                return value.Scale==0?Integral(rounded):Integral(rounded with{Precision=whole,Scale=0});
            }
            var fixedType=$"decimal({Text(whole+scale)},{Text(scale)})";
            // T-SQL の CAST は、小数の桁を四捨五入で減らす。
            var result=Number(truncate?$"CAST(ROUND({value.Sql},{Text(scale)},1) AS {fixedType})":$"CAST({value.Sql} AS {fixedType})",whole+scale,scale) with{SqlType="decimal",Written=whole+scale,NotNull=value.NotNull,FromUnsized=value.IsRough};
            return scale==0?Integral(result):result;
        }
        if(scale<0){throw Refuse("割り算の結果を、整数の桁で丸める形は、まだ変換できません。");}
        var (left,right)=(ratio.Left,ratio.Right);
        if(left.IsRough||right.IsRough){
            (left,right)=(Halved(left),Halved(right));
            if(left.SqlType!="decimal"&&right.SqlType!="decimal"){left=Typed(left,"decimal");}
            if(left.Constant is not null){left=Typed(left with{SqlType=""},"decimal");}
            if(right.Constant is not null){right=Typed(right with{SqlType=""},"decimal");}
            // 途中の桁は切り捨てるので、丸める桁より多く残れば、丸めた答えは変わらない。
            var averaged=ratio.Average is not null&&ratio.AverageScale>scale;
            if(!averaged&&Kept(left,right)<=scale){left=Widened(left,false);}
            if(!averaged&&Kept(left,right)<=scale){throw Refuse($"桁を書かない数(NUMBER)の割り算は、小数 {Text(Math.Max(Kept(left,right)-1,0))} 桁までに丸める形だけを変換できます。");}
            var divided=$"ROUND({(averaged?ratio.Average:$"{left.Sql}/{right.Sql}")},{Text(scale)}{(truncate?",1":"")})";
            if(half+scale>digits){return Unsized(false) with{Sql=$"CAST({divided} AS decimal(38,19))",NotNull=value.NotNull};}
            var fixedResult=Number($"CAST({divided} AS decimal({Text(half+scale)},{Text(scale)}))",half+scale,scale) with{SqlType="decimal",Written=half+scale,NotNull=value.NotNull,FromUnsized=true};
            return fixedResult;
        }
        // C# の割り算は28桁である。ちょうど半分でない値が、半分に丸められない桁までにする。
        // 半分との差は、整数にした割る数の2倍分の1より小さくならない。商の誤差は、上から28桁目と、小数の28桁目の、大きい方までである。
        if(left.Precision+Math.Max(scale+right.Scale-left.Scale,0)>27||right.Precision+Math.Max(scale,left.Scale-right.Scale)>27){throw Refuse("割り算の結果の桁が多すぎて、丸めた値が元の DB と同じになるかを確かめられません。割る前に CAST で桁を減らしてください。");}
        string quotient;
        if(ratio.Average is not null&&ratio.AverageScale>scale){quotient=ratio.Average;}
        else{
            if(Kept(left,right)<=scale){(left,right)=(Typed(left with{SqlType=""},"decimal"),Typed(right with{SqlType=""},"decimal"));}
            // 書かれた小数の桁は、T-SQL では書いた文字の数になる。上で数えた桁にそろえる。
            if(left is{Constant:not null,Scale:>0}){left=Typed(left with{SqlType=""},"decimal");}
            if(right is{Constant:not null,Scale:>0}){right=Typed(right with{SqlType=""},"decimal");}
            if(left.SqlType!="decimal"&&right.SqlType!="decimal"){left=Typed(left,"decimal");}
            if(Kept(left,right)<=scale){
                left=left with{Sql=$"CAST({left.Sql} AS decimal({Text(left.Whole+scale)},{Text(scale)}))",Precision=left.Whole+scale,Scale=scale,Written=left.Whole+scale};
                if(Kept(left,right)<=scale){throw Refuse("割り算の結果の桁が多すぎます。割る前に CAST で桁を減らしてください。");}
            }
            quotient=$"{left.Sql}/{right.Sql}";
        }
        var places=ratio.Whole+1+scale;
        var made=Number($"CAST(ROUND({quotient},{Text(scale)}{(truncate?",1":"")}) AS decimal({Text(places)},{Text(scale)}))",places,scale) with{SqlType="decimal",Written=places,NotNull=value.NotNull};
        return scale==0?Integral(made):made;

        // T-SQL の割り算の、結果の小数の桁。ここより下は切り捨てる。
        static int Kept(OracleValue left,OracleValue right){
            var scale=Math.Max(6,left.Scale+right.Written+1);
            var whole=left.Written-left.Scale+right.Scale;
            return whole+scale>38?Math.Min(scale,whole<32?38-whole:6):scale;
        }
        static decimal Power(int count){
            var result=1m;
            for(var index=0;index<count;index++){result*=10;}
            return result;
        }
    }
    /// <summary>小数の無い decimal を、桁に合う整数の型にする。</summary>
    private static OracleValue Integral(OracleValue value)=>Number("",value.Precision,0) is{SqlType:not "decimal"} fits&&value.SqlType=="decimal"?fits with{Sql=$"CAST({value.Sql} AS {fits.SqlType})",NotNull=value.NotNull,Least=value.Least,FromUnsized=value.FromUnsized}:value;

    // ---- 選ぶ式 ----
    private OracleValue Case(OracleCase choice){
        var input=choice.Input is null?null:this.Value(choice.Input);
        var conditions=choice.Branches.Select(branch=>input is null?this.Condition(branch.When):this.Compare("=",input,this.Value(branch.When)).Sql).ToArray();
        return this.Choose(conditions,[..choice.Branches.Select(branch=>this.Value(branch.Then)),choice.Else is null?Null:this.Value(choice.Else)]);
    }
    /// <summary>条件に合う値を選ぶ。values の最後は、どれにも合わないときの値。</summary>
    private OracleValue Choose(string[] conditions,OracleValue[] values){
        var shape=Unified(values);
        if(shape.Kind==OracleKind.Null){return Null;}
        return shape with{Sql="CASE"+string.Concat(conditions.Select((condition,index)=>$" WHEN {condition} THEN {Typeless(values[index],shape)}"))+(values[^1].Kind==OracleKind.Null?"":" ELSE "+values[^1].Sql)+" END",NotNull=values.All(static value=>value.NotNull)};

        static string Typeless(OracleValue value,OracleValue shape)=>value.Kind==OracleKind.Null?"NULL":value.Sql;
    }
    private static OracleValue Coalesce(OracleValue[] values){
        var shape=Unified(values);
        OracleValue[] present=[..values.Where(static value=>value.Kind!=OracleKind.Null)];
        return present.Length==0?Null:present.Length==1?present[0]:shape with{Sql="COALESCE("+string.Join(",",present.Select(static value=>value.Sql))+")",NotNull=present.Any(static value=>value.NotNull)};
    }
    /// <summary>選ばれうる値を全部持てる、1つの型。</summary>
    private static OracleValue Unified(IEnumerable<OracleValue> values){
        OracleValue[] present=[..values.Where(static value=>value.Kind!=OracleKind.Null).Select(Whole)];
        if(present.Length==0){return Null;}
        if(present.All(static value=>value.Kind==OracleKind.Number)){
            if(present.Any(static value=>value.IsUnsized)){
                var unsized=Unsized(present.All(static value=>value.Scale==0));
                return present.All(value=>value.IsUnsized||value.Whole<=unsized.Whole&&value.Scale<=unsized.Scale)?unsized:throw Refuse("桁の多い数と、桁を書かない数を、1つの値に混ぜています。CAST で桁を決めてください。");
            }
            var scale=present.Max(static value=>value.Scale);
            var result=Number("",present.Max(static value=>value.Whole)+scale,scale);
            var type=present.Select(static value=>value.SqlType).Append(scale==0?"int":"decimal").MaxBy(Rank)!;
            return result with{FromUnsized=present.Any(static value=>value.FromUnsized),SqlType=type,Written=type=="decimal"?Math.Min(38,present.Max(static value=>value.Written-value.Scale)+scale):type=="bigint"?19:10,Least=present.All(static value=>value.Least is not null)?present.Min(static value=>value.Least):null};
        }
        if(present.All(static value=>value.Kind is OracleKind.Date or OracleKind.Timestamp)){
            return new("",present.Any(static value=>value.Kind==OracleKind.Timestamp)?OracleKind.Timestamp:OracleKind.Date,"datetime2"){Scale=present.Max(static value=>value.Scale),WholeDay=present.All(static value=>value.WholeDay)};
        }
        if(present.All(static value=>value.Kind==OracleKind.Boolean)){return new("",OracleKind.Boolean,"bit");}
        if(present.Length==1){return present[0] with{Sql="",Word=null,Constant=null,Open=null};}
        if(present.All(static value=>value.Kind==OracleKind.Text)){
            if(present.Any(static value=>value.Padded)){
                return present.All(value=>value.Padded&&value.Length==present[0].Length&&value.National==present[0].National)?present[0] with{Sql="",Open=null}:throw Refuse("CHAR の列を、長さの違う文字と混ぜています。元の DB と、埋めた空白の数が違うことがあります。RTRIM で空白を消してください。");
            }
            return new("",OracleKind.Text,"nvarchar"){
                Length=present.Any(static value=>value.Length is null)?null:present.Max(static value=>value.Length),National=present.All(static value=>value.National),IsWide=present.Any(static value=>value.IsWide),Trimmed=present.All(static value=>value.Trimmed),
                // CHAR どうしは、同じ長さのときだけ CHAR になる。
                IsChar=present.All(static value=>value.IsChar==true)?present.All(value=>value.Length==present[0].Length)&&present.All(static value=>!value.IsWide)?true:null:present.Any(static value=>value.IsChar is null)?null:false
            };
        }
        throw Refuse(present.Any(static value=>value.Kind is OracleKind.Double or OracleKind.Bytes or OracleKind.Zoned)?"浮動小数、バイト列、時間帯のある日時を、ほかの値と一緒に選ぶ形は、まだ変換できません。":"種類の違う値を、1つの列に混ぜています。TO_CHAR などで種類をそろえてください。");
    }

    // ---- 文字 ----
    private void NoteWide(OracleValue value){
        if(value.IsWide){this.Notes["TEXT_LENGTH"]="文字の数や位置を、元の DB は絵文字などを1と数え、取り込んだ後は2と数えます。ほかの文字だけなら同じです。";}
    }
    /// <summary>つないだり切ったりできる文字にする。</summary>
    private OracleValue AsText(OracleValue value)=>value switch{
        {Kind:OracleKind.Text,Padded:false} or{Kind:OracleKind.Null}=>value,
        {Kind:OracleKind.Text}=>throw Refuse("CHAR の列の文字を計算しています。元の DB と、埋めた空白の数が違うことがあります。先に RTRIM で空白を消してください。"),
        {Kind:OracleKind.Number,Ratio:null,Scale:0,Constant:{} number}=>Words(number.ToString(CultureInfo.InvariantCulture)) with{IsChar=false},
        {Kind:OracleKind.Number,Ratio:null,Scale:0}=>new($"CAST({value.Sql} AS nvarchar({Text(value.Precision+1)}))",OracleKind.Text,"nvarchar"){Length=value.Precision+1,NotNull=value.NotNull},
        {Kind:OracleKind.Number,Ratio:null}=>throw Refuse("小数を文字に直すと、書き方(0.5 と .5 など)が違います。"),
        {Kind:OracleKind.Number}=>throw Unrounded(),
        {Kind:OracleKind.Date or OracleKind.Timestamp or OracleKind.Zoned}=>throw Refuse("日付を文字に直す書き方が、つないだ人の設定で変わります。TO_CHAR に書き方を渡してください。"),
        _=>throw Refuse("この種類の値は、文字に直せません。")
    };
    private OracleValue Concat(OracleValue left,OracleValue right){
        (left,right)=(this.AsText(left),this.AsText(right));
        if(left.Kind==OracleKind.Null){return right;}
        if(right.Kind==OracleKind.Null){return left;}
        if(left.Word is{} first&&right.Word is{} second){return Words(first+second) with{IsChar=left.IsChar==true&&right.IsChar==true};}
        var filled=left.NotNull||right.NotNull;
        var sql=Opened(left)+"+"+Opened(right);
        return new(filled?"("+sql+")":$"NULLIF({sql},N'')",OracleKind.Text,"nvarchar"){
            Length=left.Length+right.Length is <=4000 and var length?length:null,NotNull=filled,Open=filled?null:"("+sql+")",National=left.National||right.National,IsWide=left.IsWide||right.IsWide,
            IsChar=left.IsChar==false||right.IsChar==false?false:null
        };
    }
    private static string Opened(OracleValue value)=>value.NotNull?value.Sql:value.Open??$"COALESCE({value.Sql},N'')";
    /// <summary>空になりうる文字の式を、空なら NULL になる値にする。</summary>
    private static OracleValue Emptied(string sql,OracleValue source,int? length)=>source with{Sql=$"NULLIF({sql},N'')",NotNull=false,Open=source.NotNull?sql:$"COALESCE({sql},N'')",Length=length,Word=null,IsChar=false,Trimmed=false,Padded=false,SqlType="nvarchar"};
}
