using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.PostgreSql;

internal sealed partial class PostgreSqlWriter{
    private const string Support=PostgreSqlSupport.Schema+".";
    // varchar は8000バイト、nvarchar は4000文字で切れる(max を除く)。
    private const int maximumAnsi=8000;
    private const int maximumUnicode=4000;
    private protected override string Expression(NativeExpression expression,string? qualifier=null){
        var text=expression switch{
            NativeLocalExpression local=>this.Expression(local.Expression,qualifier),
            NativeConstantExpression constant=>this.Constant(constant.Value),
            // 小数点より下の無い decimal。そのまま書くと整数になる。
            NativeSqlOperator{Operator:"DecimalLiteral",Operands:[NativeConstantExpression{Value:decimal number}]}=>"("+this.Constant(number)+"::numeric)",
            NativeUnaryExpression{Operator:"-"} unary=>"(-"+this.Number(unary.Operand,qualifier)+")",
            NativeUnaryExpression{Operator:not "!"} unary=>throw new NotSupportedException("この演算子は PostgreSQL の形で書けません。 "+unary.Operator),
            NativeBinaryExpression binary=>this.BinaryText(binary,qualifier),
            NativeGroupedAggregate or NativeWindowFunction or NativeScalarQuery=>this.Ungrouped(()=>base.Expression(expression,qualifier)),
            NativeScalarCall call=>this.Call(call,qualifier),
            NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"ROWCOUNT"}]}=>this.ReadRowCount(),
            NativeSqlOperator{Operator:"GlobalVariable",Operands:[NativeConstantExpression{Value:"IDENTITY"}]}=>this.ReadIdentity(true),
            NativeSqlOperator{Operator:"Function",Operands:[NativeConstantExpression{Value:"SCOPE_IDENTITY"}]}=>this.ReadIdentity(false),
            _=>base.Expression(expression,qualifier)
        };
        return this.groupKeys?.GetValueOrDefault(text)??text;
    }
    private string Call(NativeScalarCall call,string? qualifier){
        var function=source.Function(call.Schema,call.Name)??throw new NotSupportedException("呼び出す関数の宣言が見つかりません。 "+call.Schema+"."+call.Name);
        if(function.Parameters.Length!=call.Arguments.Length){throw new NotSupportedException("引数の数が宣言と違います。 "+call.Schema+"."+call.Name);}
        if(this.rule!=TableRule.None){this.RuleFunction(function);}
        return this.Relation(call.Schema,call.Name)+"("+string.Join(",",call.Arguments.Select((argument,index)=>this.ConvertTo(argument,qualifier,this.ParameterType(function.Parameters[index]))))+")";
    }

    // ---- 定数 ----
    private string Constant(object? value){
        var text=this.Literal(value);
        // SQL Server は、int に入らない整数を decimal として読む。
        return NativeExpressionTypes.Constant(value) is{Name:"decimal"}&&!text.Contains('.',StringComparison.Ordinal)?text+"::numeric":text;
    }
    internal override string Literal(object? value)=>value switch{
        null=>"NULL",
        string text=>TextLiteral(text),
        char character=>TextLiteral(character.ToString()),
        bool boolean=>boolean?"true":"false",
        int.MinValue=>"(-2147483648)::integer",
        byte or sbyte or short or ushort or int or uint or long or ulong or decimal=>Signed(Convert.ToString(value,CultureInfo.InvariantCulture)!),
        float number when float.IsFinite(number)=>"'"+number.ToString("R",CultureInfo.InvariantCulture)+"'::real",
        double number when double.IsFinite(number)=>"'"+number.ToString("R",CultureInfo.InvariantCulture)+"'::double precision",
        byte[] bytes=>"'\\x"+Convert.ToHexString(bytes)+"'::bytea",
        _=>throw new NotSupportedException("定数を PostgreSQL の形で書けません。 "+value.GetType())
    };
    private static string Signed(string number)=>number.StartsWith('-')?"("+number+")":number;
    private static string TextLiteral(string text){
        if(text.Contains('\0',StringComparison.Ordinal)){throw new NotSupportedException("PostgreSQL の文字には、番号0の文字を入れられません。");}
        for(var index=0;index<text.Length;index++){
            if(!char.IsSurrogate(text[index])){continue;}
            if(!char.IsSurrogatePair(text,index)){throw new NotSupportedException("1文字の途中で切れた文字は、PostgreSQL の文字にできません。");}
            index++;
        }
        return "'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
    }

    // ---- 比較 ----
    private string BinaryText(NativeBinaryExpression binary,string? qualifier){
        // 文字の番号の順を 0 と比べる式は、その順での文字どうしの比較。
        if(binary is{Left:NativeSqlOperator{Operator:NativeSqlOperator.PostgreSql+"CompareCodePoints",Operands:var texts},Right:NativeConstantExpression{Value:0},Operator:"<" or "<=" or ">" or ">=" or "==" or "!="}){
            return "("+this.CodePoints(texts[0],qualifier)+" "+(binary.Operator switch{"=="=>"=","!="=>"<>",_=>binary.Operator})+" "+this.CodePoints(texts[1],qualifier)+")";
        }
        var (left,right)=(this.Expression(binary.Left,qualifier),this.Expression(binary.Right,qualifier));
        if(binary.Operator is "&&" or "||"){return "("+left+(binary.Operator=="&&"?" AND ":" OR ")+right+")";}
        if(!binary.UsesSqlNullSemantics&&binary.Operator is "==" or "!="){
            var missing=binary.Operator=="=="?" IS NULL)":" IS NOT NULL)";
            if(binary.Right is NativeConstantExpression{Value:null}){return "("+left+missing;}
            if(binary.Left is NativeConstantExpression{Value:null}){return "("+right+missing;}
        }
        if(binary.OrdinalText){
            return "("+this.Text(binary.Left,left)+" COLLATE \"C\" IS "+(binary.Operator=="!="?"":"NOT ")+"DISTINCT FROM "+this.Text(binary.Right,right)+" COLLATE \"C\")";
        }
        var operation=binary.Operator switch{"==" or "="=>"=","!="=>"<>","<" or "<=" or ">" or ">="=>binary.Operator,_=>throw new NotSupportedException("この演算子は PostgreSQL の形で書けません。 "+binary.Operator)};
        return "("+this.Comparison(operation,binary.Left,left,binary.Right,right,binary.SqlCollation??binary.Text?.Collation,binary.Text?.IgnoresTrailingSpaces)+")";
    }
    private protected override void Compare(NativeBinaryExpression binary,ref string left,ref string right)=>throw new InvalidOperationException();
    private protected override string SameText(string left,string right)=>throw new InvalidOperationException();
    private protected override string KeyEquals(NativeJoinKey key,string left,string right)=>this.Comparison("=",key.Left,left,key.Right,right,null,null);
    private string Comparison(string operation,NativeExpression left,string leftText,NativeExpression right,string rightText,string? collation,bool? ignoresTrailingSpaces){
        var (first,second)=(this.types.Get(left),this.types.Get(right));
        if(SqlTypeRules.IsNull(first)||SqlTypeRules.IsNull(second)){return leftText+" "+operation+" "+rightText;}
        if(IsCharacters(first)&&IsCharacters(second)){return this.TextComparison(operation,left,leftText,right,rightText,collation,ignoresTrailingSpaces);}
        // bit と 0・1 の比較は、boolean どうしの比較にする。
        if(first.Name=="bit"&&Flag(right) is{} flag){return leftText+" "+operation+" "+flag;}
        if(second.Name=="bit"&&Flag(left) is{} other){return other+" "+operation+" "+rightText;}
        var common=NativeTypeSource.Common(first,second);
        if(SqlTypeRules.IsBinary(common)||common.Name is "sql_variant" or "xml"){throw new NotSupportedException("比べ方が製品で違うため、比べられません。 "+common);}
        if(common.Name=="uniqueidentifier"&&operation is not ("=" or "<>")){throw new NotSupportedException("uniqueidentifier の大小は、製品で違います。");}
        RequireSameDigits(left,first,right,second);
        // 同じ種類の値は PostgreSQL もそのまま比べる。real だけは、もう片方を real にする。
        var plain=SqlTypeRules.IsNumeric(first)&&SqlTypeRules.IsNumeric(second)&&common.Name!="real"||SqlTypeRules.IsTemporal(first)&&SqlTypeRules.IsTemporal(second)||first.Name==second.Name;
        if(plain){return leftText+" "+operation+" "+rightText;}
        if(IsCharacters(first)!=IsCharacters(second)&&!SqlTypeRules.IsInteger(common)&&common.Name!="float"
            &&(IsCharacters(first)?left:right) is not NativeConstantExpression{Value:string}){
            throw new NotSupportedException("文字と "+common+" の比較は、文字の読み方が製品で違うため書けません。");
        }
        return this.ConvertValue(left,leftText,first,common)+" "+operation+" "+this.ConvertValue(right,rightText,second,common);

        static string? Flag(NativeExpression expression)=>expression is NativeConstantExpression{Value:var value}?value switch{true or 1=>"true",false or 0=>"false",_=>null}:null;
    }
    private string TextComparison(string operation,NativeExpression left,string leftText,NativeExpression right,string rightText,string? collation,bool? ignoresTrailingSpaces){
        var (first,second)=(this.types.Get(left).Collation,this.types.Get(right).Collation);
        if(collation=="DATABASE_DEFAULT"){collation=source.DefaultCollation;}
        if(collation is null&&first is not null&&second is not null&&!first.Equals(second,StringComparison.OrdinalIgnoreCase)){
            throw new NotSupportedException("照合順序の違う文字どうしは比べられません。 "+first+","+second);
        }
        collation??=first??second??source.DefaultCollation;
        var trims=ignoresTrailingSpaces??SqlCollation.Get(collation).IgnoresTrailingSpaces;
        // 列に付いている照合順序で比べることになるなら、書かない。
        var known=source.Catalog is not null&&(Follows(left)||Follows(right))&&(Follows(left)||Neutral(left))&&(Follows(right)||Neutral(right));
        var (a,b)=(Side(left,leftText),Side(right,rightText));
        if(operation is not ("=" or "<>")&&SqlCollation.Get(collation).IsBinary){
            if(SqlTypeRules.IsUnicode(this.types.Get(left))||SqlTypeRules.IsUnicode(this.types.Get(right))){return Utf16Order(a)+" "+operation+" "+Utf16Order(b);}
        }
        if(!known){
            var rule=" COLLATE "+PostgreSqlSupport.Collation(collation);
            if(left is NativeConstantExpression&&right is not NativeConstantExpression){b+=rule;}else{a+=rule;}
        }
        return a+" "+operation+" "+b;

        bool Follows(NativeExpression expression)=>expression is NativeColumnExpression&&this.types.Get(expression).Collation?.Equals(collation,StringComparison.OrdinalIgnoreCase)==true;
        static bool Neutral(NativeExpression expression)=>expression is NativeConstantExpression or NativeParameterExpression;
        string Side(NativeExpression expression,string text)=>!trims?this.Text(expression,text)
            :expression is NativeConstantExpression{Value:string or char} constant?TextLiteral(constant.Value.ToString()!.TrimEnd(' ')):"rtrim("+text+")";
    }

    // ---- 文字の値 ----
    /// <summary>文字の値。char(n) は、PostgreSQL では使うときに後ろの空白が消えるので、足し直す。</summary>
    private string Text(NativeExpression expression,string text){
        var type=this.types.Get(expression);
        return type.Name switch{
            "char"=>expression is NativeConstantExpression?text:FormattableString.Invariant($"rpad({text},{type.Length??1})"),
            "nchar"=>expression is NativeConstantExpression?text:FormattableString.Invariant($"(rtrim({text})||repeat(' ',{type.Length??1}-{Support}utf16_length(rtrim({text}))))"),
            _=>IsCharacters(type)||SqlTypeRules.IsNull(type)?text:throw new NotSupportedException("文字ではない値を、文字として使っています。 "+type)
        };
    }
    /// <summary>文字数を UTF-16 で数えるか。補助文字(絵文字など)を1文字と数える照合順序(_SC、_140_)と、補助文字を持てない varchar では数えない。</summary>
    private bool CountsUtf16(SqlTypeDescriptor type)=>SqlTypeRules.IsUnicode(type)&&!CountsCharacters(this.Collation(type));
    private static bool CountsCharacters(string collation)=>collation.Contains("_SC",StringComparison.OrdinalIgnoreCase)||collation.Contains("_140_",StringComparison.Ordinal);
    private static string Head(string text,int length)=>FormattableString.Invariant($"{Support}utf16_substring({text},1,{length})");
    // 補助文字も、varchar に入らない文字も現れないと分かる値。
    private bool IsAscii(NativeExpression expression)=>expression switch{
        NativeConstantExpression{Value:var value}=>value is not (string or char)||value.ToString()!.All(char.IsAscii),
        NativeSqlConversion conversion=>!IsCharacters(this.types.Get(conversion.Operand))||this.IsAscii(conversion.Operand),
        NativeSqlOperator{Operator:"Case",Operands:[_,var first,var second]}=>this.IsAscii(first)&&this.IsAscii(second),
        NativeSqlOperator{Operator:"IntegerSwitch"} choice=>choice.Operands.Where((_,index)=>index%2==1||index==choice.Operands.Length-1).All(this.IsAscii),
        NativeSqlOperator{Operator:"Concat" or "ConcatStrings" or "Coalesce" or "IsNullValue" or "NonNullLiteral"} joined=>joined.Operands.All(this.IsAscii),
        _=>!IsCharacters(this.types.Get(expression))
    };

    // ---- 型の変換 ----
    private protected override string Conversion(NativeSqlConversion conversion,string? qualifier)=>
        this.ConvertValue(conversion.Operand,this.Expression(conversion.Operand,qualifier),this.types.Get(conversion.Operand),this.types.Get(conversion),conversion.Style);
    private string ConvertTo(NativeExpression expression,string? qualifier,SqlTypeDescriptor to)=>this.ConvertValue(expression,this.Expression(expression,qualifier),this.types.Get(expression),to);
    private static string Money(string text,SqlTypeDescriptor type)=>Support+(type.Name=="money"?"to_money(":"to_smallmoney(")+text+")";
    /// <summary>型 from の値を型 to へ変換する。expression は値の元の式で、定数かどうかを見る。</summary>
    private string ConvertValue(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to,int? style=null){
        if(SqlTypeRules.IsNull(from)){return "NULL::"+Type(to);}
        if(SqlTypeRules.IsNull(to)){return text;}
        if(from.Name=="xml"||to.Name=="xml"){return from.Name==to.Name?text:throw new NotSupportedException("xml とほかの型の変換は、文字の書き方が製品で違うため書けません。");}
        if(IsCharacters(to)){return IsCharacters(from)?this.TextToText(expression,text,from,to):this.ToText(text,from,to,style);}
        if(SqlTypeRules.IsTemporal(to)||to.Name=="time"){return ToTemporal(expression,text,from,to,style);}
        if(style is not (null or 0)){throw Unknown();}
        var name=Type(to);
        var plain=text;
        switch(from.Name){
            case "bit" when to.Name=="bit":return text;
            case "bit":plain=text+"::integer";break;
            case "char" or "varchar" or "text" or "nchar" or "nvarchar" or "ntext":
                plain=to.Name switch{
                    "tinyint" or "smallint" or "int" or "bigint"=>Support+"to_bigint("+this.Text(expression,text)+")",
                    "decimal"=>Support+"to_numeric("+this.Text(expression,text)+")",
                    "float" or "real"=>Support+"to_double("+this.Text(expression,text)+")",
                    "uniqueidentifier" when expression is NativeConstantExpression{Value:string constant}&&Guid.TryParseExact(constant,"D",out _)=>text,
                    _=>throw Unknown()
                };
                break;
            case "uniqueidentifier" when to.Name=="uniqueidentifier":return text;
            case "binary" or "varbinary" when SqlTypeRules.IsBinary(to):
                return to.Length is null or -1||from.Length is>0&&from.Length<=to.Length&&to.Name=="varbinary"?text:to.Name=="varbinary"?FormattableString.Invariant($"substring({text},1,{to.Length})"):throw Unknown();
            case "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "money" or "smallmoney" or "float" or "real":break;
            default:throw Unknown();
        }
        var numeric=SqlTypeRules.IsNumeric(from);
        switch(to.Name){
            case "bit" when numeric:return "("+text+" <> 0)";
            case "tinyint" or "smallint" or "int" or "bigint":
                if(from.Name==to.Name){return text;}
                if(SqlTypeRules.IsMoney(from)){plain="round("+text+")";}
                // PostgreSQL の変換は四捨五入する。SQL Server は切り捨てる。
                else if(from.Name is "decimal" or "float" or "real"){plain="trunc("+text+")";}
                return to.Name=="tinyint"?plain+"::smallint::"+name:Cast(plain,name);
            case "decimal" when to==NativeTypeSource.OpenDecimal&&from.Name is not("float" or "real"):return from.Name=="decimal"?text:Cast(plain,name);
            case "decimal":
                if(from.Name=="decimal"&&from!=NativeTypeSource.OpenDecimal&&from.Precision==to.Precision&&from.Scale==to.Scale){return text;}
                return (from.Name is "float" or "real"?Support+"to_exact("+text+")":plain)+"::"+name;
            case "money" or "smallmoney" when from.Name is not ("char" or "varchar" or "text" or "nchar" or "nvarchar" or "ntext"):
                if(from.Name==to.Name||from.Name=="smallmoney"){return text;}
                return Money(from.Name is "float" or "real"?Support+"to_exact("+text+")":plain,to);
            case "float" or "real":return from.Name==to.Name?text:Cast(plain,name);
            case "uniqueidentifier":return Cast(plain,name);
            default:throw Unknown();
        }
        NotSupportedException Unknown()=>new("この型の変換は、同じ答えになる書き方が PostgreSQL にありません。 "+from+" → "+to+(style is null?"":" (書式 "+style.Value.ToString(CultureInfo.InvariantCulture)+")"));
    }
    private string TextToText(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to){
        var limit=to.Length is>0?to.Length.Value:-1;
        var fixedLength=to.Name is "char" or "nchar";
        if(fixedLength&&from.Name==to.Name&&from.Length==to.Length){return text;}
        if(expression is NativeConstantExpression{Value:string constant}&&constant.All(char.IsAscii)){
            text=TextLiteral(limit>=0&&constant.Length>limit?constant[..limit]:constant);
            return fixedLength?text+"::"+Type(to):text;
        }
        var ascii=this.IsAscii(expression);
        text=this.Text(expression,text);
        if(!SqlTypeRules.IsUnicode(to)&&!ascii){
            var page=SqlCollation.Get(this.Collation(from)).CodePage;
            // 文字コードに無い文字は、SQL Server では ? などに変わる。黙って違う値にしないで、実行したときのエラーにする。
            if(SqlTypeRules.IsUnicode(from)&&page==1252){text=Support+"to_windows1252("+text+")";}
            // 932 と UTF-8 の varchar の長さは、文字数でなくバイト数。
            else if(page!=1252&&(SqlTypeRules.IsUnicode(from)||limit>=0&&(from.Length is not>0||from.Length>limit))){throw new NotSupportedException("varchar の長さをバイトで数える文字コードへの変換は、PostgreSQL にはありません。 "+to);}
        }
        if(fixedLength){return (this.CountsUtf16(to)&&!ascii?Head(text,limit):text)+"::"+Type(to);}
        if(limit<0||from.Length is>0&&from.Length<=limit){return text;}
        return this.CountsUtf16(from)&&!ascii?Head(text,limit):text+"::"+Type(to);
    }
    // 数・日付・GUID から文字へ。
    private string ToText(string text,SqlTypeDescriptor from,SqlTypeDescriptor to,int? style){
        string value;
        // 入りきらないときの答えが決まっている型だけ、その答えを持つ。
        var (longest,instead)=(0,"NULL");
        switch(from.Name){
            case "bit" when style is null or 0:(value,longest)=(text+"::integer::text",1);break;
            case "tinyint" or "smallint" or "int" or "bigint" when style is null or 0:
                (value,longest)=(text+"::text",from.Name switch{"tinyint"=>3,"smallint"=>6,"int"=>11,_=>20});
                if(from.Name!="bigint"&&!SqlTypeRules.IsUnicode(to)){instead="'*'";}
                break;
            case "decimal" when style is null or 0&&from!=NativeTypeSource.OpenDecimal:(value,longest)=(text+"::text",(from.Precision??18)+3);break;
            case "money" or "smallmoney" when style is null or 0 or 2:(value,longest)=(style==2?text+"::text":"round("+text+",2)::text",21);break;
            case "uniqueidentifier" when style is null&&to.Length is -1 or null or>=36:(value,longest)=("upper("+text+"::text)",36);break;
            case "date" or "datetime" or "datetime2" or "smalldatetime":(value,longest)=(DateText(text,from,style),0);break;
            default:throw new NotSupportedException("この型を文字にする書き方が、PostgreSQL にありません。 "+from+(style is null?"":" (書式 "+style.Value.ToString(CultureInfo.InvariantCulture)+")"));
        }
        if(to.Length is>0 and var limit&&limit<longest){value=FormattableString.Invariant($"{Support}fit({value},{limit},{instead})");}
        // SQL Server は、金額を長さの決まった文字にするときだけ、右へ寄せる。
        if(from.Name is "money" or "smallmoney"&&to.Name is "char" or "nchar"){value=FormattableString.Invariant($"lpad({value},{to.Length??1})");}
        // 日付は、入りきらない分が切れる。
        return to.Name is "char" or "nchar"||longest==0&&to.Length>0?value+"::"+Type(to):value;
    }
    private static string DateText(string text,SqlTypeDescriptor from,int? style){
        var date=from.Name=="date";
        var digits=from.Name switch{"datetime"=>3,"datetime2"=>from.Scale??7,_=>0};
        // 桁は6まで書ける。7桁目は、PostgreSQL の値には無い。
        var fraction=digits==0?"":FormattableString.Invariant($".FF{Math.Min(digits,6)}");
        var format=style switch{
            101=>"MM/DD/YYYY",102=>"YYYY.MM.DD",103=>"DD/MM/YYYY",104=>"DD.MM.YYYY",105=>"DD-MM-YYYY",110=>"MM-DD-YYYY",111=>"YYYY/MM/DD",112=>"YYYYMMDD",23=>"YYYY-MM-DD",
            20 or 120=>date?"YYYY-MM-DD":"YYYY-MM-DD HH24:MI:SS",
            21 or 25 or 121 when from.Name!="smalldatetime"=>date?"YYYY-MM-DD":"YYYY-MM-DD HH24:MI:SS"+fraction,
            null or 0 when from.Name is "date" or "datetime2"=>date?"YYYY-MM-DD":"YYYY-MM-DD HH24:MI:SS"+fraction,
            8 or 108 when !date=>"HH24:MI:SS",
            _=>throw new NotSupportedException("日付を文字にするこの書式は、まだ PostgreSQL の形で書けません。 "+from+" "+(style??0).ToString(CultureInfo.InvariantCulture))
        };
        var value="to_char("+text+(date?"::timestamp":"")+",'"+format+"')";
        return digits==7&&format.Contains(".FF",StringComparison.Ordinal)?"("+value+"||'0')":value;
    }
    private static string ToTemporal(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to,int? style){
        if(IsCharacters(from)&&expression is NativeConstantExpression{Value:string constant}){return DateLiteral(constant,to,style);}
        if(from.Name=="time"&&to.Name=="time"&&(from.Scale??7)<=(to.Scale??7)){return text;}
        if(!SqlTypeRules.IsTemporal(from)||style is not (null or 0)){throw new NotSupportedException("この値を日付へ変換する書き方が、PostgreSQL にありません。 "+from+" → "+to);}
        if(from.Name==to.Name&&(from.Scale??7)<=(to.Scale??7)){return text;}
        if(to.Name=="time"){throw new NotSupportedException("この値を時刻へ変換する書き方が、PostgreSQL にありません。 "+from+" → "+to);}
        return to.Name switch{
            "date"=>text+"::date",
            "datetime"=>from.Name=="smalldatetime"?text+"::"+Type(to):Support+"to_datetime("+text+")",
            "datetime2" when from.Name is "date" or "smalldatetime"=>text+"::"+Type(to),
            "datetime2" when from.Name=="datetime2"||(to.Scale??7)<=3=>Support+"checked("+text+"::"+Type(to)+")",
            "datetime2"=>throw new NotSupportedException("datetime の時刻は 1/300 秒ごとなので、桁の多い datetime2 へは同じ値にできません。"),
            _=>throw new NotSupportedException("この値を日付へ変換する書き方が、PostgreSQL にありません。 "+from+" → "+to)
        };
    }
    // 日付の定数は、書くときに読む。読み方が設定で変わる書き方は断る。
    private static string DateLiteral(string text,SqlTypeDescriptor to,int? style){
        if(to.Name=="time"&&style==126&&TimeOnly.TryParseExact(text,"HH:mm:ss.FFFFFFF",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)&&time.Ticks%10==0){
            return "time '"+time.ToString("HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture)+"'";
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
        if(to.Name=="date"){return "date '"+value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+"'";}
        var digits=to.Name=="datetime"?3:Math.Min(to.Scale??7,(byte)6);
        if(value.Ticks%(long)Math.Pow(10,7-digits)!=0||to.Name=="datetime"&&(value.Year<1753||value.Millisecond%10 is not (0 or 3 or 7))){throw new NotSupportedException("日付の定数の桁が、型に入りません。 "+text+" → "+to);}
        return "timestamp '"+value.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF",CultureInfo.InvariantCulture)+"'";
    }

    // ---- 計算 ----
    private string Number(NativeExpression expression,string? qualifier){
        var type=this.types.Get(expression);
        return SqlTypeRules.IsNumeric(type)?this.Expression(expression,qualifier):throw new NotSupportedException("数ではない値の計算は書けません。 "+type);
    }
    private string Arithmetic(string operation,NativeSqlOperator expression,string? qualifier){
        var type=this.types.Get(expression);
        var (left,right)=(expression.Operands[0],expression.Operands[1]);
        if(!SqlTypeRules.IsNumeric(type)){throw new NotSupportedException("数ではない値の計算は書けません。 "+type);}
        var approximate=type.Name is "float" or "real";
        if(approximate&&operation=="Modulo"){throw new NotSupportedException("float の余りは、PostgreSQL にはありません。");}
        var (a,b)=(Side(left),Side(right));
        if(operation=="Divide"&&!SqlTypeRules.IsInteger(type)&&!approximate){
            var quotient=Quotient(a,b,type.Scale??0);
            return SqlTypeRules.IsMoney(type)?Money(quotient,type):type.Precision==38?quotient+"::"+Type(type):quotient;
        }
        var symbol=operation switch{"Add"=>"+","Subtract"=>"-","Multiply"=>"*","Divide"=>"/",_=>"%"};
        var text="("+a+symbol+b+")";
        if(SqlTypeRules.IsMoney(type)){return Money(text,type);}
        if(type.Name=="tinyint"){return text+"::"+TinyInt;}
        // 38桁に入らない分は、SQL Server が小数の桁を減らす。
        return type is{Name:"decimal",Precision:38}&&type!=NativeTypeSource.OpenDecimal?text+"::"+Type(type):text;

        // 途中の値が、結果の型より小さい型であふれないように、結果の型にそろえる。小数は桁が増えるだけなので、そのままでよい。
        string Side(NativeExpression operand){
            var from=this.types.Get(operand);
            var value=this.Expression(operand,qualifier);
            if(SqlTypeRules.IsNull(from)){return "NULL::"+Type(type);}
            if(IsCharacters(from)&&!SqlTypeRules.IsInteger(type)&&!approximate){throw new NotSupportedException("文字と "+type+" の計算は、文字の読み方が製品で違うため書けません。");}
            if(SqlTypeRules.IsInteger(type)||approximate){return this.ConvertValue(operand,value,from,type);}
            return SqlTypeRules.IsInteger(from)?value.EndsWith("::numeric",StringComparison.Ordinal)?value:value+"::numeric":from.Name=="bit"?value+"::integer::numeric":value;
        }
    }
    // SQL Server の小数の割り算は、決まった桁で切り捨てる。
    private static string Quotient(string left,string right,int scale){
        if(scale==0){return "div("+left+","+right+")";}
        var zeros=new string('0',scale);
        return "(div("+left+"*1"+zeros+","+right+")*0."+zeros[1..]+"1)";
    }
    private protected override string PartitionKey(NativeExpression key,string? qualifier)=>this.RowKey(key,this.Expression(key,qualifier),"組に分ける");
    // 前後の行の値を読む関数の結果は、読む値と代わりの値の、広い方の型になる。決まりを付けた型は、元の型に戻る。
    private protected override string Window(NativeWindowFunction window,string? qualifier)=>base.Window(window,qualifier)
        +(window.Function is "LAG" or "LEAD"&&this.types.Get(window) is{Name:"tinyint" or "smallint" or "real"} type?"::"+(type.Name=="tinyint"?TinyInt:Type(type)):"");
    // 代わりの値は、読む値の型へ直す。PostgreSQL は広い方の型を結果にするので、直さないと列の型が変わる。
    private protected override string WindowDefault(NativeWindowFunction window,string text){
        var (value,missing)=(this.types.Get(window.Operands[0]),this.types.Get(window.Operands[1]));
        // char(n) の代わりの値は、読む値が char(n) でなければ、後ろの空白が消える。
        if(missing.Name is "char" or "nchar"&&value.Name is not("char" or "nchar")){return this.Text(window.Operands[1],text);}
        return value.Name is "date" or "time"&&missing.Name!=value.Name?text+"::"+Type(value):text;
    }
    private protected override string Aggregate(string function,NativeExpression? operand,string text,bool distinct){
        if(function is "COUNT" or "COUNT_BIG"){
            var counted="count("+(distinct?"DISTINCT ":"")+(operand is null?"*":distinct?this.RowKey(operand,text,"数える"):text)+")"+this.Over;
            return function=="COUNT"?counted+"::integer":counted;
        }
        var type=this.types.Get(operand!);
        var result=NativeExpressionTypes.Aggregate(function,type)??throw new NotSupportedException("この型は集約できません。 "+type);
        if(function is "MIN" or "MAX"){
            if(type.Name is "bit" or "uniqueidentifier" or "xml"||SqlTypeRules.IsBinary(type)){throw new NotSupportedException("この型の最小と最大は、PostgreSQL の形で書けません。 "+type);}
            // 値は、いちばん前か後ろに並ぶ行から取る。
            if(this.IsUtf16Order(type)){
                if(this.Over.Length!=0){throw new NotSupportedException("文字の番号の順で比べる文字の最小と最大は、OVER を付けて PostgreSQL の形で書けません。");}
                return "(array_agg("+text+" ORDER BY "+Utf16Order(this.RowKey(type,text,"比べる"))+(function=="MIN"?"":" DESC")+") FILTER (WHERE "+text+" IS NOT NULL))[1]";
            }
            var extreme=function.ToLowerInvariant()+"("+text+(IsCharacters(type)&&(operand is not NativeColumnExpression||source.Catalog is null)?" COLLATE "+PostgreSqlSupport.Collation(this.Collation(type)):"")+")"+this.Over;
            return type.Name=="tinyint"?extreme+"::"+TinyInt:extreme;
        }
        if(type.Name=="real"){text+="::double precision";}
        var values=(distinct?"DISTINCT ":"")+text;
        var (total,count)=("sum("+values+")"+this.Over,"count("+values+")"+this.Over);
        var sum=result.Name switch{"int" or "bigint"=>total+"::"+Type(result),"money"=>Money(total,result),_=>total};
        if(function=="SUM"){return sum;}
        return result.Name switch{
            "int" or "bigint"=>"("+sum+"/"+count+")::"+Type(result),
            "float"=>"avg("+values+")"+this.Over,
            _=>Quotient(sum,count,result.Scale??4)
        };
    }

    // ---- 演算と関数 ----
    private protected override string Operator(NativeSqlOperator expression,string? qualifier){
        var operands=expression.Operands;
        switch(expression.Operator){
            case "Add" or "Subtract" or "Multiply" or "Divide" or "Modulo" when operands.Length==2:return this.Arithmetic(expression.Operator,expression,qualifier);
            case "Concat" when operands.Length==2:{
                var (first,second)=(this.types.Get(operands[0]),this.types.Get(operands[1]));
                var joined="("+this.Text(operands[0],this.Expression(operands[0],qualifier))+"||"+this.Text(operands[1],this.Expression(operands[1],qualifier))+")";
                return source.FromPostgreSql==true?joined:this.Limited(joined,this.types.Get(expression),first.Length is>0&&second.Length is>0?first.Length.Value+second.Length.Value:first.Length==-1||second.Length==-1?-1:null);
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
            case "Collate" or "GroupCollation" when operands is [var value,NativeConstantExpression{Value:string}]:{
                var text=this.Text(value,this.Expression(value,qualifier));
                var collation=this.Collation(this.types.Get(expression));
                return source.Catalog is not null&&value is NativeColumnExpression&&this.types.Get(value).Collation==collation?text:"("+text+" COLLATE "+PostgreSqlSupport.Collation(collation)+")";
            }
            case "IsNull" when operands.Length==1:return "("+this.Expression(operands[0],qualifier)+" IS NULL)";
            case "Exists" when operands is [NativeScalarQuery]:return "EXISTS "+this.Expression(operands[0],qualifier);
            case "BooleanValue" when operands.Length==1:return "("+this.Expression(operands[0],qualifier)+" IS TRUE)";
            case "Case" when operands.Length==3:return this.Choice(operands,expression,qualifier);
            case "IntegerSwitch" when operands.Length>=3&&operands.Length%2==1:return this.Choice(operands,expression,qualifier);
            case "Coalesce" or "IsNullValue" or "NonNullLiteral" when operands.Length==2:{
                var type=this.types.Get(expression);
                return SqlTypeRules.IsNull(this.types.Get(operands[0]))?this.ConvertTo(operands[1],qualifier,type)
                    :"COALESCE("+this.ConvertTo(operands[0],qualifier,type)+","+this.ConvertTo(operands[1],qualifier,type)+")";
            }
            case "Grouping" when operands.Length==1:return "GROUPING("+this.Ungrouped(()=>this.GroupKey(operands[0]))+")::smallint::"+TinyInt;
            // 元の LIKE の型を、共通の型へ直してから比べている。元の型のまま比べる。
            case "Like" when operands is [var whole,NativeSqlOperator{Operator:NativeSqlOperator.PostgreSql+"LikePattern",Operands:[var original]},NativeConstantExpression{Value:null or PostgreSqlTypes.TextCollation},NativeConstantExpression{Value:'\\'}]:
                return "("+this.CodePoints(whole,qualifier)+" LIKE "+this.CodePoints(original,qualifier)+")";
            case "Like" or "AnsiLike" when operands is [var value,var pattern,NativeConstantExpression{Value:null or string} rule,NativeConstantExpression{Value:null or char} escape]:
                return this.Like(value,pattern,(string?)rule.Value,(char?)escape.Value,expression.Operator=="AnsiLike",qualifier);
            default:return expression.Operator.StartsWith(NativeSqlOperator.PostgreSql,StringComparison.Ordinal)?this.Own(expression,qualifier)
                :throw new NotSupportedException("この演算は、PostgreSQL の形で書けません。 "+expression.Operator);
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
        return this.CountsUtf16(type)?Head(text,limit):FormattableString.Invariant($"left({text},{limit})");
    }
    private string Like(NativeExpression value,NativeExpression pattern,string? collation,char? escape,bool ansi,string? qualifier){
        var type=this.types.Get(value);
        var text=this.Text(value,this.Expression(value,qualifier));
        var wanted=collation is null or "DATABASE_DEFAULT"?collation is null?this.Collation(type):source.DefaultCollation:collation;
        var rules=SqlCollation.Get(wanted);
        // 文字の数え方は、比べるときの照合順序で決まる。
        var utf16=SqlTypeRules.IsUnicode(type)&&!CountsCharacters(wanted)&&wanted!=PostgreSqlTypes.TextCollation;
        if(escape is{} mark&&char.IsSurrogate(mark)){throw new NotSupportedException("LIKE の打ち消しの印に、絵文字などの半分は使えません。");}
        // 比べ方が文字の番号だけのときは、PostgreSQL の LIKE と同じ答えになる。ほかは、文字によって答えが変わるので、補助の関数で比べる。
        var native=rules.IsBinary;
        string match;
        if(pattern is NativeConstantExpression{Value:string constant}){
            var last=' ';
            var start=0;
            for(var index=0;index<constant.Length;index++){
                start=index;
                if(constant[index]==escape){
                    if(++index==constant.Length){throw new NotSupportedException("LIKE の最後の文字が、打ち消しの印です。");}
                    last='x';
                    if(constant[index]==' '){last=' ';}
                    continue;
                }
                last=constant[index];
                // [ ] の中では、打ち消しの印も普通の文字になる。閉じていない [ は、ただの文字。
                if(last!='['||index+2>=constant.Length||constant.IndexOf(']',index+2) is not(>=0 and var close)){continue;}
                native=false;
                if(rules.IsBinary&&constant.AsSpan(index,close-index).ContainsAnyInRange('\uD800','\uFFFF')){throw new NotSupportedException("LIKE の [ ] の中の文字の順が、PostgreSQL と違います。");}
                index=close;
            }
            match=TextLiteral(constant);
            if(ansi&&last!='%'){
                // varchar の LIKE は、値の後ろに余った空白を無視する。空白にも合う終わり方では、どこまで余りかが決まらない。
                if(constant.Length>0&&(last is ' ' or '_'||last==']'&&constant[start]=='['&&SqlLike.IsUnicodeMatch(" ",constant[start..],rules)==true)){
                    throw new NotSupportedException("空白か _ で終わる varchar の LIKE は、後ろの空白の扱いが違うため書けません。");
                }
                text="rtrim("+text+")";
            }
            // _ は UTF-16 の1つ分に合う。
            if(native&&utf16&&constant.Contains('_',StringComparison.Ordinal)){
                if(constant.Any(char.IsSurrogate)){match=Support+"utf16_units("+match+")";}
                text=Support+"utf16_units("+text+")";
            }
        }else{
            if(ansi||escape is not null){throw new NotSupportedException("定数でない形の varchar の LIKE は、後ろの空白の扱いが違うため書けません。");}
            native=false;
            match=this.Text(pattern,this.Expression(pattern,qualifier));
        }
        var rule=source.Catalog is not null&&value is NativeColumnExpression&&type.Collation==wanted?"":" COLLATE "+PostgreSqlSupport.Collation(wanted);
        var symbol=escape is null?"''":TextLiteral(escape.Value.ToString());
        return native?"("+text+rule+" LIKE "+match+" ESCAPE "+symbol+")":Support+"like_text("+text+rule+","+match+","+symbol+","+(utf16?"true":"false")
            +(!ansi&&escape is null&&rules.SplitsLastCharacter?","+TextLiteral(PostgreSqlSupport.CasedCollation(wanted)):"")+")";
    }
    private static string DatePart(string part)=>part.ToLowerInvariant() switch{
        "yy" or "yyyy" or "year"=>"year","qq" or "q" or "quarter"=>"quarter","mm" or "m" or "month"=>"month","dy" or "y" or "dayofyear"=>"dayofyear","dd" or "d" or "day"=>"day",
        "wk" or "ww" or "week"=>"week","hh" or "hour"=>"hour","mi" or "n" or "minute"=>"minute","ss" or "s" or "second"=>"second","ms" or "millisecond"=>"millisecond",
        "isowk" or "isoww" or "iso_week"=>"iso_week",_=>throw new NotSupportedException("日付のこの単位は、PostgreSQL の形で書けません。 "+part)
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
        string Searched(int index)=>this.Searched(operands[index],Characters(index),this.types.Get(expression));
        switch(name){
            case "LTRIM" or "RTRIM" when operands.Length==1:return name.ToLowerInvariant()+"("+Characters(0)+")";
            case "TRIM" when operands.Length==1:return "btrim("+Characters(0)+")";
            case "ISJSON" when operands.Length==1:return Support+"is_json("+Characters(0)+")";
            case "JSON_VALUE" or "JSON_QUERY" when operands is [_,NativeConstantExpression{Value:string path}]:
                return SqlServerConstraintExpression.TryJsonPropertyPath(path,out var property)?Support+"json_property("+Characters(0)+","+this.Literal(property)+","+(name=="JSON_QUERY"?"true":"false")+")"
                    :throw new NotSupportedException("JSON から値を読む場所の書き方は、$.名前 の形だけです。 "+path);
            // TRY_CONVERT(datetime2,文字,126)
            case "TRY_ISO_DATETIME2" when operands.Length==1:return Support+"try_iso_timestamp("+Characters(0)+")";
            case "UPPER" or "LOWER" when operands.Length==1:return name.ToLowerInvariant()+"("+Characters(0)+" COLLATE \"pg_c_utf8\")";
            case "LEN" when operands.Length==1:{
                var trimmed="rtrim("+(Of(0).Name is "char" or "nchar"?Value(0):Characters(0))+")";
                return Utf16(0)?Support+"utf16_length("+trimmed+")":"char_length("+trimmed+")";
            }
            case "DATALENGTH" when operands.Length==1:{
                var from=Of(0);
                if(SqlTypeRules.IsBinary(from)){return "octet_length("+Value(0)+")";}
                if(!SqlTypeRules.IsUnicode(from)&&SqlCollation.Get(this.Collation(from)).CodePage!=1252){throw new NotSupportedException("varchar の長さをバイトで数える文字コードは、PostgreSQL にはありません。");}
                var characters=Characters(0);
                return SqlTypeRules.IsUnicode(from)?"("+Support+"utf16_length("+characters+")*2)":"char_length("+characters+")";
            }
            case "SUBSTRING" when operands.Length==3&&IsCharacters(Of(0)):
                return (Utf16(0)?Support+"utf16_substring(":"substring(")+Characters(0)+","+Whole(1)+","+Whole(2)+")";
            case "LEFT" when operands.Length==2:
                return !Utf16(0)&&Size(1) is not null?"left("+Characters(0)+","+Whole(1)+")":Support+"utf16_substring("+Characters(0)+",1,"+Whole(1)+")";
            case "RIGHT" when operands.Length==2:
                return !Utf16(0)&&Size(1) is not null?"right("+Characters(0)+","+Whole(1)+")":Support+"utf16_right("+Characters(0)+","+Whole(1)+")";
            case "REPLICATE" when operands.Length==2:{
                var count=Size(1);
                var repeated=count is null?"(CASE WHEN "+Whole(1)+">=0 THEN repeat("+Characters(0)+","+Whole(1)+") END)":"repeat("+Characters(0)+","+Whole(1)+")";
                var length=Of(0).Length is>0 and var unit?(int)Math.Min((long)unit*(count??int.MaxValue),int.MaxValue):-1;
                return length<0?repeated:this.Limited(repeated,Of(0),length);
            }
            case "SPACE" when operands.Length==1&&Size(0) is{} spaces:return this.Limited("repeat(' ',"+Whole(0)+")",SqlTypeRules.VarChar(1,null),spaces);
            case "REPLACE" when operands.Length==3:return (SqlCollation.Get(this.Collation(this.types.Get(expression))).IsBinary?"replace(":Support+"replace_text(")+Searched(0)+","+Characters(1)+","+Characters(2)+")";
            case "CHARINDEX" when operands.Length is 2 or 3:
                return Support+"charindex("+Characters(0)+","+this.Searched(operands[1],Characters(1),this.Joined(operands[0],operands[1]))+(operands.Length==3?","+Whole(2):"")+")";
            case "CONCAT" when operands.Length>=2:{
                var parts=operands.Select((operand,index)=>IsCharacters(Of(index))||SqlTypeRules.IsNull(Of(index))?Characters(index):this.ToText(Value(index),Of(index),SqlTypeRules.NVarChar(-1,null),null));
                // PostgreSQL は、計算列の中に concat を書かせない。
                var text=this.rule is TableRule.Computed or TableRule.Function?"("+string.Join("||",parts.Select(static part=>"COALESCE("+part+",'')"))+")":"concat("+string.Join(",",parts)+")";
                var lengths=operands.Select((_,index)=>SqlTypeRules.IsNull(Of(index))?0:IsCharacters(Of(index))?Of(index).Length??-1:maximumDigits).ToArray();
                return this.Limited(text,operands.Any((operand)=>SqlTypeRules.IsUnicode(this.types.Get(operand)))?SqlTypeRules.NVarChar(-1,type.Collation):SqlTypeRules.VarChar(-1,type.Collation),lengths.Contains(-1)?-1:lengths.Sum());
            }
            case "ABS" when operands.Length==1:return this.Magnitude("abs",operands[0],type,qualifier);
            case "FLOOR" when operands.Length==1:return this.Magnitude("floor",operands[0],type,qualifier);
            case "CEILING" when operands.Length==1:return this.Magnitude("ceil",operands[0],type,qualifier);
            case "SIGN" when operands.Length==1:{
                var sign=this.Magnitude("sign",operands[0],type,qualifier);
                return type.Name is "float"?sign:Cast(sign,Type(type));
            }
            case "SQRT" when operands.Length==1:return "sqrt("+this.ConvertTo(operands[0],qualifier,SqlTypeRules.Float)+")";
            case "ROUND" when operands.Length is 2 or 3&&operands.Skip(1).All(static operand=>operand is NativeConstantExpression{Value:int}):return this.Round(operands,type,qualifier);
            case "YEAR" or "MONTH" or "DAY" when operands.Length==1:return this.Extract(name.ToLowerInvariant(),operands[0],qualifier);
            case "DATEPART" when part is not null&&operands.Length==1:return this.Extract(part,operands[0],qualifier);
            case "DATEDIFF" or "DATEDIFF_BIG" when part is not null&&operands.Length==2:{
                var unit=part switch{"millisecond"=>"milliseconds","year" or "quarter" or "month" or "week" or "day" or "hour" or "minute" or "second"=>part,_=>throw new NotSupportedException("日付のこの単位の差は、PostgreSQL の形で書けません。 "+part)};
                if(!SqlTypeRules.IsTemporal(Of(0))||!SqlTypeRules.IsTemporal(Of(1))){throw new NotSupportedException("日付でない値の差は書けません。");}
                return Support+"datediff('"+unit+"',"+Value(0)+","+Value(1)+")"+(name=="DATEDIFF"?"::integer":"");
            }
            case "DATEADD" when part is not null&&operands.Length==2:return this.AddDate(part,operands[0],operands[1],qualifier);
            case "EOMONTH" when operands.Length==1&&SqlTypeRules.IsTemporal(Of(0)):return "(date_trunc('month',"+Value(0)+"::timestamp)+interval '1 month -1 day')::date";
            // 1つの文の中では、いつ読んでも同じ時刻になる。
            case "GETDATE" when operands.IsEmpty:return this.Now(Support+"to_datetime(clock_timestamp()::timestamp)");
            case "GETUTCDATE" when operands.IsEmpty:return this.Now(Support+"to_datetime(clock_timestamp() AT TIME ZONE 'UTC')");
            case "SYSUTCDATETIME" when operands.IsEmpty:return this.rule==TableRule.None?this.Now("clock_timestamp() AT TIME ZONE 'UTC'"):"(clock_timestamp() AT TIME ZONE 'UTC')";
            case "SYSDATETIME" when operands.IsEmpty:return this.Now("clock_timestamp()::timestamp");
            case "NEWID" when operands.IsEmpty&&this.rule==TableRule.Default:return "gen_random_uuid()";
            default:throw new NotSupportedException("関数 "+name+" は、まだ PostgreSQL の形で書けません。");
        }
    }
    // 文字にした数の、いちばん長い長さ。
    private const int maximumDigits=42;
    // 大文字と小文字の区別は、照合順序で決まる。PostgreSQL 18 より前では、区別しない照合順序の検索ができない。
    private string Searched(NativeExpression expression,string text,SqlTypeDescriptor type)=>
        source.Catalog is not null&&expression is NativeColumnExpression&&this.types.Get(expression).Collation is{} own&&own==this.Collation(type)?text:"("+text+" COLLATE "+PostgreSqlSupport.Collation(this.Collation(type))+")";
    private SqlTypeDescriptor Joined(NativeExpression first,NativeExpression second){
        var (left,right)=(this.types.Get(first),this.types.Get(second));
        if(left.Collation is not null&&right.Collation is not null&&left.Collation!=right.Collation){throw new NotSupportedException("照合順序の違う文字どうしは比べられません。 "+left.Collation+","+right.Collation);}
        return right with{Collation=left.Collation??right.Collation};
    }
    private string Magnitude(string function,NativeExpression operand,SqlTypeDescriptor type,string? qualifier){
        var from=this.types.Get(operand);
        var text=this.Number(operand,qualifier);
        if(from.Name!=type.Name){text=this.ConvertValue(operand,text,from,type);}
        // 整数の丸めは、値が変わらない。
        if(SqlTypeRules.IsInteger(type)&&function is "floor" or "ceil"){return text;}
        text=function+"("+text+")";
        return SqlTypeRules.IsMoney(type)?Money(text,type):text;
    }
    private string Round(ImmutableArray<NativeExpression> operands,SqlTypeDescriptor type,string? qualifier){
        var digits=(int)((NativeConstantExpression)operands[1]).Value!;
        var truncates=operands.Length==3&&(int)((NativeConstantExpression)operands[2]).Value!!=0;
        var text=this.ConvertTo(operands[0],qualifier,type);
        var function=truncates?"trunc(":"round(";
        var place=","+digits.ToString(CultureInfo.InvariantCulture)+")";
        if(!SqlTypeRules.IsNumeric(this.types.Get(operands[0]))){throw new NotSupportedException("数ではない値の計算は書けません。");}
        return type.Name switch{
            "float"=>Support+"round_double("+text+","+digits.ToString(CultureInfo.InvariantCulture)+(truncates?",true)":",false)"),
            "decimal"=>function+text+place+"::"+Type(type),
            "money" or "smallmoney"=>Money(function+text+place,type),
            _=>digits>=0?text:function+text+"::numeric"+place+"::"+Type(type)
        };
    }
    private string Extract(string part,NativeExpression operand,string? qualifier){
        var type=this.types.Get(operand);
        if(!SqlTypeRules.IsTemporal(type)){throw new NotSupportedException("日付でない値の、日付の部分は書けません。 "+type);}
        var text=this.Expression(operand,qualifier);
        if(type.Name=="date"&&part is "hour" or "minute" or "second" or "millisecond"){throw new NotSupportedException("date には時刻がありません。");}
        return part switch{
            "year" or "quarter" or "month" or "day" or "hour" or "minute"=>"extract("+part+" FROM "+text+")::integer",
            "dayofyear"=>"extract(doy FROM "+text+")::integer",
            "iso_week"=>"extract(week FROM "+text+")::integer",
            // 秒は小数も付いてくる。
            "second"=>"trunc(extract(second FROM "+text+"))::integer",
            "millisecond"=>"(trunc(extract(milliseconds FROM "+text+"))::integer%1000)",
            _=>throw new NotSupportedException("日付のこの部分は、設定で答えが変わるため書けません。 "+part)
        };
    }
    private string AddDate(string part,NativeExpression count,NativeExpression operand,string? qualifier){
        var type=this.types.Get(operand);
        if(!SqlTypeRules.IsTemporal(type)){throw new NotSupportedException("日付でない値には、日付の足し算を書けません。 "+type);}
        var time=part is "hour" or "minute" or "second" or "millisecond";
        if(type.Name=="date"&&time||type.Name=="smalldatetime"||type.Name=="datetime2"&&(type.Scale??7)<3&&part=="millisecond"||part is not ("year" or "quarter" or "month" or "day" or "week" or "dayofyear" or "hour" or "minute" or "second" or "millisecond")){
            throw new NotSupportedException("この日付の足し算は、PostgreSQL の形で書けません。 "+part+" "+type);
        }
        var unit=part switch{"quarter"=>"3 months","dayofyear"=>"1 day",_=>"1 "+part};
        var amount=count is NativeConstantExpression{Value:int number}&&part is not "quarter"
            ?"interval '"+number.ToString(CultureInfo.InvariantCulture)+" "+(part=="dayofyear"?"day":part)+"'":this.ConvertTo(count,qualifier,SqlTypeRules.Int)+"*interval '"+unit+"'";
        var moved=this.Expression(operand,qualifier)+"+"+amount;
        // 9999年を超えたらエラーにする。datetime は 1753年より前もエラー。
        return type.Name switch{
            "datetime"=>Support+"to_datetime("+moved+")",
            "date"=>Support+"checked("+moved+")::date",
            _=>Support+"checked("+moved+")"
        };
    }
}
