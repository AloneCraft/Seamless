using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.SqlServer;

namespace Seamless.Database.MySql;

internal enum MySqlKind{Null,Integer,Decimal,Double,Text,Date,DateTime,Time,Timestamp,Bytes}

/// <summary>訳した式。SqlType・Precision・Scale は T-SQL の側の型、残りは MySQL の側の決まり。</summary>
internal sealed record MySqlValue(string Sql,MySqlKind Kind,string SqlType){
    internal int Precision{get;init;}
    /// <summary>小数の桁。日付と時刻では、秒の小数の桁。</summary>
    internal int Scale{get;init;}
    /// <summary>MySQL が結果に出すときの、小数の桁。割り算の途中の値は、これより多くの桁を持つ。</summary>
    internal int? Shown{get;init;}
    /// <summary>途中の桁が MySQL と違うか、実行の仕方で変わる値。結果に出すか、丸めるときだけ使える。</summary>
    internal bool OnlyShown{get;init;}
    /// <summary>行によって、小数の桁が違う値。文字にすると、桁の数が決まらない。</summary>
    internal bool Loose{get;init;}
    internal bool Unsigned{get;init;}
    /// <summary>bit の列の値のままか。文字と混ぜると、MySQL は数字でなく、1バイトの 0x00 か 0x01 にする。</summary>
    internal bool IsBits{get=>field||this.SqlType=="bit";init;}
    /// <summary>真偽の式。値として使うときは、1、0、NULL にする。</summary>
    internal bool IsCondition{get;init;}
    /// <summary>「不明」にならない真偽の式。</summary>
    internal bool IsKnown{get;init;}
    /// <summary>文字の数。null は決まっていない。</summary>
    internal int? Length{get;init;}
    internal string? Collation{get;init;}
    /// <summary>照合順序の弱さ。小さい方が、比べ方を決める。</summary>
    internal int Weakness{get;init;}=5;
    /// <summary>T-SQL で COLLATE を書かないときの照合順序。相手に従うなら null。</summary>
    internal string? Label{get;init;}
    /// <summary>絵文字など、UTF-16 で2つ分の文字が入りうるか。</summary>
    internal bool IsWide{get;init;}
    /// <summary>書かれた値そのもの。</summary>
    internal MySqlLiteral? Literal{get;init;}
    internal bool IsNumber=>this.Kind is MySqlKind.Integer or MySqlKind.Decimal or MySqlKind.Double;
    internal bool IsExact=>this.Kind is MySqlKind.Integer or MySqlKind.Decimal;
    internal string TypeText=>this.SqlType switch{
        "decimal"=>string.Create(CultureInfo.InvariantCulture,$"decimal({this.Precision},{this.Scale})"),
        "nvarchar"=>this.Length is <=4000 and >0?string.Create(CultureInfo.InvariantCulture,$"nvarchar({this.Length})"):"nvarchar(max)",
        "datetime2" or "time" or "datetimeoffset"=>string.Create(CultureInfo.InvariantCulture,$"{this.SqlType}({this.Scale})"),
        _=>this.SqlType
    };
}
/// <summary>読める表やビュー。</summary>
/// <param name="PrimaryKey">主キーの列。無ければ空。</param>
/// <param name="Unstable">元の列の途中の桁が、実行の仕方で変わるビューの列。</param>
internal sealed record MySqlRelation(string Name,IReadOnlyList<(string Name,MySqlColumnType Type)> Columns,string[] PrimaryKey,IReadOnlySet<string> Unstable){
    internal bool IsView{get;init;}
    /// <summary>番号を自動で付ける列。</summary>
    internal string? Identity{get;init;}
    /// <summary>値を省くと、元の DB と違う値になる列。</summary>
    internal IReadOnlySet<string> Unfilled{get;init;}=global::System.Collections.Frozen.FrozenSet<string>.Empty;
    /// <summary>行を書き換えると、元の DB が今の時刻に変える列。</summary>
    internal IReadOnlySet<string> Touched{get;init;}=global::System.Collections.Frozen.FrozenSet<string>.Empty;
    /// <summary>値を式から求める列。</summary>
    internal IReadOnlySet<string> Computed{get;init;}=global::System.Collections.Frozen.FrozenSet<string>.Empty;
    /// <summary>この表を参照する、ほかの表と、参照される列。</summary>
    internal IReadOnlyList<(string Table,string[] Columns)> Incoming{get;init;}=[];
    /// <summary>手続きの中だけの表の、T-SQL での書き方。</summary>
    internal string? Work{get;init;}
    /// <summary>T-SQL での書き方。</summary>
    internal string Text=>this.Work??"[dbo]."+MySqlReader.Quote(this.Name);
}
internal sealed record MySqlParameter(string? Name,string Mode,MySqlColumnType Type);
/// <summary>作った関数か手続きの、引数と戻り値。</summary>
internal sealed record MySqlSignature(string Name,bool IsFunction,MySqlParameter[] Parameters,MySqlColumnType? Returns){
    /// <summary>表かビューを読むか。読む関数を呼び出す関数も含む。</summary>
    internal bool Reads{get;init;}
    /// <summary>書き出しが最後に足した引数で、戻り値を返すか。その引数は Parameters に入れない。</summary>
    internal bool ReturnsStatus{get;init;}
}
/// <summary>訳すときに見る、DB の全体。</summary>
internal sealed record MySqlContext(string Database,string Version,string Collation,int DivisionDigits,Func<string,MySqlRelation?> Relation,Func<string,MySqlSignature?> Routine){
    /// <summary>補助の関数が、Seamless の書いた物と同じか。</summary>
    internal Func<string,bool> Support{get;init;}=static _=>false;
}

/// <summary>
/// MySQL の式と問い合わせを、同じ値になる T-SQL へ直す。直した T-SQL は、SQL Server から取り込むときと同じ部品が C# へ訳す。
/// 同じ値にできない形は、理由を付けて <see cref="NotSupportedException"/> にする。
/// </summary>
internal sealed partial class MySqlReader(MySqlContext context,string connectionCollation){
    private const string binary="Latin1_General_BIN2";
    /// <summary>訳せても、元の DB と違う所。</summary>
    internal SortedDictionary<string,string> Notes{get;}=new(StringComparer.Ordinal);
    // エラーになる計算が、NULL ではなくエラーになる文の中か。
    private bool fails;
    // CHECK の条件か。取り込んだ後の制約は、IN、CAST、NOT( ) を書けないので、同じ意味の比較の並びにする。
    private bool checking;
    // ビューの中か。
    private bool viewing;
    /// <summary>表かビューを読んだか。</summary>
    internal bool Reads{get;private set;}
    private Scope? scope;
    // UPDATE の、もう代入した列。
    private HashSet<string>? changed;
    private static NotSupportedException Refuse(string reason)=>new(reason);
    private static string Text(int value)=>value.ToString(CultureInfo.InvariantCulture);
    internal static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
    private static string Literal(string text)=>"N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
    private void NoteWide(params ReadOnlySpan<MySqlValue> values){
        foreach(var value in values){
            if(value.IsWide){this.Notes["TEXT_LENGTH"]="文字の数や位置を、元の DB は絵文字などを1と数え、取り込んだ後は2と数えます。ほかの文字だけなら同じです。";}
        }
    }

    // ---- 型 ----
    /// <summary>列や変数の型から、値の形を作る。</summary>
    internal static MySqlValue Shape(MySqlColumnType type){
        // 合計などの列は、C# の decimal に入る桁までにする。入らない値は、黙って変わらずにエラーになる。
        if(type.Name=="decimal"&&type.Precision>28){type=type with{Precision=28,Scale=type.Scale>28?throw Refuse("小数の桁が多すぎます。"):type.Scale};}
        if(MySqlTypes.Map(type,true,out var reason,out _) is not{} mapped){throw Refuse($"型 {type.Declared}: {reason}");}
        var name=mapped.SqlTypeName!;
        var unsigned=type.Declared.Contains(" unsigned",StringComparison.Ordinal);
        return type.Name switch{
            "bit"=>new("",MySqlKind.Integer,"bit"){Precision=1,Unsigned=true},
            "year"=>new("",MySqlKind.Integer,name){Precision=5,Unsigned=true},
            "tinyint" or "smallint" or "mediumint" or "int" or "bigint"=>new("",MySqlKind.Integer,name){Precision=name switch{"tinyint"=>3,"smallint"=>5,"int"=>10,"bigint"=>19,_=>20},Unsigned=unsigned},
            "decimal"=>new("",MySqlKind.Decimal,name){Precision=type.Precision!.Value,Scale=type.Scale??0,Unsigned=unsigned},
            "float" or "double"=>new("",MySqlKind.Double,name),
            "date"=>new("",MySqlKind.Date,name),
            "datetime"=>new("",MySqlKind.DateTime,name){Scale=type.Digits??0},
            "time"=>new("",MySqlKind.Time,name){Scale=type.Digits??0},
            "timestamp"=>new("",MySqlKind.Timestamp,name){Scale=type.Digits??0},
            "char" or "varchar" or "tinytext" or "text" or "mediumtext" or "longtext"=>new("",MySqlKind.Text,"nvarchar"){
                Length=type.Name is "text" or "mediumtext" or "longtext"?null:(int)type.Length!.Value,Collation=type.Collation,Weakness=2,Label=MySqlTypes.Collation(type.Collation!),
                IsWide=type.Collation!.StartsWith("utf8mb4",StringComparison.Ordinal)||type.Collation.StartsWith("utf16",StringComparison.Ordinal)||type.Collation.StartsWith("utf32",StringComparison.Ordinal)
            },
            _=>new("",MySqlKind.Bytes,name)
        };
    }

    // ---- 名前の見える範囲 ----
    private sealed class Row(string alias,MySqlRelation? table){
        internal string Alias=>alias;
        internal MySqlRelation? Table=>table;
        internal List<(string Name,MySqlValue Value)> Columns{get;}=[];
    }
    private sealed class Scope(Scope? outer){
        internal Scope? Outer=>outer;
        internal List<Row> Rows{get;}=[];
        internal Dictionary<string,MySqlValue> Merged{get;}=new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string,MySqlOutput> Tables{get;}=new(StringComparer.OrdinalIgnoreCase);
        /// <summary>同じ値になる列の組。左の列が決まれば、右の列も決まる。</summary>
        internal List<((Row Row,string Column) Known,(Row Row,string Column) Follows)> Equal{get;}=[];
        internal HashSet<string>? Keys{get;set;}
        /// <summary>まとめるキーの RTRIM(列) と、同じまとまりになる、後ろの空白を区別しない照合順序の列。</summary>
        internal Dictionary<string,string> Padded{get;}=[];
        /// <summary>集計の外で使った列。</summary>
        internal List<(Row Row,string Column,string Sql)> Uses{get;}=[];
        internal Dictionary<string,MySqlExpression> Aliases{get;}=new(StringComparer.OrdinalIgnoreCase);
        internal bool SeesAliases{get;set;}
        internal int Aggregates{get;set;}
        /// <summary>集計があるか。</summary>
        internal bool Aggregated{get;set;}
        /// <summary>WINDOW 句の、名前の付いた窓。</summary>
        internal IReadOnlyList<(string Name,MySqlWindow Window)> Windows{get;set;}=[];
    }
    /// <summary>手続きや関数の変数。名前は大文字と小文字を区別しない。</summary>
    private Dictionary<string,MySqlValue> variables=new(StringComparer.OrdinalIgnoreCase);
    private MySqlValue Resolve(MySqlName name){
        var column=name.Parts[^1];
        if(name.Parts.Length==1&&this.variables.TryGetValue(column,out var variable)){return variable;}
        if(name.Parts.Length==1&&this.numbers.ContainsKey(column)){throw UnknownCounter(column);}
        if(name.Parts.Length==3&&!name.Parts[0].Equals(context.Database,StringComparison.OrdinalIgnoreCase)){throw Refuse($"別の DB の {string.Join(".",name.Parts)} を読みます。");}
        for(var at=this.scope;at is not null;at=at.Outer){
            var rows=name.Parts.Length==1?at.Rows:at.Rows.Where(row=>row.Alias.Equals(name.Parts[^2],StringComparison.OrdinalIgnoreCase)).ToList();
            if(name.Parts.Length==1&&at.SeesAliases&&at.Aliases.TryGetValue(column,out var expression)){
                // 別名と同じ名前の列があるときは、どちらを指すかを決められる場合だけ通す。
                at.SeesAliases=false;
                try{
                    var value=this.Translate(expression);
                    if(rows.Any(row=>row.Columns.Any(item=>item.Name.Equals(column,StringComparison.OrdinalIgnoreCase)))&&this.Translate(name).Sql!=value.Sql){throw Refuse($"名前 {column} が、別名と列のどちらを指すか決められません。");}
                    return value;
                }finally{at.SeesAliases=true;}
            }
            if(name.Parts.Length==1&&at.Merged.TryGetValue(column,out var merged)){return merged;}
            var found=rows.SelectMany(row=>row.Columns.Where(item=>item.Name.Equals(column,StringComparison.OrdinalIgnoreCase)).Select(item=>(row,item))).Take(2).ToArray();
            if(found.Length>1){throw Refuse($"列 {column} が、どの表の物か決まりません。");}
            if(found is [var only]){
                if(this.changed?.Contains(only.item.Name)==true&&only.row.Table is null&&at.Outer is null){throw Refuse($"UPDATE の後ろの代入が、前の代入で変わった列 {only.item.Name} を読みます。元の DB は変わった後の値を、SQL Server は変わる前の値を読みます。");}
                if(at.Keys is not null&&at.Aggregates==0){at.Uses.Add((only.row,only.item.Name,only.item.Value.Sql));}
                return only.item.Value;
            }
            if(rows.Count!=0&&name.Parts.Length>1){break;}
        }
        throw Refuse($"列 {string.Join(".",name.Parts)} が見つかりません。");
    }

    // ---- 式 ----
    /// <summary>式だけを訳す。列は、渡した名前と型の物だけが見える。</summary>
    internal string Check(MySqlExpression expression,IReadOnlyList<(string Name,MySqlColumnType Type)> columns){
        this.checking=true;
        this.scope=new(null);
        var row=new Row("",null);
        row.Columns.AddRange(columns.Select(static column=>(column.Name,Shape(column.Type) with{Sql=Quote(column.Name)})));
        this.scope.Rows.Add(row);
        // 決まった日付は、比べる列と同じ型にそろえてあるので、文字のままで同じ値になる。
        return Moment().Replace(this.Condition(expression),"'$1'");
    }
    [global::System.Text.RegularExpressions.GeneratedRegex(@"CAST\('(\d{4}-\d\d-\d\d(?:T[\d:.]+)?|\d\d:[\d:.]+)' AS (?:date|(?:datetime2|time)\(\d\))\)")]private static partial global::System.Text.RegularExpressions.Regex Moment();
    private string Condition(MySqlExpression expression)=>AsCondition(this.Translate(expression)).Sql;
    private MySqlValue Translate(MySqlExpression expression){
        var at=this.scope;
        var uses=at?.Uses.Count??0;
        var divided=this.divided;
        this.divided=false;
        var value=this.Expression(expression);
        // MySQL は、OVER の無い部分を先に計算して、結果に出す桁に丸めた表へ置く。
        if(this.divided&&IsWindowed(value)){throw Refuse("OVER のある式の中に、割り算があります。元の DB は、割り算の結果を途中で丸めてから使います。たとえば a/b*RANK() OVER (…) では、a/b を小数の4桁に丸めてから掛けます。ROUND(a/b,4) のように、桁を決めてください。");}
        this.divided=divided||this.divided&&value.Shown is not null;
        // GROUP BY に書いた式そのものなら、中の列は、まとめた後の値である。
        if(at?.Keys?.Contains(value.Sql)==true){at.Uses.RemoveRange(uses,at.Uses.Count-uses);}
        return value;
    }
    private MySqlValue Number(MySqlExpression expression)=>AsNumber(this.Translate(expression));
    private MySqlValue Expression(MySqlExpression expression)=>expression switch{
        MySqlLiteral literal=>this.LiteralOf(literal),
        MySqlName name=>this.Resolve(name),
        MySqlUnary{Operator:"NOT"} not=>Negated(AsCondition(this.Translate(not.Operand))),
        MySqlUnary{Operator:"-"} minus=>Negative(this.Number(minus.Operand)),
        MySqlUnary=>throw Refuse("ビットの反転(~)は、符号の無い64ビットの数になるため、変換できません。"),
        MySqlBinary{Operator:"AND" or "OR" or "XOR"} logical=>this.Logical(logical),
        // 真偽の式が 0 でないこと。目録のビューでは、条件にした CASE がこの形になる。
        MySqlBinary{Operator:"<>",Left:MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:"0"},Right:var tested} when this.Translate(tested) is{IsCondition:true} condition=>condition,
        MySqlBinary{Operator:"=" or "<=>" or "<>" or "<" or "<=" or ">" or ">="} comparison=>this.Compare(comparison.Operator,this.Translate(comparison.Left),this.Translate(comparison.Right),IsTrimmed(comparison.Left)&&IsTrimmed(comparison.Right)),
        MySqlBinary binary=>this.Fraction(binary)??this.Arithmetic(binary.Operator,this.Number(binary.Left),this.Number(binary.Right)),
        MySqlIs test=>this.Test(test),
        MySqlBetween between=>this.Between(between),
        MySqlInList list=>this.InList(list),
        MySqlInQuery or MySqlExists or MySqlScalarQuery when this.repeats=>throw ReadsInLoop(),
        MySqlInQuery query=>this.InQuery(query),
        MySqlLike like=>this.Split(like)??this.Like(like),
        MySqlExists exists=>new("EXISTS("+this.Query(exists.Query,null).Sql+")",MySqlKind.Integer,""){IsCondition=true,IsKnown=true},
        MySqlScalarQuery query=>this.Scalar(query),
        MySqlCase choice=>this.Divided(choice)??this.Case(choice),
        MySqlCast cast=>this.Utf16(cast)??this.Cast(this.Translate(cast.Operand),cast.Type),
        MySqlCollate collate=>this.Collate(this.AsText(this.Translate(collate.Operand)),collate.Collation),
        MySqlDateMove move=>this.Move(move),
        MySqlCall call=>this.Utf16(call)??this.Fixed(call)??this.Call(call),
        MySqlOver over=>this.Over(over),
        _=>throw Refuse("この式は読めません。")
    };
    private MySqlValue LiteralOf(MySqlLiteral literal){
        switch(literal.Kind){
            case MySqlLiteralKind.Null:return new("NULL",MySqlKind.Null,"");
            case MySqlLiteralKind.True or MySqlLiteralKind.False:return Whole(literal.Kind==MySqlLiteralKind.True?"1":"0");
            case MySqlLiteralKind.Integer:return Whole(literal.Text);
            case MySqlLiteralKind.Decimal:{
                var digits=literal.Text.TrimStart('0');
                var scale=literal.Text.Length-1-literal.Text.IndexOf('.',StringComparison.Ordinal);
                if(scale==0){return Whole(literal.Text[..^1]);}
                var text=digits.StartsWith('.')?"0"+digits:digits;
                return new(text,MySqlKind.Decimal,"decimal"){Precision=Math.Max(scale,digits.Length-1),Scale=scale,Literal=literal};
            }
            case MySqlLiteralKind.Double:return new(literal.Text,MySqlKind.Double,"float"){Literal=literal};
            case MySqlLiteralKind.Text:return new(Literal(literal.Text),MySqlKind.Text,"nvarchar"){Length=Math.Max(1,literal.Text.Length),Collation=connectionCollation,Weakness=4,IsWide=literal.Text.Any(char.IsSurrogate),Literal=literal};
            case MySqlLiteralKind.Hex or MySqlLiteralKind.Bits:return new("0x"+literal.Text,MySqlKind.Bytes,"varbinary"){Literal=literal};
            case MySqlLiteralKind.Date:return Temporal(literal.Text,MySqlKind.Date)??throw Refuse($"日付 '{literal.Text}' を読めません。");
            case MySqlLiteralKind.Timestamp:return Temporal(literal.Text,MySqlKind.DateTime)??throw Refuse($"日時 '{literal.Text}' を読めません。");
            default:return Temporal(literal.Text,MySqlKind.Time)??throw Refuse($"時刻 '{literal.Text}' を読めません。");
        }

        MySqlValue Whole(string text){
            text=text.TrimStart('0');
            if(text.Length==0){text="0";}
            return int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out _)?new(text,MySqlKind.Integer,"int"){Precision=10,Literal=literal}
                :long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out _)?new("CAST("+text+" AS bigint)",MySqlKind.Integer,"bigint"){Precision=19,Literal=literal}
                :throw Refuse($"数 {text} は大きすぎます。");
        }
    }
    [GeneratedRegex(@"\A\s*(\d{4})-(\d{1,2})-(\d{1,2})(?:[ T](\d{1,2}):(\d{1,2})(?::(\d{1,2})(?:\.(\d{1,6}))?)?)?\s*\z",RegexOptions.CultureInvariant)]private static partial Regex Moments();
    [GeneratedRegex(@"\A(\d{1,2}):(\d{1,2}):(\d{1,2})(?:\.(\d{1,6}))?\z",RegexOptions.CultureInvariant)]private static partial Regex Clocks();
    /// <summary>書かれた日付や時刻。はっきり1通りに読める形だけを通す。</summary>
    private static MySqlValue? Temporal(string text,MySqlKind kind){
        if(kind==MySqlKind.Time){
            var clock=Clocks().Match(text);
            var time=clock.Success?$"{clock.Groups[1].Value.PadLeft(2,'0')}:{clock.Groups[2].Value.PadLeft(2,'0')}:{clock.Groups[3].Value.PadLeft(2,'0')}":"";
            return TimeOnly.TryParseExact(time,"HH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out _)?Made("time",time,clock.Groups[4].Value,MySqlKind.Time):null;
        }
        var match=Moments().Match(text);
        if(!match.Success){return null;}
        var parts=match.Groups.Cast<Group>().Skip(1).Select(static group=>group.Success?group.Value:"0").ToArray();
        var numbers=parts.Take(6).Select(static part=>int.Parse(part,NumberStyles.None,CultureInfo.InvariantCulture)).ToArray();
        if(numbers[0] is 0||numbers[1] is 0 or >12||numbers[2]<1||numbers[2]>DateTime.DaysInMonth(numbers[0],numbers[1])||numbers[3]>23||numbers[4]>59||numbers[5]>59){return null;}
        var date=string.Create(CultureInfo.InvariantCulture,$"{numbers[0]:0000}-{numbers[1]:00}-{numbers[2]:00}");
        if(kind==MySqlKind.Date){return match.Groups[4].Success?null:new("CAST('"+date+"' AS date)",MySqlKind.Date,"date");}
        return Made("datetime2",date+string.Create(CultureInfo.InvariantCulture,$"T{numbers[3]:00}:{numbers[4]:00}:{numbers[5]:00}"),match.Groups[7].Value,MySqlKind.DateTime);

        static MySqlValue Made(string type,string body,string fraction,MySqlKind kind)=>
            new($"CAST('{body}{(fraction.Length==0?"":"."+fraction)}' AS {type}({Text(fraction.Length)}))",kind,type){Scale=fraction.Length};
    }

    // ---- 真偽と数の行き来 ----
    private static MySqlValue Truth(string sql,bool known=false)=>new(sql,MySqlKind.Integer,""){IsCondition=true,IsKnown=known};
    private static MySqlValue Flag(string condition)=>Truth("CASE WHEN "+condition+" THEN 1 ELSE 0 END=1",true);
    private static MySqlValue AsCondition(MySqlValue value)=>value switch{
        {IsCondition:true}=>value,
        {Kind:MySqlKind.Null}=>Truth("1=NULL"),
        {Kind:MySqlKind.Bytes,Literal:not null}=>AsCondition(HexNumber(value)),
        {IsNumber:true,OnlyShown:false}=>Truth("("+value.Sql+")<>0"),
        {IsNumber:true}=>throw Rounded(),
        _=>throw Refuse("文字や日付を、そのまま条件に使う形は変換できません。")
    };
    private static MySqlValue AsNumber(MySqlValue value)=>!value.IsCondition?value
        :new(value.IsKnown?"CASE WHEN "+value.Sql+" THEN 1 ELSE 0 END":$"CASE WHEN {value.Sql} THEN 1 WHEN NOT({value.Sql}) THEN 0 END",MySqlKind.Integer,"int"){Precision=10};
    private static NotSupportedException Rounded()=>Refuse("割り算の結果を、さらに計算や比較に使っています。途中の小数の桁が、実行の仕方で変わるか、C# の桁に入りません。先に ROUND か CAST で桁を決めてください。");
    private static MySqlValue Negated(MySqlValue value)=>Truth("NOT("+value.Sql+")",value.IsKnown);
    private MySqlValue Logical(MySqlBinary binary){
        var (left,right)=(AsCondition(this.Translate(binary.Left)),AsCondition(this.Translate(binary.Right)));
        var known=left.IsKnown&&right.IsKnown;
        return binary.Operator=="XOR"?Truth($"(({left.Sql}) AND NOT({right.Sql}) OR NOT({left.Sql}) AND ({right.Sql}))",known):Truth($"(({left.Sql}) {binary.Operator} ({right.Sql}))",known);
    }
    private MySqlValue Test(MySqlIs test){
        var value=this.Translate(test.Operand);
        if(test.What is "TRUE" or "FALSE"){
            var condition=AsCondition(value).Sql;
            var result=Flag(test.What=="TRUE"?condition:"NOT("+condition+")");
            return test.Not?Negated(result):result;
        }
        if(value.IsCondition){
            if(value.IsKnown){return Truth(test.Not?"1=1":"1=0",true);}
            value=AsNumber(value);
        }
        return Truth(value.Kind==MySqlKind.Null?test.Not?"1=0":"1=1":"("+value.Sql+") IS "+(test.Not?"NOT ":"")+"NULL",true);
    }

    // ---- 比較 ----
    /// <param name="trimmed">両方とも、後ろの空白を除いた文字か。</param>
    private MySqlValue Compare(string operation,MySqlValue left,MySqlValue right,bool trimmed=false){
        (left,right)=this.Comparable(AsNumber(left),AsNumber(right));
        if(trimmed&&operation is ("=" or "<=>" or "<>")){(left,right)=Unpadded(left,right);}
        if(operation=="<=>"){
            return left.Kind==MySqlKind.Null&&right.Kind==MySqlKind.Null?Truth("1=1",true):left.Kind==MySqlKind.Null?Truth("("+right.Sql+") IS NULL",true)
                :right.Kind==MySqlKind.Null?Truth("("+left.Sql+") IS NULL",true):Flag($"{left.Sql}={right.Sql} OR ({left.Sql}) IS NULL AND ({right.Sql}) IS NULL");
        }
        return Truth(left.Sql+operation+right.Sql);
    }
    private static bool IsTrimmed(MySqlExpression expression)=>expression switch{MySqlCollate{Operand:var inner}=>IsTrimmed(inner),MySqlCall{Name:"RTRIM",Schema:null,Arguments.Length:1}=>true,_=>false};
    // 後ろの空白を除いた文字どうしが等しいかは、除く前の文字を、後ろの空白を区別しない照合順序で比べても同じ。この形だと、C# からもう一度書き出すときにも伝わる。
    private static (MySqlValue Left,MySqlValue Right) Unpadded(MySqlValue left,MySqlValue right)=>
        left.Label==right.Label&&Unpadded(left) is{} first&&Unpadded(right) is{} second?(first,second):(left,right);
    private static MySqlValue? Unpadded(MySqlValue trimmed)=>
        trimmed.Label is{} label&&label.StartsWith("Latin1_General_100_",StringComparison.Ordinal)&&label.EndsWith("_NOPAD",StringComparison.Ordinal)&&Trimmed().Match(trimmed.Sql) is{Success:true} match
            ?Collated(trimmed with{Sql=match.Groups[1].Value},label[..^"_NOPAD".Length]):null;
    [GeneratedRegex(@"\ARTRIM\(((?:\[[^\]]+\]\.)*\[[^\]]+\]|@\w+)\)(?: COLLATE \w+)?\z",RegexOptions.CultureInvariant)]private static partial Regex Trimmed();
    /// <summary>MySQL が比べるときの型に、両方をそろえる。</summary>
    private (MySqlValue Left,MySqlValue Right) Comparable(MySqlValue left,MySqlValue right){
        if(left.Kind==MySqlKind.Null||right.Kind==MySqlKind.Null){return (left,right);}
        if(left.OnlyShown||right.OnlyShown){throw Rounded();}
        if(left.Kind==MySqlKind.Bytes&&left.Literal is not null&&right.IsNumber){left=HexNumber(left);}
        if(right.Kind==MySqlKind.Bytes&&right.Literal is not null&&left.IsNumber){right=HexNumber(right);}
        if(left.Kind==MySqlKind.Text&&right.Kind!=MySqlKind.Text){left=Read(left,right);}
        else if(right.Kind==MySqlKind.Text&&left.Kind!=MySqlKind.Text){right=Read(right,left);}
        if(left.IsNumber&&right.IsNumber){return left.Kind==MySqlKind.Double||right.Kind==MySqlKind.Double?(Double(left),Double(right)):(left,right);}
        if(left.Kind==MySqlKind.Text&&right.Kind==MySqlKind.Text){
            var name=this.Combined([left,right]).Collation;
            var collation=Known(name);
            // 片方の列がこの照合順序で、もう片方が決まっていなければ、COLLATE は要らない。
            return left.Label==collation&&right.Label is null||right.Label==collation&&left.Label is null?(left,right):(Collated(left,collation),Collated(right,collation));
        }
        if(left.Kind is MySqlKind.Date or MySqlKind.DateTime&&right.Kind is MySqlKind.Date or MySqlKind.DateTime||left.Kind==MySqlKind.Time&&right.Kind==MySqlKind.Time){return (left,right);}
        throw Refuse(left.Kind==MySqlKind.Bytes||right.Kind==MySqlKind.Bytes?"バイト列の比較は、SQL Server では後ろの 0 を区別しないため、変換できません。"
            :left.Kind==MySqlKind.Timestamp||right.Kind==MySqlKind.Timestamp?"timestamp の比較は、接続の時間帯で結果が変わるため、変換できません。":"種類の違う値の比較は、変換の決まりが違うため、変換できません。");

        static MySqlValue Read(MySqlValue text,MySqlValue other){
            if(text.Literal is{} literal){
                if(other.Kind is MySqlKind.Date or MySqlKind.DateTime or MySqlKind.Time
                    &&(other.Kind==MySqlKind.Date?Temporal(literal.Text,MySqlKind.Date):null) is var date&&(date??Temporal(literal.Text,other.Kind==MySqlKind.Time?MySqlKind.Time:MySqlKind.DateTime)) is{} moment){return moment;}
                // 15桁までなら、double で比べる MySQL と、そのまま比べる結果が同じになる。
                if(other.IsNumber&&(other.Kind==MySqlKind.Double||other.Precision<19)&&PlainNumbers().IsMatch(literal.Text)&&literal.Text.Count(char.IsAsciiDigit)<=15){
                    return new(literal.Text,MySqlKind.Decimal,"decimal"){Precision=15,Scale=Math.Max(0,literal.Text.Length-1-literal.Text.LastIndexOf('.') is var scale&&literal.Text.Contains('.')?scale:0)};
                }
            }
            throw Refuse(other.IsNumber?"文字と数の比較は、文字を数に直す決まりが違うため、変換できません。":"文字と日付の比較は、文字を日付に直す決まりが違うため、変換できません。");
        }
    }
    [GeneratedRegex(@"\A-?\d+(\.\d+)?\z",RegexOptions.CultureInvariant)]private static partial Regex PlainNumbers();
    private static MySqlValue HexNumber(MySqlValue value){
        var text=value.Literal!.Text;
        return ulong.TryParse(text,value.Literal.Kind==MySqlLiteralKind.Hex?NumberStyles.AllowHexSpecifier:NumberStyles.AllowBinarySpecifier,CultureInfo.InvariantCulture,out var number)&&number<=int.MaxValue
            ?new(number.ToString(CultureInfo.InvariantCulture),MySqlKind.Integer,"int"){Precision=10,Unsigned=true,Literal=new(MySqlLiteralKind.Integer,number.ToString(CultureInfo.InvariantCulture))}:throw Refuse("バイト列を数として使う形は変換できません。");
    }
    // 小数の列は C# では専用の型で、double へ直せない。0 を足して、ふつうの小数にしてから直す。
    private static MySqlValue Double(MySqlValue value)=>value.SqlType=="float"?value
        :new("CAST("+(value.Kind==MySqlKind.Decimal&&value.Sql.EndsWith(']')?$"({value.Sql}+0)":value.Sql)+" AS float)",MySqlKind.Double,"float");
    private MySqlValue Between(MySqlBetween between){
        var value=this.Translate(between.Operand);
        var (low,high)=(this.Translate(between.Low),this.Translate(between.High));
        var kinds=new[]{value,low,high}.Select(AsNumber).Where(static item=>item.Kind!=MySqlKind.Null&&!(item.Kind==MySqlKind.Text&&item.Literal is not null)).ToArray();
        // 3つを同じ型にそろえてから比べる。数に小数が混ざるときは、3つとも double になる。
        if(kinds.Any(static item=>item.Kind==MySqlKind.Double)&&kinds.All(static item=>item.IsNumber)){(value,low,high)=(Wide(value),Wide(low),Wide(high));}
        else if(kinds.Any(static item=>item.Kind==MySqlKind.Text)&&kinds.Any(static item=>item.Kind!=MySqlKind.Text)){throw Refuse("BETWEEN に、文字とほかの種類の値が混ざっています。");}
        if(this.checking&&between.Not){return Truth($"({this.Compare("<",value,low).Sql} OR {this.Compare(">",value,high).Sql})");}
        var result=Truth($"({this.Compare(">=",value,low).Sql} AND {this.Compare("<=",value,high).Sql})");
        return between.Not?Negated(result):result;

        static MySqlValue Wide(MySqlValue item)=>AsNumber(item) is{IsNumber:true,OnlyShown:false} number?Double(number):item;
    }
    private MySqlValue InList(MySqlInList list){
        var value=AsNumber(this.Translate(list.Operand));
        var pairs=list.Items.Select(item=>this.Comparable(value,AsNumber(this.Translate(item)))).ToArray();
        if(this.checking){return Truth("("+string.Join(list.Not?" AND ":" OR ",pairs.Select(pair=>pair.Left.Sql+(list.Not?"<>":"=")+pair.Right.Sql))+")");}
        // 左の書き方が同じなら、1つの IN にまとめられる。
        var result=Truth(pairs.All(pair=>pair.Left.Sql==pairs[0].Left.Sql)?pairs[0].Left.Sql+" IN ("+string.Join(",",pairs.Select(static pair=>pair.Right.Sql))+")"
            :"("+string.Join(" OR ",pairs.Select(static pair=>pair.Left.Sql+"="+pair.Right.Sql))+")");
        return list.Not?Negated(result):result;
    }
    private MySqlValue InQuery(MySqlInQuery query){
        var value=AsNumber(this.Translate(query.Operand));
        var other=this.Query(query.Query,null);
        if(other.Columns.Count!=1){throw Refuse("IN の副問い合わせの列が1つではありません。");}
        var (left,right)=this.Comparable(value,other.Columns[0].Value with{Sql="?"});
        if(right.Sql!="?"){other=this.Query(query.Query,(_,item)=>this.Comparable(value,AsNumber(item)).Right);}
        var result=Truth(left.Sql+" IN ("+other.Sql+")");
        return query.Not?Negated(result):result;
    }
    private MySqlValue Scalar(MySqlScalarQuery query){
        var result=this.Query(query.Query,null);
        return result.Columns is [var column]?column.Value with{Sql="("+result.Sql+")"}:throw Refuse("値として使う副問い合わせの列が1つではありません。");
    }

    // ---- 計算 ----
    private static MySqlValue Negative(MySqlValue value)=>value switch{
        {Kind:MySqlKind.Null}=>value,
        {OnlyShown:true}=>throw Rounded(),
        {Literal:not null,Kind:MySqlKind.Integer,SqlType:"int"} or{Literal:not null,Kind:MySqlKind.Decimal} or{Literal:not null,Kind:MySqlKind.Double}=>value with{Sql="(-"+value.Sql+")",Literal=null},
        {Kind:MySqlKind.Integer,SqlType:not "decimal"}=>new("(-"+Big(value)+")",MySqlKind.Integer,"bigint"){Precision=19},
        {IsNumber:true}=>value with{Sql="(-"+value.Sql+")",Unsigned=false,Literal=null},
        _=>throw Refuse("文字や日付を、数として計算する形は変換できません。")
    };
    private static string Big(MySqlValue value)=>value.SqlType=="bigint"?value.Sql:"CAST("+value.Sql+" AS bigint)";
    private static bool MayBeNegative(MySqlValue value)=>!value.Unsigned&&value.Literal is null;
    private static bool IsNonZero(MySqlValue value)=>value.Literal is{Kind:MySqlLiteralKind.Integer or MySqlLiteralKind.Decimal or MySqlLiteralKind.Double} literal&&literal.Text.AsSpan().IndexOfAnyInRange('1','9')>=0;
    private string Divisor(MySqlValue value)=>this.fails||IsNonZero(value)?value.Sql:"NULLIF("+value.Sql+",0)";
    private MySqlValue Arithmetic(string operation,MySqlValue left,MySqlValue right){
        if(operation is "&" or "|" or "^" or "<<" or ">>"){throw Refuse($"ビットの計算({operation})は、符号の無い64ビットの数になるため、変換できません。");}
        if(left.Kind==MySqlKind.Bytes&&left.Literal is not null){left=HexNumber(left);}
        if(right.Kind==MySqlKind.Bytes&&right.Literal is not null){right=HexNumber(right);}
        if(left.Kind==MySqlKind.Null||right.Kind==MySqlKind.Null){return new("NULL",MySqlKind.Null,"");}
        if(!left.IsNumber||!right.IsNumber){throw Refuse("文字や日付を、数として計算する形は変換できません。");}
        if(left.OnlyShown||right.OnlyShown){throw Rounded();}
        if(left.Kind==MySqlKind.Double||right.Kind==MySqlKind.Double){
            (left,right)=(Double(left),Double(right));
            return new(operation switch{
                "/"=>"("+left.Sql+"/"+this.Divisor(right)+")",
                "+" or "-" or "*"=>"("+left.Sql+operation+right.Sql+")",
                _=>throw Refuse($"浮動小数の {operation} は、対応する計算がありません。")
            },MySqlKind.Double,"float");
        }
        var whole=left.Kind==MySqlKind.Integer&&right.Kind==MySqlKind.Integer;
        var unsigned=left.Unsigned||right.Unsigned;
        if(whole&&unsigned&&operation is "+" or "-" or "*"&&(operation=="-"||MayBeNegative(left)||MayBeNegative(right))){
            this.Notes["UNSIGNED"]="符号の無い数を使う計算の結果が負になると、元の DB はエラーになります。取り込んだ後は、負の数になります。";
        }
        if(whole&&unsigned&&operation is "+" or "*"&&(left.SqlType=="decimal"||right.SqlType=="decimal")&&left.Literal?.Text!="0"&&right.Literal?.Text!="0"){
            this.Notes["UNSIGNED_OVER"]="符号の無い64ビットの数の計算の結果が 18446744073709551615 を超えると、元の DB はエラーになります。取り込んだ後は、そのまま大きい数になります。";
        }
        if(operation=="/"){return this.Divide(left,right);}
        if(whole&&left.SqlType!="decimal"&&right.SqlType!="decimal"){
            return new(operation is "DIV" or "%"?$"({Big(left)}{(operation=="DIV"?"/":"%")}{this.Divisor(right with{Sql=Big(right)})})":$"({Big(left)}{operation}{right.Sql})",MySqlKind.Integer,"bigint"){Precision=19,Unsigned=unsigned};
        }
        if(operation=="DIV"){throw Refuse("小数か、符号の無い64ビットの数の DIV は、変換できません。");}
        var scale=operation=="*"?left.Scale+right.Scale:Math.Max(left.Scale,right.Scale);
        var integral=operation=="%"?Math.Min(left.Precision-left.Scale,right.Precision-right.Scale):operation=="*"?left.Precision+right.Precision+1-scale:Math.Max(left.Precision-left.Scale,right.Precision-right.Scale)+1;
        // SQL Server は、38桁を超えると小数の桁を減らす。減らない範囲だけを通す。
        if(integral+scale>38&&(operation=="*"?scale>6:integral-1+scale>38)){throw Refuse("計算の結果の桁が多すぎて、小数の桁を保てません。");}
        return new($"({left.Sql}{operation}{(operation=="%"?this.Divisor(right):right.Sql)})",whole?MySqlKind.Integer:MySqlKind.Decimal,"decimal"){
            Precision=Math.Min(38,integral+scale),Scale=scale,Unsigned=unsigned,Loose=left.Loose||right.Loose,
            Shown=left.Shown is null&&right.Shown is null?null:Math.Min(30,operation=="*"?(left.Shown??left.Scale)+(right.Shown??right.Scale):Math.Max(left.Shown??left.Scale,right.Shown??right.Scale))
        };
    }
    // MySQL は、9桁ずつの区切りまで計算して切り捨てた値を持ち、結果に出すときに丸める。同じ桁まで計算できれば、途中の値も同じになる。
    private MySqlValue Divide(MySqlValue left,MySqlValue right){
        var quotient=this.Quotient(left,right);
        // OVER を使った割り算を、次の計算の前に丸めるかは、版で違う。実物で確かめた版だけを読む。
        return !IsWindowed(quotient)?quotient:context.Version switch{
            ['8','.','0' or '4','.',..]=>quotient,
            ['9','.','7','.',..]=>Show(quotient),
            _=>throw Refuse($"OVER の結果を割り算に使っています。元の DB の版 {context.Version} が、割り算の結果を途中で丸めるかを、確かめていません。確かめた版は 8.0、8.4、9.7 です。SELECT t.a/t.n FROM (SELECT a,COUNT(*) OVER () n FROM …) t のように、OVER の結果を内側の問い合わせで求めてから、外側で割ってください。")
        };
    }
    private MySqlValue Quotient(MySqlValue left,MySqlValue right){
        if(left.Loose||right.Loose){throw Rounded();}
        this.divided|=!IsWindowed(left)&&!IsWindowed(right);
        var shown=Math.Min(30,(left.Shown??left.Scale)+context.DivisionDigits);
        var (first,second)=(Words(left.Scale),Words(right.Scale));
        var kept=Words(first+second+Math.Max(0,context.DivisionDigits-(first-left.Scale)-(second-right.Scale)));
        // SQL Server の割り算の、結果の桁。
        var scale=Math.Max(6,left.Scale+right.Precision+1);
        var integral=left.Precision-left.Scale+right.Scale;
        if(integral+scale>38){scale=Math.Min(scale,integral<32?38-integral:6);}
        if(scale<=shown){throw Refuse("割り算の結果の桁が多すぎて、小数の桁を保てません。");}
        var dividend=left.SqlType=="decimal"?left.Sql:$"CAST({left.Sql} AS decimal({Text(left.Precision)},0))";
        // 書かれた数の桁は、SQL Server では書いた文字の数になる。上で数えた桁にそろえる。
        var quotient="("+dividend+"/"+this.Divisor(right.Literal is null?right:right with{Sql=$"CAST({right.Sql} AS decimal({Text(right.Precision)},{Text(right.Scale)}))"})+")";
        var precision=Math.Min(38,integral+scale);
        return scale<kept?new(quotient,MySqlKind.Decimal,"decimal"){Precision=precision,Scale=scale,Shown=shown,OnlyShown=true}
            :new($"CAST(ROUND({quotient},{Text(kept)},1) AS decimal({Text(precision-scale+kept)},{Text(kept)}))",MySqlKind.Decimal,"decimal"){Precision=precision-scale+kept,Scale=kept,Shown=shown};

        static int Words(int digits)=>(digits+8)/9*9;
    }
    /// <summary>結果に出す値。途中の桁を、MySQL が出す桁へ丸める。</summary>
    private static MySqlValue Show(MySqlValue value){
        value=AsNumber(value);
        return value.Shown is{} shown&&shown<value.Scale?Fixed(value,Math.Min(38,value.Precision-value.Scale+shown+1),shown)
            :value.Shown is{} wider&&wider>value.Scale?Fixed(value,Math.Min(38,value.Precision-value.Scale+wider),wider):value with{Shown=null,OnlyShown=false};
    }
    private static MySqlValue Fixed(MySqlValue value,int precision,int scale)=>value.SqlType=="decimal"&&value.Precision==precision&&value.Scale==scale?value
        :value with{Sql=$"CAST({value.Sql} AS decimal({Text(precision)},{Text(scale)}))",Kind=MySqlKind.Decimal,SqlType="decimal",Precision=precision,Scale=scale,Shown=null,OnlyShown=false,Loose=false,IsBits=false,Literal=null};

    // ---- 文字 ----
    private static string Known(string? collation)=>collation is not null&&MySqlTypes.Collation(collation) is{} name?name:throw Refuse(collation is null?"文字の比べ方(照合順序)が決まりません。":MySqlTypes.Unmatched(collation));
    private static MySqlValue Collated(MySqlValue value,string collation)=>value.Label==collation?value:value with{Sql=value.Sql+" COLLATE "+collation,Label=collation};
    private MySqlValue Collate(MySqlValue value,string collation)=>value.Kind==MySqlKind.Null?value:Collated(value with{Collation=collation,Weakness=0},Known(collation));
    /// <summary>bit の値を、文字と混ぜても数字になる整数にする。</summary>
    private static MySqlValue AsDigits(MySqlValue value)=>value.IsBits?Integer($"CAST({value.Sql} AS int)"):value;
    /// <summary>何と混ぜても値の変わらない文字にする。</summary>
    private MySqlValue AsText(MySqlValue value){
        value=AsNumber(value);
        if(value.IsBits){throw Refuse("bit の値を、文字として使っています。元の DB は、数字の 1 ではなく、1バイトの 0x01 にします。たとえば CONCAT(f,'-') は '1-' になりません。数字にするなら、f+0 と書いてください。");}
        switch(value.Kind){
            case MySqlKind.Text or MySqlKind.Null:return value;
            case MySqlKind.Integer:return Made(value.Sql,value.Precision+1);
            case MySqlKind.Decimal when !value.Loose:return Made(Show(value).Sql,value.Precision+3);
            case MySqlKind.Date:return Made(value.Sql,10);
            case MySqlKind.DateTime:return Made(value.Sql,value.Scale==0?19:20+value.Scale);
        }
        throw Refuse(value.Kind==MySqlKind.Double?"浮動小数を文字に直すと、書き方が違うことがあります。":value.Kind==MySqlKind.Decimal?"小数の桁が行によって違う値を、文字に直しています。":"この種類の値を文字に直す形は、変換できません。");

        MySqlValue Made(string sql,int length)=>new($"CAST({sql} AS nvarchar({Text(length)}))",MySqlKind.Text,"nvarchar"){Length=length,Collation=connectionCollation,Weakness=5};
    }
    /// <summary>混ぜた文字の照合順序。</summary>
    private (string Collation,int Weakness,string? Label) Combined(IEnumerable<MySqlValue> values){
        var texts=values.Where(static value=>value.Kind==MySqlKind.Text).ToArray();
        var weakness=texts.Min(static value=>value.Weakness);
        var names=texts.Where(value=>value.Weakness==weakness).Select(static value=>value.Collation!).Distinct(StringComparer.Ordinal).ToArray();
        if(names.Length>1){names=weakness==0||names.Where(static name=>name.EndsWith("_bin",StringComparison.Ordinal)).ToArray() is not [var only]?throw Refuse($"照合順序の違う文字({string.Join("と",names)})を、一緒に使っています。"):[only];}
        var labels=texts.Select(static value=>value.Label).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return (names[0],weakness,labels.Length==0?null:labels.Length==1?labels[0]:"");
    }
    private MySqlValue TextOf(string sql,int? length,params MySqlValue[] sources){
        var (collation,weakness,label)=this.Combined(sources);
        return new(sql,MySqlKind.Text,"nvarchar"){Length=length,Collation=collation,Weakness=weakness,Label=label,IsWide=sources.Any(static source=>source.IsWide)};
    }
    private MySqlValue Like(MySqlLike like){
        var value=this.AsText(this.Translate(like.Operand));
        var pattern=this.AsText(this.Translate(like.Pattern));
        if(value.Kind==MySqlKind.Null||pattern.Kind==MySqlKind.Null){return Truth("1=NULL");}
        var escape='\\';
        if(like.Escape is not null){
            if(like.Escape is not MySqlLiteral{Kind:MySqlLiteralKind.Text,Text:{Length:<=1} mark}){throw Refuse("LIKE の ESCAPE は、1文字の決まった文字だけを変換できます。");}
            escape=mark.Length==0?'\0':mark[0];
        }
        var name=this.Combined([value,pattern]).Collation;
        var collation=Known(name);
        string sql;
        if(pattern.Literal is{} literal){
            var text=new global::System.Text.StringBuilder();
            for(var index=0;index<literal.Text.Length;index++){
                var character=literal.Text[index];
                if(character==escape&&escape!='\0'&&index+1<literal.Text.Length){Plain(literal.Text[++index]);}
                else if(character is '%' or '_'){
                    text.Append(character);
                    if(character=='_'&&!collation.EndsWith("_NOPAD",StringComparison.Ordinal)&&collation!="Ordinal"){this.NoteWide(value);}
                }else{Plain(character);}
            }
            sql=Literal(text.ToString());

            void Plain(char character){
                if(character is '%' or '_' or '[' or '\\'){text.Append('\\');}
                text.Append(character);
            }
        }else{
            if(escape!='\\'){throw Refuse("LIKE の ESCAPE は、決まった文字の並びと一緒のときだけ変換できます。");}
            // MySQL に [ ] の指定は無い。\\ をいったん別の印にして、\[ と [ を「文字の [」にそろえる。後ろに1つだけ残った \ は、文字の \ である。
            const string mark="N'\\'+NCHAR(65535)";
            sql=pattern.Sql+" COLLATE "+binary;
            sql=Swap(sql,@"N'\\'",mark);
            sql=Swap(sql,@"N'\['","N'['");
            sql=Swap(sql,"N'['",@"N'\['");
            sql=Swap(Swap(sql+"+NCHAR(65534)",@"N'\'+NCHAR(65534)",@"N'\\'"),"NCHAR(65534)","N''");
            sql=Swap(sql,mark,@"N'\\'");
            this.NoteWide(value);

            static string Swap(string source,string from,string to)=>$"REPLACE({source},{from},{to})";
        }
        var result=Truth($"{(value.Label==collation?value.Sql:value.Sql+" COLLATE "+collation)} {(this.checking&&like.Not?"NOT LIKE":"LIKE")} {sql}{(pattern.Literal is null?" COLLATE "+collation:"")}{(sql.Contains('\\',StringComparison.Ordinal)?" ESCAPE N'\\'":"")}");
        return like.Not&&!this.checking?Negated(result):result;
    }

    // ---- 選ぶ式 ----
    private MySqlValue Case(MySqlCase choice){
        var input=choice.Input is null?null:this.Translate(choice.Input);
        var conditions=choice.Branches.Select(branch=>input is null?this.Condition(branch.When):this.Compare("=",input,this.Translate(branch.When)).Sql).ToArray();
        return this.Choose(conditions,[..choice.Branches.Select(branch=>this.Translate(branch.Then)),choice.Else is null?new("NULL",MySqlKind.Null,""):this.Translate(choice.Else)]);
    }
    private MySqlValue Choose(string[] conditions,MySqlValue[] values){
        var shape=this.Unified(values,out var converted);
        return shape.Kind==MySqlKind.Null?shape:shape with{IsBits=values.Any(static value=>value.IsBits),Sql="CASE"+string.Concat(conditions.Select((condition,index)=>$" WHEN {condition} THEN {converted[index].Sql}"))+(converted[^1].Kind==MySqlKind.Null?"":" ELSE "+converted[^1].Sql)+" END"};
    }
    /// <summary>選ばれうる値を、MySQL と同じ1つの型にそろえる。</summary>
    private MySqlValue Unified(MySqlValue[] values,out MySqlValue[] converted){
        converted=[..values.Select(AsNumber)];
        var present=converted.Where(static value=>value.Kind!=MySqlKind.Null).ToArray();
        if(present.Length==0){return new("NULL",MySqlKind.Null,"");}
        if(present.All(static value=>value.IsNumber)){
            if(present.Any(static value=>value.Kind==MySqlKind.Double)){
                converted=[..converted.Select(static value=>value.Kind==MySqlKind.Null?value:value.OnlyShown?throw Rounded():Double(value))];
                return new("",MySqlKind.Double,"float");
            }
            var scale=present.Max(static value=>value.Scale);
            var integral=present.Max(static value=>value.Precision-value.Scale);
            var type=present.Any(static value=>value.SqlType=="decimal")?"decimal":present.MaxBy(static value=>value.Precision)!.SqlType;
            if(type=="decimal"&&integral+scale>38){throw Refuse("選ぶ値の桁が多すぎて、小数の桁を保てません。");}
            return new("",present.All(static value=>value.Kind==MySqlKind.Integer)?MySqlKind.Integer:MySqlKind.Decimal,type){
                Precision=type=="decimal"?integral+scale:integral,Scale=scale,Unsigned=present.All(static value=>value.Unsigned),OnlyShown=present.Any(static value=>value.OnlyShown),
                Loose=present.Any(static value=>value.Loose)||present.Any(value=>value.Scale!=scale),Shown=present.Any(static value=>value.Shown is not null)?present.Max(static value=>value.Shown??value.Scale):null
            };
        }
        if(present.All(static value=>value.Kind is MySqlKind.Date or MySqlKind.DateTime)){
            return present.All(static value=>value.Kind==MySqlKind.Date)?new("",MySqlKind.Date,"date"):new("",MySqlKind.DateTime,"datetime2"){Scale=present.Max(static value=>value.Scale)};
        }
        if(present.All(value=>value.Kind==present[0].Kind&&value.Kind is MySqlKind.Time or MySqlKind.Timestamp)){return present[0] with{Sql="",Scale=present.Max(static value=>value.Scale)};}
        converted=[..converted.Select(this.AsText)];
        var texts=converted.Where(static value=>value.Kind!=MySqlKind.Null).ToArray();
        return this.TextOf("",texts.Any(static value=>value.Length is null)?null:texts.Max(static value=>value.Length),texts);
    }
}
