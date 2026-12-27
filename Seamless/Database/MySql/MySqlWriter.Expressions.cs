using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.MySql;

internal sealed partial class MySqlWriter{
    // varchar は8000バイト、nvarchar は4000文字で切れる(max を除く)。
    private const int maximumAnsi=8000;
    private const int maximumUnicode=4000;
    private protected override string Expression(NativeExpression expression,string? qualifier=null){
        if(expression is NativeColumnExpression{OuterDepth:0}){qualifier??=this.groupRow;}
        var text=expression switch{
            NativeConstantExpression constant=>this.Constant(constant.Value),
            NativeUnaryExpression{Operator:"-"} unary=>this.Negative(unary,qualifier),
            NativeUnaryExpression{Operator:not "!"} unary=>throw new NotSupportedException("この演算子は MySQL の形で書けません。 "+unary.Operator),
            NativeBinaryExpression binary=>this.BinaryText(binary,qualifier),
            NativeGroupedAggregate or NativeWindowFunction=>this.Ungrouped(()=>base.Expression(expression,qualifier),keepsRow:true),
            NativeScalarQuery=>this.Ungrouped(()=>base.Expression(expression,qualifier),keepsRow:false),
            NativeScalarCall call=>this.Call(call,qualifier),
            NativeLocalExpression local=>this.Expression(local.Expression,qualifier),
            NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"ROWCOUNT"}]}=>this.ReadRowCount(),
            NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"IDENTITY"}]}=>this.ReadIdentity(true),
            NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"SCOPE_IDENTITY"}]}=>this.ReadIdentity(false),
            NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"TRANCOUNT"}]}=>this.ReadTransactionCount(),
            _=>base.Expression(expression,qualifier)
        };
        if(this.types.Find(expression)?.Name=="datetimeoffset"){this.noted|=MySqlNotes.Offset;}
        return this.groupKeys?.GetValueOrDefault(text)??text;
    }
    // 書いている文の中で呼ぶ関数。
    private readonly HashSet<(string Schema,string Name)> called=[];
    private string Call(NativeScalarCall call,string? qualifier){
        var function=this.source.Function(call.Schema,call.Name)??throw new NotSupportedException("呼び出す関数の宣言が見つかりません。 "+call.Schema+"."+call.Name);
        this.called.Add((function.Schema,function.Name));
        if(function.Parameters.Length!=call.Arguments.Length){throw new NotSupportedException("引数の数が宣言と違います。 "+call.Schema+"."+call.Name);}
        return this.Relation(call.Schema,call.Name)+"("+string.Join(",",call.Arguments.Select((argument,index)=>this.ConvertTo(argument,qualifier,this.ParameterType(function.Parameters[index]))))+")";
    }

    // ---- 定数 ----
    private string Constant(object? value){
        var text=this.Literal(value);
        // SQL Server は、int に入らない整数を decimal として読む。
        return NativeExpressionTypes.Constant(value) is{Name:"decimal"} type&&!text.Contains('.',StringComparison.Ordinal)?Cast(text,Type(type)):text;
    }
    internal override string Literal(object? value)=>value switch{
        null=>"NULL",
        string text=>TextLiteral(text),
        char character=>TextLiteral(character.ToString()),
        bool boolean=>boolean?"1":"0",
        byte or sbyte or short or ushort or int or uint or long or ulong or decimal=>Signed(Convert.ToString(value,CultureInfo.InvariantCulture)!),
        // 短い書き方だと、いちばん大きい数が float の範囲を超える。
        float number when float.IsFinite(number)=>"CAST("+Approximate(((double)number).ToString("R",CultureInfo.InvariantCulture))+" AS FLOAT)",
        double number when double.IsFinite(number)=>Approximate(number.ToString("R",CultureInfo.InvariantCulture)),
        byte[] bytes=>"X'"+Convert.ToHexString(bytes)+"'",
        _=>throw new NotSupportedException("定数を MySQL の形で書けません。 "+value.GetType())
    };
    private static string Signed(string number)=>number.StartsWith('-')?"("+number+")":number;
    // 指数が無いと、小数(decimal)として読まれる。
    private static string Approximate(string number)=>Signed(number.Contains('E',StringComparison.Ordinal)?number:number+"E0");
    private static string TextLiteral(string text){
        for(var index=0;index<text.Length;index++){
            if(!char.IsSurrogate(text[index])){continue;}
            if(!char.IsSurrogatePair(text,index)){throw new NotSupportedException("1文字の途中で切れた文字は、MySQL の文字にできません。");}
            index++;
        }
        // \ の読み方は sql_mode で変わる。制御文字と一緒に、番号で書く。
        return text.Any(static letter=>letter=='\\'||char.IsControl(letter))?"_utf8mb4 X'"+Convert.ToHexString(Encoding.UTF8.GetBytes(text))+"'"
            :"_utf8mb4'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
    }

    // ---- 比較 ----
    private string BinaryText(NativeBinaryExpression binary,string? qualifier){
        var (left,right)=(this.Expression(binary.Left,qualifier),this.Expression(binary.Right,qualifier));
        if(binary.Operator is "&&" or "||"){return "("+left+(binary.Operator=="&&"?" AND ":" OR ")+right+")";}
        if(!binary.UsesSqlNullSemantics&&binary.Operator is "==" or "!="){
            var missing=binary.Operator=="=="?" IS NULL)":" IS NOT NULL)";
            if(binary.Right is NativeConstantExpression{Value:null}){return "("+left+missing;}
            if(binary.Left is NativeConstantExpression{Value:null}){return "("+right+missing;}
        }
        if(binary.OrdinalText){
            var same="("+this.Text(binary.Left,left)+" COLLATE utf8mb4_0900_bin <=> "+this.Text(binary.Right,right)+")";
            return binary.Operator=="!="?"(NOT "+same+")":same;
        }
        var operation=binary.Operator switch{"==" or "="=>"=","!="=>"<>","<" or "<=" or ">" or ">="=>binary.Operator,_=>throw new NotSupportedException("この演算子は MySQL の形で書けません。 "+binary.Operator)};
        return "("+this.Comparison(operation,binary.Left,left,binary.Right,right,binary.SqlCollation??binary.Text?.Collation,binary.Text?.IgnoresTrailingSpaces)+")";
    }
    private protected override void Compare(NativeBinaryExpression binary,ref string left,ref string right)=>throw new InvalidOperationException();
    private protected override string SameText(string left,string right)=>throw new InvalidOperationException();
    private protected override string KeyEquals(NativeJoinKey key,string left,string right)=>this.Comparison("=",key.Left,left,key.Right,right,null,null);
    private string Comparison(string operation,NativeExpression left,string leftText,NativeExpression right,string rightText,string? collation,bool? ignoresTrailingSpaces){
        var (first,second)=(this.types.Get(left),this.types.Get(right));
        if(SqlTypeRules.IsNull(first)||SqlTypeRules.IsNull(second)){return leftText+" "+operation+" "+rightText;}
        if(SqlTypeRules.IsString(first)&&SqlTypeRules.IsString(second)){return this.TextComparison(operation,left,leftText,right,rightText,collation,ignoresTrailingSpaces);}
        var common=SqlTypeRules.Common(first,second);
        if(SqlTypeRules.IsBinary(common)||common.Name is "sql_variant" or "xml"){throw new NotSupportedException("比べ方が製品で違うため、比べられません。 "+common);}
        if(common.Name=="uniqueidentifier"&&operation is not ("=" or "<>")){throw new NotSupportedException("uniqueidentifier の大小は、製品で違います。");}
        RequireSameDigits(left,first,right,second);
        // 数どうし、日時どうしは、MySQL もそのまま比べる。real だけは、もう片方を real にする。
        // 時差の付いた日時は、同じ瞬間かどうかで比べる。時差の無い日時は、世界標準時と見なす。
        var plain=IsNumber(first)&&IsNumber(second)&&common.Name!="real"||IsMoment(first)&&IsMoment(second)||first.Name==second.Name;
        if(plain){return leftText+" "+operation+" "+rightText;}
        // 文字と数をそのまま比べると、MySQL は両方を浮動小数として読む。
        if(SqlTypeRules.IsString(first)!=SqlTypeRules.IsString(second)&&!SqlTypeRules.IsInteger(common)&&(SqlTypeRules.IsString(first)?left:right) is not NativeConstantExpression{Value:string}){
            throw new NotSupportedException("文字と "+common+" の比較は、文字の読み方が製品で違うため書けません。");
        }
        return this.ConvertValue(left,leftText,first,common)+" "+operation+" "+this.ConvertValue(right,rightText,second,common);

        static bool IsNumber(SqlTypeDescriptor type)=>type.Name=="bit"||SqlTypeRules.IsNumeric(type);
        static bool IsMoment(SqlTypeDescriptor type)=>type.Name=="datetimeoffset"||SqlTypeRules.IsTemporal(type);
    }
    private string TextComparison(string operation,NativeExpression left,string leftText,NativeExpression right,string rightText,string? collation,bool? ignoresTrailingSpaces){
        var (first,second)=(this.types.Get(left).Collation,this.types.Get(right).Collation);
        if(collation=="DATABASE_DEFAULT"){collation=this.DefaultCollation;}
        if(collation is null&&first is not null&&second is not null&&!first.Equals(second,StringComparison.OrdinalIgnoreCase)){
            throw new NotSupportedException("照合順序の違う文字どうしは比べられません。 "+first+","+second);
        }
        collation??=given is null?this.DefaultCollation:first??second??this.DefaultCollation;
        var trims=ignoresTrailingSpaces??SqlCollation.Get(collation).IgnoresTrailingSpaces;
        var (a,b)=(Side(left,leftText),Side(right,rightText));
        if(operation is not ("=" or "<>")&&SqlCollation.Get(collation).IsBinary&&(SqlTypeRules.IsUnicode(this.types.Get(left))||SqlTypeRules.IsUnicode(this.types.Get(right)))){
            return Utf16Order(a)+" "+operation+" "+Utf16Order(b);
        }
        var rule=" COLLATE "+this.Rule(collation);
        if(operation is not ("=" or "<>")&&!SqlCollation.Get(collation).IsBinary){this.noted|=MySqlNotes.Order;}
        if(left is NativeConstantExpression&&right is not NativeConstantExpression){b+=rule;}else{a+=rule;}
        return a+" "+operation+" "+b;

        string Side(NativeExpression expression,string text)=>!trims?this.Text(expression,text)
            :expression is NativeConstantExpression{Value:string or char} constant?TextLiteral(constant.Value.ToString()!.TrimEnd(' ')):"RTRIM("+text+")";
    }

    // ---- 文字の値 ----
    /// <summary>文字の値。char(n) は、MySQL では読むと後ろの空白が消えるので、足し直す。</summary>
    private string Text(NativeExpression expression,string text){
        var type=this.types.Get(expression);
        return type.Name switch{
            "char" or "nchar" when expression is NativeConstantExpression=>text,
            "nchar" when !this.IsAscii(expression)=>FormattableString.Invariant($"CONCAT(RTRIM({text}),REPEAT(' ',{type.Length??1}-{Utf16Length("RTRIM("+text+")")}))"),
            "char" or "nchar"=>FormattableString.Invariant($"RPAD({text},{type.Length??1},' ')"),
            _=>SqlTypeRules.IsString(type)||SqlTypeRules.IsNull(type)?text:throw new NotSupportedException("文字ではない値を、文字として使っています。 "+type)
        };
    }
    private static string Utf16Length(string text)=>"(LENGTH(CONVERT("+text+" USING utf16)) DIV 2)";
    /// <summary>文字数を UTF-16 で数えるか。補助文字(絵文字など)を1文字と数える照合順序(_SC、_140_)と、補助文字を持てない varchar では数えない。</summary>
    private bool CountsUtf16(SqlTypeDescriptor type)=>SqlTypeRules.IsUnicode(type)&&!CountsCharacters(type.Collation??given?.DefaultCollation??"");
    private static bool CountsCharacters(string collation)=>collation.Contains("_SC",StringComparison.OrdinalIgnoreCase)||collation.Contains("_140_",StringComparison.Ordinal);
    private static string Head(string text,int length)=>Support("utf16_substring",text,"1",length.ToString(CultureInfo.InvariantCulture));
    // 補助文字も、varchar に入らない文字も現れないと分かる値。
    private bool IsAscii(NativeExpression expression)=>expression switch{
        NativeConstantExpression{Value:var value}=>value is not (string or char)||value.ToString()!.All(char.IsAscii),
        NativeSqlConversion conversion=>!SqlTypeRules.IsString(this.types.Get(conversion.Operand))||this.IsAscii(conversion.Operand),
        NativeSqlOperator{Operator:"Case",Operands:[_,var first,var second]}=>this.IsAscii(first)&&this.IsAscii(second),
        NativeSqlOperator{Operator:"IntegerSwitch"} choice=>choice.Operands.Where((_,index)=>index%2==1||index==choice.Operands.Length-1).All(this.IsAscii),
        NativeSqlOperator{Operator:"Concat" or "ConcatStrings" or "Coalesce" or "IsNullValue" or "NonNullLiteral"} joined=>joined.Operands.All(this.IsAscii),
        _=>!SqlTypeRules.IsString(this.types.Get(expression))
    };

    // ---- 型の変換 ----
    private protected override string Conversion(NativeSqlConversion conversion,string? qualifier)=>
        this.ConvertValue(conversion.Operand,this.Expression(conversion.Operand,qualifier),this.types.Get(conversion.Operand),this.types.Get(conversion),conversion.Style);
    private string ConvertTo(NativeExpression expression,string? qualifier,SqlTypeDescriptor to)=>this.ConvertValue(expression,this.Expression(expression,qualifier),this.types.Get(expression),to);
    /// <summary>型 from の値を型 to へ変換する。expression は値の元の式で、定数かどうかを見る。</summary>
    private string ConvertValue(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to,int? style=null){
        if(SqlTypeRules.IsNull(from)){_=Type(to);return "NULL";}
        if(SqlTypeRules.IsNull(to)){return text;}
        if(SqlTypeRules.IsString(to)){return SqlTypeRules.IsString(from)?this.TextToText(expression,text,from,to):this.ToText(expression,text,from,to,style);}
        if(SqlTypeRules.IsTemporal(to)||to.Name=="datetimeoffset"){return ToTemporal(expression,text,from,to,style);}
        if(style is not (null or 0)){throw Unknown();}
        _=Type(to);
        if(from.Name==to.Name&&from.Name is not ("decimal" or "binary" or "varbinary")){return text;}
        if(SqlTypeRules.IsBinary(from)&&SqlTypeRules.IsBinary(to)){
            return to.Length is null or -1||from.Length is>0&&from.Length<=to.Length&&to.Name=="varbinary"?text:to.Name=="varbinary"?FormattableString.Invariant($"LEFT({text},{to.Length})"):throw Unknown();
        }
        if(SqlTypeRules.IsString(from)){
            return to.Name switch{
                "tinyint" or "smallint" or "int"=>Checked(to,Support("text_to_bigint",this.Text(expression,text))),
                "bigint"=>Support("text_to_bigint",this.Text(expression,text)),
                "decimal" when (to.Scale??0)<=MySqlSupport.MaximumScale=>Checked(to,Support("text_to_decimal",this.Text(expression,text))),
                "uniqueidentifier" when expression is NativeConstantExpression{Value:string constant}&&Guid.TryParseExact(constant,"D",out var id)=>"X'"+Convert.ToHexString(id.ToByteArray())+"'",
                _=>throw Unknown()
            };
        }
        if(from.Name=="datetimeoffset"){throw LostOffset("ほかの型へ変換する");}
        if(from.Name!="bit"&&!SqlTypeRules.IsNumeric(from)){throw Unknown();}
        // 符号の無い型のままだと、引き算が負になるときにエラーになる。
        if(from.Name is "bit" or "tinyint"){text="CAST("+text+" AS SIGNED)";}
        switch(to.Name){
            case "bit":return "("+text+"<>0)";
            case "tinyint" or "smallint" or "int" or "bigint":
                if(from.Name is "float" or "real"){text=Support("double_to_bigint",text);return to.Name=="bigint"?text:Checked(to,text);}
                // MySQL の変換は四捨五入する。SQL Server は、money だけを四捨五入し、ほかは切り捨てる。
                if(SqlTypeRules.IsMoney(from)){text="ROUND("+text+",0)";}
                else if(from.Name=="decimal"){if((from.Scale??0)!=0){text="TRUNCATE("+text+",0)";}}
                else if(SqlTypeRules.Precedence(from)<=SqlTypeRules.Precedence(to)){return text;}
                return Checked(to,text);
            case "decimal" or "money" or "smallmoney" when from.Name is not ("float" or "real"):{
                var (precision,scale)=SqlTypeRules.Shape(from);
                var (wanted,digits)=SqlTypeRules.Shape(to);
                if(from.Name=="decimal"&&(precision,scale)==(wanted,digits)&&to.Name=="decimal"){return text;}
                if(to.Name=="decimal"&&digits>=scale&&wanted-digits>=precision-scale||to.Name=="money"&&from.Name=="smallmoney"){return Cast(text,Type(to));}
                if(scale<=MySqlSupport.MaximumScale){return Checked(to,text);}
                // 関数に渡せる桁で切り捨てても、残す桁がそれより少なければ、四捨五入の答えは変わらない。
                return digits<MySqlSupport.MaximumScale?Checked(to,FormattableString.Invariant($"TRUNCATE({text},{MySqlSupport.MaximumScale})")):throw Unknown();
            }
            case "float":return "CAST("+text+" AS DOUBLE)";
            case "real":return Checked(to,text);
            default:throw Unknown();
        }
        NotSupportedException Unknown()=>new("この型の変換は、同じ答えになる書き方が MySQL にありません。 "+from+" → "+to+(style is null?"":" (書式 "+style.Value.ToString(CultureInfo.InvariantCulture)+")"));
    }
    private string TextToText(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to){
        var limit=to.Length is>0?to.Length.Value:-1;
        var fixedLength=to.Name is "char" or "nchar";
        if(fixedLength&&from.Name==to.Name&&from.Length==to.Length){return text;}
        if(expression is NativeConstantExpression{Value:string constant}&&constant.All(char.IsAscii)){return TextLiteral(limit>=0&&constant.Length>limit?constant[..limit]:constant);}
        var ascii=this.IsAscii(expression);
        text=this.Text(expression,text);
        if(!SqlTypeRules.IsUnicode(to)&&!ascii){
            var page=SqlCollation.Get(this.Collation(from)).CodePage;
            // 文字コードに無い文字は、SQL Server では ? などに変わる。黙って違う値にしないで、実行したときのエラーにする。
            if(SqlTypeRules.IsUnicode(from)&&page==1252){text=Support("windows1252",text);}
            // 932 と UTF-8 の varchar の長さは、文字数でなくバイト数。
            else if(page!=1252&&(SqlTypeRules.IsUnicode(from)||limit>=0&&(from.Length is not>0||from.Length>limit))){throw new NotSupportedException("varchar の長さをバイトで数える文字コードへの変換は、MySQL にはありません。 "+to);}
        }
        if(limit<0||from.Length is>0&&from.Length<=limit){return text;}
        return this.CountsUtf16(from)&&!ascii?Head(text,limit):FormattableString.Invariant($"LEFT({text},{limit})");
    }
    // 数・日付から文字へ。
    private string ToText(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to,int? style){
        string value;
        // 入りきらないときの答えが決まっている型だけ、その答えを持つ。
        var (longest,instead)=(0,"NULL");
        switch(from.Name){
            case "bit" when style is null or 0:(value,longest)=("CAST(CAST("+text+" AS SIGNED) AS CHAR)",1);break;
            case "tinyint" or "smallint" or "int" or "bigint" when style is null or 0:
                (value,longest)=("CAST("+text+" AS CHAR)",from.Name switch{"tinyint"=>3,"smallint"=>6,"int"=>11,_=>20});
                if(from.Name!="bigint"&&!SqlTypeRules.IsUnicode(to)){instead="'*'";}
                break;
            case "decimal" when style is null or 0:(value,longest)=("CAST("+Shaped()+" AS CHAR)",(from.Precision??18)+3);break;
            case "money" or "smallmoney" when style is null or 0 or 2:(value,longest)=("CAST("+(style==2?Shaped():"ROUND("+Shaped()+",2)")+" AS CHAR)",21);break;
            case "datetimeoffset":throw LostOffset("文字にする");
            case "date" or "datetime" or "datetime2" or "smalldatetime":(value,longest)=(DateText(text,from,style),0);break;
            default:throw new NotSupportedException("この型を文字にする書き方が、MySQL にありません。 "+from+(style is null?"":" (書式 "+style.Value.ToString(CultureInfo.InvariantCulture)+")"));
        }
        if(to.Length is>0 and var limit){
            var size=limit.ToString(CultureInfo.InvariantCulture);
            // 日付は、入りきらない分が切れる。
            if(longest==0){return "LEFT("+value+","+size+")";}
            if(limit<longest){value=Support("fit",value,size,instead);}
            // SQL Server は、金額を長さの決まった文字にするときだけ、右へ寄せる。
            if(from.Name is "money" or "smallmoney"&&to.Name is "char" or "nchar"){value="LPAD("+value+","+size+",' ')";}
        }
        return value;

        // 後ろの 0 も書かれるように、桁を決める。
        string Shaped()=>expression is NativeColumnExpression?text:Cast(text,Type(from));
    }
    private static string DateText(string text,SqlTypeDescriptor from,int? style){
        var date=from.Name=="date";
        var digits=from.Name switch{"datetime"=>3,"datetime2"=>from.Scale??7,_=>0};
        var format=style switch{
            101=>"%m/%d/%Y",102=>"%Y.%m.%d",103=>"%d/%m/%Y",104=>"%d.%m.%Y",105=>"%d-%m-%Y",110=>"%m-%d-%Y",111=>"%Y/%m/%d",112=>"%Y%m%d",23=>"%Y-%m-%d",
            20 or 120=>date?"%Y-%m-%d":"%Y-%m-%d %H:%i:%s",
            21 or 25 or 121 when from.Name!="smalldatetime"=>date?"%Y-%m-%d":"%Y-%m-%d %H:%i:%s.%f",
            null or 0 when from.Name is "date" or "datetime2"=>date?"%Y-%m-%d":"%Y-%m-%d %H:%i:%s.%f",
            8 or 108 when !date=>"%H:%i:%s",
            _=>throw new NotSupportedException("日付を文字にするこの書式は、まだ MySQL の形で書けません。 "+from+" "+(style??0).ToString(CultureInfo.InvariantCulture))
        };
        var value="DATE_FORMAT("+text+",'"+format+"')";
        if(!format.EndsWith("%f",StringComparison.Ordinal)){return value;}
        // %f は6桁。7桁目は、MySQL の値には無い。
        return digits switch{7=>"CONCAT("+value+",'0')",6=>value,0=>value.Replace(".%f","",StringComparison.Ordinal),_=>FormattableString.Invariant($"LEFT({value},{20+digits})")};
    }
    private static string ToTemporal(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to,int? style){
        if(SqlTypeRules.IsString(from)&&expression is NativeConstantExpression{Value:string constant}){return DateLiteral(constant,to,style);}
        if(from.Name=="datetimeoffset"&&to.Name!="datetimeoffset"){throw LostOffset(to+" へ変換する");}
        if(to.Name=="datetimeoffset"&&style is null or 0){
            // 時差は分までなので、世界標準時に直してから丸めても、同じ桁になる。時差の無い日時は、時差 0 と見なす。
            return from.Name!=to.Name?ToTemporal(expression,text,from,to with{Name="datetime2"},style):Digits(from)<=Digits(to)?text:Checked(to,text);
        }
        if(!SqlTypeRules.IsTemporal(from)||style is not (null or 0)){throw new NotSupportedException("この値を日付へ変換する書き方が、MySQL にありません。 "+from+" → "+to);}
        if(from.Name==to.Name&&(from.Scale??7)<=(to.Scale??7)){return text;}
        return to.Name switch{
            "date"=>"DATE("+text+")",
            "datetime"=>from.Name=="smalldatetime"?Cast(text,Type(to)):Support("datetime",text),
            "datetime2" when from.Name is "date" or "smalldatetime"=>Cast(text,Type(to)),
            "datetime2" when from.Name=="datetime2"&&Digits(from)<=Digits(to)=>text,
            "datetime2" when from.Name=="datetime2"||(to.Scale??7)<=3=>Checked(to,text),
            "datetime2"=>throw new NotSupportedException("datetime の時刻は 1/300 秒ごとなので、桁の多い datetime2 へは同じ値にできません。"),
            _=>throw new NotSupportedException("この値を日付へ変換する書き方が、MySQL にありません。 "+from+" → "+to)
        };
    }
    // 時差は書き出した DB に残らないので、元の時差での年月日や時刻が要る計算は、同じ答えにできない。
    private static NotSupportedException LostOffset(string purpose)=>new("時差の付いた日時(datetimeoffset)は、世界標準時に直して書き出します。元の時差は MySQL に残らないので、"+purpose+"ことはできません。"
        +"たとえば「2026-01-01 08:00 +09:00」は「2025-12-31 23:00」になり、年も日も変わります。使う年月日や時刻を別の列(datetime2 など)に持つと、書き出せます。");
    // 日付の定数は、書くときに読む。読み方が設定で変わる書き方は断る。
    private static string DateLiteral(string text,SqlTypeDescriptor to,int? style){
        if(to.Name=="datetimeoffset"){
            string[] moments=["yyyyMMdd","yyyy-MM-dd","yyyy-MM-ddTHH:mm:ss.FFFFFFF","yyyy-MM-dd HH:mm:ss.FFFFFFF","yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz","yyyy-MM-dd HH:mm:ss.FFFFFFFzzz","yyyy-MM-dd HH:mm:ss.FFFFFFF zzz","yyyy-MM-ddTHH:mm:ss.FFFFFFF'Z'"];
            if(style is not(null or 0)||!DateTimeOffset.TryParseExact(text,moments,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var moment)){throw new NotSupportedException("日付の定数を読めません。 "+text+" → "+to);}
            return DateLiteral(moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture),to with{Name="datetime2"},null);
        }
        string[] formats=style switch{
            112=>["yyyyMMdd"],
            20 or 120=>["yyyy-MM-dd HH:mm:ss","yyyy-MM-dd"],
            21 or 23 or 25 or 121 or 126=>["yyyy-MM-dd","yyyy-MM-ddTHH:mm:ss","yyyy-MM-ddTHH:mm:ss.FFFFFFF","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFFF"],
            null or 0=>to.Name is "datetime" or "smalldatetime"?["yyyyMMdd","yyyyMMdd HH:mm:ss","yyyy-MM-ddTHH:mm:ss","yyyy-MM-ddTHH:mm:ss.FFFFFFF"]
                :["yyyyMMdd","yyyy-MM-dd","yyyy-MM-ddTHH:mm:ss","yyyy-MM-ddTHH:mm:ss.FFFFFFF","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFFF"],
            _=>[]
        };
        if(!DateTime.TryParseExact(text,formats,CultureInfo.InvariantCulture,DateTimeStyles.None,out var value)||to.Name=="smalldatetime"){throw new NotSupportedException("日付の定数を読めません。 "+text+" → "+to);}
        if(to.Name=="date"){return "DATE'"+value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+"'";}
        var digits=to.Name=="datetime"?3:Digits(to);
        if(value.Ticks%(long)Math.Pow(10,7-digits)!=0||to.Name=="datetime"&&(value.Year<1753||value.Millisecond%10 is not (0 or 3 or 7))){throw new NotSupportedException("日付の定数の桁が、型に入りません。 "+text+" → "+to);}
        return "TIMESTAMP'"+value.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture)+"'";
    }

    // ---- 計算 ----
    private string Negative(NativeUnaryExpression unary,string? qualifier){
        var type=this.types.Get(unary);
        var text="(-"+this.Number(unary.Operand,qualifier)+")";
        // bigint のいちばん小さい数は、MySQL もエラーにする。
        return type.Name is "smallint" or "int" or "money" or "smallmoney"?this.CheckedWhole(type,text):text;
    }
    private string Number(NativeExpression expression,string? qualifier){
        var type=this.types.Get(expression);
        if(!SqlTypeRules.IsNumeric(type)){throw new NotSupportedException("数ではない値の計算は書けません。 "+type);}
        var text=this.Expression(expression,qualifier);
        return type.Name=="tinyint"?"CAST("+text+" AS SIGNED)":text;
    }
    private string Arithmetic(string operation,NativeSqlOperator expression,string? qualifier){
        var type=this.types.Get(expression);
        var (left,right)=(expression.Operands[0],expression.Operands[1]);
        if(!SqlTypeRules.IsNumeric(type)){throw new NotSupportedException("数ではない値の計算は書けません。 "+type);}
        var integer=SqlTypeRules.IsInteger(type);
        var approximate=type.Name is "float" or "real";
        if(approximate&&operation=="Modulo"){throw new NotSupportedException("float の余りは書けません。");}
        var (a,b)=(Side(left),Side(right));
        if(operation is "Divide" or "Modulo"){
            // 0 でないと分かる数で割るときは、確かめなくてよい。
            var safe=right is NativeConstantExpression{Value:int and not (0 or -1)};
            if(operation=="Divide"){
                if(approximate){return Rounded(Support("quotient_double",a,b));}
                if(integer){return safe?"("+a+" DIV "+b+")":Checked(type,Support("quotient",a,b));}
                return this.Quotient(a,Shape(left),b,Shape(right),type);
            }
            if(safe&&integer){return "MOD("+a+","+b+")";}
            if(integer){return Checked(type,Support("remainder",a,b));}
            return Math.Max(Shape(left).Scale,Shape(right).Scale)<=MySqlSupport.MaximumScale?Cast(Support("remainder",a,b),Type(type)):throw TooFine(type);
        }
        var text="("+a+(operation switch{"Add"=>"+","Subtract"=>"-",_=>"*"})+b+")";
        // bigint は、MySQL も桁あふれをエラーにする。
        if(type.Name=="bigint"||type.Name=="float"){return text;}
        if(type.Name=="decimal"){
            // 途中の値は、小数30桁までしか持てない。
            if((operation=="Multiply"?Shape(left).Scale+Shape(right).Scale:0)>maximumScale){throw TooFine(type);}
            // 38桁に入らない分は、SQL Server が小数の桁を減らす。
            return type.Precision==38?Checked(type,text):text;
        }
        return this.CheckedWhole(type,text);

        string Rounded(string value)=>type.Name=="real"?Checked(type,value):value;
        (int Precision,int Scale) Shape(NativeExpression operand)=>this.types.Get(operand) is var from&&SqlTypeRules.IsNull(from)?(1,0):SqlTypeRules.Shape(from);
        // 途中の値が、結果の型より小さい型であふれないように、結果の型にそろえる。小数は桁が増えるだけなので、そのままでよい。
        string Side(NativeExpression operand){
            var from=this.types.Get(operand);
            var value=this.Expression(operand,qualifier);
            if(SqlTypeRules.IsNull(from)){return "NULL";}
            if(SqlTypeRules.IsString(from)&&!integer){throw new NotSupportedException("文字と "+type+" の計算は、文字の読み方が製品で違うため書けません。");}
            if(integer||approximate){value=this.ConvertValue(operand,value,from,type);}
            return type.Name=="tinyint"||from.Name is "tinyint" or "bit"&&!integer&&!approximate?"CAST("+value+" AS SIGNED)":value;
        }
    }
    private static NotSupportedException TooFine(SqlTypeDescriptor type)=>new("途中の値の桁が、MySQL の decimal(65桁、小数30桁)に入りません。 "+type);
    // SQL Server の小数の割り算は、決まった桁で切り捨てる。両方を整数にしてから割り、桁を戻す。
    private string Quotient(string left,(int Precision,int Scale) dividend,string right,(int Precision,int Scale) divisor,SqlTypeDescriptor type){
        var scale=type.Scale??4;
        var (up,down)=(scale+divisor.Scale,divisor.Scale);
        // 割られる数に小数が残るときは、割る数の方も大きくする。
        if(up<dividend.Scale){(up,down)=(dividend.Scale,down+dividend.Scale-up);}
        if(scale>maximumScale||dividend.Precision-dividend.Scale+up>maximumDigits||divisor.Precision-divisor.Scale+down>maximumDigits){throw TooFine(type);}
        var quotient=Support("quotient",Power(left,up),Power(right,down));
        if(scale!=0){quotient="("+quotient+"*0."+new string('0',scale-1)+"1)";}
        // 38桁に収まらない答えと、money の範囲の外は、エラーになる。
        return type.Name=="decimal"&&type.Precision!=38?quotient:Checked(type,quotient);

        static string Power(string text,int digits)=>digits==0?text:"("+text+"*1"+new string('0',digits)+")";
    }
    private protected override string PartitionKey(NativeExpression key,string? qualifier)=>this.RowKey(key,this.Expression(key,qualifier),"組に分ける");
    // 番号は符号の無い整数になり、そのまま引くと、0 より小さい答えがエラーになる。
    private protected override string Window(NativeWindowFunction window,string? qualifier)=>
        base.Window(window,qualifier) is var text&&window.Function is "ROW_NUMBER" or "RANK" or "DENSE_RANK"?"CAST("+text+" AS SIGNED)":text;
    // char(n) の代わりの値は、読む値が char(n) でなければ、後ろの空白が消える。
    private protected override string WindowDefault(NativeWindowFunction window,string text)=>
        this.types.Get(window.Operands[1]).Name is "char" or "nchar"&&this.types.Get(window.Operands[0]).Name is not("char" or "nchar")?this.Text(window.Operands[1],text):text;
    private protected override string Aggregate(string function,NativeExpression? operand,string text,bool distinct){
        if(function is "COUNT" or "COUNT_BIG"){return "COUNT("+(distinct?"DISTINCT ":"")+(operand is null?"*":distinct?this.RowKey(operand,text,"数える"):text)+")"+this.Over;}
        var type=this.types.Get(operand!);
        var result=NativeExpressionTypes.Aggregate(function,type)??throw new NotSupportedException("この型は集約できません。 "+type);
        if(function is "MIN" or "MAX"){
            if(type.Name is "bit" or "uniqueidentifier"||SqlTypeRules.IsBinary(type)){throw new NotSupportedException("この型の最小と最大は、MySQL の形で書けません。 "+type);}
            if(!SqlTypeRules.IsString(type)){return function+"("+text+")"+this.Over;}
            // UTF-16 の順で比べ、文字へ戻す。
            if(this.IsUtf16Order(type)){return "CONVERT(CONVERT("+function+"("+Utf16Order(text)+")"+this.Over+" USING utf16) USING utf8mb4)";}
            this.NoteOrder(type);
            return function+"("+text+" COLLATE "+Rule(this.Collation(type))+")"+this.Over;
        }
        var values=(distinct?"DISTINCT ":"")+text;
        // 小数の列は、合計しても元の桁のまま。範囲だけが広がる。
        var (total,count)=("SUM("+values+")"+this.Over,"COUNT("+values+")"+this.Over);
        var sum=result.Name=="float"?total:Checked(function=="AVG"&&result.Name=="decimal"?SqlTypeRules.Decimal(38,type.Scale??0):result,total);
        if(function=="SUM"){return sum;}
        return result.Name switch{
            // 1行も無ければ合計が NULL なので、0 では割らない。
            "int" or "bigint"=>"("+sum+" DIV "+count+")",
            "float"=>"AVG("+values+")"+this.Over,
            _=>this.Quotient(sum,(38,type.Scale??0),count,(19,0),result)
        };
    }

    // ---- 演算と関数 ----
    private protected override string Operator(NativeSqlOperator expression,string? qualifier){
        var operands=expression.Operands;
        switch(expression.Operator){
            case "Add" or "Subtract" or "Multiply" or "Divide" or "Modulo" when operands.Length==2:return this.Arithmetic(expression.Operator,expression,qualifier);
            case "Concat" when operands.Length==2:{
                var (first,second)=(this.types.Get(operands[0]),this.types.Get(operands[1]));
                // || は、sql_mode で意味が変わるので使わない。
                var joined="CONCAT("+this.Text(operands[0],this.Expression(operands[0],qualifier))+","+this.Text(operands[1],this.Expression(operands[1],qualifier))+")";
                return this.Limited(joined,this.types.Get(expression),first.Length is>0&&second.Length is>0?first.Length.Value+second.Length.Value:first.Length==-1||second.Length==-1?-1:null);
            }
            case "ConcatStrings" when operands.Length>=2:return this.Function("CONCAT",null,operands,expression,qualifier);
            case "Round" or "Substring" or "Len" or "Replicate" or "LTrim" or "RTrim" or "Replace" or "DataLength" or "Left" or "Right" or "Year" or "Month" or "Day" or "GetDate":
                return this.Function(expression.Operator.ToUpperInvariant(),null,operands,expression,qualifier);
            case "DatePartYear" or "DatePartMonth" or "DatePartDay":return this.Function("DATEPART",expression.Operator[8..].ToLowerInvariant(),operands,expression,qualifier);
            case "DatePartIsoWeek":return this.Function("DATEPART","iso_week",operands,expression,qualifier);
            case "DateDiffYear":return this.Function("DATEDIFF","year",operands,expression,qualifier);
            case "DateAddMillisecond":return this.Function("DATEADD","millisecond",operands,expression,qualifier);
            case "DateAddMonth":return this.Function("DATEADD","month",operands,expression,qualifier);
            case "Function" when operands is [NativeConstantExpression{Value:string name},NativeSqlOperator{Operator:"Keyword",Operands:[NativeConstantExpression{Value:string part}]},..]:
                return this.Function(name,DatePart(part),operands[2..],expression,qualifier);
            case "Function" when operands is [NativeConstantExpression{Value:string name},..]:return this.Function(name,null,operands[1..],expression,qualifier);
            case "Collate" or "GroupCollation" when operands is [var value,NativeConstantExpression{Value:string}]:
                // 比べる所で、式の型に付いた照合順序を書く。
                _=Rule(this.Collation(this.types.Get(expression)));
                return this.Text(value,this.Expression(value,qualifier));
            case "IsNull" when operands.Length==1:return "("+this.Expression(operands[0],qualifier)+" IS NULL)";
            case "Exists" when operands is [NativeScalarQuery]:return "(EXISTS "+this.Expression(operands[0],qualifier)+")";
            case "BooleanValue" when operands.Length==1:return "("+this.Expression(operands[0],qualifier)+" IS TRUE)";
            case "Case" when operands.Length==3:return this.Choice(operands,expression,qualifier);
            case "IntegerSwitch" when operands.Length>=3&&operands.Length%2==1:return this.Choice(operands,expression,qualifier);
            case "Coalesce" or "IsNullValue" or "NonNullLiteral" when operands.Length==2:{
                var type=this.types.Get(expression);
                return SqlTypeRules.IsNull(this.types.Get(operands[0]))?this.ConvertTo(operands[1],qualifier,type)
                    :"COALESCE("+this.ConvertTo(operands[0],qualifier,type)+","+this.ConvertTo(operands[1],qualifier,type)+")";
            }
            case "Grouping" when operands.Length==1:return "GROUPING("+this.Ungrouped(()=>this.GroupKey(operands[0]),keepsRow:false)+")";
            case "Like" or "AnsiLike" when operands is [var value,var pattern,NativeConstantExpression{Value:null or string} rule,NativeConstantExpression{Value:null or char} escape]:
                return this.Like(value,pattern,(string?)rule.Value,(char?)escape.Value,expression.Operator=="AnsiLike",qualifier);
            default:throw new NotSupportedException("この演算は、MySQL の形で書けません。 "+expression.Operator);
        }
    }
    private string Choice(ImmutableArray<NativeExpression> operands,NativeExpression expression,string? qualifier){
        var type=this.types.Get(expression);
        var text=string.Concat(Enumerable.Range(0,operands.Length/2).Select(index=>"WHEN "+this.Expression(operands[index*2],qualifier)+" THEN "+Value(operands[index*2+1])+" "));
        return "(CASE "+text+"ELSE "+Value(operands[^1])+" END)";
        string Value(NativeExpression value)=>value is NativeConstantExpression{Value:null}?"NULL":this.ConvertTo(value,qualifier,type);
    }
    // 長さの上限を超えた分は切れる。length は、つないだ長さで、max なら -1、分からなければ null。
    private string Limited(string text,SqlTypeDescriptor type,int? length){
        if(length is null){throw new NotSupportedException("文字の長さが決まりません。");}
        var limit=SqlTypeRules.IsUnicode(type)?maximumUnicode:maximumAnsi;
        if(length<=limit){return text;}
        return this.CountsUtf16(type)?Head(text,limit):FormattableString.Invariant($"LEFT({text},{limit})");
    }
    // 表の CHECK を書いているときの、LIKE に添える条件。ほかの所では null。
    private List<string>? guards;
    private string Like(NativeExpression value,NativeExpression pattern,string? collation,char? escape,bool ansi,string? qualifier){
        var type=this.types.Get(value);
        var text=this.Text(value,this.Expression(value,qualifier));
        var wanted=collation is null?this.Collation(type):collation=="DATABASE_DEFAULT"?this.DefaultCollation:collation;
        var rule=Rule(wanted);
        var rules=SqlCollation.Get(wanted);
        // _ が絵文字の半分に合うかは、比べる照合順序で決まる。
        var halves=SqlTypeRules.IsUnicode(type)&&!rules.KeepsSurrogatePairs;
        // 濁点などを別の文字で付けた形があると、MySQL の LIKE は答えが変わる。
        var marked=SqlTypeRules.IsUnicode(type)&&!rules.IsBinary&&!this.IsAscii(value);
        if(escape is{} mark&&char.IsSurrogate(mark)){throw new NotSupportedException("LIKE の打ち消しの印に、絵文字などの半分は使えません。");}
        string match;
        if(pattern is NativeConstantExpression{Value:string constant}){
            // 打ち消しの印は | に決める。\ の読み方は sql_mode で変わるので使わない。
            var written=new StringBuilder();
            var last=' ';
            var start=0;
            var (single,sets)=(false,false);
            for(var index=0;index<constant.Length;index++){
                start=index;
                var letter=constant[index];
                if(letter==escape){
                    if(++index==constant.Length){throw new NotSupportedException("LIKE の最後の文字が、打ち消しの印です。");}
                    letter=constant[index];
                    if(letter is '%' or '_' or '|' or '['){written.Append('|');}
                    // 印の付いた [ は、補助の関数でなければ読めない。
                    sets|=letter=='[';
                    written.Append(letter);
                    last=letter==' '?' ':'x';
                    continue;
                }
                // [ ] の中では、打ち消しの印も普通の文字になる。閉じていない [ は、ただの文字。
                if(letter=='['&&index+2<constant.Length&&constant.IndexOf(']',index+2) is >=0 and var close){
                    RequireOrder(constant[(index+1)..close]);
                    written.Append(constant,index,close-index+1);
                    sets=true;
                    index=close;
                    last=']';
                    continue;
                }
                if(letter=='|'){written.Append('|');}
                sets|=letter=='[';
                written.Append(letter);
                single|=letter=='_';
                last=letter;
            }
            match=TextLiteral(written.ToString());
            if(ansi&&last!='%'){
                // varchar の LIKE は、値の後ろに余った空白を無視する。空白にも合う終わり方では、どこまで余りかが決まらない。
                if(constant.Length>0&&(last is ' ' or '_'||last==']'&&constant[start]=='['&&SqlLike.IsUnicodeMatch(" ",constant[start..],rules)==true)){
                    throw new NotSupportedException("空白か _ で終わる varchar の LIKE は、後ろの空白の扱いが違うため書けません。");
                }
                text="RTRIM("+text+")";
            }
            var native=!sets&&!marked;
            if(!sets&&marked&&this.guards is not null&&!single&&constant.All(char.IsAscii)){
                // 表の式では補助の関数を呼べない。探す文字のすぐ後ろに濁点などが付いた行だけは、答えが変わるので断る。
                var letters=string.Concat(constant.Where(char.IsAsciiLetterOrDigit).SelectMany(static letter=>new[]{char.ToLowerInvariant(letter),char.ToUpperInvariant(letter)}).Concat(constant.Where(static letter=>!char.IsAsciiLetterOrDigit(letter)&&letter!='%'))
                    .SelectMany(static letter=>letter is >'!' and <='~'?new[]{letter,(char)(letter+0xFEE0)}:[letter]).Distinct().OrderBy(static letter=>letter=='-').ThenBy(static letter=>letter));
                if(letters.IndexOfAny(['[',']','\\','^','&','$','{','}','\''])>=0||letters.Any(char.IsControl)){throw new NotSupportedException("LIKE の記号に、濁点などが付いた値を見分けられません。");}
                if(letters.Length!=0){this.guards.Add("NOT REGEXP_LIKE("+text+",_utf8mb4'["+letters+"]["+MySqlSupport.Following+"]|[[:Grapheme_Cluster_Break=Prepend:]]["+letters+"]',_utf8mb4'c')");}
                native=true;
            }
            if(native){return Native();}
            // 付く文字のある値だけを、補助の関数で比べる。式の中に書いた正規表現は1回だけ作られるので、列なら速い。値を2度書くので、列だけにする。
            if(!sets&&value is NativeColumnExpression&&constant.All(static letter=>!char.IsSurrogate(letter)&&StringInfo.GetNextTextElementLength("a"+letter)==1&&StringInfo.GetNextTextElementLength(letter+"a")==1)){
                return "(CASE WHEN REGEXP_LIKE("+text+",_utf8mb4'"+MySqlSupport.Joining+"',_utf8mb4'c') THEN "+Helper()+" ELSE "+Native()+" END)";
            }

            string Native(){
                var utf16=halves&&(single||constant.Any(char.IsSurrogate));
                return "("+(utf16?Support("utf16_units",text):text)+" COLLATE "+rule+" LIKE "+(utf16&&constant.Any(char.IsSurrogate)?Support("utf16_units",match):match)+" ESCAPE '|')";
            }
        }else{
            if(ansi||escape is not null){throw new NotSupportedException("定数でない形の varchar の LIKE は、後ろの空白の扱いが違うため書けません。");}
            match="REPLACE("+this.Text(pattern,this.Expression(pattern,qualifier))+",'|','||')";
        }
        return Helper();

        string Helper()=>Support(MySqlSupport.LikeName(rule),text,match,halves?"1":"0",escape is null&&rules.SplitsLastCharacter?"1":"0");
        // 範囲の順は、C# と同じと確かめた文字だけで書く。
        void RequireOrder(string body){
            if(rules.IsBinary){
                if(body.Any(static letter=>letter>='\uD800')){throw new NotSupportedException("LIKE の [ ] の中の文字の順が、MySQL と違います。");}
                return;
            }
            for(var index=body.StartsWith('^')?2:1;index+1<body.Length;index++){
                if(body[index]!='-'){continue;}
                if(!MySqlSupport.rangeEnds.Contains(body[index-1],StringComparison.Ordinal)||!MySqlSupport.rangeEnds.Contains(body[index+1],StringComparison.Ordinal)){throw new NotSupportedException("LIKE の [ ] の中の文字の順が、MySQL と違うことがあります。");}
                index+=2;
            }
        }
    }
    private static string DatePart(string part)=>part.ToLowerInvariant() switch{
        "yy" or "yyyy" or "year"=>"year","qq" or "q" or "quarter"=>"quarter","mm" or "m" or "month"=>"month","dy" or "y" or "dayofyear"=>"dayofyear","dd" or "d" or "day"=>"day",
        "wk" or "ww" or "week"=>"week","hh" or "hour"=>"hour","mi" or "n" or "minute"=>"minute","ss" or "s" or "second"=>"second","ms" or "millisecond"=>"millisecond",
        "isowk" or "isoww" or "iso_week"=>"iso_week",_=>throw new NotSupportedException("日付のこの単位は、MySQL の形で書けません。 "+part)
    };
    private string Function(string name,string? part,ImmutableArray<NativeExpression> operands,NativeSqlOperator expression,string? qualifier){
        var type=this.types.Get(expression);
        string Value(int index)=>this.Expression(operands[index],qualifier);
        string Characters(int index)=>this.Text(operands[index],Value(index));
        string Whole(int index)=>this.ConvertTo(operands[index],qualifier,SqlTypeRules.Int);
        SqlTypeDescriptor Of(int index)=>this.types.Get(operands[index]);
        bool Utf16(int index)=>this.CountsUtf16(Of(index))&&!this.IsAscii(operands[index]);
        // 負でない定数。負の長さは、SQL Server ではエラーになる。
        int? Size(int index)=>operands[index] is NativeConstantExpression{Value:int and>=0 and var size}?size:null;
        switch(name){
            case "LTRIM" or "RTRIM" or "TRIM" when operands.Length==1:return name+"("+Characters(0)+")";
            case "UPPER" or "LOWER" when operands.Length==1:return Support(name.ToLowerInvariant(),Characters(0));
            case "LEN" when operands.Length==1:{
                var trimmed="RTRIM("+(Of(0).Name is "char" or "nchar"?Value(0):Characters(0))+")";
                return Utf16(0)?Utf16Length(trimmed):"CHAR_LENGTH("+trimmed+")";
            }
            case "DATALENGTH" when operands.Length==1:{
                var from=Of(0);
                if(SqlTypeRules.IsBinary(from)){return "LENGTH("+Value(0)+")";}
                if(!SqlTypeRules.IsUnicode(from)&&SqlCollation.Get(this.Collation(from)).CodePage!=1252){throw new NotSupportedException("varchar の長さをバイトで数える文字コードは、MySQL では数え方が違います。");}
                return SqlTypeRules.IsUnicode(from)?"LENGTH(CONVERT("+Characters(0)+" USING utf16))":"CHAR_LENGTH("+Characters(0)+")";
            }
            // MySQL は、0 文字目からだと空を返し、負の位置は後ろから数える。
            case "SUBSTRING" when operands.Length==3&&SqlTypeRules.IsString(Of(0)):
                return !Utf16(0)&&operands[1] is NativeConstantExpression{Value:int and>0}&&Size(2) is not null?"SUBSTRING("+Characters(0)+","+Whole(1)+","+Whole(2)+")"
                    :Support("utf16_substring",Characters(0),Whole(1),Whole(2));
            case "LEFT" when operands.Length==2:
                return !Utf16(0)&&Size(1) is not null?"LEFT("+Characters(0)+","+Whole(1)+")":Support("utf16_substring",Characters(0),"1",Whole(1));
            case "RIGHT" when operands.Length==2:
                return !Utf16(0)&&Size(1) is not null?"RIGHT("+Characters(0)+","+Whole(1)+")":Support("utf16_right",Characters(0),Whole(1));
            case "REPLICATE" when operands.Length==2:{
                var count=Size(1);
                var repeated="REPEAT("+Characters(0)+","+Whole(1)+")";
                if(count is null){repeated="(CASE WHEN "+Whole(1)+">=0 THEN "+repeated+" END)";}
                var length=Of(0).Length is>0 and var unit?(int)Math.Min((long)unit*(count??int.MaxValue),int.MaxValue):-1;
                return length<0?repeated:this.Limited(repeated,Of(0),length);
            }
            case "SPACE" when operands.Length==1&&Size(0) is{} spaces:return this.Limited("REPEAT(' ',"+Whole(0)+")",SqlTypeRules.VarChar(1,null),spaces);
            case "REPLACE" when operands.Length==3&&SqlCollation.Get(this.Collation(type)).IsBinary:return "REPLACE("+Characters(0)+","+Characters(1)+","+Characters(2)+")";
            case "REPLACE":throw new NotSupportedException("MySQL の REPLACE は、いつも大文字と小文字を区別します。区別しない照合順序の置き換えは書けません。");
            case "CHARINDEX":throw new NotSupportedException("MySQL の LOCATE は、照合順序で等しくてもバイト数の違う文字を見つけません。位置を探す関数は書けません。");
            case "CONCAT" when operands.Length>=2:{
                // MySQL の CONCAT は、1つでも NULL なら NULL になる。SQL Server は空の文字とみなす。
                var text="CONCAT("+string.Join(",",operands.Select((operand,index)=>{
                    if(SqlTypeRules.IsNull(Of(index))){return "''";}
                    var item=SqlTypeRules.IsString(Of(index))?Characters(index):this.ToText(operand,Value(index),Of(index),SqlTypeRules.NVarChar(-1,null),null);
                    return operand is NativeConstantExpression?item:"COALESCE("+item+",'')";
                }))+")";
                var lengths=operands.Select((_,index)=>SqlTypeRules.IsNull(Of(index))?0:SqlTypeRules.IsString(Of(index))?Of(index).Length??-1:longestNumber).ToArray();
                return this.Limited(text,operands.Any(operand=>SqlTypeRules.IsUnicode(this.types.Get(operand)))?SqlTypeRules.NVarChar(-1,type.Collation):SqlTypeRules.VarChar(-1,type.Collation),lengths.Contains(-1)?-1:lengths.Sum());
            }
            case "ABS" or "FLOOR" or "CEILING" or "SIGN" when operands.Length==1:return this.Magnitude(name,operands[0],type,qualifier);
            case "ROUND" when operands.Length is 2 or 3&&operands.Skip(1).All(static operand=>operand is NativeConstantExpression{Value:int}):return this.Round(operands,type,qualifier);
            case "YEAR" or "MONTH" or "DAY" when operands.Length==1:return this.Extract(name.ToLowerInvariant(),operands[0],qualifier);
            case "DATEPART" when part is not null&&operands.Length==1:return this.Extract(part,operands[0],qualifier);
            case "DATEDIFF" or "DATEDIFF_BIG" when part is not null&&operands.Length==2:{
                if(part is not ("year" or "quarter" or "month" or "week" or "day" or "hour" or "minute" or "second" or "millisecond")){throw new NotSupportedException("日付のこの単位の差は、MySQL の形で書けません。 "+part);}
                if(Of(0).Name=="datetimeoffset"||Of(1).Name=="datetimeoffset"){throw LostOffset("日付の差を数える");}
                if(!SqlTypeRules.IsTemporal(Of(0))||!SqlTypeRules.IsTemporal(Of(1))){throw new NotSupportedException("日付でない値の差は書けません。");}
                var difference=Support("diff_"+part,Value(0),Value(1));
                return name=="DATEDIFF"&&part is "minute" or "second" or "millisecond"?Checked(SqlTypeRules.Int,difference):difference;
            }
            case "DATEADD" when part is not null&&operands.Length==2:return this.AddDate(part,operands[0],operands[1],qualifier);
            case "EOMONTH" when operands.Length==1&&SqlTypeRules.IsTemporal(Of(0)):return "LAST_DAY("+Value(0)+")";
            // 1つの文の中では、いつ読んでも同じ時刻になる。
            case "GETDATE" when operands.IsEmpty:return Support("datetime","NOW(6)");
            case "GETUTCDATE" when operands.IsEmpty:return Support("datetime","UTC_TIMESTAMP(6)");
            case "SYSUTCDATETIME" or "SYSDATETIMEOFFSET" when operands.IsEmpty:return "UTC_TIMESTAMP(6)";
            case "SYSDATETIME" when operands.IsEmpty:return "NOW(6)";
            default:throw new NotSupportedException("関数 "+name+" は、まだ MySQL の形で書けません。");
        }
    }
    // 文字にした数の、いちばん長い長さ。
    private const int longestNumber=42;
    private string Magnitude(string function,NativeExpression operand,SqlTypeDescriptor type,string? qualifier){
        var from=this.types.Get(operand);
        var text=this.Number(operand,qualifier);
        if(from.Name!=type.Name){text=this.ConvertValue(operand,this.Expression(operand,qualifier),from,type);}
        // 整数の丸めは、値が変わらない。
        if(SqlTypeRules.IsInteger(type)&&function is "FLOOR" or "CEILING"){return text;}
        text=function+"("+text+")";
        return SqlTypeRules.IsMoney(type)||type.Name=="int"&&function=="ABS"?Checked(type,text):text;
    }
    private string Round(ImmutableArray<NativeExpression> operands,SqlTypeDescriptor type,string? qualifier){
        var digits=(int)((NativeConstantExpression)operands[1]).Value!;
        var truncates=operands.Length==3&&(int)((NativeConstantExpression)operands[2]).Value!!=0;
        if(!SqlTypeRules.IsNumeric(this.types.Get(operands[0]))){throw new NotSupportedException("数ではない値の計算は書けません。");}
        var text=this.ConvertTo(operands[0],qualifier,type);
        var place=","+digits.ToString(CultureInfo.InvariantCulture)+")";
        if(type.Name=="float"){return Support("round_double",text,digits.ToString(CultureInfo.InvariantCulture),truncates?"1":"0");}
        if(SqlTypeRules.IsInteger(type)&&digits>=0){return text;}
        text=(truncates?"TRUNCATE(":"ROUND(")+text+place;
        // 桁の繰り上がりで、型に入らなくなることがある。
        return truncates?type.Name=="decimal"?Cast(text,Type(type)):text:Checked(type,text);
    }
    private string Extract(string part,NativeExpression operand,string? qualifier){
        var type=this.types.Get(operand);
        if(type.Name=="datetimeoffset"){throw LostOffset("年月日や時刻を取り出す");}
        if(!SqlTypeRules.IsTemporal(type)){throw new NotSupportedException("日付でない値の、日付の部分は書けません。 "+type);}
        var text=this.Expression(operand,qualifier);
        if(type.Name=="date"&&part is "hour" or "minute" or "second" or "millisecond"){throw new NotSupportedException("date には時刻がありません。");}
        return part switch{
            // YEAR は符号の無い数なので、そのまま引き算すると負の数でエラーになる。
            "year"=>"CAST(YEAR("+text+") AS SIGNED)",
            "quarter" or "month" or "day" or "dayofyear" or "hour" or "minute" or "second"=>part.ToUpperInvariant()+"("+text+")",
            "iso_week"=>"WEEK("+text+",3)",
            "millisecond"=>"(MICROSECOND("+text+") DIV 1000)",
            _=>throw new NotSupportedException("日付のこの部分は、設定で答えが変わるため書けません。 "+part)
        };
    }
    private string AddDate(string part,NativeExpression count,NativeExpression operand,string? qualifier){
        var type=this.types.Get(operand);
        if(type.Name=="datetimeoffset"){throw LostOffset("日付や時刻を足す");}
        if(!SqlTypeRules.IsTemporal(type)){throw new NotSupportedException("日付でない値には、日付の足し算を書けません。 "+type);}
        var time=part is "hour" or "minute" or "second" or "millisecond";
        if(type.Name=="date"&&time||type.Name=="smalldatetime"||type.Name=="datetime2"&&(type.Scale??7)<3&&part=="millisecond"||part is not ("year" or "quarter" or "month" or "day" or "week" or "dayofyear" or "hour" or "minute" or "second" or "millisecond")){
            throw new NotSupportedException("この日付の足し算は、MySQL の形で書けません。 "+part+" "+type);
        }
        // 9999年を超えたらエラーにする。datetime は 1753年より前もエラー。
        var moved=Support("add_"+(part=="dayofyear"?"day":part),this.Expression(operand,qualifier),this.ConvertTo(count,qualifier,SqlTypeRules.Int));
        return type.Name switch{"datetime"=>Support("datetime",moved),"date"=>"DATE("+moved+")",_=>moved};
    }
}
