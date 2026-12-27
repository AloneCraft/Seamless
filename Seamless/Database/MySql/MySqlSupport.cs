using System.Globalization;
using System.Text.RegularExpressions;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.MySql;

/// <summary>
/// 書き出し先の DB に置く、補助の関数。名前は seamless__ で始め、使う物だけを作る。
/// MySQL が黙って別の値にする所(範囲の外、0 での割り算、読めない文字など)を、SQL Server と同じくエラーにする。
/// 関数は、作ったときの sql_mode を覚える。<see cref="Session"/> の設定で作れば、呼ぶ側の設定では動きが変わらない。
/// </summary>
internal static partial class MySqlSupport{
    internal const string Prefix="seamless__";
    /// <summary>表や定義を作る前に、接続へ流す設定。</summary>
    internal const string Session="SET NAMES utf8mb4,sql_mode='STRICT_TRANS_TABLES,NO_ZERO_IN_DATE,NO_ZERO_DATE,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION,ONLY_FULL_GROUP_BY,NO_AUTO_VALUE_ON_ZERO';";
    /// <summary>補助の関数が受け取れる、小数の桁。整数の部分は38桁まで入る。</summary>
    internal const int MaximumScale=27;
    private const string wide="decimal(65,27)";
    private const string whole="decimal(65,0)";
    private const string text="longtext CHARACTER SET utf8mb4";
    private static string Integer(int value)=>value.ToString(CultureInfo.InvariantCulture);
    /// <summary>補助の関数の、引数の数。</summary>
    internal static int ParameterCount(string name){
        var (depth,count)=(0,1);
        foreach(var character in Definition(name)!.SkipWhile(static character=>character!='(')){
            if(character=='('){depth++;}
            else if(character==')'&&--depth==0){return count;}
            else if(character==','&&depth==1){count++;}
        }
        throw new InvalidOperationException(name);
    }
    /// <summary>名前から、関数の定義を作る。名前の後ろに桁や単位が付く物もある。</summary>
    internal static string? Definition(string name)=>
        // 複数行の文字列の改行は、ソースの取り出し方(Windows は CRLF)で変わる。どこで組み立てても同じ本文にする。
        Text(name)?.ReplaceLineEndings("\n");
    private static string? Text(string name){
        // 戻り値の型に入らない値は、strict の設定で作った関数ではエラーになる。
        if(name is "int" or "smallint" or "bigint"){return Simple(whole,name);}
        switch(name){
            case "tinyint":return Simple(whole,"tinyint unsigned");
            case "bit":return Simple("double","bit(1)","value<>0");
            case "real":return Simple("double","float");
            // money の範囲は decimal(19,4) より狭い。
            case "money":return Ranged("decimal(19,4)","-922337203685477.5808","922337203685477.5807");
            case "smallmoney":return Ranged("decimal(10,4)","-214748.3648","214748.3647");
            case "double_to_bigint":return Simple("double","bigint","TRUNCATE(value,0)");
            // 整数どうしの、0 の方向への割り算。割り切れる数にしてから割るので、div_precision_increment に依らない。
            case "quotient":return Function(Two(whole),whole,"IF dividend IS NULL THEN RETURN NULL; END IF;\n    IF divisor=0 THEN "+Signal("22012","0 で割りました。")+" END IF;\n    RETURN (dividend-MOD(dividend,divisor))/divisor;");
            case "remainder":return Function(Two(wide),wide,"IF dividend IS NULL THEN RETURN NULL; END IF;\n    IF divisor=0 THEN "+Signal("22012","0 で割りました。")+" END IF;\n    RETURN MOD(dividend,divisor);");
            case "quotient_double":return Function(Two("double"),"double","IF dividend IS NULL THEN RETURN NULL; END IF;\n    IF divisor=0 THEN "+Signal("22012","0 で割りました。")+" END IF;\n    RETURN dividend/divisor;");
            // 半分は0から遠い方へ。MySQL の ROUND は、浮動小数を近い偶数へ丸める。
            case "round_double":return Function("value double,digits int,truncates int","double","""
                DECLARE factor double DEFAULT POW(10e0,digits);
                    DECLARE moved double DEFAULT value*factor;
                    DECLARE result double DEFAULT TRUNCATE(moved,0);
                    IF truncates=0 AND ABS(moved-result)>=0.5e0 THEN SET result=result+SIGN(moved); END IF;
                    RETURN result/factor+0e0;
                """);
            case "text_to_bigint":return Function("value "+text,"bigint","""
                DECLARE number longtext CHARACTER SET utf8mb4 DEFAULT TRIM(value);
                """+"\n    IF number REGEXP '[^-+0-9]' OR number NOT REGEXP '^[-+]?[0-9]*$' THEN "+Signal("22018","整数に変換できません。")+" END IF;"
                +"\n    IF number IN ('','+','-') THEN RETURN 0; END IF;\n    RETURN CAST(number AS decimal(65,0));");
            case "text_to_decimal":return Function("value "+text,wide,"DECLARE number longtext CHARACTER SET utf8mb4 DEFAULT TRIM(value);"
                // 符号だけのときは、SQL Server では範囲の外のエラーになる。
                +"\n    IF number IN ('+','-') OR number REGEXP '^[-+]?0*[1-9][0-9]{38}' THEN "+Signal("22003","数の範囲の外です。")+" END IF;"
                +"\n    IF number REGEXP '[^-+.0-9]' OR number NOT REGEXP '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)$' OR number REGEXP '[.][0-9]{28}' THEN "+Signal("22018","数に変換できません。")+" END IF;"
                +"\n    RETURN CAST(number AS decimal(65,27));");
            // 数を文字にして入りきらないとき。instead があればその文字、無ければエラー。
            case "fit":return Function("value "+text+",size int,instead "+text,text,"IF CHAR_LENGTH(value)>size THEN\n        IF instead IS NULL THEN "+Signal("22003","数が文字の長さに入りません。")+" END IF;\n        RETURN instead;\n    END IF;\n    RETURN value;");
            // varchar に入らない文字は、SQL Server では ? などに変わる。黙って違う値にしないで、エラーにする。
            case "windows1252":return Function("value "+text,text,"IF CONVERT(CONVERT(value USING latin1) USING utf8mb4) COLLATE utf8mb4_0900_bin<>value THEN "+Signal("22018","varchar に入らない文字があります。")+" END IF;\n    RETURN value;");
            // 列へ入れる文字。絵文字などを2と数えて長すぎれば、列の長さを超えたときと同じエラーにする。後ろの余った空白は切る。
            case "utf16_fit":return Function("value "+text+",size int",text,"DECLARE kept longtext CHARACTER SET utf8mb4 DEFAULT RTRIM(value);"
                +"\n    IF value IS NULL OR LENGTH(CONVERT(value USING utf16)) DIV 2<=size THEN RETURN value; END IF;"
                +"\n    IF LENGTH(CONVERT(kept USING utf16)) DIV 2>size THEN "+Signal("22001","文字が列の長さに入りません。").Replace(" SET "," SET MYSQL_ERRNO=1406,",StringComparison.Ordinal)+" END IF;"
                +"\n    RETURN CONCAT(kept,REPEAT(' ',size-LENGTH(CONVERT(kept USING utf16)) DIV 2));");
            // 位置と長さは UTF-16 の数え方。絵文字などは2と数える。
            case "utf16_substring":return Part("start bigint,size bigint","start","GREATEST(start,1)");
            case "utf16_right":return Part("size bigint","first","GREATEST(LENGTH(units) DIV 2-size,0)+1");
            // MySQL の UPPER と LOWER は、直すとバイト数の増える文字があると、その後ろの文字を黙って落とす。落ちたときは、後ろに空白を足して1文字ずつ直す。
            case "upper" or "lower":return Function("value "+text,text,"DECLARE result longtext CHARACTER SET utf8mb4 DEFAULT "+name.ToUpperInvariant()+"(value COLLATE utf8mb4_0900_as_ci);\n    DECLARE place int DEFAULT 1;"
                +"\n    IF value IS NULL OR CHAR_LENGTH(result)=CHAR_LENGTH(value) THEN RETURN result; END IF;\n    SET result='';\n    WHILE place<=CHAR_LENGTH(value) DO"
                +"\n        SET result=CONCAT(result,LEFT("+name.ToUpperInvariant()+"(CONCAT(SUBSTRING(value,place,1),'    ') COLLATE utf8mb4_0900_as_ci),1));\n        SET place=place+1;\n    END WHILE;\n    RETURN result;");
            // 補助文字(絵文字など)を、UTF-16 の2つ分の文字に分ける。LIKE の _ を、SQL Server と同じ数え方で合わせるときに使う。
            case "utf16_units":return Function("value "+text,text,"""
                DECLARE result longtext CHARACTER SET utf8mb4 DEFAULT '';
                    DECLARE place int DEFAULT 1;
                    DECLARE code int;
                    IF value IS NULL OR LENGTH(CONVERT(value USING utf16))=CHAR_LENGTH(value)*2 THEN RETURN value; END IF;
                    WHILE place<=CHAR_LENGTH(value) DO
                        SET code=CONV(HEX(CONVERT(SUBSTRING(value,place,1) USING utf32)),16,10);
                        SET result=CONCAT(result,IF(code<65536,SUBSTRING(value,place,1),
                            CONVERT(UNHEX(CONCAT(LPAD(HEX(983040+(code-65536) DIV 1024),8,'0'),LPAD(HEX(1048576+(code-65536)%1024),8,'0'))) USING utf32)));
                        SET place=place+1;
                    END WHILE;
                    RETURN result;
                """);
            // datetime は 1753年から。時刻は 1/300 秒ごと。
            case "datetime":return Function("value datetime(6)","datetime(3)","""
                DECLARE fraction bigint DEFAULT MICROSECOND(value);
                    DECLARE result datetime(6) DEFAULT DATE_ADD(DATE_SUB(value,INTERVAL fraction MICROSECOND),INTERVAL (((fraction*3+5000) DIV 10000)*20+3) DIV 6*1000 MICROSECOND);
                """+"\n    IF value IS NOT NULL AND (result IS NULL OR result<'1753-01-01') THEN "+Signal("22008","日付が範囲の外です。")+" END IF;\n    RETURN result;");
        }
        if(name.StartsWith("like_",StringComparison.Ordinal)){return Like(name);}
        var match=Shaped().Match(name);
        if(!match.Success){return null;}
        if(match.Groups[1].Success){
            var (precision,scale)=(int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture),int.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture));
            return Simple(wide,$"decimal({Integer(precision)},{Integer(scale)})");
        }
        if(match.Groups[3].Success){return Simple("datetime(6)",$"datetime({match.Groups[3].Value})");}
        if(match.Groups[5].Success){
            // 単位の境目をいくつまたいだかを数える。週は日曜から。
            const string days="DATEDIFF(later,earlier)";
            // YEAR は符号の無い数なので、そのまま引くと負の数でエラーになる。
            const string years="(CAST(YEAR(later) AS SIGNED)-CAST(YEAR(earlier) AS SIGNED))";
            const string months=years+"*12+MONTH(later)-MONTH(earlier)";
            const string minutes="(HOUR(later)-HOUR(earlier))*60+MINUTE(later)-MINUTE(earlier)";
            const string seconds=days+"*86400+("+minutes+")*60+SECOND(later)-SECOND(earlier)";
            return "CREATE FUNCTION "+Prefix+name+"(earlier datetime(6),later datetime(6)) RETURNS bigint DETERMINISTIC NO SQL SQL SECURITY INVOKER RETURN "+match.Groups[5].Value switch{
                "year"=>years,"quarter"=>years+"*4+QUARTER(later)-QUARTER(earlier)","month"=>months,"day"=>days,
                "week"=>"(TO_DAYS(later)+6) DIV 7-(TO_DAYS(earlier)+6) DIV 7",
                "hour"=>days+"*24+HOUR(later)-HOUR(earlier)",
                "minute"=>days+"*1440+"+minutes,"second"=>seconds,
                _=>"("+seconds+")*1000+MICROSECOND(later) DIV 1000-MICROSECOND(earlier) DIV 1000"
            };
        }
        // MySQL は、範囲を出ると NULL を返す。0001年より前は 0000 年になる。
        var unit=match.Groups[4].Value;
        var moved="DATE_ADD(value,INTERVAL "+(unit=="millisecond"?"amount*1000 MICROSECOND":"amount "+unit.ToUpperInvariant())+")";
        return Function("value datetime(6),amount bigint","datetime(6)","IF value IS NOT NULL AND amount IS NOT NULL AND ("+moved+" IS NULL OR YEAR("+moved+")=0) THEN "+Signal("22008","日付が範囲の外です。")+" END IF;\n    RETURN "+moved+";");

        string Function(string inputs,string returns,string body)=>"CREATE FUNCTION "+Prefix+name+"("+inputs+") RETURNS "+returns+" DETERMINISTIC NO SQL SQL SECURITY INVOKER BEGIN\n    "+body+"\nEND";
        string Simple(string input,string returns,string value="value")=>"CREATE FUNCTION "+Prefix+name+"(value "+input+") RETURNS "+returns+" DETERMINISTIC NO SQL SQL SECURITY INVOKER RETURN "+value;
        string Ranged(string returns,string first,string last)=>Function("value "+wide,returns,"IF ROUND(value,4) NOT BETWEEN "+first+" AND "+last+" THEN "+Signal("22003",name+" の範囲の外です。")+" END IF;\n    RETURN value;");
        string Part(string inputs,string start,string first)=>Function("value "+text+","+inputs,text,"DECLARE units longblob DEFAULT CAST(CONVERT(value USING utf16) AS BINARY);"
            +"\n    DECLARE first bigint DEFAULT "+first+";\n    DECLARE part longblob;"
            +"\n    IF size<0 THEN "+Signal("22011","取り出す長さが負です。")+" END IF;"
            +"\n    IF "+start+"+size<=first THEN RETURN ''; END IF;"
            +"\n    IF LENGTH(units)=CHAR_LENGTH(value)*2 THEN RETURN SUBSTRING(value,first,"+start+"+size-first); END IF;"
            +"\n    SET part=SUBSTRING(units,first*2-1,("+start+"+size-first)*2);"
            +"\n    IF ORD(part) BETWEEN 220 AND 223 OR ORD(SUBSTRING(part,GREATEST(LENGTH(part)-1,1),1)) BETWEEN 216 AND 219 THEN "+Signal("22021","1文字の途中で切れるため、MySQL の文字にできません。")+" END IF;"
            +"\n    RETURN CONVERT(part USING utf16);");
        static string Two(string type)=>"dividend "+type+",divisor "+type;
        static string Signal(string state,string message)=>"SIGNAL SQLSTATE '"+state+"' SET MESSAGE_TEXT='"+message+"';";
    }
    /// <summary>文の中で使う補助の関数を作る文。使う物が無ければ空。関数の中は、ほかの補助の関数を使わない。</summary>
    internal static IReadOnlyList<string> Statements(IEnumerable<string> statements)=>[..statements.SelectMany(static statement=>References().Matches(statement).Select(static match=>match.Groups[1].Value))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(Definition).OfType<string>()];
    /// <summary>
    /// 比べ方が同じ MySQL の照合順序。無ければ null。後ろの空白は、比べる前に RTRIM で落とすので、ここでは区別する物を選ぶ。
    /// かなと幅の違いも区別する照合順序と、大文字と小文字だけを区別する照合順序は、同じ物が MySQL に無い。
    /// </summary>
    internal static string? Collation(string name){
        var upper=name.ToUpperInvariant();
        if(upper=="ORDINAL"||upper.Contains("_BIN",StringComparison.Ordinal)){return "utf8mb4_0900_bin";}
        // MySQL の utf8mb4_0900_ai_ci から取り込んだ列。SQL Server の _CI_AI は、後ろの空白の比べ方が違うので含めない。
        if(upper=="LATIN1_GENERAL_100_CI_AI_NOPAD"){return "utf8mb4_0900_ai_ci";}
        // 同じく、大文字と小文字を区別する MySQL の列から取り込んだ物。
        if(upper=="LATIN1_GENERAL_100_CS_AS_KS_WS_NOPAD"){return "utf8mb4_0900_as_cs";}
        if(upper=="JAPANESE_CS_AS_WS_NOPAD"){return "utf8mb4_ja_0900_as_cs";}
        if(IsJapanese(name)){return "utf8mb4_0900_as_ci";}
        var english=upper.StartsWith("LATIN1_GENERAL",StringComparison.Ordinal)||upper.StartsWith("SQL_LATIN1_GENERAL_CP1_",StringComparison.Ordinal);
        return english&&upper.Contains("_CI_AS",StringComparison.Ordinal)&&!upper.Contains("_KS",StringComparison.Ordinal)&&!upper.Contains("_WS",StringComparison.Ordinal)?"utf8mb4_0900_as_ci":null;
    }
    /// <summary>かなと幅を区別しない日本語の照合順序か。「ー」のある文字の比べ方だけが MySQL と違うので、知らせて書く。</summary>
    internal static bool IsJapanese(string name)=>name.ToUpperInvariant() is var upper&&upper.StartsWith("JAPANESE",StringComparison.Ordinal)&&upper.Contains("_CI_AS",StringComparison.Ordinal)
        &&!upper.Contains("_KS",StringComparison.Ordinal)&&!upper.Contains("_WS",StringComparison.Ordinal);
    /// <summary>列に付ける照合順序。同じ比べ方の物が無ければ、大文字と小文字、アクセント記号の扱いが同じ物にする。</summary>
    internal static string Nearest(string name)=>Collation(name)??(name.Contains("_CS",StringComparison.OrdinalIgnoreCase)?name.StartsWith("JAPANESE",StringComparison.OrdinalIgnoreCase)?"utf8mb4_ja_0900_as_cs":"utf8mb4_0900_as_cs":name.Contains("_AI",StringComparison.OrdinalIgnoreCase)?"utf8mb4_0900_ai_ci":"utf8mb4_0900_as_ci");
    // 元の DB と MySQL で、同じ文字とみなすかが違うことのある組。
    private static readonly (string Left,string Right)[] pairs=[("ああ","あー"),("あ","ア"),("A","Ａ")];
    /// <summary>pairs の組を、MySQL の照合順序が同じとみなすか。試験で実物と比べる。</summary>
    internal static bool SamePair(string rule,int pair)=>rule!="utf8mb4_0900_as_cs"&&pair!=0;
    internal static IReadOnlyList<(string Left,string Right)> Pairs=>pairs;
    /// <summary>文字のキーで、同じ値とみなす組の違い。番号の順に比べる照合順序では null。</summary>
    internal static string? KeyDifference(string collation){
        var source=SqlCollation.Get(collation);
        if(source.IsBinary){return null;}
        var rule=Nearest(collation);
        for(var index=0;index<pairs.Length;index++){
            var (left,right)=pairs[index];
            var same=source.Compare(left,right)==0;
            if(same==SamePair(rule,index)){continue;}
            return $"たとえば「{left}」と「{right}」を、元の DB は{(same?"同じ値として、2つ目を断りますが、MySQL は別の値として、両方を受け取ります。":"別の値として、両方を受け取りますが、MySQL は同じ値として、2つ目を断ります。")}";
        }
        return "新しい文字や、ごくまれな文字だけ、同じ値とみなす組が違うことがあります。";
    }
    [GeneratedRegex(@"\bseamless__([a-z_0-9]+)\(",RegexOptions.CultureInvariant)]private static partial Regex References();
    [GeneratedRegex(@"\A(?:decimal_(\d+)_(\d+)|datetime2_([0-6])|add_(year|quarter|month|week|day|hour|minute|second|millisecond)|diff_(year|quarter|month|week|day|hour|minute|second|millisecond))\z",RegexOptions.CultureInvariant)]private static partial Regex Shaped();
}
