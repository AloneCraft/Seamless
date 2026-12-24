using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Seamless.Database.PostgreSql;

/// <summary>
/// 書き出し先の DB に置く、補助の型・照合順序・関数。スキーマ seamless に、使う物だけを作る。
/// PostgreSQL にそのままの形が無い SQL Server の動き(文字数の数え方、値の範囲、変換できない文字など)を、1か所で受け持つ。
/// </summary>
internal static partial class PostgreSqlSupport{
    internal const string Schema="seamless";
    private const string Immutable=" LANGUAGE plpgsql IMMUTABLE STRICT PARALLEL SAFE AS $$\n";
    // 並びの順に作れば、使う物が先にできる。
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
        ("charindex","CREATE FUNCTION seamless.charindex(pattern text,value text,start integer DEFAULT 1) RETURNS integer"+Immutable
            +"""
            DECLARE
                skipped integer:=greatest(start,1)-1;
                rest text;
                place integer;
            BEGIN
                IF pattern='' THEN RETURN 0; END IF;
                rest:=CASE WHEN skipped=0 THEN value ELSE seamless.utf16_substring(value,skipped+1,2147483647-skipped) END;
                place:=strpos(rest,pattern);
                IF place=0 THEN RETURN 0; END IF;
                RETURN skipped+seamless.utf16_length(left(rest,place-1))+1;
            END $$;
            """),
        ("like_pattern","CREATE FUNCTION seamless.like_pattern(value text) RETURNS text"+Immutable
            +"""
            BEGIN
                IF strpos(value COLLATE "C",'[')>0 THEN RAISE EXCEPTION 'LIKE の [ ] の指定は、PostgreSQL にはありません。' USING ERRCODE='feature_not_supported'; END IF;
                RETURN value;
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
                IF btrim(value,' ') COLLATE "C" !~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)$' THEN RAISE EXCEPTION '数に変換できません。' USING ERRCODE='invalid_text_representation'; END IF;
                RETURN btrim(value,' ')::numeric;
            END $$;
            """),
        ("to_double","CREATE FUNCTION seamless.to_double(value text) RETURNS double precision"+Immutable
            +"""
            BEGIN
                IF btrim(value,' ') COLLATE "C"='' THEN RETURN 0; END IF;
                IF btrim(value,' ') COLLATE "C" !~ '^[-+]?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]+)?$' THEN RAISE EXCEPTION '数に変換できません。' USING ERRCODE='invalid_text_representation'; END IF;
                RETURN btrim(value,' ')::double precision;
            END $$;
            """),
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
    ];
    private static readonly Regex Reference=References();
    private static readonly Regex Collations=CollationReferences();
    internal static string Collation(string name)=>Schema+".\""+name+"\"";
    /// <summary>文の中で使う補助の物を作る文。使う物が無ければ空。</summary>
    internal static IReadOnlyList<string> Statements(IEnumerable<string> statements){
        var used=new HashSet<string>(StringComparer.Ordinal);
        var collations=new SortedSet<string>(StringComparer.Ordinal);
        foreach(var statement in statements){Read(statement);}
        if(used.Count==0&&collations.Count==0){return [];}
        return ["CREATE SCHEMA seamless;",..collations.Select(CreateCollation),..objects.Where(item=>used.Contains(item.Name)).Select(static item=>item.Definition)];

        void Read(string text){
            foreach(Match match in Collations.Matches(text)){collations.Add(match.Groups[1].Value);}
            foreach(Match match in Reference.Matches(text)){
                var name=match.Groups[1].Value;
                if(objects.FirstOrDefault(item=>item.Name==name) is{Definition:{} definition}&&used.Add(name)){Read(definition);}
            }
        }
    }
    // 同じ決まりの照合順序を、元と同じ名前で作る。大文字と小文字、かな、幅の違いは、名前の末尾で決まる。
    private static string CreateCollation(string name){
        var upper=name.ToUpperInvariant();
        if(upper=="ORDINAL"||upper.Contains("_BIN",StringComparison.Ordinal)){return "CREATE COLLATION "+Collation(name)+" (provider=libc,locale='C');";}
        var language=upper.StartsWith("JAPANESE",StringComparison.Ordinal)?"ja-JP"
            :upper.StartsWith("LATIN1_GENERAL",StringComparison.Ordinal)||upper.StartsWith("SQL_LATIN1_GENERAL_CP1_",StringComparison.Ordinal)?"en-US":null;
        var level=(upper.Contains("_CI_AS",StringComparison.Ordinal),upper.Contains("_CI_AI",StringComparison.Ordinal),upper.Contains("_CS_AS",StringComparison.Ordinal),
            upper.Contains("_KS",StringComparison.Ordinal)||upper.Contains("_WS",StringComparison.Ordinal)) switch{
                (true,_,_,false)=>"ks-level2",
                (_,true,_,false)=>"ks-level1",
                (_,_,true,false)=>"ks-level2-kc-true",
                (_,_,true,true) when upper.Contains("_KS_WS",StringComparison.Ordinal)=>"ks-level3",
                _=>null
            };
        if(language is null||level is null){throw new NotSupportedException("同じ比べ方の照合順序を PostgreSQL に作れません。 "+name);}
        return "CREATE COLLATION "+Collation(name)+" (provider=icu,locale='"+language+"-u-"+level+"',deterministic=false);";
    }
    [GeneratedRegex(@"\bseamless\.([a-z_0-9]+)",RegexOptions.CultureInvariant)]private static partial Regex References();
    [GeneratedRegex("\\bseamless\\.\"([A-Za-z0-9_]+)\"",RegexOptions.CultureInvariant)]private static partial Regex CollationReferences();
}
