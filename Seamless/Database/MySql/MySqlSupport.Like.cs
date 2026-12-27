using System.Globalization;
using System.Text;

namespace Seamless.Database.MySql;

// LIKE の補助の関数。
// MySQL の LIKE は文字の番号を1つずつ見る。SQL Server と C# は、濁点などを別の文字で付けた形を1文字と数え、[ ] も読む。
internal static partial class MySqlSupport{
    /// <summary>LIKE の補助の関数の名前。照合順序ごとに1つ作る。MySQL は、照合順序を引数で受け取れない。</summary>
    internal static string LikeName(string collation)=>"like"+collation["utf8mb4".Length..];
    // 1文字の区切りは、C# の数え方そのものから作る。前の文字に付く文字と、何も付かない制御文字。
    private static readonly Lazy<(string Marks,string Controls)> letters=new(static ()=>(Ranges(static text=>StringInfo.GetNextTextElementLength("a"+text)>1),Ranges(static text=>StringInfo.GetNextTextElementLength(text+"\u0301")==1)));
    private static string Ranges(Func<string,bool> matches){
        var result=new StringBuilder();
        var first=-1;
        for(var code=1;code<=0x10000;code++){
            if(code<0x10000&&!char.IsSurrogate((char)code)&&matches(((char)code).ToString())){
                if(first<0){first=code;}
                continue;
            }
            if(first<0){continue;}
            // 関数は、作ったときの sql_mode を覚えるので、\ の読み方は変わらない。
            result.Append(CultureInfo.InvariantCulture,$@"\\u{first:X4}");
            if(code-1>first){result.Append(CultureInfo.InvariantCulture,$@"-\\u{code-1:X4}");}
            first=-1;
        }
        return result.ToString();
    }
    // 次の文字とまとまる文字。
    private const string leading=@"\\u0600-\\u0605\\u06DD\\u070F\\u0890\\u0891\\u08E2\\u0D4E";
    // MySQL の正規表現で、C# と同じ区切り方を書けない文字。昔の文字、国旗、肌の色など。
    private const string unusual="["+leading+@"\\u1100-\\u11FF\\uA960-\\uA97F\\uD7B0-\\uD7FF\\U00010000-\\U0001F1FF\\U0001F3FB-\\U0001F3FF\\U000E0000-\\U000E0FFF]|\\u200D[^ -~]";
    // 形が英数字と記号だけのとき、付く文字が前にあっても答えに関わらない文字。英数字とは等しくならない。
    private const string separate=@"\\u3041-\\u30FF\\u3400-\\u9FFF\\uAC00-\\uD7A3\\uFF66-\\uFF9D\\U0001F300-\\U0001FAFF";
    // pattern の打ち消しの印は | に決める。utf16 が1なら、絵文字などを2文字と数える。splits が1なら、「文字と最後の %」だけの形は、文字と、それに付く文字の間でも切れる。
    private static string? Like(string name){
        var collation="utf8mb4"+name["like".Length..];
        if(collation is not("utf8mb4_0900_bin" or "utf8mb4_0900_ai_ci" or "utf8mb4_0900_as_ci" or "utf8mb4_0900_as_cs" or "utf8mb4_ja_0900_as_cs")){return null;}
        const string exact=text+" COLLATE utf8mb4_0900_bin";
        var binary=collation=="utf8mb4_0900_bin";
        var (marks,controls)=letters.Value;
        var compared=" COLLATE "+collation;
        // 正規表現は、関数の中では呼ぶたびに作り直されて遅い。付く文字が無ければ使わない。
        string Letter(string source,string at)=>binary?$"SUBSTRING({source},{at},1)":$"IF(joined,REGEXP_SUBSTR(SUBSTRING({source},{at}),'^(?:[{controls}]|[^{controls}][{marks}]*)',1,1,'c'),SUBSTRING({source},{at},1))";
        string Matches(string source,string expression)=>$"REGEXP_LIKE({source},'{expression}','c')";
        string Units(string variable)=>$"""
                IF LENGTH(CONVERT({variable} USING utf16))<>CHAR_LENGTH({variable})*2 THEN
                        SET item='',place=1;
                        WHILE place<=CHAR_LENGTH({variable}) DO
                            SET near=CONV(HEX(CONVERT(SUBSTRING({variable},place,1) USING utf32)),16,10);
                            SET item=CONCAT(item,IF(near<65536,SUBSTRING({variable},place,1),
                                CONVERT(UNHEX(CONCAT(LPAD(HEX(983040+(near-65536) DIV 1024),8,'0'),LPAD(HEX(1048576+(near-65536)%1024),8,'0'))) USING utf32)));
                            SET place=place+1;
                        END WHILE;
                        SET {variable}=item,place=1;
                    END IF;
            """;
        var simple=binary?"":$"""
                SET item=CONCAT(value,pattern);
                IF (CONVERT(CONVERT(item USING cp932) USING utf8mb4)<>item OR LOCATE('ﾞ',item)>0 OR LOCATE('ﾟ',item)>0) AND CONVERT(CONVERT(item USING latin1) USING utf8mb4)<>item THEN
                    IF simple AND LOCATE('_',pattern)=0 AND {Matches("pattern","^[ -~]*$")} AND NOT {Matches("value","[^"+separate+"]["+marks+"]|["+leading+"]")} THEN
                        RETURN value{compared} LIKE pattern ESCAPE '|';
                    END IF;
                    SET item=CONCAT(value,' ',pattern);
                    IF {Matches("item",unusual)} THEN
                        SIGNAL SQLSTATE '0A000' SET MESSAGE_TEXT='LIKE の値に、MySQL では同じ数え方のできない文字があります。';
                    END IF;
                    SET joined={Matches("item","["+marks+"]")};
                    SET simple=simple AND NOT joined;
                END IF;

            """;
        var order=binary?$"""
                IF NOT simple AND {Matches("pattern",@"[\\uE000-\\U0010FFFF]")} THEN SIGNAL SQLSTATE '0A000' SET MESSAGE_TEXT='LIKE の [ ] の中の文字の順が、MySQL と違います。'; END IF;

            """:"";
        var range=binary?"":$"""
                                    IF CHAR_LENGTH(letter)<>1 OR CHAR_LENGTH(later)<>1 OR LOCATE(letter,'{rangeEnds}')=0 OR LOCATE(later,'{rangeEnds}')=0 THEN SIGNAL SQLSTATE '0A000' SET MESSAGE_TEXT='LIKE の [ ] の中の文字の順が、MySQL と違います。'; END IF;

            """;
        // 切れる所の文字だけは、大文字と小文字も同じでなければ合わない。ひらがなとカタカナ、半角と全角は、同じでよいので、それを分ける utf8mb4_0900_as_cs は使えない。
        var split=binary?"":$"""
                        IF NOT matched AND splits AND plain AND resume=0 AND following=CHAR_LENGTH(pattern) AND SUBSTRING(pattern,following,1)='%'
                            AND CHAR_LENGTH(item)>1 AND SUBSTRING(item,1,1)=letter COLLATE {(collation=="utf8mb4_0900_as_ci"?"utf8mb4_ja_0900_as_cs":collation)} THEN RETURN 1; END IF;

            """;
        return $"""
            CREATE FUNCTION {Prefix}{name}(value {exact},pattern {exact},utf16 int,splits int) RETURNS int DETERMINISTIC NO SQL SQL SECURITY INVOKER BEGIN
                DECLARE item,letter,later,body {exact};
                DECLARE kind varchar(1) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin;
                DECLARE place,token,plain int DEFAULT 1;
                DECLARE resume,retry,near,closing,following,matched,negated,joined int DEFAULT 0;
                DECLARE simple int DEFAULT LOCATE('[',pattern)=0;
                IF value IS NULL OR pattern IS NULL THEN RETURN NULL; END IF;
            {simple}{order}    IF utf16 THEN
                    {Units("value").TrimStart()}
                    {Units("pattern").TrimStart()}
                END IF;
                IF simple THEN RETURN value{compared} LIKE pattern ESCAPE '|'; END IF;
                LOOP
                    SET kind=SUBSTRING(pattern,token,1);
                    IF kind='%' THEN
                        SET token=token+1,resume=token,retry=place;
                    ELSEIF place>CHAR_LENGTH(value) THEN
                        RETURN token>CHAR_LENGTH(pattern);
                    ELSE
                        SET item={Letter("value","place")},matched=0,following=token,closing=IF(kind='[',LOCATE(']',pattern,token+2),0);
                        IF kind='_' THEN
                            SET matched=1,plain=0,following=token+1;
                        ELSEIF closing>0 THEN
                            SET body=SUBSTRING(pattern,token+1,closing-token-1),negated=0,near=1,plain=0,following=closing+1;
                            IF LEFT(body,1)='^' THEN SET negated=1,body=SUBSTRING(body,2); END IF;
                            WHILE near<=CHAR_LENGTH(body) AND NOT matched DO
                                SET letter={Letter("body","near")};
                                SET near=near+CHAR_LENGTH(letter);
                                IF near<CHAR_LENGTH(body) AND SUBSTRING(body,near,1)='-' THEN
                                    SET later={Letter("body","near+1")};
                                    SET near=near+1+CHAR_LENGTH(later);
            {range}                        SET matched=item{compared}>=letter AND item{compared}<=later;
                                ELSE
                                    SET matched=item{compared}=letter;
                                END IF;
                            END WHILE;
                            SET matched=matched<>negated;
                        ELSEIF kind<>'' THEN
                            IF kind='|' THEN SET following=token+1; END IF;
                            SET letter=IF(kind='[','[',{Letter("pattern","following")});
                            SET following=following+CHAR_LENGTH(letter),matched=item{compared}=letter;
            {split}            END IF;
                        IF matched THEN
                            SET place=place+CHAR_LENGTH(item),token=following;
                        ELSEIF resume>0 THEN
                            SET retry=retry+CHAR_LENGTH({Letter("value","retry")}),place=retry,token=resume;
                        ELSE
                            RETURN 0;
                        END IF;
                    END IF;
                END LOOP;
            END
            """;
    }
    /// <summary>[ ] の範囲の両端に使える文字。ほかの文字は、並ぶ順が C# と違うことがある。</summary>
    internal static readonly string rangeEnds=string.Concat(new[]{('0','9'),('A','Z'),('a','z'),('ぁ','ゖ'),('ァ','ヺ')}.SelectMany(static range=>Enumerable.Range(range.Item1,range.Item2-range.Item1+1).Select(static code=>(char)code)));
    /// <summary>前の文字に付く文字。正規表現の [ ] の中に書く。</summary>
    internal const string Following="[:M:][:Cf:][:Grapheme_Extend:][:Grapheme_Cluster_Break=SpacingMark:]";
    /// <summary>補助の関数で比べる文字。前か後ろの文字とまとまる文字と、数え方の分からない文字。</summary>
    internal const string Joining="["+Following+"[:Cn:][:Grapheme_Cluster_Break=Prepend:][:Hangul_Syllable_Type=L:][:Hangul_Syllable_Type=V:][:Hangul_Syllable_Type=T:]\U00010000-\U0001F1FF\U0001F3FB-\U0001F3FF]";
}
