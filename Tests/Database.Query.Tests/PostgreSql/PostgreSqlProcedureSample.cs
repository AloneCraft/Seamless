namespace Database.Verification.Tests;

/// <summary>PL/pgSQL の手続きの見本。取り込みと書き戻しの試験が、同じ順に呼ぶ。</summary>
internal static class PostgreSqlProcedureSample{
    internal const string Tables="""
        CREATE SCHEMA app;
        CREATE TABLE app.items(id integer PRIMARY KEY,name varchar(10),price numeric(8,2),day date,active boolean NOT NULL DEFAULT true);
        INSERT INTO app.items VALUES(1,'a',1.50,'2024-02-29',true),(2,'b',NULL,NULL,false),(3,NULL,10.25,'2020-01-01',true),(4,'a',1.50,'2024-02-29',true),(5,'e',99.99,'2023-12-31',false);
        CREATE TABLE app.log(no integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,note text,amount bigint,code varchar(3));
        CREATE TABLE app.pairs(a integer NOT NULL,b integer NOT NULL,t text,PRIMARY KEY(a,b));
        CREATE TABLE app.empty(id integer PRIMARY KEY,v text,word text DEFAULT 'it''s',day date DEFAULT '2024-02-29',at timestamp DEFAULT '2026-01-02 03:04:05.123456',late time DEFAULT '23:59:59.5');
        CREATE DOMAIN app.year AS integer CHECK(VALUE BETWEEN 1901 AND 2155);
        CREATE TABLE app.films(id integer PRIMARY KEY,made app.year,title text CHECK(length(title)>0));
        """;
    private static string Body(string head,string body)=>head+" LANGUAGE plpgsql AS $body$\n"+body+"\n$body$";
    internal static readonly string[] Procedures=[
        Body("CREATE PROCEDURE app.add_log(p_note text,p_amount bigint)","BEGIN INSERT INTO app.log(note, amount) VALUES (p_note, p_amount); END"),
        Body("CREATE PROCEDURE app.add_code(p_code text,INOUT p_no integer)","BEGIN INSERT INTO app.log(note, amount, code) VALUES ('code', p_no, p_code) RETURNING no INTO p_no; RAISE NOTICE 'added % as %', p_code, p_no; END"),
        Body("CREATE PROCEDURE app.raise_prices(rate numeric,OUT changed integer,OUT most numeric)","""
            BEGIN
              UPDATE app.items SET price = price * rate, name = left(coalesce(name, '') || '+', 10) WHERE price IS NOT NULL AND active;
              GET DIAGNOSTICS changed = ROW_COUNT;
              SELECT max(price) INTO most FROM app.items;
            END
            """),
        Body("CREATE PROCEDURE app.remove(lowest integer,INOUT note text)","BEGIN DELETE FROM app.items i WHERE i.id >= lowest AND NOT EXISTS (SELECT 1 FROM app.pairs p WHERE p.a = i.id); IF FOUND THEN note := note || ' gone'; ELSE note := NULL; END IF; END"),
        Body("CREATE PROCEDURE app.fails_late(a integer)","BEGIN INSERT INTO app.empty VALUES (a, 'x'); UPDATE app.empty SET v = 'y'; IF a > 5 THEN RAISE EXCEPTION 'late %', a; END IF; INSERT INTO app.empty VALUES (100 / a, 'z'); END"),
        Body("CREATE PROCEDURE app.keeps_going(a integer)","""
            BEGIN
              INSERT INTO app.log(note) VALUES ('first');
              BEGIN
                INSERT INTO app.log(note, amount) VALUES ('second', a);
                INSERT INTO app.pairs VALUES (a, a, 'p');
                INSERT INTO app.pairs VALUES (a, 1, 'q');
              EXCEPTION
                WHEN unique_violation THEN INSERT INTO app.log(note) VALUES ('dup ' || a);
                WHEN not_null_violation THEN INSERT INTO app.log(note) VALUES ('null');
              END;
              INSERT INTO app.log(note) VALUES ('last');
            END
            """),
        Body("CREATE PROCEDURE app.inner_block(a integer)","""
            BEGIN
              INSERT INTO app.log(note) VALUES ('outer');
              BEGIN
                INSERT INTO app.log(note) VALUES ('middle');
                BEGIN
                  INSERT INTO app.log(note, code) VALUES ('inner', repeat('x', a));
                  IF a = 2 THEN RAISE EXCEPTION 'two'; END IF;
                  INSERT INTO app.log(note) VALUES ('after inner');
                EXCEPTION WHEN string_data_right_truncation THEN
                  INSERT INTO app.log(note) VALUES ('long');
                  RAISE EXCEPTION 'again';
                END;
                INSERT INTO app.log(note) VALUES ('after middle');
              EXCEPTION WHEN raise_exception THEN INSERT INTO app.log(note) VALUES ('caught');
              END;
              IF a = 0 THEN PERFORM 1 / a; END IF;
            END
            """),
        Body("CREATE PROCEDURE app.returns_early(a integer)","BEGIN BEGIN INSERT INTO app.log(note) VALUES ('early'); IF a = 1 THEN RETURN; END IF; INSERT INTO app.log(note) VALUES ('not early'); EXCEPTION WHEN OTHERS THEN RAISE; END; INSERT INTO app.log(note, amount) VALUES ('end', 1 / a); END"),
        Body("CREATE PROCEDURE app.calls_twice(a integer,OUT last_no integer)","DECLARE n integer := a; BEGIN CALL app.add_code('c' || a, n); CALL app.add_log('called', n + 1); last_no := n; IF a = 7 THEN CALL app.fails_late(9); END IF; END"),
        Body("CREATE PROCEDURE app.copies()","BEGIN INSERT INTO app.log(note, amount) SELECT name, count(*) FROM app.items GROUP BY name ORDER BY count(*) DESC, min(id); INSERT INTO app.log(note) SELECT note FROM app.log WHERE no < 3 ORDER BY no DESC; END"),
        Body("CREATE PROCEDURE app.per_row()","DECLARE r record; BEGIN FOR r IN SELECT id, price FROM app.items ORDER BY id DESC LOOP IF r.price IS NULL THEN DELETE FROM app.items WHERE id = r.id; ELSE UPDATE app.items SET price = r.price + r.id WHERE id = r.id; INSERT INTO app.log(note, amount) VALUES ('row', r.id); END IF; END LOOP; END"),
        Body("CREATE PROCEDURE app.commits(a integer)","BEGIN FOR i IN 1..4 LOOP INSERT INTO app.log(note, amount) VALUES ('commit', i); IF i % 2 = 0 THEN COMMIT; ELSIF i = 3 THEN ROLLBACK; END IF; END LOOP; INSERT INTO app.log(note, amount) VALUES ('tail', 10 / a); END"),
        Body("CREATE PROCEDURE app.many_values()","BEGIN INSERT INTO app.pairs(a, b, t) VALUES (50, 1, 'x'), (50, 2, DEFAULT), (51, 1.6, NULL); END".Replace("DEFAULT","'d'",StringComparison.Ordinal)),
        Body("CREATE PROCEDURE app.defaults(a integer)","BEGIN INSERT INTO app.items(id, name, active) VALUES (a, 'def', DEFAULT); INSERT INTO app.items VALUES (a + 1, 'pos', 3.14159); END"),
        Body("CREATE PROCEDURE app.too_long(a text)","BEGIN INSERT INTO app.items(id, name) VALUES (900, a); END"),
        Body("CREATE PROCEDURE app.notices(a boolean,b numeric,d date)","BEGIN RAISE INFO 'a=%', a; RAISE WARNING '% and %', round(b, 2), d IS NULL; RAISE NOTICE 'plain'; END"),
        "CREATE PROCEDURE app.plain_sql(a integer,b text) LANGUAGE sql AS $$ INSERT INTO app.log(note, amount) VALUES (b, a); UPDATE app.log SET amount = amount + 1 WHERE note = b; DELETE FROM app.log WHERE amount > 1000; $$",
        "CREATE PROCEDURE app.atomic_sql(a integer) LANGUAGE sql BEGIN ATOMIC INSERT INTO app.empty(id, v) VALUES (a, 'atomic'); INSERT INTO app.empty(id, v) VALUES (a + 1, 'more'); END",
        "CREATE PROCEDURE app.by_path() LANGUAGE plpgsql SET search_path=app AS $$ BEGIN UPDATE pairs SET t = 'path' WHERE a = 50; CALL add_log('path', 0); END $$",
        Body("CREATE PROCEDURE app.clocked()","DECLARE t timestamptz := now(); BEGIN IF t <> now() OR t <> CURRENT_TIMESTAMP OR now()::date <> CURRENT_DATE THEN RAISE EXCEPTION 'moved'; END IF; INSERT INTO app.log(note) VALUES ('clock'); END"),
        Body("CREATE PROCEDURE app.only_reads(INOUT n bigint)","BEGIN SELECT count(*) + n INTO n FROM app.log; END"),
        Body("CREATE PROCEDURE app.put_pair(p_a integer,p_b integer,p_t text,OUT n integer,OUT hit boolean)","""
            BEGIN
              INSERT INTO app.pairs(a, b, t) VALUES (p_a, p_b, p_t) ON CONFLICT (a, b) DO UPDATE SET t = EXCLUDED.t || coalesce(pairs.t, '-') WHERE pairs.t IS DISTINCT FROM 'keep';
              GET DIAGNOSTICS n = ROW_COUNT;
              hit := FOUND;
            END
            """),
        Body("CREATE PROCEDURE app.set_pair(p_a integer,p_t text)","BEGIN INSERT INTO app.pairs AS x VALUES (p_a, 1, p_t) ON CONFLICT ON CONSTRAINT pairs_pkey DO UPDATE SET t = EXCLUDED.t; END"),
        Body("CREATE PROCEDURE app.keep_pair(p_a integer,p_t text,OUT n integer)","BEGIN INSERT INTO app.pairs(b, t, a) VALUES (1, p_t, p_a) ON CONFLICT DO NOTHING; GET DIAGNOSTICS n = ROW_COUNT; END"),
        Body("CREATE PROCEDURE app.keep_day(p_id integer)","BEGIN INSERT INTO app.empty(id, v, day) VALUES (p_id, NULL, '2024-03-01') ON CONFLICT (id) DO NOTHING; IF NOT FOUND THEN INSERT INTO app.log(note) VALUES ('same'); END IF; END"),
        Body("CREATE PROCEDURE app.joined_update(p_b integer)","BEGIN UPDATE app.items i SET price = i.price + p.a, name = left(p.t, 10), active = true FROM app.pairs p WHERE p.a = i.id AND p.b = p_b AND p.t IS NOT NULL; IF FOUND THEN INSERT INTO app.log(note) VALUES ('joined'); END IF; END"),
        Body("CREATE PROCEDURE app.joined_delete(OUT n integer)","BEGIN DELETE FROM app.items i USING app.pairs p, app.log l WHERE p.a = i.id AND l.amount > p.b; GET DIAGNOSTICS n = ROW_COUNT; END"),
        Body("CREATE PROCEDURE app.add_film(p_id integer,p_made integer,p_title text)","BEGIN INSERT INTO app.films VALUES (p_id, p_made, p_title); END"),
        Body("CREATE PROCEDURE app.move_film(p_made integer)","BEGIN BEGIN UPDATE app.films SET made = p_made + id; EXCEPTION WHEN OTHERS THEN INSERT INTO app.log(note) VALUES ('year'); END; END")];
    // 呼ぶ順に、表の中身が変わっていく。
    internal static readonly string[] Calls=["add_log('one',1)","add_log(NULL,NULL)","add_code('A',5)","add_code('A',6)","add_code('ABCD',6)","add_code('AB   ',6)","raise_prices(1.155,NULL,NULL)","raise_prices(1000000,NULL,NULL)","keeps_going(1)","keeps_going(2)","keeps_going(2)","keeps_going(NULL)",
        "remove(4,'n')","remove(4,'n')","fails_late(3)","fails_late(3)","fails_late(6)","fails_late(0)","inner_block(1)","inner_block(2)","inner_block(9)","inner_block(0)","returns_early(1)","returns_early(2)","returns_early(0)",
        "calls_twice(1,NULL)","calls_twice(7,NULL)","calls_twice(1,NULL)","copies()","per_row()","commits(1)","commits(0)","many_values()","many_values()","defaults(30)","defaults(30)","too_long('0123456789   ')","too_long('01234567890')",
        "notices(true,1.50,'2024-01-02')","notices(NULL,NULL,NULL)","plain_sql(5,'sql')","plain_sql(1000,'sql')","atomic_sql(70)","atomic_sql(69)","by_path()","clocked()","only_reads(5)","only_reads(NULL)",
        "put_pair(3,1,'x',NULL,NULL)","put_pair(3,1,'y',NULL,NULL)","put_pair(3,2,'keep',NULL,NULL)","put_pair(3,2,'z',NULL,NULL)","put_pair(NULL,2,'z',NULL,NULL)","put_pair(5,1,NULL,NULL,NULL)","put_pair(5,1,'v',NULL,NULL)",
        "set_pair(3,'set')","set_pair(4,'new')","set_pair(4,NULL)","set_pair(NULL,'n')","keep_pair(3,'no',NULL)","keep_pair(2,'yes',NULL)","keep_pair(NULL,'yes',NULL)","keep_day(70)","keep_day(71)","keep_day(71)",
        "joined_update(1)","joined_update(9)","joined_delete(NULL)","joined_delete(NULL)",
        "add_film(1,2000,'a')","add_film(2,1900,'a')","add_film(3,NULL,'')","add_film(4,NULL,NULL)","add_film(5,2155,'b')","move_film(2150)","move_film(1901)","move_film(NULL)"];
}
