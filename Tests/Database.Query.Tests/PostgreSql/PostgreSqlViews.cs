using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Seamless.Database;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;

namespace Database.Verification.Tests;

/// <summary>実物の PostgreSQL のビューと、C# へ変換したビューの答えを比べる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlViews{
    internal const string Tables="""
        CREATE SCHEMA app;CREATE SCHEMA "Other";
        CREATE TABLE app.customers(id integer PRIMARY KEY,name varchar(20),kind character(3),active boolean,joined date,score double precision,rate real,big bigint,small smallint,note text,key uuid);
        INSERT INTO app.customers VALUES
            (1,'山田 太郎','a',true,'2024-02-29',1.5,0.1,9000000000,7,'  両端の空白  ','00112233-4455-6677-8899-aabbccddeeff'),
            (2,'😀絵文字😀x','ab ',false,'2023-12-31',-2.5,0.2,-9000000000,-7,'a,b,,c','ffffffff-ffff-ffff-ffff-ffffffffffff'),
            (3,'Abc','abc',NULL,'2020-12-28',0.5,0.3,1,3,'50%_[x]\y',NULL),
            (4,NULL,NULL,true,NULL,NULL,NULL,NULL,NULL,NULL,NULL),
            (5,'','',false,'0001-01-01',3.5,1.5,0,0,'',NULL),
            (6,'abc ','b',true,'9999-12-31',1e300,1e30,5,1,'xyxyz',NULL);
        CREATE TABLE app.orders(id integer PRIMARY KEY,customer_id integer,day date,at timestamp,moment timestamptz,clock time,qty integer NOT NULL,price numeric(10,2),tax numeric(5,4),wide numeric(28,10));
        INSERT INTO app.orders VALUES
            (10,1,'2024-01-31','2024-01-31 23:59:59.999999','2024-01-31 23:59:59+09','12:00:00',3,19.99,0.1000,123456789012345678.0123456789),
            (11,1,'2024-12-30','2024-12-30 00:00:00','2024-12-30 00:00:00+00','23:59:59.999999',7,0.05,0.0800,-1),
            (12,2,'2021-01-03','2021-01-03 05:06:07.5','2021-01-03 05:06:07.5+00','00:00:00',0,100.00,NULL,0.0000000001),
            (13,2,NULL,NULL,NULL,NULL,-7,-19.99,0.1000,NULL),
            (14,99,'2024-01-31','2024-01-31 23:59:59.999999',NULL,NULL,2,NULL,0.0001,3),
            (15,NULL,'1999-12-31','1999-12-31 12:34:56.789012',NULL,NULL,2,19.99,0.1000,99999999999999999.5);
        CREATE TABLE "Other"."Mixed ""Case"(id integer PRIMARY KEY,"Value" integer,"ふりがな" text);
        INSERT INTO "Other"."Mixed ""Case" VALUES(1,5,'あ'),(2,5,'い'),(3,NULL,'あ');
        """;
    // 名前ごとのビューの中身。実物に作り、pg_get_viewdef が返す形を変換する。
    internal static readonly (string Name,string Query)[] translated=[
        ("plain","SELECT id,name,kind,active,joined,score,rate,big,small,note,key FROM app.customers"),
        ("order_kinds","SELECT * FROM app.orders"),
        ("integers","SELECT id,qty/2 AS half,qty%3 AS rest,qty%id AS free_rest,-qty AS minus,small+small AS s,big/7 AS b,big%7 AS br,small*big AS sb,abs(qty) AS a FROM app.orders o JOIN app.customers c USING(id) UNION ALL SELECT o.id,qty/2,qty%3,qty%o.id,-qty,NULL::smallint,big/7,big%7,small*big,abs(qty) FROM app.orders o LEFT JOIN app.customers c ON c.id=o.customer_id"),
        ("numerics","SELECT id,price*qty AS total,price+tax AS plus,price-1 AS less,price*tax AS taxed,round(price*tax,2) AS cut,round(price,-1) AS tens,round(price) AS whole,trunc(price,1) AS t,ceil(price) AS up,floor(price) AS down,abs(price) AS a,sign(price) AS s,-price AS n,price%7 AS m,wide+1 AS w FROM app.orders"),
        ("quotients","SELECT id,price/3 AS third,1/price AS inverse,qty/3.0 AS q,price/NULLIF(qty,0) AS each,(price*100)/7 AS p,wide/3 AS w,tax/price AS tiny,round(price/3,2)/7 AS again,qty::numeric/7000000 AS small FROM app.orders"),
        ("floats","SELECT id,score+1 AS a,score*rate AS b,rate+rate AS c,score/3 AS d,round(score) AS r,trunc(score) AS t,floor(score) AS f,ceil(score) AS u,abs(score) AS ab,-score AS n,big::double precision AS bd,rate::double precision AS rd,score>rate AS g FROM app.customers WHERE id<6"),
        ("casts","SELECT id,price::integer AS i,price::numeric(6,1) AS n1,price::double precision AS d,qty::text AS qt,price::text AS pt,(qty>0)::text AS bt,qty::bigint AS big,qty::boolean AS flag,(price>0)::integer AS one,at::date AS at_day,day::timestamp AS day_at,(price*tax)::text AS longer FROM app.orders"),
        ("float_casts","SELECT id,score::integer AS i,score::smallint AS s,score::bigint AS b,(score+0.5)::integer AS half FROM app.customers WHERE id<6"),
        ("texts","SELECT id,name||'さん' AS a,name||note AS b,length(name) AS l,length(kind) AS kl,substring(name,2,3) AS s1,substr(name,0,3) AS s0,substring(name FROM 3) AS s3,left(name,2) AS l2,left(name,-2) AS lm,right(name,2) AS r2,right(name,-2) AS rm,trim(note) AS t,ltrim(note) AS lt,rtrim(note) AS rt,trim(both 'xyz' from note) AS tx,replace(note,'xy','!') AS rp,strpos(name,'字') AS p,position('x' in note) AS q FROM app.customers"),
        ("more_texts","SELECT id,lpad(name,5,'*-') AS lp,rpad(name,7) AS rp,repeat(note,2) AS re,reverse(name) AS rv,split_part(note,',',2) AS sp,split_part(note,',',-1) AS sl,concat(name,'-',id,'-',kind) AS c,concat_ws('/',name,note,id) AS cw,octet_length(name) AS o,starts_with(name,'山') AS st,name::varchar(3) AS v3,kind::text AS kt,kind||'|' AS kp FROM app.customers"),
        ("likes","SELECT id,note LIKE '%x%' AS a,note LIKE 'a,%' AS b,note LIKE '%\\_%' AS c,note LIKE '_0%' AS d,note NOT LIKE '%[x]%' AS e,name LIKE '%' AS f,name LIKE '_絵文字_x' AS g,note LIKE name AS h,note LIKE '%\\\\y' AS i,name LIKE 'Abc' AS j FROM app.customers"),
        ("comparisons","SELECT id,name='Abc' AS a,name<>'Abc' AS b,kind='a' AS c,kind=name AS d,name COLLATE \"C\"<'a' AS e,joined>'2020-12-31' AS f,active AS g,NOT active AS h,active IS TRUE AS i,active IS NOT TRUE AS j,active IS FALSE AS k,active IS UNKNOWN AS l,name IS DISTINCT FROM note AS m,NOT(big IS DISTINCT FROM 1) AS n,id IN(1,3,NULL) AS o,id NOT IN(1,3) AS p,name IN('Abc','') AS q,small BETWEEN 0 AND 5 AS r,key='00112233-4455-6677-8899-AABBCCDDEEFF' AS s FROM app.customers"),
        ("logic","SELECT id FROM app.customers WHERE (active OR score>0) AND NOT(name='Abc' AND small>5) AND (note IS NOT NULL OR id=4)"),
        ("cases","SELECT id,CASE WHEN qty>5 THEN 'many' WHEN qty>0 THEN 'some' END AS a,CASE qty WHEN 3 THEN 1 WHEN 7 THEN 2.5 ELSE 0 END AS b,COALESCE(price,tax,0) AS c,NULLIF(qty,2) AS d,GREATEST(qty,3,id) AS e,LEAST(price,tax) AS f,COALESCE(day,at::date) AS g,CASE WHEN price>0 THEN price ELSE qty END AS h FROM app.orders"),
        ("dates","SELECT id,day+1 AS a,day-30 AS b,day-date '2024-01-01' AS c,extract(year FROM day) AS y,extract(month FROM at) AS m,extract(dow FROM day) AS w,extract(isodow FROM day) AS iw,extract(doy FROM day) AS dy,extract(week FROM day) AS wk,extract(isoyear FROM day) AS iy,extract(quarter FROM day) AS q,extract(second FROM at) AS s,extract(hour FROM at) AS h,date_part('minute',at) AS mi,date_trunc('month',at) AS tm,date_trunc('week',at) AS tw,date_trunc('hour',at) AS th,date_trunc('quarter',at) AS tq FROM app.orders"),
        ("moments","SELECT id,moment,clock FROM app.orders WHERE moment>'2021-06-01 00:00:00+09' OR clock='00:00:00' OR at>=day"),
        ("inner_join","SELECT o.id,c.name FROM app.orders o JOIN app.customers c ON c.id=o.customer_id AND o.qty>0"),
        ("left_join","SELECT o.id,c.name,c.active IS NULL AS missing,c.score FROM app.orders o LEFT JOIN app.customers c ON c.id=o.customer_id AND c.active"),
        ("right_join","SELECT o.id,c.id AS customer,o.price*2 AS twice FROM app.orders o RIGHT JOIN app.customers c ON c.id=o.customer_id"),
        ("cross_join","SELECT a.id,b.id AS other FROM app.customers a,app.customers b WHERE a.id<b.id AND b.small IS NOT NULL"),
        ("triple_join","SELECT o.id,c.name,m.\"Value\" FROM app.orders o LEFT JOIN app.customers c ON c.id=o.customer_id LEFT JOIN \"Other\".\"Mixed \"\"Case\" m ON m.id=c.id"),
        ("value_rows","SELECT v.a,v.b,v.c FROM (VALUES(1,'x',1.5),(2,NULL,2),(NULL,'z',NULL)) v(a,b,c)"),
        ("value_top","VALUES(3,'c'),(1,'a'),(2,'b'),(NULL,'d') ORDER BY 1 LIMIT 3"),
        ("value_join","SELECT o.id,v.label FROM app.orders o JOIN (VALUES(1,'一'),(2,'二')) v(id,label) ON v.id=o.customer_id"),
        ("union_top","SELECT id,name FROM app.customers UNION ALL SELECT id,note FROM app.customers ORDER BY id DESC NULLS LAST LIMIT 4"),
        ("union_top_name","(SELECT id AS n FROM app.customers UNION SELECT customer_id FROM app.orders) ORDER BY n NULLS FIRST LIMIT 3"),
        ("full_join","SELECT o.id,o.price,c.id AS customer,c.name,o.qty*2 AS twice FROM app.orders o FULL JOIN app.customers c ON c.id=o.customer_id"),
        ("full_using","SELECT id,o.qty,c.name,o.id AS a,c.id AS b FROM app.orders o FULL JOIN (SELECT id+9 AS id,name FROM app.customers) c USING(id) WHERE o.qty IS NULL OR o.qty>0"),
        ("full_wide","SELECT c.id,c.key,m.\"ふりがな\" AS f,x.v FROM app.customers c FULL JOIN \"Other\".\"Mixed \"\"Case\" m ON m.\"Value\"=c.id AND c.small>=0 FULL JOIN (VALUES(5,'five'),(77,'many')) x(n,v) ON x.n=m.\"Value\""),
        ("full_groups","SELECT COALESCE(o.customer_id,c.id) AS k,count(o.id) AS n,count(c.id) AS m FROM app.orders o FULL JOIN app.customers c ON c.id=o.customer_id GROUP BY COALESCE(o.customer_id,c.id)"),
        ("natural_join","SELECT * FROM (SELECT id,name FROM app.customers) a NATURAL JOIN (SELECT id,qty FROM app.orders) b NATURAL LEFT JOIN (SELECT id,small FROM app.customers) c"),
        ("natural_match","SELECT * FROM (SELECT id,name FROM app.customers) a NATURAL LEFT JOIN (SELECT id::bigint AS id,small FROM app.customers WHERE small>0) b"),
        ("join_alias","SELECT j.id,j.k,j.d,j.qty,j.name FROM (app.orders o JOIN (SELECT id+9 AS id,name FROM app.customers) c USING(id)) j(id,k,d)"),
        ("lateral_plain","SELECT c.id,x.id AS o FROM app.customers c CROSS JOIN LATERAL (SELECT o.id FROM app.orders o WHERE o.customer_id=c.id) x"),
        ("lateral_left","SELECT c.id,x.o,x.q FROM app.customers c LEFT JOIN LATERAL (SELECT o.id AS o,o.qty AS q FROM app.orders o WHERE o.customer_id=c.id AND o.qty>0) x ON x.q<100"),
        ("lateral_values","SELECT o.id,v.k,v.v FROM app.orders o CROSS JOIN LATERAL (VALUES('price',o.price),('tax',o.tax),('none',NULL)) v(k,v) WHERE v.v IS NOT NULL"),
        ("lateral_count","SELECT c.id,x.n,x.total FROM app.customers c,LATERAL (SELECT count(*) AS n,sum(o.qty) AS total FROM app.orders o WHERE o.customer_id=c.id) x"),
        ("lateral_first","SELECT c.id,x.id AS o,x.price FROM app.customers c LEFT JOIN LATERAL (SELECT o.id,o.price FROM app.orders o WHERE o.customer_id=c.id ORDER BY o.price DESC,o.id LIMIT 1) x ON true"),
        ("lateral_exists","SELECT c.id,x.id AS o FROM app.customers c JOIN LATERAL (SELECT o.id FROM app.orders o WHERE o.customer_id=c.id ORDER BY o.day NULLS FIRST,o.id DESC LIMIT 1) x ON true"),
        ("lateral_steps","SELECT o.id,b.half,d.rest FROM app.orders o,LATERAL (SELECT o.qty/2 AS half) b,LATERAL (SELECT o.qty-b.half*2 AS rest) d WHERE d.rest<>0"),
        ("lateral_free","SELECT c.id,x.n FROM app.customers c,LATERAL (SELECT count(*) AS n FROM app.orders) x"),
        ("rollup","SELECT customer_id,qty,count(*) AS n,sum(price) AS total,GROUPING(customer_id,qty) AS g FROM app.orders GROUP BY ROLLUP(customer_id,qty)"),
        ("cube","SELECT customer_id,qty>0 AS plus,count(*) AS n,GROUPING(customer_id) AS a,GROUPING(qty>0) AS b FROM app.orders GROUP BY CUBE(customer_id,(qty>0)) HAVING count(*)>1 OR GROUPING(customer_id)=1"),
        ("grouping_sets","SELECT customer_id,day,qty,max(price) AS top FROM app.orders GROUP BY GROUPING SETS((customer_id,day),(qty),(),(qty))"),
        ("grouping_mixed","SELECT customer_id,qty+1 AS q,qty,COALESCE(day,date '2000-01-01') AS d,sum(qty) AS s FROM app.orders GROUP BY customer_id,ROLLUP((qty,day),qty+1)"),
        ("grouping_distinct","SELECT customer_id,qty,count(*) AS n FROM app.orders GROUP BY DISTINCT ROLLUP(customer_id,qty),ROLLUP(customer_id)"),
        ("grouping_once","SELECT DISTINCT customer_id IS NULL AS a,count(*)>1 AS b FROM app.orders GROUP BY CUBE(customer_id,qty)"),
        ("grouping_empty","SELECT id,count(*) AS n FROM app.orders WHERE qty>1000 GROUP BY ROLLUP(id)"),
        ("grouping_top","SELECT customer_id,sum(qty) AS s FROM app.orders GROUP BY ROLLUP(customer_id) ORDER BY GROUPING(customer_id) DESC,sum(price) NULLS LAST,customer_id LIMIT 3"),
        ("having_only","SELECT 1 AS one,'x' AS t FROM app.orders HAVING 2>1"),
        ("having_never","SELECT 1 AS one FROM app.orders HAVING 1>2"),
        ("having_empty","SELECT 1 AS one WHERE 1=2 HAVING true"),
        ("limit_value","SELECT id FROM app.orders ORDER BY id LIMIT (SELECT count(*) FROM app.customers WHERE small>0)"),
        ("limit_none","SELECT id FROM app.orders ORDER BY id LIMIT (SELECT NULL::bigint)"),
        ("row_compare","SELECT id,(qty,price)=(3,19.99) AS a,(qty,price)<>(3,19.99) AS b,(qty,price)<(2,20) AS c,(qty,price,id)>=(2,19.99,15) AS d,(qty,customer_id) IN ((3,1),(7,2),(2,99)) AS e,(price,tax) IS NULL AS f,(price,tax) IS NOT NULL AS g,(qty,customer_id) NOT IN ((3,1),(7,NULL)) AS h FROM app.orders"),
        ("series","SELECT n,n*n AS sq FROM generate_series(1,12) n"),
        ("series_step","SELECT s.v,s.i,c.id FROM generate_series(10,-10,-5) WITH ORDINALITY s(v,i) LEFT JOIN app.customers c ON c.small=s.v+7"),
        ("series_none","SELECT n FROM generate_series(3,1) n"),
        ("unnest_list","SELECT u.v,u.n FROM unnest(ARRAY['b',NULL,'a']) WITH ORDINALITY u(v,n)"),
        ("renamed","SELECT x.a,x.b FROM app.customers x(a,b)"),
        ("grouped","SELECT customer_id,count(*) AS n,count(price) AS np,count(DISTINCT price) AS dp,sum(qty) AS q,sum(price) AS p,avg(price) AS ap,avg(qty) AS aq,min(price) AS lo,max(day) AS hi,sum(price*qty) AS total,sum(DISTINCT qty) AS dq FROM app.orders GROUP BY customer_id"),
        ("grouped_hidden","SELECT count(*) AS n FROM app.orders GROUP BY customer_id"),
        ("grouped_key","SELECT c.id,c.name,sum(o.qty) AS q FROM app.customers c LEFT JOIN app.orders o ON o.customer_id=c.id GROUP BY c.id"),
        ("having","SELECT kind,count(*) AS n FROM app.customers GROUP BY kind HAVING count(*)>0 AND max(small)>0"),
        ("grouped_text","SELECT upper_note,count(*) AS n FROM (SELECT left(note,1) AS upper_note FROM app.customers) s GROUP BY upper_note"),
        ("whole","SELECT count(*) AS n,sum(big) AS b,avg(big) AS ab,avg(small) AS s,sum(score) FILTER(WHERE id<6) AS f,avg(rate) FILTER(WHERE id<6) AS r,count(*) FILTER(WHERE active) AS act,bool_and(active) AS al,bool_or(active) AS an FROM app.customers"),
        ("whole_empty","SELECT count(*) AS n,sum(price) AS p,avg(price) AS a,max(qty) AS m,bool_and(qty>0) AS b FROM app.orders WHERE id<0"),
        ("aggregate_math","SELECT customer_id,round(sum(price)/count(*),3) AS r,sum(price)/count(*) AS q,sum(qty)*1.0/count(*) AS w,round(100.0*sum(price)/NULLIF(sum(qty),0),1) AS pct,round(avg(price),2) AS a FROM app.orders GROUP BY customer_id"),
        ("distinct_rows","SELECT DISTINCT customer_id,price FROM app.orders"),
        ("duplicates","SELECT price,tax FROM app.orders"),
        ("union_distinct","SELECT id,name FROM app.customers UNION SELECT customer_id,'x' FROM app.orders"),
        ("union_types","SELECT qty AS v FROM app.orders UNION ALL SELECT price FROM app.orders UNION ALL SELECT 1.23456"),
        ("intersect_rows","SELECT id FROM app.customers INTERSECT SELECT customer_id FROM app.orders"),
        ("except_rows","SELECT id FROM app.customers EXCEPT SELECT customer_id FROM app.orders"),
        ("subquery_in","SELECT id FROM app.customers WHERE id IN(SELECT customer_id FROM app.orders)"),
        ("subquery_not_in","SELECT id FROM app.customers WHERE id NOT IN(SELECT customer_id FROM app.orders WHERE customer_id IS NOT NULL)"),
        ("subquery_not_in_null","SELECT id FROM app.customers WHERE id NOT IN(SELECT customer_id FROM app.orders)"),
        ("subquery_in_group","SELECT id FROM app.customers WHERE id IN(SELECT customer_id FROM app.orders GROUP BY customer_id HAVING count(*)>1)"),
        ("subquery_exists","SELECT id,EXISTS(SELECT 1 FROM app.orders o WHERE o.customer_id=c.id) AS any_order FROM app.customers c WHERE NOT EXISTS(SELECT 1 FROM app.orders o WHERE o.customer_id=c.id AND o.qty<0)"),
        ("subquery_value","SELECT id,(SELECT count(*) FROM app.orders o WHERE o.customer_id=c.id) AS n,(SELECT max(price) FROM app.orders o WHERE o.customer_id=c.id) AS m,(SELECT name FROM app.customers d WHERE d.id=c.id+1) AS next FROM app.customers c"),
        ("derived","SELECT t.customer_id,t.total,c.name FROM (SELECT customer_id,sum(price) AS total FROM app.orders GROUP BY customer_id) t LEFT JOIN app.customers c ON c.id=t.customer_id"),
        ("derived_group_sum","SELECT sum(n) AS total FROM (SELECT count(*) AS n FROM app.orders GROUP BY customer_id) t"),
        ("with_query","WITH busy AS(SELECT customer_id AS id,count(*) AS n FROM app.orders GROUP BY customer_id),named(k,label) AS(SELECT id,name FROM app.customers) SELECT b.n,x.label FROM busy b JOIN named x ON x.k=b.id WHERE b.n>(SELECT avg(n) FROM busy)-1"),
        ("view_on_view","SELECT customer_id,p*2 AS twice,ap+1 AS more FROM app.grouped WHERE n>0"),
        ("limited","SELECT id,price FROM app.orders ORDER BY price DESC NULLS LAST,id LIMIT 3"),
        ("limited_nulls","SELECT id,price FROM app.orders ORDER BY price DESC,id LIMIT 3"),
        ("limited_up","SELECT id FROM app.orders ORDER BY day,id DESC LIMIT 5"),
        ("ordered","SELECT id FROM app.customers ORDER BY name"),
        ("constants","SELECT 1 AS a,'文字'::text AS b,1.50 AS c,true AS d,NULL::integer AS e,date '2024-02-29' AS f,2147483648 AS g,(-2147483648)::integer AS h,1e3::double precision AS i,'x'::character(3) AS j"),
        ("Quoted Name","SELECT \"Value\",\"ふりがな\" AS \"別 名\",id AS \"select\" FROM \"Other\".\"Mixed \"\"Case\"")
    ];
    // 答えが変わるので断る形と、理由に入っている言葉。
    private static readonly (string Name,string Query,string Reason)[] refused=[
        ("r_upper","SELECT upper(name) AS v FROM app.customers","言語の設定"),
        ("r_ilike","SELECT id FROM app.customers WHERE name ILIKE 'a%'","ILIKE"),
        ("r_regex","SELECT id FROM app.customers WHERE name ~ '^a'","正規表現"),
        ("r_text_order","SELECT id FROM app.customers WHERE name>'a'","COLLATE"),
        ("r_text_max","SELECT max(name) AS v FROM app.customers","同じ順"),
        ("r_window_ties","SELECT row_number() OVER(ORDER BY day) AS v FROM app.orders","1つに決まりません"),
        ("r_window_lag","SELECT lag(id) OVER(PARTITION BY customer_id ORDER BY day) AS v FROM app.orders","1つに決まりません"),
        ("r_window_rows","SELECT sum(qty) OVER(ORDER BY day ROWS 1 PRECEDING) AS v FROM app.orders","1つに決まりません"),
        ("r_window_no_order","SELECT row_number() OVER() AS v FROM app.orders","ORDER BY が要ります"),
        ("r_window_no_order_rows","SELECT sum(qty) OVER(ROWS 1 PRECEDING) AS v FROM app.orders","ORDER BY の無い ROWS"),
        ("r_window_range","SELECT sum(qty) OVER(ORDER BY id RANGE 1 PRECEDING) AS v FROM app.orders","OVER の範囲"),
        ("r_window_groups","SELECT sum(qty) OVER(ORDER BY id GROUPS 1 PRECEDING) AS v FROM app.orders","GROUPS と EXCLUDE"),
        ("r_window_exclude","SELECT sum(qty) OVER(ORDER BY id ROWS 1 PRECEDING EXCLUDE CURRENT ROW) AS v FROM app.orders","GROUPS と EXCLUDE"),
        ("r_window_ntile","SELECT ntile(2) OVER(ORDER BY id) AS v FROM app.orders","ntile"),
        ("r_window_first","SELECT first_value(qty) OVER(ORDER BY id) AS v FROM app.orders","first_value"),
        ("r_window_offset","SELECT lag(qty,id) OVER(ORDER BY id) AS v FROM app.orders","整数の定数"),
        ("r_window_text_max","SELECT max(name) OVER() AS v FROM app.customers","同じ順"),
        ("r_window_rollup","SELECT customer_id,rank() OVER(ORDER BY count(*)) AS v FROM app.orders GROUP BY ROLLUP(customer_id)","GROUPING SETS"),
        ("r_distinct_on","SELECT DISTINCT ON(customer_id) customer_id,id FROM app.orders ORDER BY customer_id,id","DISTINCT ON"),
        ("r_recursive","WITH RECURSIVE t(n) AS(SELECT 1 UNION ALL SELECT n+1 FROM t WHERE n<3) SELECT n FROM t","取り込む物の中にありません"),
        ("r_now","SELECT now() AS v","今の日時"),
        ("r_today","SELECT id FROM app.orders WHERE day<CURRENT_DATE","今の日時"),
        ("r_string_agg","SELECT string_agg(name,',') AS v FROM app.customers","string_agg"),
        ("r_limit","SELECT id FROM app.orders LIMIT 2","ORDER BY の無い LIMIT"),
        ("r_lateral_ties","SELECT c.id,x.id AS o FROM app.customers c LEFT JOIN LATERAL (SELECT o.id FROM app.orders o WHERE o.customer_id=c.id ORDER BY o.day LIMIT 1) x ON true","主キー"),
        ("r_lateral_group","SELECT c.id,x.n FROM app.customers c,LATERAL (SELECT count(*) AS n FROM app.orders o WHERE o.customer_id=c.id GROUP BY o.day) x","LATERAL"),
        ("r_lateral_value","SELECT c.id,x.n FROM app.customers c LEFT JOIN LATERAL (SELECT 1 AS n FROM app.orders o WHERE o.customer_id=c.id) x ON true","LATERAL"),
        ("r_series","SELECT n FROM app.customers c,generate_series(1,c.id) n","整数の定数"),
        ("r_series_long","SELECT n FROM generate_series(1,100000) n","1000行"),
        ("r_grouping","SELECT customer_id,(SELECT count(*) FROM app.customers c WHERE c.id=o.customer_id) AS n FROM app.orders o GROUP BY ROLLUP(customer_id)","副問い合わせ"),
        ("r_offset","SELECT id FROM app.orders ORDER BY id LIMIT 2 OFFSET 1","OFFSET"),
        ("r_date_text","SELECT day::text AS v FROM app.orders","表示の設定"),
        ("r_double_divide","SELECT price/3/7 AS v FROM app.orders","割り算や平均"),
        ("r_except_all","SELECT id FROM app.orders EXCEPT ALL SELECT id FROM app.customers","EXCEPT ALL"),
        ("r_interval","SELECT at+interval '1 day' AS v FROM app.orders","interval"),
        ("r_array","SELECT ARRAY[id] AS v FROM app.orders","対応する型がありません"),
        ("r_depends","SELECT v FROM app.r_upper","r_upper")
    ];

    // OVER を使うビュー。順番が1つに決まる形と、同じ順位の行がまとまる形。
    internal static readonly (string Name,string Query)[] windows=[
        ("w_numbers","SELECT id,row_number() OVER(ORDER BY id) AS a,row_number() OVER(PARTITION BY customer_id ORDER BY id DESC) AS b,rank() OVER(ORDER BY day) AS c,dense_rank() OVER(ORDER BY day DESC) AS d,rank() OVER(PARTITION BY customer_id ORDER BY qty NULLS FIRST) AS e FROM app.orders"),
        ("w_near","SELECT id,lag(qty) OVER(ORDER BY id) AS a,lead(price,2) OVER(ORDER BY id) AS b,lag(qty,1,-1) OVER(PARTITION BY customer_id ORDER BY id) AS c,lead(day,1,date '2000-01-01') OVER(ORDER BY day,id) AS d,lag(qty,0) OVER(ORDER BY id) AS e FROM app.orders"),
        ("w_defaults","SELECT o.id,lag(o.day,1,date '2001-02-03') OVER w AS d,lag(o.clock,1,time '01:02:03') OVER w AS t,lag(o.at,1,timestamp '2001-02-03 04:05:06') OVER w AS s,lag(o.at,2,date '2001-02-03') OVER w AS sd,lag(o.price,1,7.25) OVER w AS p,lag(o.qty,1,100) OVER w AS q,lag(c.name,1,'none') OVER w AS n,lag(c.active,1,true) OVER w AS b,lag(c.score,1,0.5) OVER w AS f,lag(c.big,1,1) OVER w AS g,lag(c.small,1,2) OVER w AS m,lag(c.key,1) OVER w AS u FROM app.orders o LEFT JOIN app.customers c ON c.id=o.customer_id WINDOW w AS(ORDER BY o.id)"),
        ("w_whole","SELECT id,count(*) OVER() AS n,count(price) OVER(PARTITION BY customer_id) AS c,sum(qty) OVER(PARTITION BY customer_id) AS s,sum(price) OVER() AS p,avg(qty) OVER() AS a,min(day) OVER(PARTITION BY customer_id) AS low,max(price) OVER() AS high,bool_and(qty>0) OVER(PARTITION BY customer_id) AS every_plus,bool_or(qty>5) OVER() AS any_big FROM app.orders"),
        ("w_running","SELECT id,sum(qty) OVER(ORDER BY day) AS peers,count(*) OVER(ORDER BY customer_id) AS n,sum(price) OVER(PARTITION BY customer_id ORDER BY id) AS total,avg(price) OVER(ORDER BY id) AS mean,max(qty) OVER(ORDER BY day DESC NULLS LAST) AS high,sum(qty) FILTER(WHERE price>0) OVER(ORDER BY id) AS paid FROM app.orders"),
        ("w_frames","SELECT id,sum(qty) OVER(ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) AS a,sum(qty) OVER(ORDER BY id ROWS 2 PRECEDING) AS b,sum(qty) OVER(ORDER BY id ROWS BETWEEN 2 FOLLOWING AND UNBOUNDED FOLLOWING) AS c,count(price) OVER(ORDER BY id ROWS BETWEEN 3 PRECEDING AND 2 PRECEDING) AS d,sum(qty) OVER(ORDER BY day RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) AS e,sum(qty) OVER(ORDER BY day RANGE BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) AS f FROM app.orders"),
        ("w_named","SELECT id,row_number() OVER w AS a,sum(qty) OVER(w ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS b,rank() OVER(p ORDER BY day) AS c,count(*) OVER p AS d FROM app.orders WINDOW p AS(PARTITION BY customer_id),w AS(p ORDER BY id)"),
        ("w_grouped","SELECT customer_id,sum(qty) AS s,rank() OVER(ORDER BY sum(qty) DESC) AS r,sum(sum(qty)) OVER() AS all_qty,count(*) OVER() AS g,row_number() OVER(ORDER BY customer_id) AS n,lag(max(day)) OVER(ORDER BY customer_id) AS before FROM app.orders GROUP BY customer_id"),
        ("w_total","SELECT count(*) AS n,count(*) OVER() AS groups,sum(sum(qty)) OVER() AS all_qty FROM app.orders GROUP BY qty"),
        ("w_over_total","SELECT sum(sum(qty)) OVER() AS s,max(count(*)) OVER() AS m FROM app.orders"),
        ("w_constant","SELECT id,sum(qty) OVER(ORDER BY 1) AS s,count(*) OVER(PARTITION BY customer_id ORDER BY 'x'::text) AS n,max(qty) OVER(ORDER BY 2 RANGE CURRENT ROW) AS m FROM app.orders"),
        ("w_distinct","SELECT DISTINCT customer_id,count(*) OVER(PARTITION BY customer_id) AS n FROM app.orders"),
        ("w_first","SELECT id,row_number() OVER(ORDER BY id DESC) AS n FROM app.orders ORDER BY id LIMIT 3"),
        ("w_order","SELECT id,qty FROM app.orders ORDER BY rank() OVER(ORDER BY qty DESC),id LIMIT 3"),
        ("w_picked","SELECT x.id,x.customer_id FROM (SELECT id,customer_id,row_number() OVER(PARTITION BY customer_id ORDER BY day DESC NULLS LAST,id) AS n FROM app.orders) x WHERE x.n=1"),
        ("w_computed","SELECT id,qty-avg(qty) OVER(PARTITION BY customer_id) AS off,CASE WHEN row_number() OVER(ORDER BY id)>2 THEN 'late' ELSE 'early' END AS t,COALESCE(sum(tax) OVER(ORDER BY id),0) AS tax FROM app.orders")
    ];

    [PostgreSqlFact]public async Task ViewsReturnTheSameRows()=>await Same(Tables,translated);
    [PostgreSqlFact]public async Task WindowsReturnTheSameRows()=>await Same(Tables,windows);
    // 文字の順で並べて行を選ぶビュー。断らずに訳し、並び順の違いを知らせる。
    private static readonly (string Name,string Query)[] worded=[
        ("t_first","SELECT id,name FROM app.customers ORDER BY name NULLS LAST,id LIMIT 1"),
        ("t_union","SELECT name FROM app.customers UNION SELECT note FROM app.customers ORDER BY 1 NULLS LAST LIMIT 3"),
        ("t_grouped","SELECT note,count(*) AS n FROM app.customers GROUP BY note ORDER BY note DESC NULLS LAST LIMIT 2"),
        ("t_number","SELECT id,row_number() OVER(ORDER BY name NULLS FIRST,id) AS n FROM app.customers")
    ];
    [PostgreSqlFact]public async Task RowsChosenByTextOrderAreTranslatedWithANotice()=>await Same(Tables,worded,"PGT_TEXT_ORDER");
    [PostgreSqlFact]public async Task FunctionsReturnTheSameValues(){
        var (tables,views)=Calculated();
        await Same(tables,views);
    }
    // 決まった種の乱数で作った多くの値で、桁の決め方、丸め、文字の数え方を確かめる。
    internal static (string Tables,(string Name,string Query)[] Views) Calculated(){
        var random=new Random(20261225);
        string[] pieces=["a","b","あ","😀"," ","x","%","_","é","ab"];
        string Word(int most)=>string.Concat(Enumerable.Range(0,random.Next(most+1)).Select(_=>pieces[random.Next(pieces.Length)]));
        string Number(int digits,int scale){
            var text=string.Concat(Enumerable.Range(0,random.Next(1,digits+1)).Select(_=>(char)('0'+random.Next(10)))).PadLeft(scale+1,'0');
            return (random.Next(2)==0?"-":"")+text[..^scale]+"."+text[^scale..];
        }
        var values=Enumerable.Range(1,1500).Select(id=>{
            var divisor=Number(12,8);
            var real=(random.NextDouble()-0.5)*Math.Pow(10,random.Next(-5,6));
            if(random.Next(3)==0){real=Math.Round(real)+0.5;}
            return string.Create(CultureInfo.InvariantCulture,$"({id},{Number(16,6)},{(divisor.Trim('-','0','.').Length==0?"1":divisor)},{real:R},{(random.Next(2)==0?-1:1)*random.Next(1,100000)},'{Word(8)}','{Word(3)}',{random.Next(-5,9)},date '0001-01-01'+{random.Next(3650000)},timestamp '2000-01-01'+interval '1 microsecond'*{random.NextInt64(1000000000000000)})");
        });
        return("CREATE SCHEMA app;CREATE TABLE app.v(id integer PRIMARY KEY,a numeric(16,6),b numeric(12,8),d double precision,i integer,t text,p text,n integer,day date,at timestamp);INSERT INTO app.v VALUES"+string.Join(",\n",values)+";",[
            ("numbers","SELECT id,a/b AS q,a/i AS qi,i/a AS iq,1/b AS r,a*b AS m,a+b AS s,a-b AS u,a%b AS o,round(a/b,3) AS r3 FROM app.v WHERE a<>0"),
            ("rounding","SELECT id,round(a) AS a0,round(a,2) AS a2,round(a,-2) AS am,trunc(a,3) AS t3,a::bigint AS i,a::numeric(14,1) AS n1,a::double precision AS d,ceil(b) AS c,floor(b) AS f,b::text AS bt,round(d) AS dr,d::integer AS di,d::real AS dq,i/7 AS i7,i%7 AS m7,i%n AS mn FROM (SELECT id,a,b,d,i,NULLIF(n,0) AS n FROM app.v) v"),
            ("totals","SELECT n,avg(a) AS a,avg(i) AS i,sum(a)/sum(b) AS q,sum((a*b)::numeric(20,6)) AS m FROM (SELECT n,a,abs(b)+1 AS b,i FROM app.v) v GROUP BY n"),
            ("texts","SELECT id,length(t) AS l,octet_length(t) AS o,substring(t,n) AS s1,substring(t,n,abs(n)) AS s2,left(t,n) AS le,right(t,n) AS ri,lpad(t,n,p) AS lp,rpad(t,n,p) AS rp,btrim(t,p) AS b,ltrim(t,p) AS lt,rtrim(t,p) AS rt,replace(t,p,'あ') AS re,strpos(t,p) AS sp,reverse(t) AS rv,repeat(t,n) AS rt2,split_part(t,p,CASE WHEN n=0 THEN 1 ELSE n END) AS sl,t LIKE p AS k1,t LIKE '%'||p||'%' AS k2,t LIKE '%a%' AS k3,t COLLATE \"C\"<p AS c,t::varchar(3) AS v3,t::character(4) AS c4,starts_with(t,p) AS sw FROM app.v"),
            ("dates","SELECT id,extract(year FROM day) AS y,extract(week FROM day) AS w,extract(isoyear FROM day) AS iy,extract(isodow FROM day) AS iw,extract(dow FROM day) AS dw,extract(doy FROM day) AS dy,extract(quarter FROM day) AS q,extract(decade FROM day) AS de,extract(century FROM day) AS ce,day+n AS dn,day-at::date AS dd,date_trunc('week',at) AS tw,date_trunc('quarter',at) AS tq,date_trunc('second',at) AS ts,extract(second FROM at) AS s FROM app.v WHERE day>'0001-02-01'")
        ]);
    }
    private static async Task Same(string tables,(string Name,string Query)[] views,string? notice=null){
        await using var origin=await Create(tables,views);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        Assert.Empty(catalog.ImportIssues!.Where(static issue=>issue.Code!="POSTGRESQL_TEXT_ORDER"));
        foreach(var managed in new[]{true,false}){
            var options=new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=true};
            var generated=managed?CSharpDatabaseGenerator.GenerateManagedImport(catalog,options):CSharpDatabaseGenerator.Generate(catalog,options);
            AssertNone(string.Join("\n",generated.Compatibility.Where(issue=>issue.Kind==CompatibilityObjectKind.View&&issue.Code is not("PGT_ORDER" or "PGT_FLOAT_SUM")&&issue.Code!=notice).Select(static issue=>issue.Name+": "+issue.Difference)));
            if(notice is not null){Assert.Equal(views.Length,generated.Compatibility.Count(issue=>issue.Code==notice&&issue.Kind==CompatibilityObjectKind.View));}
            Assert.Equal(views.Select(static view=>view.Name).Order(StringComparer.Ordinal),generated.Views.Select(static view=>view.SourceName).Order(StringComparer.Ordinal));
            await PostgreSqlFunctionImports.CheckPolicy(generated);
            var context=new AssemblyLoadContext(nameof(PostgreSqlViews),isCollectible:true);
            var different=new List<string>();
            try{
                var type=TranslatedViewImport.Compile(context,generated,OptimizationLevel.Release).GetType(generated.TypeFullName,true)!;
                using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
                using(var rows=new PostgreSqlImportSource(origin.Connect(),generated.Tables,false,default)){GeneratedDatabaseLoader.Load(database,generated.Tables,rows);}
                using var read=(IDisposable)CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false).Invoke(database,[CancellationToken.None])!;
                foreach(var view in generated.Views){
                    var expected=await Expected(origin,view.SourceName);
                    try{
                        var schema=read.GetType().GetProperty(view.SchemaPropertyName)!.GetValue(read)!;
                        var getter=type.Assembly.GetType(view.DeclaringTypeName,true)!.GetMethods(BindingFlags.Public|BindingFlags.Static)
                            .Single(method=>method.Name=="get_"+view.PropertyName&&method.GetParameters().Length==1);
                        var rows=(System.Collections.IEnumerable)CompiledFixtureCall.Bind(getter,wrapTargetExceptions:false).Invoke(null,[schema])!;
                        string[] actual=[..SqlProjection.ReadSqlRows(rows).Cast<object>().Select(Line).Order(StringComparer.Ordinal)];
                        if(!expected.SequenceEqual(actual)){different.Add($"{view.SourceName}\n  元:   {string.Join("\n        ",expected.Except(actual).DefaultIfEmpty("(行の数 "+expected.Length+")"))}\n  変換: {string.Join("\n        ",actual.Except(expected).DefaultIfEmpty("(行の数 "+actual.Length+")"))}");}
                        // C# でそのまま数えても、重なった行は減らない。
                        else if(rows.Cast<object>().Count()!=expected.Length){different.Add($"{view.SourceName}: C# で数えた行の数が違う");}
                    }catch(Exception error) when(error is InvalidOperationException or OverflowException or FormatException){different.Add($"{view.SourceName}: {error}");}
                }
            }finally{context.Unload();}
            Assert.True(different.Count==0,string.Join("\n",different));
        }
    }
    internal const string failingTables="CREATE SCHEMA app;CREATE TABLE app.v(id integer PRIMARY KEY,i integer,low integer,s smallint,b bigint,lowb bigint,z integer,n numeric(12,2),d double precision,t text);INSERT INTO app.v VALUES(1,2147483647,-2147483648,32767,9223372036854775807,-9223372036854775808,0,99999.99,1e100,'abc'),(2,2147483647,-2147483648,32767,9223372036854775807,-9223372036854775808,0,99999.99,1e100,'abc');";
    internal static readonly string[] failing=["i+1","i*2","s+s::smallint*s","-low","abs(low)","low/-1","low-1","b+1","b*b","-lowb","i/z","i%z","n/z","b::integer","i::smallint","(n*1000000)::integer","d::integer","d::bigint","d*d*d*d","1/(d-d)","n::numeric(5,2)",
        "substring(t,1,z-1)","split_part(t,'a',z)","(SELECT v.i FROM app.v v)","sqrt(-1.0::double precision)","s*s","(s+s)::smallint"];
    /// <summary>元の DB が失敗する計算は、変換した C# も、答えを返さずに失敗すること。</summary>
    [PostgreSqlFact]public async Task CalculationsThatFailAtTheSourceAlsoFail(){
        await using var origin=await PostgreSqlServer.CreateAsync([],[("schema",[failingTables]),
            ..failing.Select(static (calculation,index)=>("e"+index,new[]{$"CREATE VIEW app.e{index} AS SELECT {calculation} AS x FROM app.v;"}))]);
        Assert.Empty(origin.Failures);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=true});
        AssertNone(string.Join("\n",generated.Compatibility.Where(static issue=>issue.Kind==CompatibilityObjectKind.View).Select(static issue=>issue.Name+": "+issue.Difference)));
        var context=new AssemblyLoadContext(nameof(PostgreSqlViews),isCollectible:true);
        try{
            var type=TranslatedViewImport.Compile(context,generated,OptimizationLevel.Release).GetType(generated.TypeFullName,true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            using(var rows=new PostgreSqlImportSource(origin.Connect(),generated.Tables,false,default)){GeneratedDatabaseLoader.Load(database,generated.Tables,rows);}
            using var read=(IDisposable)CompiledFixtureCall.Bind(type.GetMethod("BeginRead")!,wrapTargetExceptions:false).Invoke(database,[CancellationToken.None])!;
            var wrong=new List<string>();
            foreach(var view in generated.Views){
                var name=failing[int.Parse(view.SourceName[1..],CultureInfo.InvariantCulture)];
                string? expected=null;
                try{expected=string.Join(" / ",await Expected(origin,view.SourceName));}catch(Npgsql.PostgresException){}
                try{
                    var schema=read.GetType().GetProperty(view.SchemaPropertyName)!.GetValue(read)!;
                    var getter=type.Assembly.GetType(view.DeclaringTypeName,true)!.GetMethods(BindingFlags.Public|BindingFlags.Static).Single(method=>method.Name=="get_"+view.PropertyName&&method.GetParameters().Length==1);
                    var rows=(System.Collections.IEnumerable)CompiledFixtureCall.Bind(getter,wrapTargetExceptions:false).Invoke(null,[schema])!;
                    var actual=string.Join(" / ",SqlProjection.ReadSqlRows(rows).Cast<object>().Select(Line));
                    if(actual!=expected){wrong.Add($"{name}: 元 {expected??"失敗"} 変換 {actual}");}
                }catch(Exception error){if(expected is not null){wrong.Add($"{name}: 元 {expected} 変換 {error.GetType().Name} {error.Message}");}}
            }
            AssertNone(string.Join("\n",wrong));
        }finally{context.Unload();}
    }
    [PostgreSqlFact]public async Task ViewsThatWouldChangeAreRefused(){
        await using var origin=await Create(Tables,[..refused.Select(static view=>(view.Name,view.Query))]);
        var catalog=await PostgreSqlCatalogReader.ReadAsync((sql,_)=>origin.ReadText(sql));
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)));
        Assert.Empty(generated.Views);
        var issues=catalog.ImportIssues!.Concat(generated.Compatibility).Where(static issue=>issue.Kind==CompatibilityObjectKind.View).ToLookup(static issue=>issue.Name,static issue=>issue.Difference);
        AssertNone(string.Join("\n",refused.Where(view=>!issues[view.Name].Any(text=>text.Contains(view.Reason,StringComparison.Ordinal))).Select(view=>$"{view.Name}: {string.Join(" / ",issues[view.Name].Distinct())}")));
    }

    private static async Task<PostgreSqlServer> Create(string tables,(string Name,string Query)[] views){
        var server=await PostgreSqlServer.CreateAsync([],[("schema",[tables]),..views.Select(static view=>(view.Name,new[]{$"CREATE VIEW app.\"{view.Name}\" AS {view.Query};"}))]);
        Assert.Empty(server.Failures);
        return server;
    }
    private static async Task<string[]> Expected(PostgreSqlServer origin,string view){
        await using var connection=origin.Connect();
        await connection.OpenAsync();
        await using var command=connection.CreateCommand();
        command.CommandText=$"SELECT * FROM app.\"{view}\"";
        await using var reader=await command.ExecuteReaderAsync();
        var rows=new List<string>();
        while(await reader.ReadAsync()){
            var values=new object?[reader.FieldCount];
            for(var index=0;index<values.Length;index++){values[index]=reader.IsDBNull(index)?null:reader.GetValue(index);}
            rows.Add(string.Join("|",values.Select(Text)));
        }
        return [..rows.Order(StringComparer.Ordinal)];
    }
    internal static string Line(object row)=>string.Join("|",row.GetType().GetProperties().Where(static property=>property.Name!="EqualityContract").Select(property=>Text(property.GetValue(row))));
    internal static string Text(object? value)=>value switch{
        null=>"NULL",
        bool flag=>flag?"true":"false",
        Seamless.Database.SqlServer.Types.Bit bit=>bit==Seamless.Database.SqlServer.Types.Bit.One?"true":"false",
        // 小数の末尾の 0 は、値の違いではない。
        decimal number=>number.ToString("0.############################",CultureInfo.InvariantCulture),
        double number=>number.ToString("R",CultureInfo.InvariantCulture),
        float number=>number.ToString("R",CultureInfo.InvariantCulture),
        DateOnly date=>date.ToString("O",CultureInfo.InvariantCulture),
        TimeOnly time=>time.ToString("O",CultureInfo.InvariantCulture),
        DateTimeOffset moment=>moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture),
        DateTime time=>time.ToString("yyyy-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture),
        byte[] bytes=>Convert.ToHexString(bytes),
        string text=>"'"+text+"'",
        IFormattable other=>other.ToString(null,CultureInfo.InvariantCulture),
        _=>value.ToString()!
    };
    // 違いを全部見せるために、文字の途中を省かない形で断る。
    private static void AssertNone(string differences)=>Assert.True(differences.Length==0,differences);
}
