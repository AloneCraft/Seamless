using System.Globalization;
using System.Text.RegularExpressions;

namespace Seamless.Database.SqlServer.Functions;

// 文字列 → 時刻。
public static partial class ConversionFunctions{
    /// <summary>
    /// CONVERT(time(scale), 文字列, style)。時刻だけの文字と、日付の後ろに時刻を書いた文字を読む。日付だけなら 00:00:00、時差は捨てる。読めなければ 241。
    /// 書式の番号 style は、区切りのある数字の日付(2024/02/29 など)の順と年の桁数だけを決める。月名を使う番号では、その日付は 9807 になる。
    /// </summary>
    public static TimeOnly? StringToTime(string? text,byte scale,int style=0){
        if(text is null){
            return null;
        }
        if(!IsTimeStyle(style)){
            throw new SqlFunctionException($"{style} is not a valid style number when converting from varchar to time.",9809);
        }
        var trimmed=text.Trim(' ','\t');
        if(trimmed.Length==0){
            return TimeOnly.MinValue;
        }
        if(style is 6 or 7 or 8 or 9 or 12 or 13 or 14 or 24 or 100 or 106 or 107 or 108 or 109 or 112 or 113 or 114&&NumericDateText.IsMatch(trimmed)){
            throw new SqlFunctionException($"The input character string does not follow style {style}, either change the input character string or use a different style.",9807);
        }
        var match=TimeText.Match(trimmed);
        // 時差は、2024-02-29+09:00 のように日付だけの文字にも付けられる。
        var offset=match.Success?Match.Empty:DateWithOffset.Match(trimmed);
        var date=match.Success?match.Groups["date"].Value:offset.Success?offset.Groups["date"].Value:trimmed;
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
        // T でつなぐ形と、時差の付いた日付は、番号に関係なく年月日の順。
        var isIso=offset.Success||match.Groups["iso"].Success;
        if(date.Length>0&&!IsDate(date.Replace('\t',' '),isIso?0:style,match.Success)){
            throw Unreadable();
        }
        // 小数は9桁まで読み、1回だけ四捨五入する。
        var nanoseconds=(hour*3600L+minute*60+second)*1_000_000_000+Part("millisecond")*1_000_000L;
        if(match.Groups["fraction"].Value is{Length:>0} fraction){
            nanoseconds+=long.Parse(fraction.PadRight(9,'0'),NumberStyles.None,CultureInfo.InvariantCulture);
        }
        return new TimeOnly(SqlTemporal.RoundInDay(nanoseconds,SqlTemporal.Quantum(scale)*100,TimeSpan.TicksPerDay*100)/100);

        int Part(string name)=>match.Groups[name] is{Length:>0} part?Number(part.ValueSpan):0;
        static SqlFunctionException Unreadable()=>new("Conversion failed when converting date and/or time from character string.",241);
    }
    /// <summary>文字から time への変換で使える書式の番号か。イスラム暦の 130 と 131 には対応しない。ほかの番号は、本物でもエラー 9809 になる。</summary>
    internal static bool IsTimeStyle(int style)=>style is >=0 and <=14 or >=20 and <=25 or >=100 and <=114 or 120 or 121 or 126 or 127;

    // 時刻と一緒に書ける、存在する日付か。日付の値は time には要らない。
    private static bool IsDate(string date,int style,bool hasTime){
        if(NumericDate.Match(date) is{Success:true} numeric){
            string[] parts=[numeric.Groups[1].Value,numeric.Groups[3].Value,numeric.Groups[4].Value];
            return style switch{
                0=>parts[0].Length==4?Follows(parts,"ymd",4):Follows(parts,"mdy",parts[2].Length==4?4:2),
                1 or 10 or 22=>Follows(parts,"mdy",2),
                101 or 110=>Follows(parts,"mdy",4),
                3 or 4 or 5=>Follows(parts,"dmy",2),
                103 or 104 or 105=>Follows(parts,"dmy",4),
                2 or 11=>Follows(parts,"ymd",2),
                _=>Follows(parts,"ymd",4)
            };
        }
        if(NamedDate.Match(date) is not{Success:true} named){return false;}
        var month=1;
        if(named.Groups["name"] is{Success:true} name&&(month=MonthOf(name.Value))==0){return false;}
        // 後ろに時刻があれば、月名と1つの数字だけの日付も読める。その数字は何でもよい。
        if(named.Groups["loose"].Success){return hasTime;}
        if(named.Groups["month"] is{Success:true} number){month=Number(number.ValueSpan);}
        return Exists(named.Groups["year"].Value,month,named.Groups["day"] is{Success:true} day?Number(day.ValueSpan):1);

        static bool Follows(string[] parts,string order,int digits){
            var (year,month,day)=(parts[order.IndexOf('y')],parts[order.IndexOf('m')],parts[order.IndexOf('d')]);
            return (digits==4?year.Length==4:year.Length<=2)&&month.Length<=2&&day.Length<=2&&Exists(year,Number(month),Number(day));
        }
        static bool Exists(string text,int month,int day){
            var year=Number(text);
            if(text.Length<=2){year+=year<50?2000:1900;}
            return year>=1&&month is >=1 and <=12&&day>=1&&day<=DateTime.DaysInMonth(year,month);
        }
        static int MonthOf(string name){
            var names=CultureInfo.InvariantCulture.DateTimeFormat;
            for(var month=1;month<=12;month++){
                if(name.Equals(names.GetMonthName(month),StringComparison.OrdinalIgnoreCase)||name.Equals(names.GetAbbreviatedMonthName(month),StringComparison.OrdinalIgnoreCase)){return month;}
            }
            return 0;
        }
    }
    private static int Number(ReadOnlySpan<char> digits)=>int.Parse(digits,NumberStyles.None,CultureInfo.InvariantCulture);

    // 時刻で終わる文字。前に日付があれば date に入る。T でつなぐ形だけは、桁も区切りも決まっている。
    [GeneratedRegex("""
        \A(?:
          (?<iso>(?<date>[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}))[ \t]*T(?<hour>[0-9]{2}):(?<minute>[0-9]{2}):(?<second>[0-9]{2})(?:\.(?<fraction>[0-9]{1,9}))?(?:Z|[+\-](?<offsetHour>[0-9]{2}):(?<offsetMinute>[0-9]{2}))?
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
    [GeneratedRegex("\\A(?<date>[0-9]{4}-[0-9]{1,2}-[0-9]{1,2})(?:Z|[+-](?:0[0-9]|1[0-3]):[0-5][0-9]|[+-]14:00)\\z",RegexOptions.CultureInvariant)]
    private static partial Regex DateWithOffset{get;}
    // 同じ区切りでつないだ3つの数字。
    [GeneratedRegex("\\A([0-9]{1,4}) *([-/.]) *([0-9]{1,4}) *\\2 *([0-9]{1,4})\\z",RegexOptions.CultureInvariant)]
    private static partial Regex NumericDate{get;}
    // 月名を使う番号で、エラー 9807 になる文字。- でつなぐ形だけは、後ろに時刻のほかの文字が続くと、別の読めない文字として扱われる。
    [GeneratedRegex("\\A[0-9\uFF10-\uFF19]+ *(?:([/.]) *[0-9\uFF10-\uFF19]+ *\\1 *[0-9\uFF10-\uFF19]|- *[0-9\uFF10-\uFF19]+ *- *[0-9\uFF10-\uFF19]+(?:[ \\t]+[0-9]|\\z))",RegexOptions.CultureInvariant)]
    private static partial Regex NumericDateText{get;}
    // 区切りの無い数字の日付と、英語の月名のある日付。
    [GeneratedRegex("""
        \A(?:
          (?<year>[0-9]{4})
        | (?<year>[0-9]{4}|[0-9]{2})(?<month>[0-9]{2})(?<day>[0-9]{2})
        | (?<day>[0-9]{1,2})[ ]*(?<mark>[-/.])[ ]*(?<name>[A-Za-z]+)[ ]*\k<mark>[ ]*(?<year>[0-9]{4}|[0-9]{1,2})
        | (?<year>[0-9]{4})[ ]*(?<mark>[-/.])[ ]*(?<name>[A-Za-z]+)[ ]*\k<mark>[ ]*(?<day>[0-9]{1,2})
        | (?<day>[0-9]{1,2})[ ]*(?<name>[A-Za-z]+)[ ]*,?[ ]*(?<year>[0-9]{4}|[0-9]{1,2})
        | (?<name>[A-Za-z]+)[ ]*(?<day>[0-9]{1,2})(?:[ ]*,[ ]*|[ ]+)(?<year>[0-9]{4}|[0-9]{1,2})
        | (?<year>[0-9]{4})[ ]*(?<name>[A-Za-z]+)[ ]*(?<day>[0-9]{1,2})
        | (?<year>[0-9]{4})[ ]+(?<day>[0-9]{1,2})[ ]*(?<name>[A-Za-z]+)
        | (?<day>[0-9]{1,2})[ ]+(?<year>[0-9]{4}|[0-9]{1,2})[ ]*(?<name>[A-Za-z]+)
        | (?<name>[A-Za-z]+)[ ]*(?<year>[0-9]{4})[ ]+(?<day>[0-9]{1,2})
        | (?<name>[A-Za-z]+)[ ]*,?[ ]*(?<year>[0-9]{4})
        | (?<year>[0-9]{4})[ ]*(?<name>[A-Za-z]+)
        | (?<name>[A-Za-z]+)[ ]*(?<loose>[0-9]{1,2})
        | (?<loose>[0-9]{1,2})[ ]*(?<name>[A-Za-z]+)
        )\z
        """,RegexOptions.CultureInvariant|RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex NamedDate{get;}
}
