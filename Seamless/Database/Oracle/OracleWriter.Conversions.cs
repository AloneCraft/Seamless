using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

internal sealed partial class OracleWriter{
    private protected override string Conversion(NativeSqlConversion conversion,string? qualifier)=>
        // 桁を決める変換は、型が同じでも、型の桁より細かい値を丸める。
        IsOpen(this.types.Get(conversion))&&this.Keeps(conversion.Operand)?"CAST("+this.Expression(conversion.Operand,qualifier)+" AS "+Type(this.types.Get(conversion))+")":
        this.ConvertValue(conversion.Operand,this.Expression(conversion.Operand,qualifier),this.types.Get(conversion.Operand),this.types.Get(conversion),this.states.Get(conversion.Operand),conversion.Style,qualifier);
    private string ConvertTo(NativeExpression expression,string? qualifier,SqlTypeDescriptor to)=>
        this.ConvertValue(expression,this.Expression(expression,qualifier),this.types.Get(expression),to,this.states.Get(expression),null,qualifier);
    private static bool IsText(SqlTypeDescriptor type)=>type.Name is "char" or "varchar" or "text" or "nchar" or "nvarchar" or "ntext";
    /// <summary>型 from の値を型 to へ変換する。expression は値の元の式で、定数かどうかを見る。</summary>
    private string ConvertValue(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to,OracleTextState state,int? style=null,string? qualifier=null){
        if(SqlTypeRules.IsNull(from)){return IsLarge(to)||to.Name=="bit"?"NULL":"CAST(NULL AS "+Type(to)+")";}
        if(SqlTypeRules.IsNull(to)){return text;}
        if(SqlTypeRules.IsString(to)){return SqlTypeRules.IsString(from)?this.TextToText(expression,text,from,to,state,qualifier):this.ToText(text,from,to,style);}
        if(SqlTypeRules.IsTemporal(to)){return this.ToTemporal(expression,text,from,to,style);}
        if(style is not (null or 0)){throw Unknown();}
        if(from.Name==to.Name&&to.Name is not ("decimal" or "binary" or "varbinary")){return text;}
        if(IsText(from)){
            switch(to.Name){
                case "tinyint" or "smallint" or "int" or "bigint":return this.Checked(this.Support("to_integer",Given()),to);
                case "decimal":return "CAST("+this.Support("to_decimal",Given())+" AS "+Type(to)+")";
                case "float":return this.Support("to_float",Given());
                case "real":return this.Finite("CAST("+this.Support("to_float",Given())+" AS BINARY_FLOAT)",to);
                case "uniqueidentifier" when expression is NativeConstantExpression{Value:string constant}&&Guid.TryParseExact(constant,"D",out var guid):return "HEXTORAW('"+guid.ToString("N").ToUpperInvariant()+"')";
                default:throw Unknown();
            }
        }
        if(SqlTypeRules.IsBinary(from)&&SqlTypeRules.IsBinary(to)&&to.Name!="binary"){
            if(IsLarge(to)||from.Length is>0&&from.Length<=to.Length){return text;}
            return state.Large?throw Unknown():FormattableString.Invariant($"HEXTORAW(SUBSTR(RAWTOHEX({text}),1,{to.Length*2}))");
        }
        if(from.Name=="bit"){(text,from)=("CAST("+text+" AS NUMBER(1))",new("tinyint"));}
        if(!SqlTypeRules.IsNumeric(from)){throw Unknown();}
        var approximate=from.Name is "float" or "real";
        switch(to.Name){
            // 条件をそのまま値にすると、関数や CAST の中に書けない。
            case "bit":return "(CASE WHEN "+text+"<>0 THEN TRUE WHEN "+text+"=0 THEN FALSE END)";
            case "tinyint" or "smallint" or "int" or "bigint":{
                if(SqlTypeRules.IsInteger(from)){
                    var (range,limits)=(Limits(from),Limits(to));
                    return range.Low>=limits.Low&&range.High<=limits.High?text:this.Checked(text,to);
                }
                // money は四捨五入し、小数と浮動小数は切り捨てる。
                return this.Checked((SqlTypeRules.IsMoney(from)?"ROUND(":"TRUNC(")+(approximate?this.Support("to_exact",text):text)+")",to);
            }
            case "decimal":
                if(from.Name=="decimal"&&from.Precision==to.Precision&&from.Scale==to.Scale&&(IsOpen(to)||!this.Keeps(expression))){return text;}
                // 整数の桁が19より多い値も、桁を書かない数として持つ。小数の桁は減らないので、丸める所は無い。
                if(from.Name=="decimal"&&IsOpen(to)&&from.Scale<=to.Scale&&from.Precision-from.Scale>to.Precision-to.Scale&&!this.Keeps(expression)){return text;}
                return "CAST("+(approximate?this.Support("to_exact",text):text)+" AS "+Type(to)+")";
            case "money" or "smallmoney":return from.Name=="smallmoney"?text:this.Money(approximate?this.Support("to_exact",text):text,to);
            case "float":return "CAST("+text+" AS BINARY_DOUBLE)";
            case "real":return from.Name=="float"?this.Finite("CAST("+text+" AS BINARY_FLOAT)",to):"CAST("+text+" AS BINARY_FLOAT)";
            default:throw Unknown();
        }
        // 空の文字列は、空白1つにして渡す。読む側は後ろの空白を無視するので、答えは変わらない。
        string Given(){
            if(!state.Large&&!state.Empty){return text;}
            var trimmed=state.Large?"TO_NCHAR("+text+")":text;
            return this.Filled(state,text,trimmed,()=>this.Present(expression,qualifier),state.Large||SqlTypeRules.IsUnicode(from));
        }
        NotSupportedException Unknown()=>new("この型の変換は、同じ答えになる書き方が Oracle にありません。 "+from+" → "+to+(style is null?"":" (書式 "+style.Value.ToString(CultureInfo.InvariantCulture)+")"));
    }
    private string TextToText(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to,OracleTextState state,string? qualifier){
        var limit=to.Length is>0?to.Length.Value:-1;
        var fixedLength=to.Name is "char" or "nchar";
        var national=SqlTypeRules.IsUnicode(to);
        if(fixedLength&&from.Name==to.Name&&from.Length==to.Length){return text;}
        if(to.Name=="xml"||from.Name=="xml"){throw new NotSupportedException("XML は、まだ Oracle の形で書けません。");}
        if(expression is NativeConstantExpression{Value:string constant}&&(national||constant.All(char.IsAscii))){
            if(limit>=0&&constant.Length>limit){constant=constant[..limit];}
            return fixedLength?"CAST("+TextLiteral(constant.Length==0?" ":constant,national)+" AS "+Type(to)+")":TextLiteral(constant,national);
        }
        // 列の型は、呼ぶ側が決めている。
        var ascii=expression is not NativeColumnExpression&&this.IsAscii(expression);
        var shortens=limit>=0&&(from.Length is not>0||from.Length>limit);
        if(!national&&!ascii){
            var page=SqlCollation.Get(this.Collation(from)).CodePage;
            // 文字コードに無い文字は、SQL Server では ? などに変わる。黙って違う値にしないで、実行したときのエラーにする。
            if(SqlTypeRules.IsUnicode(from)&&page==1252){
                if(state.Large){throw new NotSupportedException("長い文字(NCLOB)を varchar にする書き方が、Oracle にありません。");}
                text=this.Support("to_windows1252",text);
            }
            // 932 と UTF-8 の varchar の長さは、文字数でなくバイト数。
            else if(page!=1252&&(SqlTypeRules.IsUnicode(from)||shortens)){throw new NotSupportedException("varchar の長さをバイトで数える文字コードへの変換は、Oracle にはありません。 "+to);}
        }else if(shortens&&!ascii){this.RequireUtf16(expression);}
        if(shortens){text=FormattableString.Invariant($"SUBSTR({text},1,{limit})");}
        // 短い文字にすると、空の文字列は NULL になる。
        if(state.Large&&!IsLarge(to)){
            if(fixedLength){throw new NotSupportedException("長い文字(CLOB)を、長さの決まった文字にする書き方がありません。");}
            return (national?"TO_NCHAR(":"TO_CHAR(")+text+")";
        }
        if(fixedLength){
            // 空の文字列も、空白で埋めた値になる。
            return "CAST("+(state.Empty?this.Filled(state,text,text,()=>this.Present(expression,qualifier),SqlTypeRules.IsUnicode(from)):text)+" AS "+Type(to)+")";
        }
        if(SqlTypeRules.IsUnicode(from)!=national){return (state.Large?national?"TO_NCLOB(":"TO_CLOB(":national?"TO_NCHAR(":"TO_CHAR(")+text+")";}
        // 長さの決まった文字のままだと、比べるときに後ろの空白が無視される。
        return from.Name is "char" or "nchar"&&!shortens?"CAST("+text+" AS "+Type(to with{Length=from.Length})+")":text;
    }
    // 数・日付・GUID から文字へ。
    private string ToText(string text,SqlTypeDescriptor from,SqlTypeDescriptor to,int? style){
        string value;
        // 入りきらないときの答えが決まっている型だけ、その答えを持つ。
        var (longest,instead)=(0,"NULL");
        switch(from.Name){
            case "bit" when style is null or 0:(value,longest)=("TO_CHAR(CAST("+text+" AS NUMBER(1)))",1);break;
            case "tinyint" or "smallint" or "int" or "bigint" when style is null or 0:
                (value,longest)=("TO_CHAR("+text+")",from.Name switch{"tinyint"=>3,"smallint"=>6,"int"=>11,_=>20});
                if(from.Name!="bigint"&&!SqlTypeRules.IsUnicode(to)){instead="'*'";}
                break;
            case "decimal" when style is null or 0:(value,longest)=(Fixed(text,from.Precision??18,from.Scale??0),(from.Precision??18)+3);break;
            case "money" or "smallmoney" when style is null or 0 or 2:(value,longest)=(Fixed(text,19,style==2?4:2),21);break;
            case "uniqueidentifier" when style is null&&to.Length is -1 or null or>=36:(value,longest)=("REGEXP_REPLACE(RAWTOHEX("+text+"),'^(.{8})(.{4})(.{4})(.{4})(.{12})$','\\1-\\2-\\3-\\4-\\5')",36);break;
            case "date" or "datetime" or "datetime2" or "smalldatetime":(value,longest)=(DateText(text,from,style),0);break;
            default:throw new NotSupportedException("この型を文字にする書き方が、Oracle にありません。 "+from+(style is null?"":" (書式 "+style.Value.ToString(CultureInfo.InvariantCulture)+")"));
        }
        var national=SqlTypeRules.IsUnicode(to);
        if(to.Length is>0 and var limit&&limit<longest){value=Returned(this.Support("fit",value,limit.ToString(CultureInfo.InvariantCulture),instead),to);}
        // 日付は、入りきらない分が切れる。
        else{
            if(longest==0&&to.Length>0){value=FormattableString.Invariant($"SUBSTR({value},1,{to.Length})");}
            if(national){value="TO_NCHAR("+value+")";}
        }
        // SQL Server は、金額を長さの決まった文字にするときだけ、右へ寄せる。
        if(from.Name is "money" or "smallmoney"&&to.Name is "char" or "nchar"){value=FormattableString.Invariant($"LPAD({value},{to.Length??1})");}
        return to.Name is "char" or "nchar"?"CAST("+value+" AS "+Type(to)+")":value;
        // 小数の桁をそろえて書く。小数点は、接続の設定によらず「.」になる。
        static string Fixed(string text,int precision,int scale)=>"TO_CHAR("+text+",'FM"+new string('9',Math.Max(precision-scale-1,0))+"0"+(scale==0?"":"."+new string('0',scale))+"')";
    }
    private static string DateText(string text,SqlTypeDescriptor from,int? style){
        var date=from.Name=="date";
        var digits=from.Name switch{"datetime"=>3,"datetime2"=>from.Scale??7,_=>0};
        var fraction=digits==0?"":FormattableString.Invariant($".FF{digits}");
        var format=style switch{
            101=>"MM/DD/YYYY",102=>"YYYY.MM.DD",103=>"DD/MM/YYYY",104=>"DD.MM.YYYY",105=>"DD-MM-YYYY",110=>"MM-DD-YYYY",111=>"YYYY/MM/DD",112=>"YYYYMMDD",23=>"YYYY-MM-DD",
            20 or 120=>date?"YYYY-MM-DD":"YYYY-MM-DD HH24:MI:SS",
            21 or 25 or 121 when from.Name!="smalldatetime"=>date?"YYYY-MM-DD":"YYYY-MM-DD HH24:MI:SS"+fraction,
            null or 0 when from.Name is "date" or "datetime2"=>date?"YYYY-MM-DD":"YYYY-MM-DD HH24:MI:SS"+fraction,
            8 or 108 when !date=>"HH24:MI:SS",
            _=>throw new NotSupportedException("日付を文字にするこの書式は、まだ Oracle の形で書けません。 "+from+" "+(style??0).ToString(CultureInfo.InvariantCulture))
        };
        return "TO_CHAR("+text+",'"+format+"')";
    }
    private string ToTemporal(NativeExpression expression,string text,SqlTypeDescriptor from,SqlTypeDescriptor to,int? style){
        if(SqlTypeRules.IsString(from)&&Written(expression) is{} constant){return DateLiteral(constant,to,style);}
        if(!SqlTypeRules.IsTemporal(from)||style is not (null or 0)){throw new NotSupportedException("この値を日付へ変換する書き方が、Oracle にありません。 "+from+" → "+to);}
        if(from.Name==to.Name&&(from.Scale??7)<=(to.Scale??7)){return text;}
        return to.Name switch{
            "date"=>"TRUNC("+text+")",
            "datetime"=>from.Name=="smalldatetime"?"CAST("+text+" AS "+Type(to)+")":this.Support("to_datetime",text),
            // 桁を減らすと四捨五入し、9999年を超えるとエラーになる。
            "datetime2" when from.Name!="datetime"||(to.Scale??7)<=3=>"CAST("+text+" AS "+Type(to)+")",
            "datetime2"=>"CAST("+this.Support("full_datetime",text)+" AS "+Type(to)+")",
            _=>throw new NotSupportedException("この値を日付へ変換する書き方が、Oracle にありません。 "+from+" → "+to)
        };
    }
    // 文字の定数。varchar の定数は、長さの足りる変換に包まれている。
    private static string? Written(NativeExpression expression)=>expression switch{
        NativeConstantExpression{Value:string text}=>text,
        NativeSqlConversion{Style:null,Operand:NativeConstantExpression{Value:string text}} conversion when NativeTypeSource.Parse(conversion.Type) is{Name:"varchar" or "nvarchar",Length:var length}&&(length==-1||length>=text.Length)=>text,
        _=>null
    };
    // 日付の定数は、書くときに読む。読み方が設定で変わる書き方は断る。
    private static string DateLiteral(string text,SqlTypeDescriptor to,int? style){
        string[] formats=style switch{
            112=>["yyyyMMdd"],
            20 or 120=>["yyyy-MM-dd HH:mm:ss","yyyy-MM-dd"],
            21 or 23 or 25 or 121 or 126=>["yyyy-MM-dd","yyyy-MM-ddTHH:mm:ss","yyyy-MM-ddTHH:mm:ss.FFFFFFF","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFFF"],
            null or 0=>to.Name is "datetime" or "smalldatetime"?["yyyyMMdd","yyyyMMdd HH:mm:ss","yyyy-MM-ddTHH:mm:ss","yyyy-MM-ddTHH:mm:ss.FFFFFFF"]
                :["yyyyMMdd","yyyy-MM-dd","yyyy-MM-ddTHH:mm:ss","yyyy-MM-ddTHH:mm:ss.FFFFFFF","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFFF"],
            _=>[]
        };
        // datetime の「年-月-日」は、言葉の設定で月と日が入れ替わる。月と日が同じ数なら、どう読んでも同じ日になる。
        if(!DateTime.TryParseExact(text,formats,CultureInfo.InvariantCulture,DateTimeStyles.None,out var value)
            &&!(style is null or 0&&to.Name=="datetime"&&DateTime.TryParseExact(text,["yyyy-MM-dd","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFF"],CultureInfo.InvariantCulture,DateTimeStyles.None,out value)&&value.Month==value.Day)
            ||to.Name=="smalldatetime"){throw new NotSupportedException("日付の定数を読めません。 "+text+" → "+to);}
        if(value>=new DateTime(1582,10,5)&&value<new DateTime(1582,10,15)){throw new NotSupportedException("1582年10月5日から14日までの日付は、Oracle の暦にはありません。 "+text);}
        if(to.Name=="date"){return "DATE '"+value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+"'";}
        var digits=to.Name=="datetime"?3:to.Scale??7;
        if(value.Ticks%(long)Math.Pow(10,7-digits)!=0||to.Name=="datetime"&&(value.Year<1753||value.Millisecond%10 is not (0 or 3 or 7))){throw new NotSupportedException("日付の定数の桁が、型に入りません。 "+text+" → "+to);}
        return "TIMESTAMP '"+value.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF",CultureInfo.InvariantCulture)+"'";
    }
}
