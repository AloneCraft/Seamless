-- PostgreSQL の動きの確認。素直な C# の書き方の表が「結果が同じ」になるかを調べる。
-- 使い方: psql -X -d <捨ててよい UTF-8 の DB> -f check.sql -o check.txt
--   * スキーマ seamless_check を作り、最後に消す。残したいときは -v keep=1 を付ける。
--   * COMMIT を試すので、全体を BEGIN で囲まない(-1 も付けない)。
--   * 途中のエラー表示は、わざと起こしているもの。結果は最後の一覧で見る。
-- 種類 same: 期待は SQL Server 17.0.1165 と .NET 10 の実測値。ok=f なら書き方を直す。
--            項目名に SQL Server か C# の片方だけを書いたものは、その片方の値。
-- 種類 pg:   期待は公式文書やソースから考えた PostgreSQL の値(他と違うはずの点)。ok=f なら考えが違う。
\set ON_ERROR_STOP off
\encoding UTF8
\if :{?keep}
\else
  \set keep 0
\endif
SELECT to_regnamespace('seamless_check') IS NOT NULL AS already,current_setting('server_encoding')<>'UTF8' AS not_utf8 \gset
\if :already
  \warn 'スキーマ seamless_check がもうあります。中身を確かめて、消してから流してください。'
  \quit
\endif
\if :not_utf8
  \warn 'UTF-8 の DB で流してください。'
  \quit
\endif
CREATE SCHEMA seamless_check;
SET search_path=seamless_check,pg_catalog;
SET TimeZone='Asia/Tokyo';
CREATE COLLATION ci_ja(provider=icu,locale='ja-JP-u-ks-level2',deterministic=false);
CREATE COLLATION ci_en(provider=icu,locale='en-US-u-ks-level2',deterministic=false);
CREATE COLLATION ai_ja(provider=icu,locale='ja-JP-u-ks-level1',deterministic=false);
CREATE COLLATION cs_ja(provider=icu,locale='ja-JP-u-ks-level2-kc-true',deterministic=false);
CREATE DOMAIN tinyint AS smallint CHECK(VALUE BETWEEN 0 AND 255);
CREATE TABLE results(n int GENERATED ALWAYS AS IDENTITY,kind text,item text,expected text,actual text);
CREATE PROCEDURE note(k text,i text,e text,a text) LANGUAGE sql AS 'INSERT INTO results(kind,item,expected,actual) VALUES(k,i,e,a)';

-- 1. 式 ---------------------------------------------------------------
CREATE TABLE cases(n int,kind text,item text,expr text,expected text);
INSERT INTO cases VALUES
  (1,'same','小数/整数 trunc(a/b,6)','trunc(20.00::numeric(9,2)/3,6)','6.666666'),
  (2,'same','小数/整数 負','trunc(-20.00::numeric(9,2)/3,6)','-6.666666'),
  (3,'pg','設計書の形 大きい値で桁が足りない SQL Server=…3.3333333333333','trunc(100000000000000000000.00::numeric(24,2)/3,13)','33333333333333333333.3300000000000'),
  (4,'same','div の形 大きい値','div(100000000000000000000.00::numeric(24,2)*10000000000000,3)*0.0000000000001','33333333333333333333.3333333333333'),
  (5,'same','割られる数の桁を増やす形','trunc(round(100000000000000000000.00::numeric(24,2),25)/3,13)','33333333333333333333.3333333333333'),
  (6,'pg','設計書の形 decimal(9,2)/int SQL Server=412580.1791666666666','trunc(9901924.30::numeric(9,2)/24,13)','412580.1791666666670'),
  (7,'same','div の形 decimal(9,2)/int','div(9901924.30::numeric(9,2)*10000000000000,24)*0.0000000000001','412580.1791666666666'),
  (8,'pg','設計書の形 decimal(24,2)/int SQL Server=818466363.9514242064190','trunc(562786474983002.75::numeric(24,2)/687611,13)','818466363.9514242100000'),
  (9,'same','div の形 decimal(24,2)/int','div(562786474983002.75::numeric(24,2)*10000000000000,687611)*0.0000000000001','818466363.9514242064190'),
  (10,'same','div の形 decimal(38,10)','div(1341026672.1239568961*1000000,407235551814.1381403296)*0.000001','0.003292'),
  (11,'same','div の形 負','div(-20.00*1000000,3)*0.000001','-6.666666'),
  (12,'same','div の形 0で割る','div(1.00*1000000,0)*0.000001','ERR 22012'),
  (13,'same','整数の平均','(select (sum(v)/count(v))::int from (values(1),(2)) t(v))','1'),
  (14,'same','整数の平均 負','(select (sum(v)/count(v))::int from (values(-1),(-2)) t(v))','-1'),
  (15,'same','整数の平均 行なし','(select (sum(v)/count(v))::int from (values(1),(2)) t(v) where false)',null),
  (16,'same','整数の平均 合計が int を超える(SQL Server はエラー)','(select (sum(v)::int/count(v))::int from (values(2147483647),(2147483647)) t(v))','ERR 22003'),
  (17,'pg','設計書の形 bigint の平均 SQL Server=…000','(select trunc(avg(v))::bigint from (values(1000000000000000000::bigint),(1000000000000000001),(1000000000000000001),(1000000000000000001)) t(v))','1000000000000000001'),
  (18,'same','bigint の平均','(select sum(v)::bigint/count(v) from (values(1000000000000000000::bigint),(1000000000000000001),(1000000000000000001),(1000000000000000001)) t(v))','1000000000000000000'),
  (19,'same','小数の平均','(select div(sum(v)*1000000,count(v))*0.000001 from (values(1::numeric(9,2)),(2),(2)) t(v))','1.666666'),
  (20,'same','小数の平均 行なし','(select div(sum(v)*1000000,count(v))*0.000001 from (values(1::numeric(9,2)),(2)) t(v) where false)',null),
  (21,'same','整数の合計の桁あふれ','(select sum(v)::int from (values(2147483647),(1)) t(v))','ERR 22003'),
  (22,'pg','sum(real) の型 SQL Server=float','(select pg_typeof(sum(v)) from (values(1::real)) t(v))','real'),
  (23,'pg','sum(int) の型 SQL Server=int','(select pg_typeof(sum(v)) from (values(1)) t(v))','bigint'),
  (24,'pg','numeric→int は四捨五入 SQL Server=2','2.9::numeric::int','3'),
  (25,'pg','float→int は偶数丸め SQL Server=2(2.9でも2)','2.9::float8::int','3'),
  (26,'same','trunc(numeric)::int','trunc(2.9::numeric)::int','2'),
  (27,'same','trunc(numeric)::int 負','trunc(-2.9::numeric)::int','-2'),
  (28,'same','trunc(float)::int','trunc(2.9::float8)::int','2'),
  (29,'same','trunc(float)::int 上限の端','trunc(2147483647.9::float8)::int','2147483647'),
  (30,'same','NaN→int は C# もエラー','trunc(''NaN''::float8)::int','ERR 22003'),
  (31,'same','money→int は四捨五入','round(2.5::numeric(19,4))::int','3'),
  (32,'same','money→int は四捨五入 負','round(-2.5::numeric(19,4))::int','-3'),
  (33,'pg','real*int の型 SQL Server と C#=real','pg_typeof(0.29::real*100)','double precision'),
  (34,'pg','(int)(Discount*100) をそのまま写すと違う SQL Server と C#=29','trunc(0.29::real*100)::int','28'),
  (35,'same','(int)(Discount*100)','trunc(0.29::real*100::real)::int','29'),
  (36,'same','(int)(Discount*100) 0.57','trunc(0.57::real*100::real)::int','57'),
  (37,'same','0〜1 を 0.001 刻みで、型をそろえないと違う数','(select count(*) from (select i::real/1000::real f from generate_series(0,1000) i) t where trunc(f*100)<>trunc(f*100::real))','48'),
  (38,'same','四捨五入','round(2.5)','3'),
  (39,'same','四捨五入 負','round(-2.345,2)','-2.35'),
  (40,'same','Math.Round(double) 桁なし','round(2.5::float8)','2'),
  (41,'pg','round(float,桁) は無い','round(2.675::float8,2)','ERR 42883'),
  (42,'same','Math.Round(decimal) 桁なし(偶数丸め)','(select string_agg((case when abs(v-trunc(v))=0.5 then 2*round(v*0.5) else round(v) end)::text,'','' order by n) from (values(1,0.5),(2,1.5),(3,2.5),(4,2.7),(5,-2.5),(6,-3.5)) t(n,v))','0,2,2,3,-2,-4'),
  (43,'same','(decimal)double は C# と同じ15桁','(1::float8/3)::numeric','0.333333333333333'),
  (44,'same','(decimal)double 1.005 C#=1.01(SQL Server=1.00)','round(1.005::float8::numeric,2)','1.01'),
  (45,'pg','(decimal)float C#=0.3333333(7桁)','(1::real/3::real)::numeric','0.333333'),
  (46,'same','decimal の列へ入れる丸め','1.005::numeric(9,2)','1.01'),
  (47,'same','int+int','2147483647+1','ERR 22003'),
  (48,'same','int の最小/-1','(-2147483648)::int/(-1)::int','ERR 22003'),
  (49,'pg','int の最小%-1 SQL Server と C#=エラー','(-2147483648)::int%(-1)::int','0'),
  (50,'same','-7%3','-7%3','-1'),
  (51,'same','-7.5%2','-7.5%2','-1.5'),
  (52,'same','smallint+smallint','30000::smallint+30000::smallint','ERR 22003'),
  (53,'same','tinyint の上(ドメイン)','(200+100)::tinyint','ERR 23514'),
  (54,'same','tinyint の下(ドメイン)','(1-2)::tinyint','ERR 23514'),
  (55,'same','abs(int の最小)','abs((-2147483648)::int)','ERR 22003'),
  (56,'same','整数/0','1/0','ERR 22012'),
  (57,'pg','float/0 SQL Server=エラー、C#=Infinity','1::float8/0','ERR 22012'),
  (58,'pg','float 桁あふれ SQL Server=エラー、C#=Infinity','1e308::float8*10','ERR 22003'),
  (59,'pg','float 0 に近い SQL Server と C#=0','1e-300::float8*1e-300::float8','ERR 22003'),
  (60,'pg','float の % は無い','5.5::float8%1::float8','ERR 42883'),
  (61,'same','文字→int の失敗','''12x''::int','ERR 22P02'),
  (62,'same','空白つきの文字→int',''' 12 ''::int','12'),
  (63,'pg','空文字→int SQL Server=0、C#=エラー','''''::int','ERR 22P02'),
  (64,'pg','''1_000''→int SQL Server と C#=エラー','''1_000''::int','1000'),
  (65,'same','NULL の並び 昇順','(select string_agg(coalesce(v::text,''N''),'','' order by v nulls first) from (values(2),(null),(1)) t(v))','N,1,2'),
  (66,'same','NULL の並び 降順','(select string_agg(coalesce(v::text,''N''),'','' order by v desc nulls last) from (values(2),(null),(1)) t(v))','2,1,N'),
  (67,'pg','NULL の並び 昇順の既定','(select string_agg(coalesce(v::text,''N''),'','' order by v) from (values(2),(null),(1)) t(v))','1,2,N'),
  (68,'pg','NULL の並び 降順の既定','(select string_agg(coalesce(v::text,''N''),'','' order by v desc) from (values(2),(null),(1)) t(v))','N,2,1'),
  (69,'pg','NaN の並び C#=NaN,-1,1','(select string_agg(v::text,'','' order by v) from (values(''NaN''::float8),(1),(-1)) t(v))','-1,1,NaN'),
  (70,'same','C# の null==null','null::int is not distinct from null::int','true'),
  (71,'same','C# の null!=1','null::int is distinct from 1','true'),
  (72,'same','C# の !(null>1)','(null::int>1) is not true','true'),
  (73,'same','C# の null is not(1 or 2)','(null::int in(1,2)) is not true','true'),
  (74,'same','C# の値としての null>1','(null::int>1) is true','false'),
  (75,'same','null+1','null::int+1',null),
  (76,'same','SQL の文字の連結と NULL','''a''||null::text',null),
  (77,'same','C# の文字の連結と null','concat(''a'',null::text)','a'),
  (78,'pg','char(n) は連結で後ろの空白が消える SQL Server=[a  b]','''[''||(''a''::char(3)||''b'')||'']''','[ab]'),
  (79,'same','char(n) を varchar で持つ形','''[''||(rpad(''a'',3)||''b'')||'']''','[a  b]'),
  (80,'same','LEN','char_length(rtrim(''ab  '','' ''))','2'),
  (81,'same','LEN タブは残る','char_length(rtrim(E''ab\t '','' ''))','3'),
  (82,'pg','絵文字の長さ SQL Server と C#=2','char_length(chr(128512))','1'),
  (83,'same','絵文字の長さ(UTF-16 で数える形)','(select char_length(s)+char_length(regexp_replace(s,''[^\U00010000-\U0010FFFF]'','''',''g'')) from (select ''x''||chr(128512) s) t)','3'),
  (84,'same','SUBSTRING(0,2)','substring(''abc'',0,2)','a'),
  (85,'same','SUBSTRING(-1,3)','substring(''abc'',-1,3)','a'),
  (86,'same','SUBSTRING(2,100)','substring(''abc'',2,100)','bc'),
  (87,'same','SUBSTRING 長さが負','substring(''abc'',1,-1)','ERR 22011'),
  (88,'same','REPLACE 大小を区別しない','replace(''aAa'',''A'' collate ci_ja,''x'')','xxx'),
  (89,'same','REPLACE 全角と半角','replace(''ＡａA'',''a'' collate ci_ja,''x'')','xxx'),
  (90,'same','CHARINDEX 大小を区別しない','strpos(''abc'',''B'' collate ci_ja)','2'),
  (91,'pg','CHARINDEX 空文字 SQL Server=0','strpos(''abc'','''')','1'),
  (92,'same','LIKE 大小を区別しない','''ABC'' like ''a%'' collate ci_ja','true'),
  (93,'same','LIKE _ と全角','''ａbc'' like ''A_C'' collate ci_ja escape ''''','true'),
  (94,'pg','LIKE の既定のエスケープ SQL Server=true','''a\c'' like ''a\c''','false'),
  (95,'same','LIKE エスケープなし','''a\c'' like ''a\c'' escape ''''','true'),
  (96,'pg','LIKE [a-c] は文字の集まりにならない SQL Server=true','''abc'' like ''[a-c]bc'' escape ''''','false'),
  (97,'pg','ILIKE は使えない','''ABC'' ilike ''a%'' collate ci_ja','ERR 0A000'),
  (98,'pg','正規表現は使えない','''ABC'' ~ ''a'' collate ci_ja','ERR 0A000'),
  (99,'pg','後ろの空白 そのまま SQL Server=true','''a ''=''a'' collate ci_ja','false'),
  (100,'same','後ろの空白 rtrim','rtrim(''a '','' '')=rtrim(''A'','' '') collate ci_ja','true'),
  (101,'same','後ろの空白 bpchar','''a ''::bpchar=''A''::bpchar collate ci_ja','true'),
  (102,'same','アクセントは区別する','''e''=''é'' collate ci_ja','false'),
  (103,'same','アクセントを区別しない(_AI)','''e''=''É'' collate ai_ja','true'),
  (104,'same','大小を区別し、かなと幅は区別しない(_CS_AS)','concat(''a''=''A'' collate cs_ja,''ア''=''ｱ'' collate cs_ja,''ア''=''あ'' collate cs_ja)','ftt'),
  (105,'same','ToUpper ß と ı','ascii(upper(''ß'' collate "pg_c_utf8"))||'' ''||ascii(upper(''ı'' collate "pg_c_utf8"))','223 73'),
  (106,'pg','ICU の upper は ß を SS にする','upper(''ß'' collate ci_ja)','SS'),
  (107,'same','cast で切り捨てる','''abcd''::varchar(2)','ab'),
  (108,'same','小数→文字','3::numeric(9,2)::text','3.00'),
  (109,'same','AddMonths 月末','(''2026-01-31''::date+make_interval(months=>1))::date','2026-02-28'),
  (110,'pg','9999-12-31 の翌日 SQL Server と C#=エラー','''9999-12-31''::date+1','10000-01-01'),
  (111,'pg','秒を int にすると丸まる SQL Server と C#=23','extract(second from timestamp ''2026-01-01 00:00:23.7'')::int','24'),
  (112,'same','Second','trunc(extract(second from timestamp ''2026-01-01 00:00:23.7''))::int','23'),
  (113,'same','Millisecond','(trunc(extract(milliseconds from timestamp ''2026-01-01 00:00:23.7''))::int%1000)','700'),
  (114,'same','Year','extract(year from timestamp ''2026-01-31'')::int','2026'),
  (115,'same','datetime2(3) の丸め','to_char(''2026-01-01 00:00:00.9995''::timestamp(3),''YYYY-MM-DD HH24:MI:SS.MS'')','2026-01-01 00:00:01.000'),
  (116,'pg','7桁目が落ちる','''2026-01-01 00:00:00.1234567''::timestamp','2026-01-01 00:00:00.123457'),
  (117,'same','datetime の 1/300 秒','(select string_agg(to_char(date_trunc(''day'',v)+make_interval(secs=>round(round(extract(epoch from v::time)*300)/300,3)::float8),''YYYY-MM-DD HH24:MI:SS.MS''),''|'' order by v) from (values(timestamp ''2026-01-01 00:00:00.001''),(''2026-01-01 00:00:00.002''),(''2026-01-01 00:00:00.005''),(''2026-01-01 00:00:00.008'')) t(v))','2026-01-01 00:00:00.000|2026-01-01 00:00:00.003|2026-01-01 00:00:00.007|2026-01-01 00:00:00.007'),
  (118,'same','DATEDIFF(month)','(select ((extract(year from b)-extract(year from a))*12+extract(month from b)-extract(month from a))::int from (select date ''2026-01-31'' a,date ''2026-02-01'' b) t)','1'),
  (119,'same','DATEDIFF(day)','timestamp ''2026-01-02 00:00''::date-timestamp ''2026-01-01 23:59''::date','1'),
  (120,'same','datetimeoffset の等しさ','''2026-01-01T00:00:00+09:00''::timestamptz=''2025-12-31T15:00:00+00:00''::timestamptz','true'),
  (121,'pg','datetimeoffset の時 SQL Server と C#=0(元の時差は残らない)','extract(hour from ''2026-01-01T00:00:00+09:00''::timestamptz at time zone ''UTC'')::int','15'),
  (122,'same','GETDATE は1文で1回','(select count(distinct g) from (select (select clock_timestamp()) g from generate_series(1,1000)) t)','1'),
  (123,'pg','clock_timestamp() は行ごとに進む','(select count(distinct g)>1 from (select clock_timestamp() g from generate_series(1,100000)) t)','true'),
  (124,'same','RAND は1文で1回','(select count(distinct g) from (select (select random()) g from generate_series(1,1000)) t)','1'),
  (125,'same','NEWID は行ごと','(select count(distinct g) from (select uuidv4() g from generate_series(1,1000)) t)','1000'),
  (126,'same','GUID の並び C# と同じ','(select string_agg(n,'','' order by g) from (values(''a'',''01000000-0000-0000-0000-000000000000''::uuid),(''b'',''00000001-0000-0000-0000-000000000000''),(''c'',''00000000-0100-0000-0000-000000000000''),(''d'',''00000000-0001-0000-0000-000000000000''),(''e'',''00000000-0000-0100-0000-000000000000''),(''f'',''00000000-0000-0001-0000-000000000000''),(''g'',''00000000-0000-0000-0100-000000000000''),(''h'',''00000000-0000-0000-0001-000000000000''),(''i'',''00000000-0000-0000-0000-010000000000''),(''j'',''00000000-0000-0000-0000-000000000001'')) t(n,g))','j,i,h,g,f,e,d,c,b,a'),
  (127,'same','GUID の並び SQL Server と同じ','(select string_agg(n,'','' order by (right(s,12)||substr(s,20,4)||substr(s,17,2)||substr(s,15,2)||substr(s,12,2)||substr(s,10,2)||substr(s,7,2)||substr(s,5,2)||substr(s,3,2)||substr(s,1,2)) collate "C") from (select n,g::text s from (values(''a'',''01000000-0000-0000-0000-000000000000''::uuid),(''b'',''00000001-0000-0000-0000-000000000000''),(''c'',''00000000-0100-0000-0000-000000000000''),(''d'',''00000000-0001-0000-0000-000000000000''),(''e'',''00000000-0000-0100-0000-000000000000''),(''f'',''00000000-0000-0001-0000-000000000000''),(''g'',''00000000-0000-0000-0100-000000000000''),(''h'',''00000000-0000-0000-0001-000000000000''),(''i'',''00000000-0000-0000-0000-010000000000''),(''j'',''00000000-0000-0000-0000-000000000001'')) t(n,g)) u)','a,b,c,d,e,f,h,g,j,i'),
  (128,'pg','max(uuid) は無い','(select max(g) from (values(uuidv4())) t(g))','ERR 42883'),
  (129,'pg','max(boolean) は無い','(select max(g) from (values(true)) t(g))','ERR 42883'),
  (130,'same','&& の順番を守る形','(select count(*) from (values(0),(1)) t(v) where case when v<>0 then 1/v=1 else false end)','1');
DO $do$
DECLARE c record; v text;
BEGIN
  FOR c IN SELECT * FROM cases ORDER BY n LOOP
    BEGIN EXECUTE 'SELECT ('||c.expr||')::text' INTO v;
    EXCEPTION WHEN OTHERS THEN v:='ERR '||SQLSTATE; END;
    CALL note(c.kind,c.item,c.expected,v);
  END LOOP;
END $do$;

-- 2. 文 ---------------------------------------------------------------
CREATE TABLE u_null(v int,UNIQUE NULLS NOT DISTINCT(v));
CREATE TABLE k_ci(v varchar(20) COLLATE ci_ja PRIMARY KEY);
CREATE TABLE k_child(v varchar(20) COLLATE ci_ja REFERENCES k_ci(v));
CREATE TABLE k_trim(v varchar(20) COLLATE ci_ja);
CREATE UNIQUE INDEX ON k_trim(rtrim(v,' '));
CREATE TABLE v3(v varchar(3));
CREATE FUNCTION f_mod(p varchar(3),d numeric(9,2)) RETURNS text LANGUAGE plpgsql AS $f$ BEGIN RETURN p||' '||d; END $f$;
CREATE TABLE stmts(n int,kind text,item text,stmt text,expected text);
INSERT INTO stmts VALUES
  (1,'same','UNIQUE の NULL は1つまで(準備)','insert into u_null values(null)','OK'),
  (2,'same','UNIQUE の NULL は1つまで','insert into u_null values(null)','ERR 23505'),
  (3,'same','キーの大小を区別しない(準備)','insert into k_ci values(''a'')','OK'),
  (4,'same','キーの大小を区別しない','insert into k_ci values(''A'')','ERR 23505'),
  (5,'pg','キーの後ろの空白 SQL Server=重複エラー','insert into k_ci values(''a '')','OK'),
  (6,'same','rtrim の一意索引(準備)','insert into k_trim values(''a'')','OK'),
  (7,'same','rtrim の一意索引','insert into k_trim values(''A '')','ERR 23505'),
  (8,'same','外部キー(同じ照合順序)大小違い','insert into k_child values(''A'')','OK'),
  (9,'same','余りが空白だけなら切って入る','insert into v3 values(''abc   '')','OK'),
  (10,'same','長すぎる文字','insert into v3 values(''abcd'')','ERR 22001'),
  (11,'pg','手続きの RETURN 値は書けない SQL Server=書ける','create procedure p_ret() language plpgsql as ''begin return 3; end''','ERR 42804'),
  (12,'pg','引数の桁の指定は無視される SQL Server=[abc] 1.01','do $x$ begin if f_mod(''abcdef'',1.005)<>''abcdef 1.005'' then raise exception ''%'',f_mod(''abcdef'',1.005); end if; end $x$','OK'),
  (13,'pg','変数へ長い文字を入れるとエラー SQL Server=切り捨て','do $x$ declare s varchar(3); begin s:=''abcdef''; end $x$','ERR 22001'),
  (14,'same','変数へ入れる前に型をそろえる','do $x$ declare s varchar(3); begin s:=''abcdef''::varchar(3); assert s=''abc''; end $x$','OK'),
  (15,'pg','OUT 引数と RETURNS TABLE は一緒に書けない','create function f_bad(out a int) returns table(b int) language sql as ''select 1,2''','ERR 42601');
DO $do$
DECLARE c record; v text;
BEGIN
  FOR c IN SELECT * FROM stmts ORDER BY n LOOP
    BEGIN EXECUTE c.stmt; v:='OK';
    EXCEPTION WHEN OTHERS THEN v:='ERR '||SQLSTATE; END;
    CALL note(c.kind,c.item,c.expected,v);
  END LOOP;
END $do$;

-- 3. 文字の比較(41語の全部の組) -------------------------------------
CREATE TABLE words(n int,s text);
INSERT INTO words VALUES (1,convert_from('\x61','UTF8')),(2,convert_from('\x41','UTF8')),(3,convert_from('\x62','UTF8')),(4,convert_from('\x42','UTF8')),(5,convert_from('\x6120','UTF8')),(6,convert_from('\xC3A1','UTF8')),(7,convert_from('\x6162','UTF8')),(8,convert_from('\x612D62','UTF8')),(9,convert_from('\x612062','UTF8')),(10,convert_from('\x615F62','UTF8')),(11,convert_from('\x636F2D6F70','UTF8')),(12,convert_from('\x636F6F70','UTF8')),(13,convert_from('\x7373','UTF8')),(14,convert_from('\xC39F','UTF8')),(15,convert_from('\x6165','UTF8')),(16,convert_from('\xC3A6','UTF8')),(17,convert_from('\xE382A2','UTF8')),(18,convert_from('\xE38182','UTF8')),(19,convert_from('\xEFBDB1','UTF8')),(20,convert_from('\xEFBD81','UTF8')),(21,convert_from('\xE38182E38182','UTF8')),(22,convert_from('\xE38182E383BC','UTF8')),(23,convert_from('\xE381B0','UTF8')),(24,convert_from('\xE381AF','UTF8')),(25,convert_from('\x31','UTF8')),(26,convert_from('\x32','UTF8')),(27,convert_from('\x3130','UTF8')),(28,convert_from('\x7E','UTF8')),(29,convert_from('\x2D','UTF8')),(30,convert_from('\x5F','UTF8')),(31,convert_from('\x69','UTF8')),(32,convert_from('\x49','UTF8')),(33,convert_from('\xC4B1','UTF8')),(34,convert_from('\x7A','UTF8')),(35,convert_from('\x5A','UTF8')),(36,convert_from('\xC3A9','UTF8')),(37,convert_from('\x65','UTF8')),(38,convert_from('\xC3A9','UTF8')),(39,convert_from('\x65CC81','UTF8')),(40,convert_from('\xF09F9880','UTF8')),(41,convert_from('\x','UTF8'));
CREATE TABLE expected_cmp(coll text,signs text);
INSERT INTO expected_cmp VALUES('ci_ja','=<<=<<<<<<<<<<<<<<=<<<<>>>>>><<<<<<<<<>><<=<<<<<<<<<<<<<<=<<<<>>>>>><<<<<<<<<>>=>>>>>><<<<>><<<><<<<>>>>>><<<<<<<<<>>>>>>>><<<<>><<<><<<<>>>>>><<<<<<<<<>><<<<<<<<<<<<<<=<<<<>>>>>><<<<<<<<<>><<<<<<<<<<<<<><<<<>>>>>><<<<<<<<<>>>>><<<<<<<<<><<<<>>>>>><<<<<<<<<>>>><<<<<<<<<><<<<>>>>>><<<<<<<<<>><<<<<<<<<<><<<<>>>>>><<<<<<<<<>><<<<<<<<<><<<<>>>>>><<<<<<<<<>><<<>><<<><<<<>>>>>><<<<<<<<<>><<>><<<><<<<>>>>>><<<<<<<<<>><>><<<><<<<>>>>>>>>><<>>>>>>>><<<><<<<>>>>>>>>><<>>>>>><<<<><<<<>>>>>><<<<<<<<<>><<<><<<<>>>>>><<<<<<<<<>>==><<<<>>>>>>>>>>>>>>>>>=><<<<>>>>>>>>>>>>>>>>>><<<<>>>>>>>>>>>>>>>>><<<<>>>>>><<<<<<<<<>>=<<>>>>>>>>>>>>>>>>><<>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>><<>>><<<<<<<<<>>>>>><<<<<<<<<>>>>><<<<<<<<<>>>><<<<<<<<<<>><<<<<<<<<<><<<<<<<<<<>=<<<>>>>>><<<>>>>>><<>>>>>>=>>>>>>>>>>>>>==>><<>>=>>>>>'),('ci_en','=<<=<<<<<<<<<<<<<<=<<<<>>>>>><<<<<<<<<>><<=<<<<<<<<<<<<<<=<<<<>>>>>><<<<<<<<<>>=>>>>>><<<<>><<<><<<<>>>>>><<<<<<<<<>>>>>>>><<<<>><<<><<<<>>>>>><<<<<<<<<>><<<<<<<<<<<<<<=<<<<>>>>>><<<<<<<<<>><<<<<<<<<<<<<><<<<>>>>>><<<<<<<<<>>>>><<<<<<<<<><<<<>>>>>><<<<<<<<<>>>><<<<<<<<<><<<<>>>>>><<<<<<<<<>><<<<<<<<<<><<<<>>>>>><<<<<<<<<>><<<<<<<<<><<<<>>>>>><<<<<<<<<>><<<>><<<><<<<>>>>>><<<<<<<<<>><<>><<<><<<<>>>>>><<<<<<<<<>><>><<<><<<<>>>>>>>>><<>>>>>>>><<<><<<<>>>>>>>>><<>>>>>><<<<><<<<>>>>>><<<<<<<<<>><<<><<<<>>>>>><<<<<<<<<>>==><<<<>>>>>>>>>>>>>>>>>=><<<<>>>>>>>>>>>>>>>>>><<<<>>>>>>>>>>>>>>>>><<<<>>>>>><<<<<<<<<>>><<>>>>>>>>>>>>>>>>><<>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>>><<>>><<<<<<<<<>>>>>><<<<<<<<<>>>>><<<<<<<<<>>>><<<<<<<<<<>><<<<<<<<<<><<<<<<<<<<>=<<<>>>>>><<<>>>>>><<>>>>>>=>>>>>>>>>>>>>==>><<>>=>>>>>');
CREATE TABLE cmp AS
SELECT row_number() OVER(ORDER BY a.n,b.n) p,a.s x,b.s y,
  CASE WHEN rtrim(a.s,' ')=rtrim(b.s,' ') COLLATE ci_ja THEN '=' WHEN rtrim(a.s,' ')<rtrim(b.s,' ') COLLATE ci_ja THEN '<' ELSE '>' END ci_ja,
  CASE WHEN rtrim(a.s,' ')=rtrim(b.s,' ') COLLATE ci_en THEN '=' WHEN rtrim(a.s,' ')<rtrim(b.s,' ') COLLATE ci_en THEN '<' ELSE '>' END ci_en
FROM words a JOIN words b ON a.n<b.n;
CREATE VIEW cmp_diff AS
SELECT e.coll,c.x,c.y,substr(e.signs,c.p::int,1) net,CASE e.coll WHEN 'ci_ja' THEN c.ci_ja ELSE c.ci_en END pg FROM cmp c CROSS JOIN expected_cmp e;
INSERT INTO results(kind,item,expected,actual)
SELECT 'same','文字の比較 '||coll||' が .NET の string.Compare と違う組の数','0',count(*) FILTER(WHERE net<>pg)::text FROM cmp_diff GROUP BY coll ORDER BY coll;

-- 4. 代入・行数・出力 ---------------------------------------------------
DO $do$
DECLARE x int:=7; r record; c int; found_after boolean;
BEGIN
  SELECT v INTO x FROM (VALUES(1)) t(v) WHERE false;
  CALL note('pg','SELECT INTO 0行 SQL Server=7 のまま','(null)',coalesce(x::text,'(null)'));
  x:=7; FOR r IN SELECT v FROM (VALUES(1)) t(v) WHERE false LOOP x:=r.v; END LOOP;
  CALL note('same','FOR で代入 0行','7',x::text);
  SELECT v INTO x FROM (VALUES(1),(2),(3)) t(v) ORDER BY v; GET DIAGNOSTICS c=ROW_COUNT;
  CALL note('pg','SELECT INTO 3行 SQL Server=値3・行数3','1 1',x||' '||c);
  x:=7; c:=0; FOR r IN SELECT v FROM (VALUES(1),(2),(3)) t(v) ORDER BY v LOOP x:=r.v; c:=c+1; END LOOP; found_after:=FOUND;
  CALL note('same','FOR で代入 3行','3 3 true',x||' '||c||' '||found_after);
  UPDATE v3 SET v=v; GET DIAGNOSTICS c=ROW_COUNT;
  CALL note('same','同じ値で更新した行も数える','1',c::text);
  BEGIN x:=(SELECT v FROM (VALUES(1),(2)) t(v)); EXCEPTION WHEN OTHERS THEN CALL note('same','副問い合わせが2行','21000',SQLSTATE); END;
END $do$;
DO $do$
DECLARE d text;
BEGIN
  BEGIN RAISE EXCEPTION USING ERRCODE='51000',MESSAGE='m',DETAIL='5';
  EXCEPTION WHEN OTHERS THEN GET STACKED DIAGNOSTICS d=PG_EXCEPTION_DETAIL; CALL note('pg','THROW 51000 を SQLSTATE に入れる','51000 m 5',SQLSTATE||' '||SQLERRM||' '||d); END;
  BEGIN RAISE EXCEPTION USING ERRCODE='100000',MESSAGE='m';
  EXCEPTION WHEN OTHERS THEN CALL note('pg','6桁のエラー番号は SQLSTATE に入らない','42704',SQLSTATE); END;
END $do$;
CREATE PROCEDURE p_out(INOUT b int,OUT c text) LANGUAGE plpgsql AS $p$ BEGIN b:=b*2; c:='x'; RETURN; END $p$;
CALL p_out(2,NULL) \gset out_
CALL note('pg','CALL は OUT と INOUT を1行で返す','4 x',:'out_b'||' '||:'out_c');
CREATE FUNCTION f_rows() RETURNS TABLE(v int) LANGUAGE plpgsql AS $f$ BEGIN RETURN QUERY SELECT i FROM generate_series(1,20000) i ORDER BY i DESC; END $f$;
INSERT INTO results(kind,item,expected,actual) SELECT 'pg','RETURN QUERY の並びが保たれる(文書の約束は無い)','true',bool_and(o+v=20001)::text FROM f_rows() WITH ORDINALITY t(v,o);
CREATE PROCEDURE p_clock() LANGUAGE plpgsql AS $p$
DECLARE a timestamptz:=now(); s timestamptz:=statement_timestamp(); c timestamptz:=clock_timestamp();
BEGIN PERFORM pg_sleep(0.05);
  CALL note('pg','手続きの中で時刻が進むか now/statement/clock SQL Server の GETDATE=進む','false false true',(now()>a)||' '||(statement_timestamp()>s)||' '||(clock_timestamp()>c)); END $p$;
CALL p_clock();

-- 5. 取引とエラー -------------------------------------------------------
CREATE TABLE log_t(id int PRIMARY KEY);
CREATE FUNCTION kept() RETURNS text LANGUAGE sql AS $f$ SELECT coalesce(string_agg(id::text,',' ORDER BY id),'') FROM seamless_check.log_t $f$;
CREATE PROCEDURE p_try() LANGUAGE plpgsql AS $p$
BEGIN
  BEGIN INSERT INTO log_t VALUES(1); INSERT INTO log_t VALUES(1); EXCEPTION WHEN OTHERS THEN INSERT INTO log_t VALUES(9); END;
END $p$;
CALL p_try();
CALL note('pg','EXCEPTION は前の書き込みも消す SQL Server=1,9','9',kept()); TRUNCATE log_t;
CREATE PROCEDURE p_try_split() LANGUAGE plpgsql AS $p$
DECLARE failed boolean:=false;
BEGIN
  BEGIN INSERT INTO log_t VALUES(1); EXCEPTION WHEN OTHERS THEN failed:=true; END;
  IF NOT failed THEN BEGIN INSERT INTO log_t VALUES(1); EXCEPTION WHEN OTHERS THEN failed:=true; END; END IF;
  IF failed THEN INSERT INTO log_t VALUES(9); END IF;
END $p$;
CALL p_try_split();
CALL note('same','文ごとに分けた EXCEPTION','1,9',kept()); TRUNCATE log_t;
CREATE PROCEDURE p_plain() LANGUAGE plpgsql AS $p$ BEGIN INSERT INTO log_t VALUES(1); INSERT INTO log_t VALUES(1); END $p$;
CALL p_plain();
CALL note('pg','取引なしの手続きが途中で失敗 SQL Server=1 が残る','',kept()); TRUNCATE log_t;
CREATE PROCEDURE p_commit() LANGUAGE plpgsql AS $p$ BEGIN INSERT INTO log_t VALUES(1); COMMIT; INSERT INTO log_t VALUES(1); END $p$;
CALL p_commit();
CALL note('same','文の後に COMMIT を置いた手続きが途中で失敗','1',kept()); TRUNCATE log_t;
CREATE PROCEDURE p_commit_only() LANGUAGE plpgsql AS $p$ BEGIN COMMIT; END $p$;
BEGIN;
CALL p_commit_only();
\set st :SQLSTATE
ROLLBACK;
CALL note('pg','取引の中で呼んだ手続きは COMMIT できない','2D000',:'st');
CREATE PROCEDURE p_commit_try() LANGUAGE plpgsql AS $p$ BEGIN BEGIN COMMIT; EXCEPTION WHEN division_by_zero THEN NULL; END; END $p$;
CALL p_commit_try();
\set st :SQLSTATE
CALL note('pg','EXCEPTION のある区間では COMMIT できない','2D000',:'st');
CREATE PROCEDURE p_commit_def() LANGUAGE plpgsql SECURITY DEFINER AS $p$ BEGIN COMMIT; END $p$;
CALL p_commit_def();
\set st :SQLSTATE
CALL note('pg','SECURITY DEFINER の手続きは COMMIT できない','2D000',:'st');
CREATE PROCEDURE p_commit_set() LANGUAGE plpgsql SET search_path=seamless_check AS $p$ BEGIN COMMIT; END $p$;
CALL p_commit_set();
\set st :SQLSTATE
CALL note('pg','SET 付きの手続きは COMMIT できない','2D000',:'st');
BEGIN;
SELECT 1/0;
SELECT 1;
\set st :SQLSTATE
ROLLBACK;
CALL note('pg','取引の中でエラーが起きた後の文','25P02',:'st');

-- 6. 結果 ---------------------------------------------------------------
SELECT version(),icu_unicode_version(),(SELECT collversion FROM pg_collation WHERE oid='seamless_check.ci_ja'::regcollation) AS icu_collation;
\qecho '== 期待と違ったもの(0行なら全部期待どおり) =='
SELECT n,kind,item,expected,actual FROM results WHERE actual IS DISTINCT FROM expected ORDER BY kind DESC,n;
\qecho '== .NET と違った文字の組 =='
SELECT * FROM cmp_diff WHERE net<>pg;
\qecho '== 全部 =='
SELECT n,kind,actual IS NOT DISTINCT FROM expected AS ok,item,expected,actual FROM results ORDER BY n;
SELECT kind,count(*),count(*) FILTER(WHERE actual IS NOT DISTINCT FROM expected) AS ok FROM results GROUP BY kind;
\if :keep
\else
  DROP SCHEMA seamless_check CASCADE;
\endif
