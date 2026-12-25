using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Seamless.Database.PostgreSql;

// LIKE、CHARINDEX、REPLACE の補助の関数と、照合順序に足す決まり。
// PostgreSQL は文字の並びどうしを比べ、C# は1文字ずつ比べる。濁点を別の文字で付けた形、ß のように2文字と等しい文字、制御文字があると、答えが変わる。
internal static partial class PostgreSqlSupport{
    /// <summary>どちらの比べ方でも、同じ答えになる文字。1文字がほかの1文字とだけ等しく、前後の文字とまとまらない。</summary>
    internal const string PlainCharacters=@"\t\n\r -~\u00A1-\u00A7\u00A9\u00AB\u00AC\u00AE\u00B0\u00B1\u00B6\u00B7\u00BB\u00BF-\u00C5\u00C7-\u00DE\u00E0-\u00E5\u00E7-\u0131\u0134-\u013E\u0141-\u0148\u014A-\u0151\u0154-\u017E"
        +@"\u0391-\u03A1\u03A3-\u03A9\u03B1-\u03C9\u0410-\u044F\u0401\u0451\u2010\u2012-\u2016\u2018-\u201E\u2020-\u2022\u203B\u2190-\u2193\u221E\u2500-\u257F\u25A0-\u25CF\u2605\u2606"
        +@"\u3001-\u3003\u3005\u3007-\u3015\u301C\u3041-\u3096\u30A1-\u30FA\u30FB\u4E00-\u9FFF\uAC00-\uD7A3\uFF01-\uFF5E\uFF61-\uFF6F\uFF71-\uFF9D\U0001F300-\U0001F3FA\U0001F400-\U0001F64F\U0001F680-\U0001F6FF\U0001F900-\U0001F9FF\U00020000-\U0002A6DF";
    /// <summary>日本語の照合順序では、前の文字によって値が変わる文字。</summary>
    internal const string FollowingCharacters=@"\u30FC\u309D\u309E\u30FD\u30FE";
    // 文字のまとまりの決まりは、C# の数え方そのものから作る。前の文字に付く文字と、何も付かない制御文字。
    private static readonly Lazy<(string Marks,string Controls)> clusters=new(static ()=>(Ranges(static text=>StringInfo.GetNextTextElementLength("a"+text)>1),Ranges(static text=>StringInfo.GetNextTextElementLength(text+"\u0301")==1)));
    private static string Ranges(Func<string,bool> matches){
        var result=new StringBuilder();
        var first=-1;
        for(var code=1;code<=0x10000;code++){
            if(code<0x10000&&!char.IsSurrogate((char)code)&&matches(((char)code).ToString())){
                if(first<0){first=code;}
                continue;
            }
            if(first<0){continue;}
            result.Append(CultureInfo.InvariantCulture,$"\\u{first:X4}");
            if(code-1>first){result.Append(CultureInfo.InvariantCulture,$"-\\u{code-1:X4}");}
            first=-1;
        }
        return result.ToString();
    }
    private static readonly ImmutableArray<(string Name,Func<string> Definition)> texts=[
        ("plain_text",static ()=>"CREATE FUNCTION seamless.plain_text(value text) RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE\nRETURN value COLLATE \"C\" ~ '^["+PlainCharacters+"]*$';"),
        // 「ー」や「ゝ」の値が、前の文字で変わる照合順序か。日本語の並びでは「カーイ」が「カアイ」の位置に来る。
        // RETURN で書くと、作ったときの照合順序で決まってしまう。呼ばれたときの照合順序で比べるよう、文字の本体にする。
        ("follows_kana",static ()=>"CREATE FUNCTION seamless.follows_kana(value text) RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$\n"
            +"SELECT CASE WHEN value COLLATE \"C\" ~ '["+FollowingCharacters+"]' THEN (left(value,0)||'カーイ')>'カアア' AND (left(value,0)||'カーイ')<'カアウ' ELSE false END\n$$;"),
        // 値を、C# と同じ1文字ずつに分ける。前の文字に付く濁点などは、前の文字に含める。
        ("letters",static ()=>"CREATE FUNCTION seamless.letters(value text,utf16 boolean) RETURNS text[]"+Immutable
            +"BEGIN\n    IF value COLLATE \"C\" ~ '[\\u1100-\\u11FF\\uA960-\\uA97F\\uD7B0-\\uD7FF\\u0600-\\u0605\\u06DD\\u070F\\u0890\\u0891\\u08E2\\u0D4E\\U00010000-\\U0001F1FF\\U0001F3FB-\\U0001F3FF\\U000E0000-\\U000E0FFF]|\\u200D[^ -~]|[\\U00010000-\\U0010FFFF]["+clusters.Value.Marks+"]' THEN\n"
            +"        RAISE EXCEPTION 'LIKE の値に、PostgreSQL では同じ数え方のできない文字があります。' USING ERRCODE='feature_not_supported';\n    END IF;\n"
            +"    RETURN ARRAY(SELECT part[1] FROM regexp_matches((CASE WHEN utf16 THEN seamless.utf16_units(value) ELSE value END) COLLATE \"C\",'["+clusters.Value.Controls+"]|[^"+clusters.Value.Controls+"]["+clusters.Value.Marks+"]*','g') AS found(part));\nEND $$;"),
        // LIKE。[ ] も読む。utf16 が真なら、絵文字などを2文字と数える。
        // cased は、「文字と最後の %」だけの型が、文字とそれに付く濁点などの間で切れても合うときに、切れた文字を比べる照合順序。大文字と小文字、アクセントを区別する。
        ("like_text",static ()=>"CREATE FUNCTION seamless.like_text(value text,pattern text,escape text,utf16 boolean,cased text DEFAULT '') RETURNS boolean"+Immutable
            +"""
            DECLARE
                items text[];
                parts text[];
                kinds text[] COLLATE "C":='{}';
                firsts integer[]:='{}';
                lasts integer[]:='{}';
                part text COLLATE "C";
                place integer:=1;
                size integer;
                token integer:=1;
                resume integer:=0;
                retry integer;
                near integer;
                matched boolean;
                -- 文字の番号で比べる照合順序か。ほかでは、a は B より前。
                binary_order boolean:=(left(value,0)||'a')>'B';
            BEGIN
                IF strpos(pattern COLLATE "C",'[')=0 AND (binary_order OR seamless.plain_text(value) AND seamless.plain_text(pattern)) THEN
                    IF utf16 THEN RETURN seamless.utf16_units(value) LIKE seamless.utf16_units(pattern) ESCAPE escape; END IF;
                    RETURN value LIKE pattern ESCAPE escape;
                END IF;
                IF binary_order THEN
                    IF pattern COLLATE "C" ~ '[\uE000-\uFFFF]' THEN RAISE EXCEPTION 'LIKE の [ ] の中の文字の順が、PostgreSQL と違います。' USING ERRCODE='feature_not_supported'; END IF;
                    items:=string_to_array(CASE WHEN utf16 THEN seamless.utf16_units(value) ELSE value END,NULL);
                    parts:=string_to_array(CASE WHEN utf16 THEN seamless.utf16_units(pattern) ELSE pattern END,NULL);
                ELSE
                    items:=seamless.letters(value,utf16);
                    parts:=seamless.letters(pattern,utf16);
                    IF EXISTS(SELECT 1 FROM unnest(parts) AS letter WHERE letter COLLATE "C" ~ '^[][%_^-].') THEN
                        RAISE EXCEPTION 'LIKE の記号に、濁点などが付いています。' USING ERRCODE='feature_not_supported';
                    END IF;
                END IF;
                -- 形を、1文字ずつの決まりに分ける。
                WHILE place<=cardinality(parts) LOOP
                    part:=parts[place];
                    size:=0;
                    IF part=escape COLLATE "C" AND escape COLLATE "C"<>'' THEN
                        place:=place+1;
                        IF place>cardinality(parts) THEN RAISE EXCEPTION 'LIKE の最後の文字が、打ち消しの印です。' USING ERRCODE='invalid_escape_sequence'; END IF;
                        part:='=';
                    ELSIF part='[' THEN
                        near:=place+2;
                        WHILE near<=cardinality(parts) AND parts[near] COLLATE "C"<>']' LOOP near:=near+1; END LOOP;
                        IF near<=cardinality(parts) THEN size:=near-place; ELSE part:='='; END IF;
                    ELSIF part NOT IN ('%','_') THEN
                        part:='=';
                    END IF;
                    IF part='[' AND parts[place+1] COLLATE "C"='^' THEN part:='^'; END IF;
                    kinds:=kinds||part;
                    firsts:=firsts||CASE part WHEN '[' THEN place+1 WHEN '^' THEN place+2 ELSE place END;
                    lasts:=lasts||(place+size-1);
                    place:=place+size+1;
                END LOOP;
                size:=cardinality(kinds)-1;
                IF cased<>'' AND size>=1 AND kinds[size+1]='%' AND cardinality(items)>=size AND char_length(items[size])>1 THEN
                    matched:=true;
                    FOR place IN 1..size LOOP
                        matched:=matched AND kinds[place]='=' AND (place=size OR items[place]=parts[firsts[place]]);
                    END LOOP;
                    -- 1文字の全体で合うなら、この後のふつうの比べ方で合う。
                    IF matched AND items[size]<>parts[firsts[size]] AND left(items[size],1)=parts[firsts[size]] THEN
                        EXECUTE 'SELECT $1='||'$2 COLLATE '||cased INTO matched USING left(items[size],1),parts[firsts[size]];
                        IF matched THEN RETURN true; END IF;
                        IF left(value,0)||'á'='a' THEN
                            RAISE EXCEPTION 'LIKE の値の文字が、PostgreSQL では同じ比べ方のできない所で切れます。' USING ERRCODE='feature_not_supported';
                        END IF;
                    END IF;
                END IF;
                place:=1;
                WHILE place<=cardinality(items) LOOP
                    part:=kinds[token];
                    IF part='%' THEN
                        resume:=token;
                        retry:=place;
                        token:=token+1;
                        CONTINUE;
                    END IF;
                    matched:=false;
                    IF part='_' THEN
                        matched:=true;
                    ELSIF part='=' THEN
                        matched:=items[place]=parts[firsts[token]];
                    ELSIF part IN ('[','^') THEN
                        near:=firsts[token];
                        WHILE near<=lasts[token] AND NOT matched LOOP
                            IF near+2<=lasts[token] AND parts[near+1] COLLATE "C"='-' THEN
                                matched:=items[place]>=parts[near] AND items[place]<=parts[near+2];
                                near:=near+3;
                            ELSE
                                matched:=items[place]=parts[near];
                                near:=near+1;
                            END IF;
                        END LOOP;
                        IF part='^' THEN matched:=NOT matched; END IF;
                    END IF;
                    IF matched THEN
                        place:=place+1;
                        token:=token+1;
                    ELSIF resume>0 THEN
                        -- 直前の % に、もう1文字を合わせてやり直す。
                        retry:=retry+1;
                        place:=retry;
                        token:=resume+1;
                    ELSE
                        RETURN false;
                    END IF;
                END LOOP;
                WHILE kinds[token]='%' LOOP token:=token+1; END LOOP;
                RETURN token>cardinality(kinds);
            END $$;
            """),
        // 値の中で、最初に合う場所。無ければ0。
        ("find_text",static ()=>"CREATE FUNCTION seamless.find_text(value text,pattern text) RETURNS integer"+Immutable
            +"DECLARE\n    size integer:=char_length(pattern);\n    place integer;\n    item text;\n    before text;\nBEGIN\n"
            +"    IF value COLLATE \"C\" !~ '^["+PlainCharacters+FollowingCharacters+"]*$' OR pattern COLLATE \"C\" !~ '^["+PlainCharacters+FollowingCharacters+"]*$' THEN\n"
            +"        RAISE EXCEPTION '文字の検索と置き換えの値に、PostgreSQL では同じ探し方のできない文字があります。' USING ERRCODE='feature_not_supported';\n    END IF;\n"
            +"    IF size=0 OR NOT seamless.follows_kana(value||pattern) THEN RETURN strpos(value,pattern); END IF;\n"
            +"    -- 「ー」や「ゝ」は、前の文字と合わせた値で比べる。\n"
            +"    FOR place IN 1..char_length(value)-size+1 LOOP\n        item:=substr(value,place,size);\n        before:=left(value,place-1);\n"
            +"        IF pattern COLLATE \"C\" ~ '^["+FollowingCharacters+"]' THEN\n"
            +"            -- 前の文字のかなとして読まれる所には合わない。ただの記号なら、どのかなよりも前に並ぶ。\n"
            +"            IF item=pattern AND before||left(item,1)||'ん'<before||'ぁ' THEN RETURN place; END IF;\n"
            +"        ELSIF before||item=before||pattern THEN\n            RETURN place;\n        END IF;\n    END LOOP;\n    RETURN 0;\nEND $$;"),
        ("charindex",static ()=>"CREATE FUNCTION seamless.charindex(pattern text,value text,start integer DEFAULT 1) RETURNS integer"+Immutable
            +"""
            DECLARE
                skipped integer:=greatest(start,1)-1;
                rest text;
                place integer;
            BEGIN
                IF pattern COLLATE "C"='' THEN RETURN 0; END IF;
                rest:=CASE WHEN skipped=0 THEN value ELSE seamless.utf16_substring(value,skipped+1,2147483647-skipped) END;
                place:=seamless.find_text(rest,pattern);
                IF place=0 THEN RETURN 0; END IF;
                RETURN skipped+seamless.utf16_length(left(rest,place-1))+1;
            END $$;
            """),
        ("replace_text",static ()=>"CREATE FUNCTION seamless.replace_text(value text,pattern text,replacement text) RETURNS text"+Immutable
            +"""
            DECLARE
                result text:='';
                place integer;
            BEGIN
                IF seamless.plain_text(value) AND seamless.plain_text(pattern) THEN RETURN replace(value,pattern,replacement); END IF;
                IF pattern COLLATE "C"='' THEN RETURN value; END IF;
                LOOP
                    place:=seamless.find_text(value,pattern);
                    IF place=0 THEN RETURN result||value; END IF;
                    result:=result||left(value,place-1)||replacement;
                    value:=substr(value,place+char_length(pattern));
                END LOOP;
            END $$;
            """),
    ];
    // .NET が、かなの種類や幅を区別しない比べ方に足している決まり。大文字と小文字を区別する照合順序では、これが無いと丸数字なども同じになる。
    private static string CollationRules(bool separatesKana,bool separatesWidth){
        var result=new StringBuilder();
        if(!separatesKana){
            for(var kana='\u3041';kana<='\u309E';kana++){
                if(kana is>'\u3096' and<'\u309D'){continue;}
                Equal(kana,(char)(kana+0x60));
            }
        }
        if(separatesWidth){return result.ToString();}
        for(var letter='!';letter<='~';letter++){
            if(letter!='\\'){Equal(letter,(char)(letter+0xFEE0));}
        }
        const string half=" ¢£¬¯¦¥₩。「」、・ヲァィゥェォャュョッアイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワン\u3164";
        const string full="\u3000￠￡￢￣￤￥￦｡｢｣､･ｦｧｨｩｪｫｬｭｮｯｱｲｳｴｵｶｷｸｹｺｻｼｽｾｿﾀﾁﾂﾃﾄﾅﾆﾇﾈﾉﾊﾋﾌﾍﾎﾏﾐﾑﾒﾓﾔﾕﾖﾗﾘﾙﾚﾛﾜﾝ\uFFA0";
        for(var index=0;index<half.Length;index++){Equal(half[index],full[index]);}
        foreach(var (first,last,wide) in new[]{('\u3131','\u314E','\uFFA1'),('\u314F','\u3154','\uFFC2'),('\u3155','\u315A','\uFFCA'),('\u315B','\u3160','\uFFD2'),('\u3161','\u3163','\uFFDA')}){
            for(var letter=first;letter<=last;letter++){Equal(letter,(char)(wide+(letter-first)));}
        }
        return result.ToString();
        void Equal(char first,char second){
            result.Append('&');
            // 記号は、決まりの書き方の一部と読まれないようにする。
            if(first<128){result.Append('\\');}
            result.Append(first).Append('=').Append(second);
        }
    }
}
