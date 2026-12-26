using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;

namespace Database.Verification.Tests;

/// <summary>PL/pgSQL の関数を取り込み、実物の PostgreSQL と同じ引数で呼んで、答えを比べる。手続きを動かす比較は、窓口の部品が要るので Management.Tests の ExternalPostgreSql にある。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlProcedureImports{
    internal const string tables="""
        CREATE SCHEMA app;
        CREATE TABLE app.items(id integer PRIMARY KEY,name varchar(10),price numeric(8,2),day date,active boolean NOT NULL DEFAULT true);
        INSERT INTO app.items VALUES(1,'a',1.50,'2024-02-29',true),(2,'b',NULL,NULL,false),(3,NULL,10.25,'2020-01-01',true),(4,'a',1.50,'2024-02-29',true),(5,'e',99.99,'2023-12-31',false);
        CREATE TABLE app.log(no integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,note text,amount bigint,code varchar(3) UNIQUE);
        CREATE TABLE app.pairs(a integer NOT NULL,b integer NOT NULL,t text,PRIMARY KEY(a,b));
        CREATE TABLE app.empty(id integer PRIMARY KEY,v text);
        """;
    private static string Body(string head,string body)=>head+" LANGUAGE plpgsql AS $body$\n"+body+"\n$body$";
    internal static readonly string[] functions=[
        Body("CREATE FUNCTION app.grade(score integer) RETURNS text","""
            DECLARE result text := 'none';
            BEGIN
              IF score >= 90 THEN result := 'A';
              ELSIF score >= 50 THEN result = 'B';
              ELSEIF score < 0 THEN RAISE EXCEPTION 'bad score %', score;
              ELSE result := 'C'; END IF;
              RETURN result;
            END
            """),
        Body("CREATE FUNCTION app.factorial(n integer) RETURNS bigint","DECLARE r bigint := 1; BEGIN FOR i IN 1..n LOOP r := r*i; END LOOP; RETURN r; END;"),
        Body("CREATE FUNCTION app.steps(n integer,by_what integer) RETURNS text","""
            DECLARE s text := '';
            BEGIN
              FOR i IN REVERSE n..1 BY by_what LOOP
                CONTINUE WHEN i % 2 = 0;
                EXIT WHEN length(s) > 6;
                s := s || i || ',';
              END LOOP;
              RETURN s;
            END
            """),
        Body("CREATE FUNCTION app.nested(n integer) RETURNS integer","""
            DECLARE total integer := 0; i integer := 0;
            BEGIN
              <<outer_loop>>
              LOOP
                i := i + 1;
                EXIT WHEN i > n;
                FOR j IN 1..10 LOOP
                  CONTINUE outer_loop WHEN j > i;
                  EXIT outer_loop WHEN total > 50;
                  total := total + j;
                END LOOP;
                total := total + 100;
              END LOOP outer_loop;
              RETURN total;
            END
            """),
        Body("CREATE FUNCTION app.name_of(wanted integer) RETURNS text","""
            DECLARE n app.items.name%TYPE; found_it boolean;
            BEGIN
              SELECT name INTO n FROM app.items WHERE id = wanted;
              found_it := FOUND;
              IF NOT FOUND THEN RETURN 'missing'; END IF;
              RETURN coalesce(n, 'null') || found_it;
            END
            """),
        Body("CREATE FUNCTION app.exact(wanted text) RETURNS integer","""
            DECLARE v integer;
            BEGIN
              SELECT id INTO STRICT v FROM app.items WHERE name = wanted;
              RETURN v;
            EXCEPTION
              WHEN no_data_found THEN RETURN -1;
              WHEN too_many_rows THEN RETURN -2;
            END
            """),
        Body("CREATE FUNCTION app.record_of(wanted integer) RETURNS text","""
            DECLARE r record; whole app.items%ROWTYPE; again app.items;
            BEGIN
              SELECT id, name, price * 2 AS twice INTO r FROM app.items WHERE id = wanted;
              SELECT * INTO whole FROM app.items WHERE id = wanted;
              SELECT * INTO again FROM app.items ORDER BY id DESC;
              RETURN r.id || '/' || coalesce(r.name, '-') || '/' || coalesce(r.twice, 0.00) || '/' || coalesce(whole.price, -1.00) || '/' || whole.active || '/' || again.id;
            END
            """),
        Body("CREATE FUNCTION app.sum_loop(lowest numeric) RETURNS numeric","""
            DECLARE r record; total numeric(12,2) := 0;
            BEGIN
              FOR r IN SELECT price, active FROM app.items WHERE price >= lowest ORDER BY id LOOP
                IF r.active THEN total := total + r.price; ELSE total := total - r.price; END IF;
              END LOOP;
              RETURN total;
            END
            """),
        Body("CREATE FUNCTION app.list_names() RETURNS text","""
            DECLARE n text; i integer; s text := '';
            BEGIN
              FOR i, n IN SELECT id, name FROM app.items ORDER BY price DESC NULLS LAST, id DESC LOOP s := s || i || coalesce(n, '?'); END LOOP;
              RETURN s || coalesce(i::text, 'none') || FOUND;
            END
            """),
        Body("CREATE FUNCTION app.no_rows() RETURNS text","""
            DECLARE n text := 'before'; r record;
            BEGIN
              FOR r IN SELECT id, v FROM app.empty LOOP n := 'never'; END LOOP;
              RETURN n || coalesce(r.v, 'null') || FOUND;
            END
            """),
        Body("CREATE FUNCTION app.kind(a integer) RETURNS text","CASE_BODY"),
        Body("CREATE FUNCTION app.searched(a integer) RETURNS text","BEGIN CASE WHEN a > 10 THEN RETURN 'big'; WHEN a IS NULL THEN RETURN 'null'; ELSE NULL; END CASE; RETURN 'small'; END"),
        Body("CREATE FUNCTION app.safe_divide(a integer,b integer) RETURNS integer","BEGIN RETURN a / b; EXCEPTION WHEN division_by_zero THEN RETURN NULL; END"),
        Body("CREATE FUNCTION app.rescue(a integer) RETURNS text","""
            DECLARE s text := 'start'; n integer;
            BEGIN
              BEGIN
                s := 'inner';
                n := 100 / a;
                IF n > 50 THEN RAISE EXCEPTION 'too %', n; END IF;
                s := s || n;
              EXCEPTION
                WHEN raise_exception THEN s := s || '-raised';
                WHEN OTHERS THEN s := s || '-other';
              END;
              RETURN s;
            END
            """),
        Body("CREATE FUNCTION app.rethrow(a integer) RETURNS integer","BEGIN RETURN 1 / a; EXCEPTION WHEN OTHERS THEN IF a = 0 THEN RAISE; END IF; RETURN 0; END"),
        Body("CREATE FUNCTION app.small(a text) RETURNS text","DECLARE v varchar(3); c char(4); BEGIN v := a; c := v; RETURN v || '|' || c || '|' || length(c); END"),
        Body("CREATE FUNCTION app.rounding(a numeric) RETURNS text","DECLARE i integer; n numeric(5,1); b bigint; BEGIN i := a; n := a; b := a; RETURN i || ' ' || n || ' ' || b; END"),
        Body("CREATE FUNCTION app.scopes(a integer) RETURNS text","""
            <<top>>
            DECLARE x integer := 1; y integer := 2;
            BEGIN
              DECLARE x integer := 10;
              BEGIN
                x := x + top.x + scopes.a;
                top.y := x;
              END;
              RETURN x || ',' || y || ',' || $1;
            END top
            """),
        Body("CREATE FUNCTION app.changes(INOUT_a integer,b integer) RETURNS integer","DECLARE other ALIAS FOR $2; BEGIN INOUT_a := INOUT_a + 1; b := b * 2; RETURN INOUT_a + other; END"),
        Body("CREATE FUNCTION app.no_return(a integer) RETURNS integer","BEGIN IF a > 0 THEN RETURN a; END IF; END"),
        Body("CREATE FUNCTION app.while_loop(a integer) RETURNS integer","DECLARE n integer := 0; BEGIN WHILE a > 1 LOOP n := n + 1; IF a % 2 = 0 THEN a := a / 2; ELSE a := a * 3 + 1; END IF; END LOOP; RETURN n; END"),
        Body("CREATE FUNCTION app.next_day(d date) RETURNS date","DECLARE e date; BEGIN e := d + 1; RETURN e; END"),
        Body("CREATE FUNCTION app.flags(a boolean) RETURNS boolean","DECLARE c CONSTANT boolean NOT NULL := true; BEGIN IF a THEN RETURN false; END IF; RETURN a IS NULL AND c; END"),
        Body("CREATE FUNCTION app.strictly(a integer,b integer) RETURNS integer STRICT","BEGIN RETURN a + b; END"),
        Body("CREATE FUNCTION app.empty_body(a integer) RETURNS integer","DECLARE n integer; BEGIN NULL; SELECT a INTO n; PERFORM id FROM app.items; IF FOUND THEN n := n + 1; END IF; PERFORM id FROM app.items WHERE id > 100; IF NOT FOUND THEN n := n + 10; END IF; RETURN n; END"),
        Body("CREATE FUNCTION app.message(a integer) RETURNS integer","BEGIN RAISE EXCEPTION 'value % is 100%% of %, %, %', a, NULL::text, a > 1, 'x'::char(3); END"),
        Body("CREATE FUNCTION app.grouped() RETURNS text","""
            DECLARE r record; s text := '';
            BEGIN
              FOR r IN SELECT name, count(*) AS n, sum(price) AS total FROM app.items GROUP BY name ORDER BY count(*) DESC, min(id) LOOP
                s := s || coalesce(r.name, '-') || r.n || ':' || coalesce(r.total, 0.00) || ' ';
              END LOOP;
              FOR r IN SELECT DISTINCT active FROM app.items ORDER BY active DESC LOOP s := s || r.active; END LOOP;
              RETURN s;
            END
            """),
        Body("CREATE FUNCTION app.cheap(most numeric) RETURNS TABLE(id integer,label text)","""
            #variable_conflict use_column
            BEGIN
              RETURN QUERY SELECT i.id, i.name::text FROM app.items i WHERE i.price <= most;
              IF NOT FOUND THEN RETURN QUERY SELECT -1, 'none'::text; END IF;
              id := 0; label := 'end';
              RETURN NEXT;
            END
            """),
        Body("CREATE FUNCTION app.series(n integer) RETURNS SETOF integer","BEGIN FOR i IN 1..n LOOP RETURN NEXT i % 3; END LOOP; IF n > 5 THEN RETURN; END IF; RETURN NEXT 100; END"),
        Body("CREATE FUNCTION app.rows_of(a integer) RETURNS SETOF app.items","DECLARE r app.items; BEGIN FOR r IN SELECT * FROM app.items WHERE id <> a ORDER BY id LOOP IF r.active THEN r.name := 'x' || r.id; RETURN NEXT r; END IF; END LOOP; END"),
        Body("CREATE FUNCTION app.counts() RETURNS text","DECLARE n integer; m bigint; BEGIN PERFORM 1 FROM app.items; GET DIAGNOSTICS n = ROW_COUNT; SELECT id INTO m FROM app.items WHERE id = 77; GET DIAGNOSTICS m := ROW_COUNT; RETURN n || ' ' || m; END"),
        // 行ごとの式の中でほかの表を読む結合。公開の時の検査は、結果セットを通さないと断る。
        Body("CREATE FUNCTION app.cross_into(a integer) RETURNS integer","DECLARE x integer; y integer; BEGIN SELECT i.id, p.id INTO x, y FROM app.items i CROSS JOIN app.items p WHERE p.id > a ORDER BY i.id DESC, p.id; RETURN x * 10 + y; END"),
        Body("CREATE FUNCTION app.cross_strict(a integer) RETURNS integer","DECLARE x integer; BEGIN SELECT i.id + p.id INTO STRICT x FROM app.items i JOIN app.items p ON i.id < p.id AND i.id > a; RETURN x; EXCEPTION WHEN no_data_found THEN RETURN -1; WHEN too_many_rows THEN RETURN -2; END"),
        Body("CREATE FUNCTION app.cross_perform() RETURNS integer","DECLARE n integer; BEGIN PERFORM i.id FROM app.items i JOIN app.items p ON i.id < p.id; GET DIAGNOSTICS n = ROW_COUNT; RETURN n; END"),
        Body("CREATE FUNCTION app.cross_for() RETURNS text","DECLARE x integer; y text; s text := ''; BEGIN FOR x, y IN SELECT i.id, p.name FROM app.items i CROSS JOIN app.items p ORDER BY i.id, p.id LOOP s := s || x || coalesce(y, '?'); END LOOP; RETURN s; END"),
        Body("CREATE FUNCTION app.cross_query(a integer) RETURNS TABLE(x integer,y text)","BEGIN RETURN QUERY SELECT i.id, p.name::text FROM app.items i JOIN app.items p ON i.id < p.id WHERE p.id > a; RETURN QUERY SELECT 0, i.name::text FROM app.items i CROSS JOIN app.items p; END")];
    internal static readonly string[] calls=["grade(95)","grade(50)","grade(10)","grade(-1)","grade(NULL)","factorial(0)","factorial(10)","factorial(30)","factorial(NULL)","steps(9,1)","steps(9,3)","steps(9,0)","steps(3,NULL)",
        "nested(0)","nested(1)","nested(3)","name_of(1)","name_of(3)","name_of(9)","exact('b')","exact('zz')","exact('a')","record_of(1)","record_of(2)","record_of(9)","sum_loop(0)","sum_loop(1000)","list_names()","no_rows()",
        "kind(1)","kind(3)","kind(4)","kind(NULL)","searched(11)","searched(1)","searched(NULL)","safe_divide(7,2)","safe_divide(1,0)","rescue(0)","rescue(1)","rescue(10)","rethrow(0)","rethrow(1)",
        "small('ab')","small('abc   ')","small('abcd')","small(NULL)","rounding(2.55)","rounding(-2.5)","rounding(99999.94)","rounding(12345678901)","scopes(100)","changes(1,2)","no_return(1)","no_return(0)","while_loop(27)","while_loop(NULL)",
        "next_day('2024-02-28')","next_day(NULL)","flags(true)","flags(false)","flags(NULL)","strictly(1,NULL)","strictly(1,2)","empty_body(1)","message(2)","grouped()","cheap(2)","cheap(0)","series(2)","series(7)","rows_of(1)","rows_of(NULL)","counts()","cross_into(0)","cross_into(9)","cross_strict(3)","cross_strict(4)","cross_strict(0)","cross_perform()","cross_for()","cross_query(0)","cross_query(4)"];

    internal static string[] Definitions()=>[..functions.Select(static function=>function.Replace("CASE_BODY","BEGIN CASE a * 2 WHEN 2, 4 THEN RETURN 'low'; WHEN 6 THEN RETURN 'mid'; END CASE; RETURN 'end'; END",StringComparison.Ordinal))];
    [PostgreSqlFact]public Task PlpgsqlFunctionsReturnTheSameAnswers()=>PostgreSqlFunctionImports.Compare(tables,Definitions(),calls);

    private static readonly (string Name,string Sql,string Reason)[] refused=[
        ("dynamic",Body("CREATE FUNCTION app.dynamic() RETURNS integer","DECLARE n integer; BEGIN EXECUTE 'SELECT 1' INTO n; RETURN n; END"),"EXECUTE"),
        ("cursors",Body("CREATE FUNCTION app.cursors() RETURNS integer","DECLARE c CURSOR FOR SELECT 1; BEGIN RETURN 1; END"),"カーソル"),
        ("writes",Body("CREATE FUNCTION app.writes() RETURNS integer","BEGIN DELETE FROM app.empty; RETURN 1; END"),"書き込み"),
        ("speaks",Body("CREATE FUNCTION app.speaks() RETURNS integer","BEGIN RAISE NOTICE 'x'; RETURN 1; END"),"届ける先"),
        ("mixed",Body("CREATE FUNCTION app.mixed(a integer) RETURNS text","DECLARE r record; BEGIN IF a=1 THEN SELECT 1 AS v INTO r; ELSE SELECT 'x'::text AS v INTO r; END IF; RETURN r.v; END"),"違う形"),
        ("clash",Body("CREATE FUNCTION app.clash(id integer) RETURNS text","DECLARE n text; BEGIN SELECT name INTO n FROM app.items WHERE id=1; RETURN n; END"),"両方に当たります"),
        ("state",Body("CREATE FUNCTION app.state() RETURNS text","BEGIN RETURN 1/0; EXCEPTION WHEN OTHERS THEN RETURN SQLERRM; END"),"SQLERRM"),
        ("digits",Body("CREATE FUNCTION app.digits() RETURNS text","BEGIN RETURN (SELECT coalesce(price,0) FROM app.items WHERE id=2); END"),"桁が値ごとに"),
        ("sorted",Body("CREATE FUNCTION app.sorted() RETURNS SETOF integer","BEGIN RETURN QUERY SELECT id FROM app.items ORDER BY id; END"),"順"),
        ("watch","CREATE FUNCTION app.watch() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END'","型"),
        ("owner","CREATE PROCEDURE app.owner() LANGUAGE plpgsql SECURITY DEFINER AS 'BEGIN NULL; END'","SECURITY DEFINER"),
        ("looped",Body("CREATE PROCEDURE app.looped()","BEGIN FOR i IN 1..3 LOOP BEGIN INSERT INTO app.empty VALUES(i); EXCEPTION WHEN OTHERS THEN NULL; END; END LOOP; END"),"繰り返しの中"),
        ("upsert",Body("CREATE PROCEDURE app.upsert()","BEGIN INSERT INTO app.log(note) VALUES('x') ON CONFLICT DO NOTHING; END"),"番号の列"),
        ("upsert_many",Body("CREATE PROCEDURE app.upsert_many()","BEGIN INSERT INTO app.empty VALUES(1),(2) ON CONFLICT DO NOTHING; END"),"1行の VALUES"),
        ("upsert_wide",Body("CREATE PROCEDURE app.upsert_wide(a bigint)","BEGIN INSERT INTO app.empty VALUES(a) ON CONFLICT DO NOTHING; END"),"入りきらない"),
        ("upsert_sum",Body("CREATE PROCEDURE app.upsert_sum(a integer)","BEGIN INSERT INTO app.empty VALUES(1,100/a) ON CONFLICT DO NOTHING; END"),"先に変数へ"),
        ("upsert_checked",Body("CREATE PROCEDURE app.upsert_checked()","BEGIN INSERT INTO app.checked VALUES(1) ON CONFLICT DO NOTHING; END"),"CHECK"),
        ("upsert_code",Body("CREATE PROCEDURE app.upsert_code()","BEGIN INSERT INTO app.watched VALUES(1) ON CONFLICT(id) WHERE id>0 DO NOTHING; END"),""),
        ("upsert_free",Body("CREATE PROCEDURE app.upsert_free()","BEGIN INSERT INTO app.empty VALUES(1,'a') ON CONFLICT(v) DO NOTHING; END"),"一意の決まりがありません"),
        ("upsert_open",Body("CREATE PROCEDURE app.upsert_open()","BEGIN INSERT INTO app.opened VALUES(1,NULL) ON CONFLICT(v) DO NOTHING; END"),"NULL を許す"),
        ("two_matches",Body("CREATE PROCEDURE app.two_matches()","BEGIN UPDATE app.empty e SET id=1 FROM app.items i WHERE i.price=e.id; END"),"1行に決まりません"),
        ("guarded",Body("CREATE PROCEDURE app.guarded()","BEGIN INSERT INTO app.log(note) VALUES('x'); EXCEPTION WHEN unique_violation THEN NULL; END"),"そのまま取り込めなかった制約"),
        ("shift",Body("CREATE PROCEDURE app.shift()","BEGIN UPDATE app.empty SET id=id+1; END"),"行の順"),
        ("numbered",Body("CREATE PROCEDURE app.numbered()","BEGIN INSERT INTO app.log OVERRIDING SYSTEM VALUE VALUES(1); END"),"OVERRIDING"),
        ("watched_write",Body("CREATE PROCEDURE app.watched_write()","BEGIN INSERT INTO app.watched VALUES(1); END"),"トリガー"),
        ("ends",Body("CREATE PROCEDURE app.ends()","BEGIN COMMIT; END"),""),
        ("calls_ends",Body("CREATE PROCEDURE app.calls_ends()","BEGIN CALL app.ends(); END"),"COMMIT"),
        ("calls_upsert",Body("CREATE PROCEDURE app.calls_upsert()","BEGIN CALL app.upsert(); END"),"呼ぶ手続き app.upsert"),
        ("no_target",Body("CREATE PROCEDURE app.no_target()","BEGIN SELECT 1; END"),"結果を受け取らない"),
        ("no_default",Body("CREATE PROCEDURE app.no_default()","BEGIN INSERT INTO app.stamped(id) VALUES(1); END"),"既定値"),
        ("logged",Body("CREATE PROCEDURE app.logged()","BEGIN RAISE LOG 'x'; END"),"LOG")];
    [PostgreSqlFact]public async Task RoutinesThatWouldChangeAreRefused(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("tables",[tables,"CREATE TABLE app.watched(id integer PRIMARY KEY);CREATE TABLE app.opened(id integer PRIMARY KEY,v integer UNIQUE NULLS NOT DISTINCT);CREATE TABLE app.checked(id integer PRIMARY KEY CHECK(id>0));CREATE TABLE app.stamped(id integer PRIMARY KEY,t text DEFAULT current_user);"]),..refused.Select(static item=>(item.Name,new[]{item.Sql+";"})),
            ("trigger",["CREATE TRIGGER watching BEFORE INSERT ON app.watched FOR EACH ROW EXECUTE FUNCTION app.watch();"])]);
        Assert.Empty(origin.Failures);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
        // ends は、calls_ends が呼ぶだけの物。これだけは訳せる。
        Assert.Equal("ends",string.Join(",",generated.Routines.Where(static routine=>!routine.IsStub).Select(static routine=>routine.SourceName)));
        var reasons=catalog.ImportIssues!.Select(static issue=>(issue.Name,Text:issue.Difference)).Concat(generated.Routines.Select(static routine=>(Name:routine.SourceName,Text:routine.CompilationDiagnostic??"")))
            .Concat(generated.Compatibility.Select(static issue=>(issue.Name,Text:issue.Difference))).ToLookup(static item=>item.Name,static item=>item.Text);
        AssertNone(string.Join("\n",refused.Where(item=>!reasons[item.Name].Any(text=>text.Contains(item.Reason,StringComparison.Ordinal))).Select(item=>item.Name+": "+string.Join(" / ",reasons[item.Name]))));
    }
    // 違いを全部見せるために、文字の途中を省かない形で断る。
    private static void AssertNone(string differences)=>Assert.True(differences.Length==0,differences);
}
