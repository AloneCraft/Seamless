using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
namespace Seamless.Database.SqlServer.Functions;
/// <summary>日付と時刻を文字列へ変えるときの元の型。小数秒の桁と既定の書式が型で変わる。</summary>
public enum SqlTemporalType{
    DateTime,SmallDateTime,Date,Time,DateTime2,DateTimeOffset
}
/// <summary>
/// CAST・CONVERT のうち、型の規則だけでは決まらない変換(書式の番号つきの日付と文字列、数値の文字列化、文字列の読み取り)。
/// どの変換を使うかは翻訳器が元と先の型から選ぶ。
/// </summary>
public static partial class ConversionFunctions{
    private static readonly string[] shortMonths=["Jan","Feb","Mar","Apr","May","Jun","Jul","Aug","Sep","Oct","Nov","Dec"];
    /// <summary>SQL Server の money または smallmoney の精度と範囲へ変換する。</summary>
    public static decimal? ToMoney(decimal? value,bool small){
        if(value is not{} amount){return null;}
        var rounded=decimal.Round(amount,4,MidpointRounding.AwayFromZero);
        var minimum=small?-214748.3648m:-922337203685477.5808m;
        var maximum=small?214748.3647m:922337203685477.5807m;
        if(rounded<minimum||rounded>maximum){
            var typeName=small?"smallmoney":"money";
            throw new SqlFunctionException($"Arithmetic overflow error converting expression to data type {typeName}.",8115){State=2};
        }
        return rounded;
    }
    // ---- 日付と時刻 → 文字列 ----
    /// <summary>
    /// CONVERT(文字列型, 日時, style)。style は 0〜14・20〜25・100〜114・120〜131 の SQL Server の番号。
    /// datetime の小数秒は3桁、datetime2・time は scale の桁、smalldatetime は秒を出さない書式もある。
    /// </summary>
    public static string? DateTimeToString(DateTime? value,SqlTemporalType type,int style=0,byte scale=7){
        if(value is not{} date){
            return null;
        }
        var fraction=Fraction(date,type,scale);
        var y4=date.Year.ToString("D4",CultureInfo.InvariantCulture);
        var y2=(date.Year%100).ToString("D2",CultureInfo.InvariantCulture);
        var mm=date.Month.ToString("D2",CultureInfo.InvariantCulture);
        var dd=date.Day.ToString("D2",CultureInfo.InvariantCulture);
        var mon=shortMonths[date.Month-1];
        var hms=date.ToString("HH:mm:ss",CultureInfo.InvariantCulture);
        if(type==SqlTemporalType.Date){
            // date は時刻を持たないので、時刻を付ける書式は日付だけになり、時刻だけの書式はエラーになる。
            switch(style){
                case 0 or 100 or 9 or 109:return mon+" "+date.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2)+" "+y4;
                case 13 or 113:return dd+" "+mon+" "+y4;
                case 20 or 120 or 21 or 25 or 121 or 126 or 127:return y4+"-"+mm+"-"+dd;
                case 22:return mm+"/"+dd+"/"+y2;
                case 8 or 24 or 108:throw new SqlFunctionException("Error converting data type date to varchar.",8114);
                case 14 or 114:throw new SqlFunctionException($"{style} is not a valid style number when converting from date to a character string.",281);
            }
        }
        if(style==0||style==100){
            if(type is SqlTemporalType.Time or SqlTemporalType.DateTimeOffset){
                throw new NotSupportedException($"{type} の style {style} は本物との照合が済んでいないので扱わない。");
            }
            return mon+" "+date.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2)+" "+y4+" "+Clock12(date,false,"",type);
        }
        return style switch{
            1=>mm+"/"+dd+"/"+y2,
            101=>mm+"/"+dd+"/"+y4,
            2=>y2+"."+mm+"."+dd,
            102=>y4+"."+mm+"."+dd,
            3=>dd+"/"+mm+"/"+y2,
            103=>dd+"/"+mm+"/"+y4,
            4=>dd+"."+mm+"."+y2,
            104=>dd+"."+mm+"."+y4,
            5=>dd+"-"+mm+"-"+y2,
            105=>dd+"-"+mm+"-"+y4,
            6=>dd+" "+mon+" "+y2,
            106=>dd+" "+mon+" "+y4,
            7=>mon+" "+dd+", "+y2,
            107=>mon+" "+dd+", "+y4,
            8 or 24 or 108=>hms,
            9 or 109=>mon+" "+date.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2)+" "+y4+" "+Clock12(date,true,fraction,type),
            10=>mm+"-"+dd+"-"+y2,
            110=>mm+"-"+dd+"-"+y4,
            11=>y2+"/"+mm+"/"+dd,
            111=>y4+"/"+mm+"/"+dd,
            12=>y2+mm+dd,
            112=>y4+mm+dd,
            13 or 113=>dd+" "+mon+" "+y4+" "+hms+Separated(fraction,type),
            14 or 114=>hms+Separated(fraction,type),
            20 or 120=>y4+"-"+mm+"-"+dd+" "+hms,
            21 or 25 or 121=>y4+"-"+mm+"-"+dd+" "+hms+Dot(fraction),
            22=>mm+"/"+dd+"/"+y2+" "+Clock12Seconds(date),
            23=>y4+"-"+mm+"-"+dd,
            126=>y4+"-"+mm+"-"+dd+"T"+hms+Dot(TrimFraction(fraction)),
            127=>y4+"-"+mm+"-"+dd+"T"+hms+Dot(TrimFraction(fraction)),
            _=>throw new SqlFunctionException($"{style} is not a valid style number when converting from datetime to a character string.",281)
        };
    }
    // ---- 文字列 → 日付と時刻 ----
    /// <summary>TRY_CONVERT(datetime2, text, 126)。時差の表記がある場合も日時部分を保持する。</summary>
    public static DateTime? TryIsoDateTime2(string? text,byte scale){
        if(text is null){return null;}
        try{
            if(DateTimeOffset.TryParseExact(text,["yyyy-MM-ddTHH:mm:sszzz","yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz"],
                CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out var offset)){
                return SqlTemporal.ToDateTime2(offset.DateTime,scale);
            }
            return SqlTemporal.ToDateTime2(StringToDateTime(SqlSession.Default,text,126),scale);
        }catch(SqlFunctionException){
            return null;
        }
    }

    /// <summary>
    /// CONVERT(日時型, 文字列, style)。style 112(yyyymmdd)・23/126/127(ISO)・120/121・101・103 などを読む。
    /// style 0 は区切りの無い yyyymmdd・ISO・月名つき・SET DATEFORMAT の順の数字を受け付ける。読めなければ 241。
    /// datetime と smalldatetime では、日付の形でも存在しない日時は 242、秒の小数が4桁以上なら読めない。smalldatetime で読めないときは 295。
    /// </summary>
    public static DateTime? StringToDateTime(SqlSession session,string? text,int style=0,SqlTemporalType target=SqlTemporalType.DateTime2){
        if(text is null){
            return null;
        }
        var trimmed=text.Trim();
        if(trimmed.Length==0){
            return new DateTime(1900,1,1);
        }
        var isOld=target is SqlTemporalType.DateTime or SqlTemporalType.SmallDateTime;
        // datetime と smalldatetime の 126 は、末尾の Z を読まない。どの読み方でも、Z の時刻を、動かすコンピューターの時差で動かさない。
        if(isOld&&(style==126&&trimmed.EndsWith('Z')||LongFraction.IsMatch(trimmed))){
            throw Unreadable();
        }
        string[] formats=style switch{
            112 or 12=>["yyyyMMdd","yyMMdd"],
            101 or 1=>["MM/dd/yyyy","MM/dd/yy","MM/dd/yyyy HH:mm:ss","M/d/yyyy"],
            103 or 3=>["dd/MM/yyyy","dd/MM/yy","d/M/yyyy"],
            104 or 4=>["dd.MM.yyyy","dd.MM.yy"],
            105 or 5=>["dd-MM-yyyy","dd-MM-yy"],
            111 or 11=>["yyyy/MM/dd","yy/MM/dd"],
            _=>[]
        };
        if(formats.Length>0&&DateTime.TryParseExact(trimmed,formats,CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out var exact)){
            return exact;
        }
        if(DateTime.TryParseExact(trimmed,["yyyy","yyMMdd","yyyyMMdd","yyyyMMdd HH:mm:ss","yyyyMMdd HH:mm:ss.FFFFFFF","yyyy-MM-ddTHH:mm:ss","yyyy-MM-ddTHH:mm:ss.FFFFFFF","yyyy-MM-ddTHH:mm:ss.FFFFFFFZ","yyyy-MM-dd","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFFF","yyyy-MM-dd HH:mm"],CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces|DateTimeStyles.AdjustToUniversal,out var iso)){
            return DateTime.SpecifyKind(iso,DateTimeKind.Unspecified);
        }
        var order=session.DateFormat.ToLowerInvariant() switch{
            "dmy"=>new[]{"d/M/yyyy","d-M-yyyy","d.M.yyyy","d/M/yy","d/M/yyyy H:mm","d/M/yyyy H:mm:ss","d/M/yyyy H:mm:ss.FFF"},
            "ymd"=>["yyyy/M/d","yyyy-M-d","yyyy.M.d","yyyy/M/d H:mm:ss"],
            _=>["yyyy-M-d","yyyy/M/d","yyyy.M.d","yyyy-M-d H:mm","yyyy/M/d H:mm","yyyy-M-d H:mm:ss","yyyy/M/d H:mm:ss","yyyy-M-d H:mm:ss.FFF","yyyy/M/d H:mm:ss.FFF",
                "M/d/yyyy","M-d-yyyy","M.d.yyyy","M/d/yy","M-d-yy","M.d.yy","M/d/yyyy H:mm","M/d/yyyy H:mm:ss","M/d/yyyy H:mm:ss.FFF","M/d/yyyy h:mm tt","M/d/yyyy h:mm:ss tt"]
        };
        if(DateTime.TryParseExact(trimmed,order,CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out var numeric)){
            return numeric;
        }
        if(DateTime.TryParseExact(trimmed,["MMM d yyyy","MMM d yyyy h:mmtt","MMM d yyyy h:mm:ss:ffftt","d MMM yyyy","d MMM yyyy HH:mm:ss","MMMM d, yyyy","MMM d, yyyy","MMMM d yyyy","yyyy MMM d","yyyy MMMM d","MMM yyyy","MMMM yyyy"],CultureInfo.GetCultureInfo("en-US"),DateTimeStyles.AllowWhiteSpaces,out var named)){
            return named;
        }
        // 時刻だけなら、日付は 1900-01-01 になる。
        if(DateTime.TryParseExact(trimmed,["H:mm","H:mm:ss","H:mm:ss.FFFFFFF","h:mmtt","h:mm tt","h:mm:sstt","h:mm:ss tt","h:mm:ss.FFFFFFFtt","h:mm:ss.FFFFFFF tt","htt","h tt"],
            CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out var time)){
            return new DateTime(1900,1,1).Add(time.TimeOfDay);
        }
        throw isOld&&DateShape.IsMatch(trimmed)
            ?new SqlFunctionException($"The conversion of a varchar data type to a {(target==SqlTemporalType.DateTime?"datetime":"smalldatetime")} data type resulted in an out-of-range value.",242){State=3}:Unreadable();

        SqlFunctionException Unreadable()=>target==SqlTemporalType.SmallDateTime
            ?new("Conversion failed when converting character string to smalldatetime data type.",295){State=3}
            :new("Conversion failed when converting date and/or time from character string.",241);
    }
    [GeneratedRegex("[0-9]:[0-9]{2}\\.[0-9]{4}",RegexOptions.CultureInvariant)]
    private static partial Regex LongFraction{get;}
    // 数字と区切り、または英語の月名だけでできた日時。
    [GeneratedRegex("\\A(?:[0-9]{6}|[0-9]{8}|[0-9]{1,4}([-/.])[0-9]{1,2}\\1[0-9]{1,4}|(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]* [0-9]{1,2},? [0-9]{4}|[0-9]{4} (?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]* [0-9]{1,2})?(?:(?:\\A|[ T])[0-9]{1,2}(?::[0-9]{2}){1,2}(?:\\.[0-9]{1,3})?(?: ?[AP]M)?)?\\z",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase)]
    private static partial Regex DateShape{get;}
    /// <summary>
    /// CONVERT(time(scale), 文字列)。時刻だけの文字と、日付の後ろに時刻を書いた文字を読む。日付だけなら 00:00:00、時差は捨てる。読めなければ 241。
    /// 日付の読み方は <see cref="StringToDateTime"/> と同じ。書式の番号には対応しない。
    /// </summary>
    public static TimeOnly? StringToTime(string? text,byte scale){
        if(text is null){
            return null;
        }
        var trimmed=text.Trim(' ','\t');
        if(trimmed.Length==0){
            return TimeOnly.MinValue;
        }
        var match=TimeText.Match(trimmed);
        // 時差は、2024-02-29+09:00 のように日付だけの文字にも付けられる。
        var date=match.Success?match.Groups["date"].Value:DateWithOffset.Replace(trimmed,"${date}");
        var hour=Part("hour");
        var minute=Part("minute");
        var second=Part("second");
        if(hour>23||minute>59||second>59||Part("offsetHour") is var ahead&&(ahead>14||Part("offsetMinute")>(ahead==14?0:59))){
            throw Unreadable();
        }
        if(match.Groups["half"].ValueSpan is{Length:>0} half){
            if(half[0] is 'A' or 'a'){
                // 12AM は0時。13AM は読めない。
                if(hour>12){throw Unreadable();}
                hour%=12;
            }else{
                // 13PM は13時。0PM は読めない。
                if(hour==0){throw Unreadable();}
                if(hour<12){hour+=12;}
            }
        }
        if(date.Length>0){
            // 時刻を2つ書いた文字は読めない。
            date=date.Replace('\t',' ');
            if(date.AsSpan().ContainsAnyExceptInRange(' ','~')||date.Contains(':')||HalfDay.IsMatch(date)){
                throw Unreadable();
            }
            _=StringToDateTime(SqlSession.Default,date);
        }
        // 小数は9桁まで読み、1回だけ四捨五入する。
        var nanoseconds=(hour*3600L+minute*60+second)*1_000_000_000+Part("millisecond")*1_000_000L;
        if(match.Groups["fraction"].Value is{Length:>0} fraction){
            nanoseconds+=long.Parse(fraction.PadRight(9,'0'),NumberStyles.None,CultureInfo.InvariantCulture);
        }
        return new TimeOnly(SqlTemporal.RoundInDay(nanoseconds,SqlTemporal.Quantum(scale)*100,TimeSpan.TicksPerDay*100)/100);

        int Part(string name)=>match.Groups[name] is{Length:>0} part?int.Parse(part.ValueSpan,NumberStyles.None,CultureInfo.InvariantCulture):0;
        static SqlFunctionException Unreadable()=>new("Conversion failed when converting date and/or time from character string.",241);
    }
    // 時刻で終わる文字。前に日付があれば date に入る。T でつなぐ形だけは、桁も区切りも決まっている。
    [GeneratedRegex("""
        \A(?:
          (?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})[ \t]*T(?<hour>[0-9]{2}):(?<minute>[0-9]{2}):(?<second>[0-9]{2})(?:\.(?<fraction>[0-9]{1,9}))?(?:Z|[+\-](?<offsetHour>[0-9]{2}):(?<offsetMinute>[0-9]{2}))?
        |
          (?:(?<date>[^:]*[^ \t:])[ \t]+)?(?<hour>[0-9]{1,2})[ \t]*
          (?:
            :[ \t]*(?<minute>[0-9]{1,2})(?:[ \t]*:[ \t]*(?<second>[0-9]{1,2})(?:[ \t]*\.[ \t]*(?<fraction>[0-9]{1,9})|[ \t]*:[ \t]*(?<millisecond>[0-9]{1,3}))?)?(?:[ \t]*(?<half>(?i:[AP]M)))?
          |
            (?<half>(?i:[AP]M))
          )
          (?:(?<![Mm])Z|[ \t]+Z|[ \t]*[+\-][ \t]*(?<offsetHour>[0-9]{1,2})[ \t]*:[ \t]*(?<offsetMinute>[0-9]{1,2}))?
        )\z
        """,RegexOptions.CultureInvariant|RegexOptions.IgnorePatternWhitespace|RegexOptions.Singleline)]
    private static partial Regex TimeText{get;}
    [GeneratedRegex("\\A(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})(?:Z|[+-](?:0[0-9]|1[0-3]):[0-5][0-9]|[+-]14:00)\\z",RegexOptions.CultureInvariant)]
    private static partial Regex DateWithOffset{get;}
    [GeneratedRegex("[0-9][ \\t]*[AP]M",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase)]
    private static partial Regex HalfDay{get;}
    // ---- 数値 → 文字列 ----
    /// <summary>整数を文字列へ。</summary>
    public static string? IntegerToString(long? value)=>value?.ToString(CultureInfo.InvariantCulture);
    /// <summary>decimal・numeric を、長さの決まった文字の型 type へ。入らなければ 8115。</summary>
    public static string? DecimalToString(decimal? value,byte scale,string type,int length){
        var text=DecimalToString(value,scale);
        if(FitNumber(ref text,type,length)){
            return text;
        }
        throw NumberTooLong(type,"Arithmetic overflow error converting numeric to data type varchar.",8115);
    }
    /// <summary>decimal・numeric を文字列へ。小数部は型の scale の桁まで0で埋める。</summary>
    public static string? DecimalToString(decimal? value,byte scale){
        if(value is not{} number){
            return null;
        }
        var text=number.ToString("F"+scale,CultureInfo.InvariantCulture);
        if(scale>0&&text.StartsWith("0.",StringComparison.Ordinal)){
            return text;
        }
        if(scale>0&&text.StartsWith("-0.",StringComparison.Ordinal)){
            return text;
        }
        return text;
    }
    /// <summary>
    /// money・smallmoney(source に書く)を、長さの決まった文字の型 type へ。入らなければ、money は 234、smallmoney は 292。
    /// ほかの数と違い、char と nchar では右に寄せ、前を空白で埋める。
    /// </summary>
    public static string? MoneyToString(decimal? value,int style,string source,string type,int length){
        var text=MoneyToString(value,style);
        if(type is "char" or "nchar"){
            text=text?.PadLeft(length);
        }
        if(FitNumber(ref text,type,length)){
            return text;
        }
        var number=234;
        if(source=="smallmoney"){
            number=292;
        }
        throw new SqlFunctionException($"There is insufficient result space to convert a {source} value to {VariableName(type)}.",number);
    }
    /// <summary>money・smallmoney を文字列へ。style 0 は小数2桁、1 は3桁ごとのカンマと小数2桁、2 は小数4桁。</summary>
    public static string? MoneyToString(decimal? value,int style=0){
        if(value is not{} number){
            return null;
        }
        return style switch{
            0=>number.ToString("0.00",CultureInfo.InvariantCulture),
            1=>number.ToString("#,0.00",CultureInfo.InvariantCulture),
            2=>number.ToString("0.0000",CultureInfo.InvariantCulture),
            126=>number.ToString("0.0000",CultureInfo.InvariantCulture),
            _=>throw new SqlFunctionException($"{style} is not a valid style number when converting from money to a character string.",281)
        };
    }
    /// <summary>float・real を、長さの決まった文字の型 type へ。入らなければ、varchar と char は 232、nvarchar と nchar は 8115。</summary>
    public static string? FloatToString(double? value,int style,string type,int length){
        var text=FloatToString(value,style);
        if(FitNumber(ref text,type,length)){
            return text;
        }
        throw NumberTooLong(type,FormattableString.Invariant($"Arithmetic overflow error for type varchar, value = {value:F6}."),232);
    }
    // 数を書いた文字が、列の長さに入るか。char と nchar は、短ければ後ろを空白で埋める。
    private static bool FitNumber(ref string? text,string type,int length){
        if(text?.Length>length){
            return false;
        }
        if(type is "char" or "nchar"){
            text=text?.PadRight(length);
        }
        return true;
    }
    // エラーの文は、char を varchar、nchar を nvarchar と書く。
    private static string VariableName(string type)=>type switch{"char"=>"varchar","nchar"=>"nvarchar",_=>type};
    private static SqlFunctionException NumberTooLong(string type,string message,int number){
        if(VariableName(type)=="nvarchar"){
            return new("Arithmetic overflow error converting expression to data type nvarchar.",8115);
        }
        return new(message,number);
    }
    /// <summary>
    /// float・real を文字列へ。style 0 は有効6桁(指数が -5 以下か 6 以上なら 1.23457e+006 の形)、1 は有効8桁の指数形、2 は有効16桁の指数形、3 は元に戻せる17桁。
    /// </summary>
    public static string? FloatToString(double? value,int style=0){
        if(value is not{} number){
            return null;
        }
        switch(style){
            case 0:{
                // 有効6桁の一般形式。指数形のときは仮数の末尾の0を省き、指数を符号と3桁にする(1.234e-005)。
                var text=number.ToString("G6",CultureInfo.InvariantCulture);
                var e=text.IndexOf('E');
                if(e<0){
                    return text;
                }
                var exponent=int.Parse(text.AsSpan(e+1),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture);
                var sign="+";
                if(exponent<0){
                    sign="-";
                }
                return text[..e]+"e"+sign+Math.Abs(exponent).ToString("D3",CultureInfo.InvariantCulture);
            }
            case 1:
                return Scientific(number,7,3);
            case 2:
                return Scientific(number,15,3);
            case 3:
                return number.ToString("R",CultureInfo.InvariantCulture);
            default:
                throw new SqlFunctionException($"{style} is not a valid style number when converting from float to a character string.",281);
        }
    }
    /// <summary>bit を文字列へ。</summary>
    public static string? BitToString(bool? value){
        if(value is not{} bit){
            return null;
        }
        if(bit){
            return "1";
        }
        return "0";
    }
    /// <summary>uniqueidentifier を文字列へ(大文字)。</summary>
    public static string? GuidToString(Guid? value)=>value?.ToString("D").ToUpperInvariant();
    // ---- 文字列 → 数値 ----
    /// <summary>文字列を int へ。前後の空白は無視する。読めなければ 245。</summary>
    public static int? StringToInt32(string? text){
        if(StringToInt64(text,"int") is not{} number){
            return null;
        }
        if(number<int.MinValue||number>int.MaxValue){
            throw new SqlFunctionException($"The conversion of the varchar value '{text}' overflowed an int column.",248);
        }
        return (int)number;
    }
    /// <summary>文字列を bigint へ。</summary>
    public static long? StringToInt64(string? text)=>StringToInt64(text,"bigint");
    /// <summary>文字列を decimal へ。scale の桁へ四捨五入する。読めなければ 8114。</summary>
    public static decimal? StringToDecimal(string? text,byte scale){
        if(text is null){
            return null;
        }
        var trimmed=text.Trim(' ');
        if(trimmed is "+" or "-"){
            throw new SqlFunctionException("Arithmetic overflow error converting varchar to data type numeric.",8115);
        }
        var digits=Unsigned(trimmed,out var negative);
        // 指数や桁区切りは読めない。
        if(!digits.ContainsAnyInRange('0','9')||digits.ContainsAnyExcept("0123456789.")||digits.Count('.')>1){
            throw new SqlFunctionException("Error converting data type varchar to numeric.",8114);
        }
        if(!decimal.TryParse(digits,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number)){
            throw new SqlFunctionException("Arithmetic overflow error converting varchar to data type numeric.",8115);
        }
        return decimal.Round(negative?-number:number,scale,MidpointRounding.AwayFromZero);
    }
    /// <summary>文字列を float へ。読めなければ 8114。</summary>
    public static double? StringToDouble(string? text){
        if(text is null){
            return null;
        }
        var trimmed=text.AsSpan().Trim(" \t\r\n");
        if(trimmed.Length==0){
            return 0;
        }
        // 指数は d でも書ける。Infinity や NaN という文字は数ではない。
        if(trimmed.ContainsAnyExcept("0123456789.+-eEdD")
            ||!double.TryParse(trimmed.ToString().Replace('d','e').Replace('D','e'),NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint|NumberStyles.AllowExponent,CultureInfo.InvariantCulture,out var number)){
            throw new SqlFunctionException("Error converting data type varchar to float.",8114);
        }
        return double.IsFinite(number)?number:throw new SqlFunctionException("Arithmetic overflow error converting varchar to data type float.",8115);
    }
    /// <summary>文字列を bit へ。'TRUE'・'FALSE' と整数を受け付ける。0以外の整数は 1。空の文字列は 0。</summary>
    public static bool? StringToBit(string? text){
        if(text is null){
            return null;
        }
        var trimmed=text.Trim(' ');
        if(trimmed.Equals("TRUE",StringComparison.OrdinalIgnoreCase)){
            return true;
        }
        if(trimmed.Equals("FALSE",StringComparison.OrdinalIgnoreCase)){
            return false;
        }
        var digits=Unsigned(trimmed,out _);
        if(digits.ContainsAnyExceptInRange('0','9')){
            throw new SqlFunctionException($"Conversion failed when converting the varchar value '{text}' to data type bit.",245);
        }
        return digits.ContainsAnyExcept('0');
    }
    /// <summary>文字列を uniqueidentifier へ。先頭の36文字(または {} で囲んだ36文字)だけを読む。読めなければ 8169。</summary>
    public static Guid? StringToGuid(string? text){
        if(text is null){
            return null;
        }
        var braced=text.StartsWith('{');
        var digits=text.AsSpan(braced?1:0);
        if(digits.Length<36||braced&&(digits.Length<37||digits[36]!='}')||!Guid.TryParseExact(digits[..36],"D",out var guid)){
            throw new SqlFunctionException("Conversion failed when converting from a character string to uniqueidentifier.",8169);
        }
        return guid;
    }
    /// <summary>文字列を varbinary へ。nvarchar は UTF-16(リトルエンディアン)、varchar は照合順序の文字コード。</summary>
    public static byte[]? StringToBinary(string? text,bool unicode,SqlCollation collation){
        if(text is null){
            return null;
        }
        if(unicode){
            return Encoding.Unicode.GetBytes(text);
        }
        return collation.Encoding.GetBytes(text);
    }
    // ---- 数値どうし・文字列の長さ ----
    /// <summary>decimal を整数型へ。0の方へ切り捨てる。型に入らなければ 8115。</summary>
    public static long? ToInteger(decimal? value,long minimum,long maximum,string typeName){
        if(value is not{} number){return null;}
        var integer=decimal.Truncate(number);
        if(integer<minimum||integer>maximum){
            throw new SqlFunctionException($"Arithmetic overflow error converting numeric to data type {typeName}.",8115){State=2};
        }
        return (long)integer;
    }
    /// <summary>int 以下の整数を、より小さい整数型へ。型に入らなければ 220。</summary>
    public static long? ToInteger(int? value,long minimum,long maximum,string typeName){
        if(value<minimum||value>maximum){
            throw new SqlFunctionException($"Arithmetic overflow error for data type {typeName}, value = {value}.",220){State=typeName=="tinyint"?2:1};
        }
        return value;
    }
    /// <summary>money と smallmoney を整数型へ。中間値はゼロから遠ざかる方向へ丸める。</summary>
    public static long? MoneyToInteger(decimal? value,long minimum,long maximum,string typeName,bool small){
        if(ToMoney(value,small) is not{} number){return null;}
        var integer=decimal.Round(number,0,MidpointRounding.AwayFromZero);
        if(integer<minimum||integer>maximum){
            var error=integer is <int.MinValue or >int.MaxValue?237:typeName=="smallint"?220:small?8115:232;
            var source=small?"smallmoney":"money";
            throw new SqlFunctionException($"Arithmetic overflow error converting {source} to data type {typeName}.",error);
        }
        return (long)integer;
    }
    /// <summary>float を整数型へ。0の方へ切り捨てる。型に入らなければ 232(bigint は 8115)。</summary>
    public static long? ToInteger(double? value,long minimum,long maximum,string typeName){
        if(value is not{} number){
            return null;
        }
        var truncated=Math.Truncate(number);
        if(truncated<minimum||truncated>maximum){
            throw new SqlFunctionException($"Arithmetic overflow error converting float to data type {typeName}.",typeName=="bigint"?8115:232){
                State=typeName switch{"int"=>3,"tinyint"=>1,_=>2}
            };
        }
        return (long)truncated;
    }
    /// <summary>
    /// float を decimal へ。桁は呼び出し側が <see cref="SqlArithmetic.Fit"/> で合わせる。
    /// C# の (decimal) は先に15桁へ丸めるので、1.005 が 1.01 になる。本物は float の正確な値(1.00499…)から丸めるので 1.00。
    /// </summary>
    public static decimal? ToDecimal(double? value){
        if(value is not{} number){
            return null;
        }
        if(!double.IsFinite(number)||Math.Abs(number)>=79228162514264337593543950336d){
            throw new SqlFunctionException("Arithmetic overflow error converting float to data type numeric.",8115){State=6};
        }
        var bits=BitConverter.DoubleToInt64Bits(number);
        var exponent=(int)(bits>>52&0x7FF);
        // 値は mantissa×2^exponent。
        var mantissa=bits&0xFFFFFFFFFFFFF|(exponent==0?0:1L<<52);
        exponent=Math.Max(exponent,1)-1075;
        for(var scale=28;;scale--){
            var scaled=mantissa*BigInteger.Pow(10,scale);
            scaled=exponent>=0?scaled<<exponent:scaled+(BigInteger.One<<-exponent-1)>>-exponent;
            if(scaled.GetBitLength()>96){continue;}
            var low=(ulong)(scaled&ulong.MaxValue);
            return new decimal((int)low,(int)(low>>32),(int)(uint)(scaled>>64),number<0,(byte)scale);
        }
    }
    /// <summary>int 以下の整数を長さの決まった文字列型へ。入らなければ "*"(本物と同じ)。</summary>
    public static string? IntegerToString(int? value,int length){
        var text=IntegerToString((long?)value);
        return length>=0&&text?.Length>length?"*":text;
    }
    /// <summary>bigint を長さの決まった文字列型へ。入らなければ 8115。</summary>
    public static string? IntegerToString(long? value,int length){
        var text=IntegerToString(value);
        if(length>=0&&text?.Length>length){
            throw new SqlFunctionException("Arithmetic overflow error converting expression to data type varchar.",8115);
        }
        return text;
    }

    /// <summary>整数を指定した長さの nvarchar に変換する。</summary>
    public static string? IntegerToUnicodeString(long? value,int length){
        var text=IntegerToString(value);
        if(text is not null&&length>=0&&text.Length>length){
            throw new SqlFunctionException("Arithmetic overflow error converting expression to data type nvarchar.",8115);
        }
        return text;
    }
    /// <summary>長さの決まった nvarchar の列へ入れる値。後ろの空白だけが入らなければ切り、それ以外で入らなければ 2628(本物と同じ)。</summary>
    [return:NotNullIfNotNull(nameof(text))]
    public static string? FitString(string? text,int length){
        if(text is null||TryFit(ref text,"nvarchar",length,null)){
            return text;
        }
        throw TooLong(text,length);
    }
    /// <summary>
    /// 長さの決まった varchar・char・nchar・nvarchar の列へ入れる値。入らないときの決まりは nvarchar の列と同じ。
    /// varchar と char の長さは、照合順序の文字コードでのバイト数で数える。char と nchar は、短ければ後ろを空白で埋める。
    /// </summary>
    [return:NotNullIfNotNull(nameof(text))]
    public static string? FitString(string? text,string type,int length,SqlCollation collation){
        if(text is null||TryFit(ref text,type,length,collation.Name)){
            return text;
        }
        throw TooLong(text,length);
    }
    private static SqlFunctionException TooLong(string text,int length)=>
        new($"String or binary data would be truncated. Truncated value: '{text[..Math.Min(length,text.Length)]}'.",2628);
    /// <summary>文字を列の型に合わせる。後ろの空白のほかに入らない文字があれば、何も変えずに false を返す。</summary>
    internal static bool TryFit(ref string text,string type,int length,string? collation){
        if(type is "varchar" or "char"&&text.AsSpan().ContainsAnyExceptInRange('\0','\x7F')){
            // 文字コードに無い文字は ? になる。
            var encoding=SqlCollation.Get(collation!).Encoding;
            var bytes=encoding.GetBytes(text);
            if(bytes.Length>length&&bytes.AsSpan(length).ContainsAnyExcept((byte)' ')){return false;}
            text=encoding.GetString(bytes);
            if(type=="char"&&bytes.Length<length){text+=new string(' ',length-bytes.Length);}
            else if(bytes.Length>length){text=text.TrimEnd(' ')+new string(' ',length-encoding.GetByteCount(text.TrimEnd(' ')));}
            return true;
        }
        if(text.Length>length){
            // 後ろの空白だけが入らないときは、切って入れる。
            if(text.AsSpan(length).ContainsAnyExcept(' ')){return false;}
            text=text[..length];
        }
        if(type is "char" or "nchar"){text=text.PadRight(length);}
        return true;
    }
    /// <summary>char(n) へ。長すぎれば切り、短ければ空白で埋める。</summary>
    public static string? FixedAnsi(string? text,int length)=>Fixed(text,length);
    /// <summary>nchar(n) へ。長すぎれば切り、短ければ空白で埋める。</summary>
    public static string? FixedUnicode(string? text,int length)=>Fixed(text,length);
    private static string? Fixed(string? text,int length){
        if(text is null){
            return null;
        }
        if(text.Length>length){
            return text[..length];
        }
        return text.PadRight(length);
    }
    /// <summary>bit を整数へ。</summary>
    public static int? BitToInteger(bool? value){
        if(value is not{} bit){
            return null;
        }
        if(bit){
            return 1;
        }
        return 0;
    }
    /// <summary>数を bit へ。0以外は 1。</summary>
    public static bool? ToBit(decimal? value){
        if(value is not{} number){
            return null;
        }
        return number!=0;
    }
    /// <summary>float を bit へ。0以外は 1。</summary>
    public static bool? ToBit(double? value){
        if(value is not{} number){
            return null;
        }
        return number!=0;
    }
    /// <summary>CAST・CONVERT で長さの決まった文字列型へ。長すぎる分は切り捨てる(明示の変換なのでエラーにしない)。</summary>
    public static string? Truncate(string? text,int length){
        if(text is null||length<0||text.Length<=length){
            return text;
        }
        return text[..length];
    }

    /// <summary>nvarchar の長さへ切り詰め、公開 C# から SQL の型を復元できるようにする。</summary>
    public static string? TruncateUnicode(string? text,int length)=>Truncate(text,length);
    /// <summary>varchar の長さへ切り詰め、公開 C# から SQL の型を復元できるようにする。</summary>
    public static string? TruncateAnsi(string? text,int length)=>Truncate(text,length);
    /// <summary>varbinary を文字列へ。nvarchar は UTF-16(リトルエンディアン。奇数の最後のバイトは捨てる)、varchar は照合順序の文字コードで読む。</summary>
    public static string? BinaryToString(byte[]? value,bool unicode,SqlCollation collation){
        if(value is null){
            return null;
        }
        if(unicode){
            return Encoding.Unicode.GetString(value,0,value.Length/2*2);
        }
        return collation.Encoding.GetString(value);
    }
    // ---- 補助 ----
    private static long? StringToInt64(string? text,string typeName){
        if(text is null){
            return null;
        }
        var digits=Unsigned(text.Trim(' '),out var negative);
        if(digits.ContainsAnyExceptInRange('0','9')){
            throw new SqlFunctionException($"Conversion failed when converting the varchar value '{text}' to data type {typeName}.",245);
        }
        // 数字が無ければ 0(空の文字列と、符号だけの文字列)。
        if(!Int128.TryParse(digits.Length==0?"0":digits,NumberStyles.None,CultureInfo.InvariantCulture,out var number)||(negative?-number:number)<long.MinValue||(negative?-number:number)>long.MaxValue){
            throw typeName=="int"?new SqlFunctionException($"The conversion of the varchar value '{text}' overflowed an int column.",248)
                :new SqlFunctionException($"Arithmetic overflow error converting expression to data type {typeName}.",8115);
        }
        return (long)(negative?-number:number);
    }
    // 符号と、その後ろ。符号と数字の間には空白があってもよい。
    private static ReadOnlySpan<char> Unsigned(string text,out bool negative){
        negative=text.StartsWith('-');
        return negative||text.StartsWith('+')?text.AsSpan(1).TrimStart(' '):text;
    }
    private static string Fraction(DateTime date,SqlTemporalType type,byte scale){
        var ticks=date.Ticks%TimeSpan.TicksPerSecond;
        switch(type){
            case SqlTemporalType.DateTime:
                return (ticks/TimeSpan.TicksPerMillisecond).ToString("D3",CultureInfo.InvariantCulture);
            case SqlTemporalType.SmallDateTime:
                return "000";
            case SqlTemporalType.Date:
                return "";
            default:{
                if(scale==0){
                    return "";
                }
                return (ticks/SqlTemporal.Quantum(scale)).ToString("D"+scale,CultureInfo.InvariantCulture);
            }
        }
    }
    // style 126・127 は、小数部が0のとき書かない。
    private static string TrimFraction(string fraction){
        if(fraction.Trim('0').Length==0){
            return "";
        }
        return fraction;
    }
    private static string Dot(string fraction){
        if(fraction.Length==0){
            return "";
        }
        return "."+fraction;
    }
    // 秒と小数秒の区切り。datetime・smalldatetime は ":"、datetime2 などは "."(style 9・13・14 など)。
    private static string Separated(string fraction,SqlTemporalType type){
        if(type is SqlTemporalType.DateTime or SqlTemporalType.SmallDateTime){
            return Colon(fraction);
        }
        return Dot(fraction);
    }
    private static string Colon(string fraction){
        if(fraction.Length==0){
            return "";
        }
        return ":"+fraction;
    }
    private static string Clock12(DateTime date,bool seconds,string fraction,SqlTemporalType type){
        var hour=date.Hour%12;
        if(hour==0){
            hour=12;
        }
        var suffix="AM";
        if(date.Hour>=12){
            suffix="PM";
        }
        var text=hour.ToString(CultureInfo.InvariantCulture).PadLeft(2)+":"+date.Minute.ToString("D2",CultureInfo.InvariantCulture);
        if(seconds){
            text+=":"+date.Second.ToString("D2",CultureInfo.InvariantCulture)+Separated(fraction,type);
        }
        return text+suffix;
    }
    private static string Clock12Seconds(DateTime date){
        var hour=date.Hour%12;
        if(hour==0){
            hour=12;
        }
        var suffix="AM";
        if(date.Hour>=12){
            suffix="PM";
        }
        return hour.ToString(CultureInfo.InvariantCulture).PadLeft(2)+":"+date.Minute.ToString("D2",CultureInfo.InvariantCulture)+":"+date.Second.ToString("D2",CultureInfo.InvariantCulture)+" "+suffix;
    }
    // 1.23457e+006 の形。指数は符号と3桁。
    private static string Scientific(double number,int decimals,int exponentDigits){
        var text=number.ToString("0."+new string('0',decimals)+"e+"+new string('0',exponentDigits),CultureInfo.InvariantCulture);
        return text;
    }
}
