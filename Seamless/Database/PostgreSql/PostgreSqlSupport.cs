using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.PostgreSql;

/// <summary>
/// 書き出し先の DB に置く、補助の型・照合順序・関数。スキーマ seamless に、使う物だけを作る。
/// PostgreSQL にそのままの形が無い SQL Server の動き(文字数の数え方、値の範囲、変換できない文字など)を、1か所で受け持つ。
/// </summary>
internal static partial class PostgreSqlSupport{
    internal const string Schema="seamless";
    internal const string UpdatedColumns="seamless_trigger.updated";
    private const string Immutable=" LANGUAGE plpgsql IMMUTABLE STRICT PARALLEL SAFE AS $$\n";
    // 並びの順に作れば、使う物が先にできる。文字の検索の関数は、この後に作る。
    private static readonly ImmutableArray<(string Name,string Definition)> objects=[
        ("tinyint","CREATE DOMAIN seamless.tinyint AS smallint CONSTRAINT tinyint_range CHECK (VALUE BETWEEN 0 AND 255);"),
        // 文字数は UTF-16 の数え方。絵文字などは2と数える。
        ("utf16_length","CREATE FUNCTION seamless.utf16_length(value text) RETURNS integer LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE\n"
            +"RETURN char_length(value)+char_length(regexp_replace(value COLLATE \"C\",'[\\u0001-\\uFFFF]','','g'));"),
        ("utf16_substring","CREATE FUNCTION seamless.utf16_substring(value text,start integer,length integer) RETURNS text"+Immutable
            +"""
            DECLARE
                result text:='';
                place integer:=1;
                size integer;
                item text;
            BEGIN
                IF length<0 THEN RAISE EXCEPTION '取り出す長さが負です。' USING ERRCODE='substring_error'; END IF;
                IF length=0 THEN RETURN ''; END IF;
                IF seamless.utf16_length(value)=char_length(value) THEN RETURN substring(value,start,length); END IF;
                FOREACH item IN ARRAY string_to_array(value COLLATE "C",NULL) LOOP
                    size:=CASE WHEN ascii(item)>65535 THEN 2 ELSE 1 END;
                    IF place>=start AND place+size<=start::bigint+length THEN
                        result:=result||item;
                    ELSIF place+size>start AND place<start::bigint+length THEN
                        RAISE EXCEPTION '1文字の途中で切れるため、PostgreSQL の文字にできません。' USING ERRCODE='character_not_in_repertoire';
                    END IF;
                    place:=place+size;
                END LOOP;
                RETURN result;
            END $$;
            """),
        ("utf16_right","CREATE FUNCTION seamless.utf16_right(value text,length integer) RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE\n"
            +"RETURN seamless.utf16_substring(value,greatest(seamless.utf16_length(value)-length,0)+1,length);"),
        // 大小を UTF-16 の順で比べるときの値。UTF-8 のバイトを1文字ずつに分け、補助文字(F0〜)より後に来るはずの U+E000〜U+FFFF(EE、EF)を後ろへ動かす。
        ("utf16_order","CREATE FUNCTION seamless.utf16_order(value text) RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE\n"
            +"RETURN translate(convert_from(convert_to(value,'UTF8'),'LATIN1') COLLATE \"C\",U&'\\00EE\\00EF',U&'\\00F5\\00F6');"),
        // 補助文字(絵文字など)を、UTF-16 の2つ分の文字に分ける。LIKE の _ を、SQL Server と同じ数え方で合わせるときに使う。
        ("utf16_units","CREATE FUNCTION seamless.utf16_units(value text) RETURNS text"+Immutable
            +"""
            BEGIN
                IF seamless.utf16_length(value)=char_length(value) THEN RETURN value; END IF;
                RETURN (SELECT string_agg(CASE WHEN ascii(item)>65535 THEN chr(983040+(ascii(item)-65536)/1024)||chr(1048576+(ascii(item)-65536)%1024) ELSE item END,'' ORDER BY place)
                    FROM string_to_table(value COLLATE "C",NULL) WITH ORDINALITY AS part(item,place));
            END $$;
            """),
        ("to_bigint","CREATE FUNCTION seamless.to_bigint(value text) RETURNS bigint"+Immutable
            +"""
            BEGIN
                IF btrim(value,' ') COLLATE "C" !~ '^[-+]?[0-9]*$' THEN RAISE EXCEPTION '整数に変換できません。' USING ERRCODE='invalid_text_representation'; END IF;
                RETURN CASE WHEN btrim(value,' ') COLLATE "C" IN ('','+','-') THEN 0 ELSE btrim(value,' ')::bigint END;
            END $$;
            """),
        ("to_numeric","CREATE FUNCTION seamless.to_numeric(value text) RETURNS numeric"+Immutable
            +"""
            BEGIN
                -- 符号だけのときは、SQL Server では範囲の外のエラーになる。
                IF btrim(value,' ') COLLATE "C" IN ('+','-') THEN RAISE EXCEPTION '数に変換できません。' USING ERRCODE='numeric_value_out_of_range'; END IF;
                IF btrim(value,' ') COLLATE "C" !~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)$' THEN RAISE EXCEPTION '数に変換できません。' USING ERRCODE='invalid_text_representation'; END IF;
                RETURN btrim(value,' ')::numeric;
            END $$;
            """),
        // 前後のタブと改行も読み飛ばし、指数は d でも書ける。
        ("to_double","CREATE FUNCTION seamless.to_double(value text) RETURNS double precision"+Immutable
            +"""
            DECLARE
                number text:=btrim(value,E' \t\r\n') COLLATE "C";
            BEGIN
                IF number='' THEN RETURN 0; END IF;
                IF number !~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eEdD][-+]?[0-9]+)?$' THEN RAISE EXCEPTION '数に変換できません。' USING ERRCODE='invalid_text_representation'; END IF;
                RETURN translate(number,'dD','ee')::double precision;
            END $$;
            """),
        // money の範囲は numeric(19,4) より狭い。
        ("to_money","CREATE FUNCTION seamless.to_money(value numeric) RETURNS numeric"+Immutable
            +"""
            BEGIN
                IF round(value,4) NOT BETWEEN -922337203685477.5808 AND 922337203685477.5807 THEN RAISE EXCEPTION 'money の範囲の外です。' USING ERRCODE='numeric_value_out_of_range'; END IF;
                RETURN round(value,4);
            END $$;
            """),
        ("to_smallmoney","CREATE FUNCTION seamless.to_smallmoney(value numeric) RETURNS numeric"+Immutable
            +"""
            BEGIN
                IF round(value,4) NOT BETWEEN -214748.3648 AND 214748.3647 THEN RAISE EXCEPTION 'smallmoney の範囲の外です。' USING ERRCODE='numeric_value_out_of_range'; END IF;
                RETURN round(value,4);
            END $$;
            """),
        // 2進の小数の正確な値。PostgreSQL の変換は先に15桁へ丸めるので、1.005 が 1.01 になる。SQL Server は正確な値から丸める。
        ("to_exact","CREATE FUNCTION seamless.to_exact(value double precision) RETURNS numeric"+Immutable
            +"""
            DECLARE
                bits bigint:=('x'||encode(float8send(value),'hex'))::bit(64)::bigint;
                exponent integer:=(bits>>52)&2047;
                result numeric:=bits&4503599627370495;
            BEGIN
                IF exponent>0 THEN result:=result+4503599627370496; ELSE exponent:=1; END IF;
                FOR step IN 1..exponent-1075 LOOP result:=result*2; END LOOP;
                FOR step IN 1..1075-exponent LOOP result:=result*0.5; END LOOP;
                RETURN CASE WHEN value<0 THEN -result ELSE result END;
            END $$;
            """),
        // 半分は0から遠い方へ。PostgreSQL の round は、近い偶数へ丸める。
        ("round_double","CREATE FUNCTION seamless.round_double(value double precision,digits integer,truncates boolean) RETURNS double precision"+Immutable
            +"""
            DECLARE
                factor double precision:=power(10::double precision,digits);
                moved double precision:=value*factor;
                result double precision:=trunc(moved);
            BEGIN
                IF NOT truncates AND abs(moved-result)>=0.5 THEN result:=result+sign(moved); END IF;
                RETURN result/factor+0;
            END $$;
            """),
        // 数を文字にして入りきらないとき。instead があればその文字、無ければエラー。
        ("fit","CREATE FUNCTION seamless.fit(value text,size integer,instead text) RETURNS text LANGUAGE plpgsql IMMUTABLE PARALLEL SAFE AS $$\n"
            +"""
            BEGIN
                IF char_length(value)>size THEN
                    IF instead IS NULL THEN RAISE EXCEPTION '数が文字の長さに入りません。' USING ERRCODE='numeric_value_out_of_range'; END IF;
                    RETURN instead;
                END IF;
                RETURN value;
            END $$;
            """),
        // 長さの決まった変数へ入れる文字。長さは、PostgreSQL の数え方。
        ("to_characters","CREATE FUNCTION seamless.to_characters(value text,size integer) RETURNS text"+Immutable
            +"""
            BEGIN
                IF rtrim(substring(value,size+1),' ')<>'' THEN RAISE EXCEPTION 'value too long for type character varying(%)',size USING ERRCODE='string_data_right_truncation'; END IF;
                RETURN left(value,size);
            END $$;
            """),
        // まだ行を入れていない変数を読んだときのエラー。先に計算されないように、IMMUTABLE にはしない。
        ("unassigned","CREATE FUNCTION seamless.unassigned(name text) RETURNS boolean LANGUAGE plpgsql AS $$\n"
            +"""
            BEGIN
                RAISE EXCEPTION 'record "%" is not assigned yet',name USING ERRCODE='object_not_in_prerequisite_state';
            END $$;
            """),
        // 列へ入れる文字。長すぎれば PostgreSQL と同じエラーにし、はみ出すのが後ろの空白だけなら切る。長さは UTF-16 の数え方。
        ("to_length","CREATE FUNCTION seamless.to_length(value text,size integer) RETURNS text"+Immutable
            +"""
            BEGIN
                IF seamless.utf16_length(rtrim(value,' '))>size THEN RAISE EXCEPTION '文字が列の長さに入りません。' USING ERRCODE='string_data_right_truncation'; END IF;
                RETURN seamless.utf16_substring(value,1,size);
            END $$;
            """),
        // varchar に入らない文字は、SQL Server では ? などに変わる。黙って違う値にしないで、エラーにする。
        ("to_windows1252","CREATE FUNCTION seamless.to_windows1252(value text) RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE\n"
            +"RETURN convert_from(convert_to(value,'WIN1252'),'WIN1252');"),
        // 日付は、0001-01-01 から 9999-12-31 まで。PostgreSQL はその先も持てる。
        ("checked","CREATE FUNCTION seamless.checked(value timestamp) RETURNS timestamp"+Immutable
            +"""
            BEGIN
                IF value<timestamp '0001-01-01' OR value>=timestamp '10000-01-01' THEN RAISE EXCEPTION '日付が範囲の外です。' USING ERRCODE='datetime_field_overflow'; END IF;
                RETURN value;
            END $$;
            """),
        // datetime は 1753年から。時刻は 1/300 秒ごと。
        ("to_datetime","CREATE FUNCTION seamless.to_datetime(value timestamp) RETURNS timestamp"+Immutable
            +"""
            DECLARE
                result timestamp:=date_trunc('second',value)+round(round(extract(microseconds FROM value-date_trunc('second',value))*3/10000)*10/3)*interval '1 millisecond';
            BEGIN
                IF result<timestamp '1753-01-01' OR result>=timestamp '10000-01-01' THEN RAISE EXCEPTION '日付が範囲の外です。' USING ERRCODE='datetime_field_overflow'; END IF;
                RETURN result;
            END $$;
            """),
        ("datediff","CREATE FUNCTION seamless.datediff(part text,first timestamp,last timestamp) RETURNS bigint LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE\n"
            +"""
            RETURN CASE part
                WHEN 'year' THEN extract(year FROM last)-extract(year FROM first)
                WHEN 'quarter' THEN (extract(year FROM last)-extract(year FROM first))*4+extract(quarter FROM last)-extract(quarter FROM first)
                WHEN 'month' THEN (extract(year FROM last)-extract(year FROM first))*12+extract(month FROM last)-extract(month FROM first)
                WHEN 'week' THEN (last::date-date '0001-12-31 BC')/7-(first::date-date '0001-12-31 BC')/7
                WHEN 'day' THEN last::date-first::date
                ELSE extract(epoch FROM date_trunc(part,last)-date_trunc(part,first))/CASE part WHEN 'hour' THEN 3600 WHEN 'minute' THEN 60 WHEN 'second' THEN 1 WHEN 'milliseconds' THEN 0.001 END
            END;
            """),
        // 再帰の問い合わせの、次の段の番号。上限を超えた段に行があれば、SQL Server と同じ文で止める。
        ("next_depth","CREATE FUNCTION seamless.next_depth(value integer,longest integer) RETURNS integer"+Immutable
            +"""
            BEGIN
                IF value>=longest THEN
                    RAISE EXCEPTION USING MESSAGE=format('The maximum recursion %s has been exhausted before statement completion.',longest),DETAIL='Number 530, State 1';
                END IF;
                RETURN value+1;
            END $$;
            """),
        // JSON の読み方は、C# の JsonFunctions と同じ。根はオブジェクトか配列だけで、深さは128まで。
        ("check_json","CREATE FUNCTION seamless.check_json(value text) RETURNS boolean"+Immutable
            +"""
            DECLARE
                -- 比べ方の付いた値を正規表現で読むため、文字の番号で比べる決まりに直す。
                shape text COLLATE "C":=value;
            BEGIN
                IF value IS NOT JSON OBJECT AND value IS NOT JSON ARRAY THEN RETURN false; END IF;
                -- 1回ごとに、いちばん内側の組が1段だけ消える。
                shape:=translate(regexp_replace(regexp_replace(shape,'"(\\.|[^"\\])*"','','g'),'[^][{}]','','g'),'{}','[]');
                FOR depth IN 1..128 LOOP
                    EXIT WHEN shape='';
                    shape:=replace(shape,'[]','');
                END LOOP;
                IF shape<>'' THEN RAISE EXCEPTION 'JSON の入れ子が、128段を超えています。' USING ERRCODE='invalid_json_text'; END IF;
                RETURN true;
            END $$;
            """),
        ("is_json","CREATE FUNCTION seamless.is_json(value text) RETURNS integer LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE\nRETURN seamless.check_json(value)::integer;"),
        // 同じ名前が2つ以上あれば、最初の物を読む。値と、オブジェクトか配列とは、読む関数が違う。
        ("json_property","CREATE FUNCTION seamless.json_property(value text,property text,fragment boolean) RETURNS text"+Immutable
            +"""
            DECLARE
                found json;
                result text;
            BEGIN
                IF NOT seamless.check_json(value) THEN RAISE EXCEPTION 'JSON の形が正しくありません。' USING ERRCODE='invalid_json_text'; END IF;
                IF value IS JSON ARRAY THEN RETURN NULL; END IF;
                SELECT item.value INTO found FROM json_each(value::json) WITH ORDINALITY AS item(key,value,place) WHERE item.key COLLATE "C"=property ORDER BY item.place LIMIT 1;
                IF found IS NULL OR fragment<>(json_typeof(found) IN('object','array')) THEN RETURN NULL; END IF;
                IF fragment THEN RETURN found::text; END IF;
                result:=found#>>'{}';
                RETURN CASE WHEN seamless.utf16_length(result)<=4000 THEN result END;
            END $$;
            """),
        // TRY_CONVERT(datetime2,…,126)。日時にならない文字は NULL。日時かもしれないが読み方を確かめていない形は、違う答えを返さず止まる。
        ("try_iso_timestamp","CREATE FUNCTION seamless.try_iso_timestamp(value text) RETURNS timestamp"+Immutable
            +"""
            DECLARE
                input text COLLATE "C":=value;
                part text[];
                word text COLLATE "C";
            BEGIN
                IF input ~ '^ *$' THEN RETURN timestamp '1900-01-01'; END IF;
                part:=regexp_match(input,'^ *(\d{4})-(\d\d)-(\d\d)(?:T(\d\d):(\d\d):(\d\d)(?:\.(\d{1,7}))?(Z|[+-]\d\d:\d\d)?)? *$');
                IF part IS NOT NULL THEN
                    IF part[1]='0000' OR part[4]::integer>23 OR part[5]::integer>59 OR part[6]::integer>59 THEN RETURN NULL; END IF;
                    IF length(part[8])=6 THEN
                        IF substr(part[8],5)::integer>59 OR substr(part[8],2,2)::integer*60+substr(part[8],5)::integer>840 THEN RETURN NULL; END IF;
                        IF part[1] IN('0001','9999') THEN RAISE EXCEPTION '日時の範囲の端で、時差の付いた日時は読めません。' USING ERRCODE='feature_not_supported'; END IF;
                    END IF;
                    IF substr(part[7],7) NOT IN('','0') THEN RAISE EXCEPTION '日時の7桁目が 0 ではありません。PostgreSQL の日時は6桁までです。' USING ERRCODE='feature_not_supported'; END IF;
                    BEGIN
                        RETURN make_timestamp(part[1]::integer,part[2]::integer,part[3]::integer,coalesce(part[4]::integer,0),coalesce(part[5]::integer,0),coalesce(part[6]::integer,0))
                            +coalesce(rpad(substr(part[7],1,6),6,'0')::integer,0)*interval '1 microsecond';
                    EXCEPTION WHEN datetime_field_overflow THEN RETURN NULL; END;
                END IF;
                IF input !~ '[0-9]' AND input ~ '[!-~]' OR input ~ '[^0-9A-Za-z/.:,+\u0009-\u000D \u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000-]' THEN RETURN NULL; END IF;
                FOR word IN SELECT upper(item.found[1]) FROM regexp_matches(input,'[A-Za-z]+','g') AS item(found) LOOP
                    IF word !~ '^(T|Z|GMT|[AP]M?|JAN(UARY)?|FEB(RUARY)?|MAR(CH)?|APR(IL)?|MAY|JUNE?|JULY?|AUG(UST)?|SEP(TEMBER)?|OCT(OBER)?|NOV(EMBER)?|DEC(EMBER)?)$' THEN RETURN NULL; END IF;
                END LOOP;
                RAISE EXCEPTION '日時のこの書き方は、PostgreSQL で同じ読み方にできません。 %',value USING ERRCODE='feature_not_supported';
            END $$;
            """),
        // トリガーの UPDATE(列) のための印。更新する文に書かれた列の番号を、すぐ後に動くトリガーへ渡す。
        ("mark_updated","CREATE FUNCTION seamless.mark_updated() RETURNS trigger LANGUAGE plpgsql AS $$\nBEGIN\n"
            +"    PERFORM pg_catalog.set_config('"+UpdatedColumns+"',concat(coalesce(nullif(pg_catalog.current_setting('"+UpdatedColumns+"',true),''),','),TG_ARGV[0],','),true);\n    RETURN NULL;\nEND $$;"),
    ];
    private static readonly Regex Reference=References();
    private static readonly Regex Collations=CollationReferences();
    internal static string Collation(string name)=>Schema+".\""+name+"\"";
    /// <summary>同じ言葉の、大文字と小文字、アクセントを区別する照合順序。</summary>
    internal static string CasedCollation(string name)=>Collation(name.IndexOf("_CI_A",StringComparison.OrdinalIgnoreCase) is>=0 and var place?name[..place]+"_CS_AS"+name[(place+6)..]:name);
    /// <summary>文の中で使う補助の物を作る文。使う物が無ければ空。</summary>
    internal static IReadOnlyList<string> Statements(IEnumerable<string> statements){
        var used=new HashSet<string>(StringComparer.Ordinal);
        var collations=new SortedSet<string>(StringComparer.Ordinal);
        foreach(var statement in statements){Read(statement);}
        if(used.Count==0&&collations.Count==0){return [];}
        return ["CREATE SCHEMA seamless;",..collations.Select(CreateCollation),..objects.Where(item=>used.Contains(item.Name)).Select(static item=>item.Definition),..texts.Where(item=>used.Contains(item.Name)).Select(static item=>item.Definition())];

        void Read(string text){
            foreach(Match match in Collations.Matches(text)){collations.Add(match.Groups[1].Value);}
            foreach(Match match in Reference.Matches(text)){
                var name=match.Groups[1].Value;
                if((objects.FirstOrDefault(item=>item.Name==name).Definition??texts.FirstOrDefault(item=>item.Name==name).Definition?.Invoke()) is{} definition&&used.Add(name)){Read(definition);}
            }
        }
    }
    // 同じ決まりの照合順序を、元と同じ名前で作る。大文字と小文字、かな、幅の違いは、名前の末尾で決まる。
    private static string CreateCollation(string name){
        var upper=name.ToUpperInvariant();
        if(upper=="ORDINAL"||upper.Contains("_BIN",StringComparison.Ordinal)){return "CREATE COLLATION "+Collation(name)+" (provider=libc,locale='C');";}
        var language=upper.StartsWith("JAPANESE",StringComparison.Ordinal)?"ja-JP"
            :upper.StartsWith("LATIN1_GENERAL",StringComparison.Ordinal)||upper.StartsWith("SQL_LATIN1_GENERAL_CP1_",StringComparison.Ordinal)?"en-US":null;
        var (kana,width)=(upper.Contains("_KS",StringComparison.Ordinal),upper.Contains("_WS",StringComparison.Ordinal));
        var level=upper.Contains("_CS_AS",StringComparison.Ordinal)?"ks-level3":kana||width?null
            :upper.Contains("_CI_AS",StringComparison.Ordinal)?"ks-level2":upper.Contains("_CI_AI",StringComparison.Ordinal)?"ks-level1":null;
        if(language is null||level is null){throw new NotSupportedException("同じ比べ方の照合順序を PostgreSQL に作れません。 "+name);}
        var rules=level=="ks-level3"?CollationRules(kana,width):"";
        if(upper.EndsWith("_NOPAD",StringComparison.Ordinal)){
            // 形の違う引用符を、元の引用符のすぐ後ろに並ぶ別の文字とする(SqlCollation と同じ)。rules を付けると locale の強さの設定は使われないので、rules の中に書く。
            rules="[strength "+level[^1]+"]"+rules+"&\\'"+string.Concat(SqlCollation.SingleQuotes.Select(static quote=>"<"+quote))+"&\\\""+string.Concat(SqlCollation.DoubleQuotes.Select(static quote=>"<"+quote));
        }
        var create="CREATE COLLATION "+Collation(name)+" (provider=icu,locale='"+language+"-u-"+level+"',"+(rules.Length==0?"":"rules='"+rules.Replace("'","''",StringComparison.Ordinal)+"',")+"deterministic=false);";
        if(rules.Length==0||level=="ks-level3"){return create;}
        // PostgreSQL 18 は、rules のある照合順序で強さの設定を使わず、a と A が違う文字になる。違う答えを返さないように、作った物を確かめて止める。
        return "DO $$ BEGIN\n    "+create+"\n    IF 'a'<>'A' COLLATE "+Collation(name)+" THEN RAISE EXCEPTION '照合順序 "+name+" と同じ比べ方を、この版の PostgreSQL に作れません。PostgreSQL 19 以上へ書き出してください。' USING ERRCODE='feature_not_supported'; END IF;\nEND $$;";
    }
    [GeneratedRegex(@"\bseamless\.([a-z_0-9]+)",RegexOptions.CultureInvariant)]private static partial Regex References();
    [GeneratedRegex("\\bseamless\\.\"([A-Za-z0-9_]+)\"",RegexOptions.CultureInvariant)]private static partial Regex CollationReferences();
}
