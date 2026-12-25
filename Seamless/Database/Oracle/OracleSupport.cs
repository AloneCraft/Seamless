using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace Seamless.Database.Oracle;

/// <summary>
/// 書き出し先の DB に置く、補助の関数。スキーマごとに1つのパッケージ SEAMLESS へ、使う物だけを入れる。
/// Oracle にそのままの形が無い SQL Server の動き(値の範囲、0で割ったとき、変換できない文字、1582年より前の日付など)を、1か所で受け持つ。
/// どの関数も、NULL を渡すと NULL を返す。
/// </summary>
internal static partial class OracleSupport{
    internal const string Package="SEAMLESS";
    // 決まった番号の無いエラーに使う番号。
    private const string refuse="RAISE_APPLICATION_ERROR(-20999,";
    private static readonly ImmutableArray<(string Name,string Signature,string Body)> functions=[
        Range("to_tinyint","0","255"),Range("to_smallint","-32768","32767"),Range("to_int","-2147483648","2147483647"),Range("to_bigint","-9223372036854775808","9223372036854775807"),
        // 桁は4つに四捨五入する。範囲は NUMBER(19,4) より狭い。
        Money("to_money","-922337203685477.5808","922337203685477.5807"),Money("to_smallmoney","-214748.3648","214748.3647"),
        ("modulo","(a NUMBER,b NUMBER) RETURN NUMBER","""
            BEGIN
                -- Oracle の MOD は、0で割ると元の数を返す。
                IF b=0 AND a IS NOT NULL THEN RAISE ZERO_DIVIDE; END IF;
                RETURN MOD(a,b);
            END;
            """),
        // 決まった桁で切り捨てる割り算。Oracle の割り算は約40桁で丸めるので、筆算で1桁ずつ求める。
        ("divide","(a NUMBER,b NUMBER,scale NUMBER) RETURN NUMBER","""
                rest NUMBER:=ABS(a);
                divisor NUMBER:=ABS(b);
                result NUMBER;
                digit NUMBER;
                unit NUMBER:=1;
            BEGIN
                IF a IS NULL OR b IS NULL THEN RETURN NULL; END IF;
                IF b=0 THEN RAISE ZERO_DIVIDE; END IF;
                WHILE TRUNC(rest)<>rest OR TRUNC(divisor)<>divisor LOOP
                    rest:=rest*10;
                    divisor:=divisor*10;
                END LOOP;
                digit:=MOD(rest,divisor);
                result:=ROUND((rest-digit)/divisor);
                rest:=digit;
                FOR place IN 1..scale LOOP
                    EXIT WHEN rest=0;
                    rest:=rest*10;
                    unit:=unit/10;
                    digit:=TRUNC(rest/divisor);
                    IF digit*divisor>rest THEN digit:=digit-1; END IF;
                    rest:=rest-digit*divisor;
                    result:=result+digit*unit;
                END LOOP;
                RETURN CASE WHEN SIGN(a)*SIGN(b)<0 THEN -result ELSE result END;
            END;
            """),
        Finite("finite","BINARY_DOUBLE"),Finite("finite_real","BINARY_FLOAT"),
        Divide("divide_double","BINARY_DOUBLE"),Divide("divide_real","BINARY_FLOAT"),
        // 2進の小数の正確な値。Oracle の変換は先に17桁へ丸めるので、半分の所の丸めが変わる。
        ("to_exact","(value BINARY_DOUBLE) RETURN NUMBER","""
                bits VARCHAR2(16);
                exponent NUMBER;
                result NUMBER;
            BEGIN
                IF value IS NULL THEN RETURN NULL; END IF;
                bits:=RAWTOHEX(UTL_RAW.CAST_FROM_BINARY_DOUBLE(value,1));
                exponent:=MOD(TO_NUMBER(SUBSTR(bits,1,3),'XXX'),2048);
                result:=TO_NUMBER(SUBSTR(bits,4),'XXXXXXXXXXXXX');
                IF exponent>0 THEN result:=result+4503599627370496; ELSE exponent:=1; END IF;
                FOR step IN 1..exponent-1075 LOOP result:=result*2; END LOOP;
                FOR step IN 1..1075-exponent LOOP result:=result*0.5; END LOOP;
                RETURN CASE WHEN value<0 THEN -result ELSE result END;
            END;
            """),
        // 半分は0から遠い方へ。Oracle の ROUND は、浮動小数を近い偶数へ丸める。
        ("round_double","(value BINARY_DOUBLE,digits NUMBER,truncates NUMBER) RETURN BINARY_DOUBLE","""
                factor BINARY_DOUBLE:=TO_BINARY_DOUBLE(POWER(10,digits));
                moved BINARY_DOUBLE:=value*factor;
                result BINARY_DOUBLE:=TRUNC(moved);
            BEGIN
                IF truncates=0 AND ABS(moved-result)>=0.5D THEN result:=result+CASE WHEN moved<0 THEN -1D ELSE 1D END; END IF;
                result:=result/factor;
                IF result IS INFINITE OR result IS NAN THEN RAISE overflow; END IF;
                RETURN result;
            END;
            """),
        // 数字だけの文字を整数にする。空白だけなら0。
        ("to_integer","(value NVARCHAR2) RETURN NUMBER","""
                digits NVARCHAR2(2000):=TRIM(value);
            BEGIN
                IF value IS NULL THEN RETURN NULL; END IF;
                IF SUBSTR(digits,1,1) IN ('+','-') THEN digits:=SUBSTR(digits,2); END IF;
                IF TRANSLATE(digits,'x0123456789','x') IS NOT NULL THEN RAISE INVALID_NUMBER; END IF;
                RETURN CASE WHEN SUBSTR(TRIM(value),1,1)='-' THEN -1 ELSE 1 END*NVL(TO_NUMBER(digits),0);
            END;
            """),
        ("to_decimal","(value NVARCHAR2) RETURN NUMBER","""
                digits NVARCHAR2(2000):=TRIM(value);
                place NUMBER;
            BEGIN
                IF value IS NULL THEN RETURN NULL; END IF;
                -- 符号だけのときは、SQL Server では範囲の外のエラーになる。
                IF digits IN ('+','-') THEN RAISE overflow; END IF;
                IF SUBSTR(digits,1,1) IN ('+','-') THEN digits:=SUBSTR(digits,2); END IF;
                place:=NVL(INSTR(digits,'.'),0);
                IF place>0 THEN digits:=SUBSTR(digits,1,place-1)||SUBSTR(digits,place+1); END IF;
                IF digits IS NULL OR TRANSLATE(digits,'x0123456789','x') IS NOT NULL THEN RAISE INVALID_NUMBER; END IF;
                RETURN CASE WHEN SUBSTR(TRIM(value),1,1)='-' THEN -1 ELSE 1 END*TO_NUMBER(digits)/CASE WHEN place>0 THEN POWER(10,LENGTH(digits)-place+1) ELSE 1 END;
            END;
            """),
        // 前後のタブと改行も読み飛ばし、指数は d でも書ける。
        ("to_float","(value NVARCHAR2) RETURN BINARY_DOUBLE","""
                number_text VARCHAR2(4000):=TRANSLATE(LTRIM(RTRIM(value,' '||CHR(9)||CHR(10)||CHR(13)),' '||CHR(9)||CHR(10)||CHR(13)),'dDe','EEE');
                result BINARY_DOUBLE;
            BEGIN
                IF value IS NULL THEN RETURN NULL; END IF;
                IF number_text IS NULL THEN RETURN 0; END IF;
                IF NOT REGEXP_LIKE(number_text,'^[-+]?([[:digit:]]+[.]?[[:digit:]]*|[.][[:digit:]]+)(E[-+]?[[:digit:]]+)?$') THEN RAISE INVALID_NUMBER; END IF;
                -- 小数点の文字は、接続の設定で変わる。
                result:=TO_BINARY_DOUBLE(REPLACE(number_text,'.',SUBSTR(TO_CHAR(0.5),1,1)));
                IF result IS INFINITE THEN RAISE overflow; END IF;
                RETURN result;
            END;
            """),
        // 数を文字にして入りきらないとき。instead があればその文字、無ければエラー。
        ("fit","(value NVARCHAR2,capacity NUMBER,instead NVARCHAR2) RETURN NVARCHAR2","""
            BEGIN
                IF LENGTH(value)>capacity THEN
                    IF instead IS NULL THEN RAISE overflow; END IF;
                    RETURN instead;
                END IF;
                RETURN value;
            END;
            """),
        // varchar に入らない文字は、SQL Server では ? などに変わる。黙って違う値にしないで、エラーにする。
        ("to_windows1252","(value NVARCHAR2) RETURN VARCHAR2","""
            BEGIN
                IF UTL_RAW.COMPARE(UTL_I18N.STRING_TO_RAW(value,'AL16UTF16'),UTL_I18N.STRING_TO_RAW(UTL_I18N.RAW_TO_NCHAR(UTL_I18N.STRING_TO_RAW(value,'WE8MSWIN1252'),'WE8MSWIN1252'),'AL16UTF16'))<>0 THEN
            """+"\n        "+refuse+"""
            'varchar に入らない文字があります。');
                END IF;
                RETURN TO_CHAR(value);
            END;
            """),
        ("like_pattern","(value NVARCHAR2) RETURN NVARCHAR2","""
            BEGIN
                IF INSTR(value,'[')>0 THEN
            """+" "+refuse+"""
            'LIKE の [ ] の指定は、Oracle にはありません。'); END IF;
                RETURN value;
            END;
            """),
        // Oracle だけが別の文字に直す文字は、C# と同じく元のまま残す。点の無い i と点のある I、新しい版の Unicode で足された文字。
        ("upper_text","(value NVARCHAR2) RETURN NVARCHAR2",Cased("NLS_UPPER",@"\0131\019B\0264\1C8A\A7CD\A7CF\A7D3\A7D5\A7DB")),
        ("lower_text","(value NVARCHAR2) RETURN NVARCHAR2",Cased("NLS_LOWER",@"\0130\1C89\A7CB\A7CC\A7CE\A7D2\A7D4\A7DA\A7DC")),
        ("comparable","(value NVARCHAR2,collation VARCHAR2) RETURN NVARCHAR2","""
            BEGIN
                IF LENGTH(value)>
            """+OracleCollation.SafeLength+" AND LENGTHB(NLSSORT(value,'NLS_SORT='||collation))>="+OracleCollation.LongestKey+" THEN "+refuse+"""
            '長すぎる文字は、Oracle では大文字と小文字などを区別せずに比べることができません。'); END IF;
                RETURN value;
            END;
            """),
        // 列へ入れる文字。長すぎても、はみ出した所が空白だけなら切ってよい。そうでなければ、列の長さのエラーになる。
        ("to_length","(value NVARCHAR2,capacity NUMBER) RETURN NVARCHAR2","""
            BEGIN
                RETURN CASE WHEN LENGTH(value)>capacity AND RTRIM(SUBSTR(value,capacity+1)) IS NULL THEN SUBSTR(value,1,capacity) ELSE value END;
            END;
            """),
        // NULL を許さない列へ入れる値。空の文字列を持てる列は、Oracle の側では NULL を断れない。
        ("required","(value NVARCHAR2) RETURN NVARCHAR2","""
                missing EXCEPTION;
                PRAGMA EXCEPTION_INIT(missing,-1400);
            BEGIN
                IF value IS NULL THEN RAISE missing; END IF;
                RETURN value;
            END;
            """),
        ("row_count","(value NUMBER) RETURN NUMBER","""
            BEGIN
                IF value IS NULL OR value<0 THEN
            """+" "+refuse+"""
            '取り出す行の数が、NULL か負です。'); END IF;
                RETURN value;
            END;
            """),
        ("substring","(value NVARCHAR2,first NUMBER,size_ NUMBER) RETURN NVARCHAR2","""
                start_ NUMBER:=GREATEST(first,1);
            BEGIN
                IF size_<0 THEN
            """+" "+refuse+"""
            '取り出す長さが負です。'); END IF;
                RETURN CASE WHEN first+size_>start_ THEN SUBSTR(value,start_,first+size_-start_) END;
            END;
            """),
        ("right_text","(value NVARCHAR2,size_ NUMBER) RETURN NVARCHAR2","""
            BEGIN
                IF size_<0 THEN
            """+" "+refuse+"""
            '取り出す長さが負です。'); END IF;
                RETURN SUBSTR(value,GREATEST(LENGTH(value)-size_,0)+1);
            END;
            """),
        ("replicate","(value NVARCHAR2,times NUMBER) RETURN NVARCHAR2","""
                result NVARCHAR2(16000);
            BEGIN
                IF value IS NOT NULL THEN
                    FOR step IN 1..NVL(times,0) LOOP result:=result||value; END LOOP;
                END IF;
                RETURN result;
            END;
            """),
        // 0001-01-01 を0とする日の番号。Oracle の日付どうしの引き算は、1582年10月より前を別の暦で数える。
        ("day_number","(value TIMESTAMP_UNCONSTRAINED) RETURN NUMBER","""
                moved NUMBER:=EXTRACT(MONTH FROM value)-3;
                years NUMBER:=EXTRACT(YEAR FROM value);
            BEGIN
                IF moved<0 THEN
                    moved:=moved+12;
                    years:=years-1;
                END IF;
                RETURN years*365+TRUNC(years/4)-TRUNC(years/100)+TRUNC(years/400)+TRUNC((153*moved+2)/5)+EXTRACT(DAY FROM value)-307;
            END;
            """),
        ("to_day","(years NUMBER,months NUMBER,days NUMBER) RETURN DATE","""
            BEGIN
                IF years NOT BETWEEN 1 AND 9999 THEN RAISE overflow; END IF;
                IF years=1582 AND months=10 AND days BETWEEN 5 AND 14 THEN
            """+" "+refuse+"""
            '1582年10月5日から14日までの日付は、Oracle の暦にはありません。'); END IF;
                RETURN TO_DATE(TO_CHAR(years*10000+months*100+days,'FM00000000'),'YYYYMMDD');
            END;
            """),
        ("from_day_number","(value NUMBER) RETURN DATE","""
                era NUMBER;
                rest NUMBER;
                years NUMBER;
                moved NUMBER;
            BEGIN
                IF value NOT BETWEEN 0 AND 3652058 THEN RAISE overflow; END IF;
                era:=TRUNC((value+306)/146097);
                rest:=value+306-era*146097;
                years:=TRUNC((rest-TRUNC(rest/1460)+TRUNC(rest/36524)-TRUNC(rest/146096))/365);
                rest:=rest-(365*years+TRUNC(years/4)-TRUNC(years/100));
                moved:=TRUNC((5*rest+2)/153);
                rest:=rest-TRUNC((153*moved+2)/5)+1;
                RETURN to_day(years+era*400+CASE WHEN moved>9 THEN 1 ELSE 0 END,moved+CASE WHEN moved>9 THEN -9 ELSE 3 END,rest);
            END;
            """),
        ("month_days","(years NUMBER,months NUMBER) RETURN NUMBER","""
            BEGIN
                RETURN CASE WHEN months IN (4,6,9,11) THEN 30 WHEN months<>2 THEN 31 WHEN MOD(years,4)=0 AND (MOD(years,100)<>0 OR MOD(years,400)=0) THEN 29 ELSE 28 END;
            END;
            """),
        ("last_day_of_month","(value TIMESTAMP_UNCONSTRAINED) RETURN DATE","""
            BEGIN
                IF value IS NULL THEN RETURN NULL; END IF;
                RETURN to_day(EXTRACT(YEAR FROM value),EXTRACT(MONTH FROM value),month_days(EXTRACT(YEAR FROM value),EXTRACT(MONTH FROM value)));
            END;
            """),
        ("day_seconds","(value TIMESTAMP_UNCONSTRAINED) RETURN NUMBER","""
            BEGIN
                RETURN EXTRACT(HOUR FROM value)*3600+EXTRACT(MINUTE FROM value)*60+EXTRACT(SECOND FROM value);
            END;
            """),
        ("dateadd","(part VARCHAR2,amount NUMBER,value TIMESTAMP_UNCONSTRAINED) RETURN TIMESTAMP_UNCONSTRAINED","""
                months NUMBER;
                days NUMBER;
                seconds NUMBER:=day_seconds(value);
                result DATE;
            BEGIN
                IF amount IS NULL OR value IS NULL THEN RETURN NULL; END IF;
                IF part IN ('year','quarter','month') THEN
                    months:=EXTRACT(YEAR FROM value)*12+EXTRACT(MONTH FROM value)-1+amount*CASE part WHEN 'year' THEN 12 WHEN 'quarter' THEN 3 ELSE 1 END;
                    IF months<12 THEN RAISE overflow; END IF;
                    -- 無い日になるときは、月の最後の日にする。
                    result:=to_day(TRUNC(months/12),MOD(months,12)+1,LEAST(EXTRACT(DAY FROM value),month_days(TRUNC(months/12),MOD(months,12)+1)));
                ELSE
                    days:=day_number(value);
                    IF part IN ('day','week') THEN days:=days+amount*CASE part WHEN 'week' THEN 7 ELSE 1 END;
                    ELSE
                        seconds:=seconds+amount*CASE part WHEN 'hour' THEN 3600 WHEN 'minute' THEN 60 WHEN 'second' THEN 1 ELSE 0.001 END;
                        days:=days+FLOOR(seconds/86400);
                        seconds:=seconds-FLOOR(seconds/86400)*86400;
                    END IF;
                    result:=from_day_number(days);
                END IF;
                RETURN CAST(result AS TIMESTAMP)+NUMTODSINTERVAL(seconds,'SECOND');
            END;
            """),
        ("datediff","(part VARCHAR2,first TIMESTAMP_UNCONSTRAINED,last TIMESTAMP_UNCONSTRAINED) RETURN NUMBER","""
                months NUMBER:=(EXTRACT(YEAR FROM last)-EXTRACT(YEAR FROM first))*12+EXTRACT(MONTH FROM last)-EXTRACT(MONTH FROM first);
                unit NUMBER;
            BEGIN
                CASE part
                    WHEN 'year' THEN RETURN EXTRACT(YEAR FROM last)-EXTRACT(YEAR FROM first);
                    WHEN 'quarter' THEN RETURN (EXTRACT(YEAR FROM last)-EXTRACT(YEAR FROM first))*4+TRUNC((EXTRACT(MONTH FROM last)-1)/3)-TRUNC((EXTRACT(MONTH FROM first)-1)/3);
                    WHEN 'month' THEN RETURN months;
                    -- 週は日曜から始まる。
                    WHEN 'week' THEN RETURN TRUNC((day_number(last)+1)/7)-TRUNC((day_number(first)+1)/7);
                    WHEN 'day' THEN RETURN day_number(last)-day_number(first);
                    ELSE
                        unit:=CASE part WHEN 'hour' THEN 3600 WHEN 'minute' THEN 60 WHEN 'second' THEN 1 ELSE 0.001 END;
                        RETURN (day_number(last)-day_number(first))*86400/unit+TRUNC(day_seconds(last)/unit)-TRUNC(day_seconds(first)/unit);
                END CASE;
            END;
            """),
        ("year_start","(years NUMBER) RETURN NUMBER","""
            BEGIN
                RETURN (years-1)*365+TRUNC((years-1)/4)-TRUNC((years-1)/100)+TRUNC((years-1)/400);
            END;
            """),
        ("day_of_year","(value TIMESTAMP_UNCONSTRAINED) RETURN NUMBER","""
            BEGIN
                RETURN day_number(value)-year_start(EXTRACT(YEAR FROM value))+1;
            END;
            """),
        // 週は月曜から始まり、木曜がある年の週になる。
        ("iso_week","(value TIMESTAMP_UNCONSTRAINED) RETURN NUMBER","""
                thursday NUMBER:=day_number(value);
                years NUMBER:=EXTRACT(YEAR FROM value);
            BEGIN
                IF value IS NULL THEN RETURN NULL; END IF;
                thursday:=thursday-MOD(thursday,7)+3;
                IF thursday<year_start(years) THEN years:=years-1;
                ELSIF thursday>=year_start(years+1) THEN years:=years+1;
                END IF;
                RETURN 1+TRUNC((thursday-year_start(years))/7);
            END;
            """),
        // datetime は 1753年から。時刻は 1/300 秒ごと。
        ("to_datetime","(value TIMESTAMP_UNCONSTRAINED) RETURN TIMESTAMP_UNCONSTRAINED","""
                fraction NUMBER:=MOD(EXTRACT(SECOND FROM value),1);
            BEGIN
                IF EXTRACT(YEAR FROM value)<1753 THEN RAISE overflow; END IF;
                RETURN value+NUMTODSINTERVAL(ROUND(ROUND(fraction*300)*10/3)/1000-fraction,'SECOND');
            END;
            """),
        // datetime の .003 と .007 は、本当は 1/300 秒と 2/300 秒。桁の多い型には、その値で入れる。
        ("full_datetime","(value TIMESTAMP_UNCONSTRAINED) RETURN TIMESTAMP_UNCONSTRAINED","""
                fraction NUMBER:=MOD(EXTRACT(SECOND FROM value),1);
            BEGIN
                RETURN value+NUMTODSINTERVAL(ROUND(ROUND(fraction*300)/300,7)-fraction,'SECOND');
            END;
            """),
    ];
    private static (string,string,string) Range(string name,string low,string high)=>(name,"(value NUMBER) RETURN NUMBER","BEGIN\n    IF value<"+low+" OR value>"+high+" THEN RAISE overflow; END IF;\n    RETURN value;\nEND;");
    private static (string,string,string) Money(string name,string low,string high)=>(name,"(value NUMBER) RETURN NUMBER","BEGIN\n    IF ROUND(value,4)<"+low+" OR ROUND(value,4)>"+high+" THEN RAISE overflow; END IF;\n    RETURN ROUND(value,4);\nEND;");
    private static (string,string,string) Finite(string name,string type)=>(name,"(value "+type+") RETURN "+type,"BEGIN\n    IF value IS INFINITE OR value IS NAN THEN RAISE overflow; END IF;\n    RETURN value;\nEND;");
    private static (string,string,string) Divide(string name,string type)=>(name,"(a "+type+",b "+type+") RETURN "+type,"    result "+type+";\nBEGIN\n    IF b=0 AND a IS NOT NULL THEN RAISE ZERO_DIVIDE; END IF;\n    result:=a/b;\n    IF result IS INFINITE OR result IS NAN THEN RAISE overflow; END IF;\n    RETURN result;\nEND;");
    private static readonly Regex Reference=References();
    /// <summary>文の中で使う補助の関数を作る文。スキーマごとに、宣言と本体の2つ。使う物が無ければ空。</summary>
    private static string Cased(string function,string kept)=>$"""
                result NVARCHAR2(32767):={function}(value,'NLS_SORT=BINARY');
                kept CONSTANT NVARCHAR2(20):=UNISTR('{kept}');
                place NUMBER;
            BEGIN
                FOR i IN 1..LENGTH(kept) LOOP
                    place:=INSTR(value,SUBSTR(kept,i,1));
                    WHILE place>0 LOOP
                        result:=SUBSTR(result,1,place-1)||SUBSTR(value,place,1)||SUBSTR(result,place+1);
                        place:=INSTR(value,SUBSTR(kept,i,1),place+1);
                    END LOOP;
                END LOOP;
                RETURN result;
            END;
            """;
    internal static IReadOnlyList<string> Statements(IEnumerable<string> statements){
        var schemas=new SortedDictionary<string,HashSet<string>>(StringComparer.Ordinal);
        foreach(var statement in statements){
            foreach(Match match in Reference.Matches(statement)){
                if(!schemas.TryGetValue(match.Groups[1].Value,out var used)){schemas.Add(match.Groups[1].Value,used=[]);}
                Add(match.Groups[2].Value,used);
            }
        }
        return [..schemas.SelectMany(static schema=>Create(schema.Key,[..functions.Where(item=>schema.Value.Contains(item.Name))]))];

        static void Add(string name,HashSet<string> used){
            var body=functions.First(item=>item.Name==name).Body;
            if(!used.Add(name)){return;}
            foreach(var item in functions){
                if(Regex.IsMatch(body,@"\b"+item.Name+@"\(",RegexOptions.CultureInvariant)){Add(item.Name,used);}
            }
        }
    }
    private static string[] Create(string schema,(string Name,string Signature,string Body)[] used){
        var name="\""+schema+"\"."+Package;
        var (declarations,bodies)=(new StringBuilder(),new StringBuilder());
        foreach(var item in used){
            declarations.Append("    FUNCTION "+item.Name+item.Signature+" DETERMINISTIC;\n");
            bodies.Append("    FUNCTION "+item.Name+item.Signature+" DETERMINISTIC IS\n    "+item.Body.Replace("\n","\n    ",StringComparison.Ordinal)+"\n");
        }
        return ["CREATE PACKAGE "+name+" AS\n"+declarations+"END;","CREATE PACKAGE BODY "+name+" AS\n    overflow EXCEPTION;\n    PRAGMA EXCEPTION_INIT(overflow,-1426);\n"+bodies+"END;"];
    }
    [GeneratedRegex("\"([^\"]+)\"\\."+Package+"\\.([a-z_0-9]+)\\(",RegexOptions.CultureInvariant)]private static partial Regex References();
}
