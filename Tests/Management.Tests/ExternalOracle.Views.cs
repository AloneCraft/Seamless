using System.Globalization;
using Oracle.ManagedDataAccess.Client;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Oracle;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed partial class ExternalOracle{
    // ---- 見本 ----
    private static readonly string[] viewTables=[
        """
        CREATE TABLE customers(id NUMBER(9) PRIMARY KEY,name VARCHAR2(20 CHAR),req VARCHAR2(20 CHAR) NOT NULL,nat NVARCHAR2(20),code CHAR(5 CHAR),parent NUMBER(9),city VARCHAR2(20 CHAR),born DATE,made TIMESTAMP(3),flag BOOLEAN,marked VARCHAR2(20 CHAR))
        """,
        "COMMENT ON COLUMN customers.marked IS '"+OracleCatalogReader.EmptyMark+"'",
        """
        CREATE TABLE orders(id NUMBER(9) PRIMARY KEY,customer NUMBER(9),total NUMBER(9,2),qty NUMBER(4),big NUMBER(18),price NUMBER(14,6),taken DATE,note CLOB,raw_data RAW(16),rate BINARY_DOUBLE)
        """,
        "INSERT INTO customers VALUES(1,'alice','a',N'Ab','ab',NULL,'Tokyo',DATE'1990-01-31',TIMESTAMP'2024-01-31 10:20:30.125',TRUE,'x')",
        "INSERT INTO customers VALUES(2,'bob','b ',N'ab','abcde',1,'Osaka',DATE'2000-02-29'+0.75,TIMESTAMP'2024-02-29 23:59:59.999',FALSE,NULL)",
        "INSERT INTO customers VALUES(3,NULL,' ',NULL,NULL,1,NULL,NULL,NULL,NULL,' ')",
        "INSERT INTO customers VALUES(4,'  sp ace  ','%_[x]',UNISTR('\\65E5\\672C'),' b',2,'Tokyo',DATE'2023-12-31',TIMESTAMP'0001-01-01 00:00:00',TRUE,'mm')",
        "INSERT INTO customers VALUES(5,UNISTR('\\65E5\\672C[1]'),'x_y',UNISTR('\\FF21'),'z',2,'  ',DATE'2024-02-28',TIMESTAMP'2024-12-31 00:00:00',NULL,NULL)",
        "INSERT INTO customers VALUES(6,'    ','ALICE',N'zz','AB',9,'osaka',DATE'2024-03-31'+1/86400,NULL,FALSE,'x')",
        "INSERT INTO orders VALUES(1,1,10.25,3,123456789012345678,1.234567,DATE'2024-01-31',TO_CLOB('n1'),HEXTORAW('0102'),0.5)",
        "INSERT INTO orders VALUES(2,1,-3.5,0,-5,0,DATE'2024-01-31'+0.5,NULL,NULL,NULL)",
        "INSERT INTO orders VALUES(3,2,0.01,-7,NULL,-99999999.999999,DATE'2024-02-29'+0.25,TO_CLOB('long note'),HEXTORAW('00'),-1.5)",
        "INSERT INTO orders VALUES(4,2,9999999.99,9999,999999999999999999,0.5,NULL,NULL,NULL,1e100)",
        "INSERT INTO orders VALUES(5,NULL,NULL,NULL,0,2.5,DATE'1999-12-31',TO_CLOB(' '),NULL,0)",
        "INSERT INTO orders VALUES(6,3,2.5,2,7,3.5,DATE'2024-12-31'+86399/86400,NULL,NULL,NULL)",
        "INSERT INTO orders VALUES(7,99,2.45,-1,8,-2.5,DATE'2020-02-29',NULL,NULL,NULL)",
        // 桁を書かない数、整数だけの数、28桁より広い数。
        "CREATE TABLE loose(id INTEGER PRIMARY KEY,n NUMBER,w NUMBER(38,2),k INTEGER)",
        "INSERT INTO loose VALUES(1,12.345678901,98765432109876543210.25,3)",
        "INSERT INTO loose VALUES(2,-0.0000000000123,NULL,1234567890123456789012345678)",
        "INSERT INTO loose VALUES(3,NULL,-1.5,NULL)",
        "INSERT INTO loose VALUES(4,1234567890123456789.123456789,0,-7)",
    ];
    private static readonly (string Name,string Sql)[] textViews=[
        // 選ぶ列と名前
        ("plain","SELECT * FROM customers"),
        ("plain_orders","SELECT o.id,o.total,o.qty,o.big,o.price,o.taken,o.note,o.raw_data,o.rate FROM orders o"),
        ("quoted_names","SELECT id \"Id\",name \"full name\",\"REQ\" \"from\" FROM customers \"c c\" WHERE \"c c\".id<4"),
        ("ordered","SELECT id,name FROM customers ORDER BY name DESC NULLS LAST"),
        ("ordered_union","SELECT id FROM customers UNION ALL SELECT id FROM orders ORDER BY 1"),
        ("constants","SELECT 1 a,-2 b,1.50 c,'x' d,N'y' e,NULL f,'' g,DATE'2024-02-29' h,TIMESTAMP'2024-02-29 01:02:03.45' i,1e3 j,.5 k,q'[it's]' l,TRUE m,'it''s' n FROM dual"),
        ("read_only","SELECT id,name FROM customers WITH READ ONLY"),
        ("checked","SELECT id,name FROM customers WHERE id>2 WITH CHECK OPTION"),
        ("commented","SELECT /*+ FULL(c) */ id, -- 番号\n name /* 名前 */ FROM customers c"),
        ("aliased(k,\"Two\")","SELECT id,name FROM customers"),
        // 空の文字列と NULL
        ("joined_texts","SELECT id,name||city a,req||name b,name||'' c,''||req d,name||'-'||city e,'['||name||']' f,name||city||name g FROM customers"),
        ("trimmed","SELECT id,RTRIM(name) a,LTRIM(name) b,TRIM(name) c,TRIM(BOTH ' ' FROM req) d,TRIM(LEADING FROM city) e,TRIM(TRAILING ' ' FROM code) f,RTRIM(code)||'|' g FROM customers"),
        ("trimmed_null","SELECT id FROM customers WHERE TRIM(name) IS NULL"),
        ("trimmed_required","SELECT id,TRIM(req) r,LENGTH(TRIM(req)) l FROM customers WHERE TRIM(req) IS NOT NULL"),
        ("marked_column","SELECT id,marked,marked||'!' a,NVL(marked,'none') b,LENGTH(marked) c FROM customers WHERE marked IS NULL OR marked<>'mm'"),
        ("marked_grouped","SELECT marked,COUNT(*) n,COUNT(marked) m FROM customers GROUP BY marked"),
        ("concat_function","SELECT id,CONCAT(name,city) a,CONCAT(CONCAT(id,'/'),qty) b FROM (SELECT c.id,name,city,o.qty FROM customers c LEFT JOIN orders o ON o.customer=c.id)"),
        ("numbers_in_text","SELECT id||'' a,'n'||qty b,big||'/'||qty c,(qty*2)||'' d FROM orders"),
        ("nvl_texts","SELECT id,NVL(name,'?') a,NVL(name,city) b,COALESCE(name,city,'none') c,NVL2(name,'y','no') d,NVL2(city,name,req) e FROM customers"),
        // 文字の関数
        ("cut","SELECT id,SUBSTR(name,2) a,SUBSTR(name,2,2) b,SUBSTR(name,0,2) c,SUBSTR(name,-2) d,SUBSTR(name,-3,2) e,SUBSTR(req,1,1) f,SUBSTR(name,100) g,SUBSTR(name,1,0) h FROM customers"),
        ("cut_by_place","SELECT id,SUBSTR(name,1,INSTR(name,'i')-1) a,SUBSTR(name,INSTR(name,'i')+1) b,SUBSTR(name,INSTR(name,'b')) c,SUBSTR(name,LENGTH(name)) d FROM customers"),
        ("places","SELECT id,INSTR(name,'a') a,INSTR(name,'b',2) b,INSTR(name,city) c,LENGTH(name) d,LENGTH(name||city) e FROM customers"),
        ("replaced","SELECT id,REPLACE(name,'a') a,REPLACE(name,'a','') b,REPLACE(name,'b','XX') c,REPLACE(name,' ','') d,REPLACE(req,'a','') e,REPLACE(name,'l',city) f FROM customers"),
        ("cases","SELECT id,UPPER(name) a,LOWER(name) b,UPPER(req)||LOWER(req) c,UPPER('abc') d FROM customers"),
        ("padded_numbers","SELECT id,LPAD(id,3,'0') a,RPAD(id,3,'*') b,LPAD(qty,2,'0') c FROM orders"),
        ("shown_dates","SELECT id,TO_CHAR(taken,'YYYY-MM-DD') a,TO_CHAR(taken,'YYYY/MM/DD HH24:MI:SS') b,TO_CHAR(taken,'yyyymm') c,TO_CHAR(taken,'DD\"th\" MM') d FROM orders"),
        ("shown_moments","SELECT id,TO_CHAR(made,'YYYYMMDDHH24MISS') a,TO_CHAR(id) b,TO_CHAR(name) c FROM customers"),
        // 比較
        ("like_words","SELECT id FROM customers WHERE name LIKE '%a%' OR req LIKE 'a%' OR name LIKE '%[1]' OR req LIKE '%\\_%' ESCAPE '\\'"),
        ("like_whole","SELECT id,CASE WHEN '😀'||req LIKE '__' THEN 1 ELSE 0 END a,CASE WHEN '😀'||name LIKE '%\\__\\_%' ESCAPE '\\' THEN 1 ELSE 0 END b,CASE WHEN '😀'||req LIKE '%___' THEN 1 ELSE 0 END c,CASE WHEN req||'😀' LIKE city||'__' THEN 1 ELSE 0 END d FROM customers"),
        ("like_halves","SELECT id FROM customers WHERE nat LIKE '_b'"),
        ("like_marks","SELECT id,CASE WHEN req LIKE '%[x]' THEN 1 ELSE 0 END a,CASE WHEN req LIKE '!%!_%' ESCAPE '!' THEN 1 END b,CASE WHEN req NOT LIKE '_' THEN 1 END c,CASE WHEN name LIKE '' THEN 1 ELSE 2 END d FROM customers"),
        ("like_variable","SELECT a.id,b.id b FROM customers a,customers b WHERE a.name LIKE b.name||'%'"),
        ("char_compared","SELECT id,CASE code WHEN 'ab' THEN 'one' WHEN 'z' THEN 'two' ELSE 'other' END a FROM customers WHERE code='ab' OR code IN('z','AB') OR code<>'ab'"),
        ("char_equal","SELECT a.id,b.id b FROM customers a JOIN customers b ON a.code=b.code"),
        ("char_trimmed","SELECT id FROM customers WHERE RTRIM(code)='ab' OR RTRIM(code)=name OR TRIM(code)='b'"),
        ("text_compared","SELECT id FROM customers WHERE req='b' OR req='b ' OR name>='b' AND name<'c' OR city BETWEEN 'O' AND 'P'"),
        ("national_compared","SELECT a.id,b.id b FROM customers a JOIN customers b ON a.nat<b.nat"),
        ("not_equal","SELECT id FROM customers WHERE name<>'bob' AND NOT(city='Tokyo')"),
        ("numbers_compared","SELECT id FROM orders WHERE total>=2.5 AND qty<>3 OR big=0 OR id='7'"),
        ("in_lists","SELECT id FROM orders WHERE qty IN(3,0,-1) OR qty NOT IN(1,2,9999) OR qty IN(NULL,2)"),
        ("not_in_null","SELECT id FROM orders WHERE qty NOT IN(1,NULL)"),
        ("betweens","SELECT id FROM orders WHERE qty BETWEEN 0 AND 3 OR total NOT BETWEEN -5 AND 100"),
        ("dates_compared","SELECT id FROM orders WHERE taken>=DATE'2024-01-31' AND taken<TO_DATE('2024/02/29 06:00:00','YYYY/MM/DD HH24:MI:SS') OR taken=TO_DATE('20200229','YYYYMMDD')"),
        ("moments_compared","SELECT id FROM customers WHERE made>TIMESTAMP'2024-01-31 10:20:30.12' OR born<made"),
        ("booleans","SELECT id,flag,NOT flag a,id>2 b,flag AND id>1 c,name IS NULL d FROM customers WHERE flag OR flag IS NULL"),
        ("booleans_compared","SELECT id FROM customers WHERE flag=FALSE OR (id>3)=TRUE"),
        ("empty_literal","SELECT id FROM customers WHERE name='' OR id=1 AND ''||'' IS NULL"),
    ];
    private static readonly (string Name,string Sql)[] numberViews=[
        // 数
        ("added","SELECT id,id+1 a,qty-1 b,total*2 c,total+qty d,-qty e,-total f,qty*qty g,big+1 h,total*total i,1-total j,+qty k FROM orders"),
        ("wide_product","SELECT id,qty*1000000 a,id*id b,big*10 c,qty*big d FROM orders WHERE id<>99"),
        ("order_of_work","SELECT id,id+2*3 a,(id+2)*3 b,id-1-1 c,10-id+1 d,2*id||'x' e,1+id||'y' f FROM orders"),
        ("rounded","SELECT id,ROUND(total) a,ROUND(total,1) b,ROUND(price,3) c,ROUND(total,-1) d,ROUND(qty,-2) e,ROUND(qty,2) f,TRUNC(total) g,TRUNC(total,1) h,TRUNC(price,-3) i,ROUND(-0.5) j FROM orders"),
        ("floors","SELECT id,FLOOR(total) a,CEIL(total) b,FLOOR(qty) c,ABS(qty) d,ABS(total) e,SIGN(total) f,SIGN(qty-3) g FROM orders"),
        ("divided","SELECT id,ROUND(total/3,2) a,ROUND(total/qty,4) b,TRUNC(total/7,3) c,ROUND(id/7,5) d,ROUND(total/3) e,ROUND(qty/3*100,1) f,ROUND(1-total/7,2) g,ROUND(total/3/7,3) h,FLOOR(qty/2) i,CEIL(qty/7) j,FLOOR(total/3) k,CAST(total/3 AS NUMBER(12,3)) l,ROUND(-(total/3),2) m FROM orders WHERE qty<>0"),
        ("divided_exactly","SELECT id,total/2 a,qty/100 b,total/0.5 c,1/4 d,qty*1.5/10 e FROM orders"),
        ("divided_halves","SELECT id,ROUND(qty/8,2) a,ROUND(qty/6,1) b,ROUND((total-qty)/total*100,1) c,ROUND(5/id,1) d,ROUND(id/16,3) e FROM orders WHERE total<>0"),
        ("remainders","SELECT id,MOD(qty,2) a,MOD(total,3) b,MOD(id,qty) c,MOD(-id,3) d,MOD(big,7) e,MOD(price,0.3) f,MOD(id,0) g FROM orders"),
        ("cast_numbers","SELECT id,CAST(total AS NUMBER(9,1)) a,CAST(total AS INTEGER) b,CAST(qty AS NUMBER(6,2)) c,CAST(id AS VARCHAR2(10)) d,CAST(price AS NUMBER(10)) e FROM orders"),
        ("cast_texts","SELECT id,CAST(name AS VARCHAR2(3 CHAR)) a,CAST(req AS VARCHAR2(60)) b,CAST(born AS DATE) c FROM customers"),
        // 選ぶ
        ("chosen","SELECT id,CASE WHEN qty>0 THEN 'plus' WHEN qty<0 THEN 'minus' WHEN qty=0 THEN 'zero' END a,CASE qty WHEN 3 THEN 1 WHEN 0 THEN 2.5 ELSE -1 END b,CASE WHEN qty>0 THEN total ELSE qty END c,CASE WHEN id=1 THEN NULL ELSE id END d FROM orders"),
        ("decoded","SELECT id,DECODE(qty,3,'three',0,'zero','many') a,DECODE(qty,NULL,'none',3,'three') b,DECODE(customer,1,total,2,qty,0) c,DECODE(note,NULL,'n','s') d FROM (SELECT id,qty,customer,total,customer note FROM orders)"),
        ("decoded_texts","SELECT id,DECODE(name,'bob',1,'alice',2,0) a,DECODE(name,city,'same','different') b,DECODE(req,'b','x','b ','y') c FROM customers"),
        ("largest","SELECT id,GREATEST(qty,1) a,LEAST(total,qty,5) b,GREATEST(taken,DATE'2024-02-01') c FROM orders"),
        ("nullifs","SELECT id,NULLIF(qty,0) a,NULLIF(total,2.5) b FROM orders"),
        ("nullif_texts","SELECT id,NULLIF(name,'bob') a FROM customers"),
        ("nvl_numbers","SELECT id,NVL(qty,0) a,NVL(total,-1) b,NVL(qty,total) c,COALESCE(qty,customer,id) d FROM orders"),
        // 日付
        ("dates_cut","SELECT id,TRUNC(taken) a,TRUNC(taken,'MM') b,TRUNC(taken,'YYYY') c,TRUNC(taken,'DD') d,LAST_DAY(taken) e,ADD_MONTHS(taken,1) f,ADD_MONTHS(taken,-2) g,ADD_MONTHS(taken,12) h FROM orders"),
        ("months_by_column","SELECT id,ADD_MONTHS(born,id) a,ADD_MONTHS(born,-id) b,TRUNC(made) c,TRUNC(made,'YEAR') d FROM customers WHERE id<>4"),
        ("dates_moved","SELECT id,taken+1 a,taken-30 b,taken+qty c,taken+1/24 d,taken-5/1440 e,taken+0.5 f,taken+INTERVAL '90' MINUTE g,taken-INTERVAL '1' DAY h,1+taken i FROM orders WHERE qty<>9999 OR qty IS NULL"),
        ("dates_apart","SELECT id,TRUNC(taken)-DATE'2024-01-01' a,ROUND(taken-DATE'2024-01-01',3) b,TRUNC(taken-DATE'2024-01-01') c,FLOOR(taken-DATE'2024-01-01') d FROM orders"),
        ("date_parts","SELECT id,EXTRACT(YEAR FROM taken) a,EXTRACT(MONTH FROM taken) b,EXTRACT(DAY FROM taken)+1 c FROM orders"),
        ("moment_parts","SELECT id,EXTRACT(YEAR FROM made) a,EXTRACT(HOUR FROM made) b,EXTRACT(MINUTE FROM made) c FROM customers"),
        ("today","SELECT id FROM orders WHERE taken<SYSDATE AND TRUNC(SYSDATE)>DATE'2020-01-01'"),
    ];
    private static readonly (string Name,string Sql)[] joinedViews=[
        // 結合
        ("comma_joined","SELECT c.id,o.id o FROM customers c,orders o WHERE c.id=o.customer AND o.qty>=0"),
        ("inner_joined","SELECT c.name,o.total FROM customers c JOIN orders o ON o.customer=c.id INNER JOIN customers p ON p.id=c.parent"),
        ("left_joined","SELECT c.id,o.id o,o.total,o.qty+1 q,NVL(o.qty,0) r FROM customers c LEFT OUTER JOIN orders o ON o.customer=c.id AND o.total>0"),
        ("right_joined","SELECT c.id,c.req||'!' r,o.id o FROM customers c RIGHT JOIN orders o ON o.customer=c.id"),
        ("cross_joined","SELECT c.id,o.id o FROM customers c CROSS JOIN orders o WHERE c.id<3 AND o.id<3"),
        ("using_joined","SELECT id,c.name,o.total FROM customers c JOIN orders o USING(id)"),
        ("using_left","SELECT id,o.total FROM customers c LEFT JOIN orders o USING(id)"),
        ("old_outer","SELECT c.id,o.id o,o.total||'' t FROM customers c,(SELECT id,customer,qty total FROM orders) o WHERE c.id=o.customer(+) AND o.total(+)>0 AND c.id<6"),
        ("old_outer_chain","SELECT c.id,p.name parent,o.id o FROM orders o,customers p,customers c WHERE c.parent=p.id(+) AND p.id=o.customer(+)"),
        ("old_outer_missing","SELECT c.id FROM customers c,orders o WHERE o.customer(+)=c.id AND o.id IS NULL"),
        ("old_outer_before","SELECT o.id o,c.req FROM customers c,orders o WHERE c.id(+)=o.customer"),
        ("nested_join","SELECT c.id,o.id o,p.id p FROM customers c LEFT JOIN (orders o JOIN customers p ON p.id=o.customer) ON c.parent=p.id"),
        ("derived","SELECT t.n,t.c FROM (SELECT customer n,COUNT(*) c FROM orders GROUP BY customer) t WHERE t.c>1"),
        ("derived_nameless","SELECT n,k FROM (SELECT id n,'A' k FROM customers UNION ALL SELECT id,'B' FROM orders) WHERE k='A' AND n>1"),
        ("with_tables","WITH a AS(SELECT id,qty FROM orders),b(x,y) AS(SELECT id,qty*2 FROM a WHERE qty>0) SELECT a.id,b.y FROM a LEFT JOIN b ON b.x=a.id"),
        ("whole_rows","SELECT o.*,c.name FROM customers c JOIN orders o ON o.customer=c.id"),
        ("sub_star","SELECT * FROM (SELECT id,name,req FROM customers) WHERE id>1"),
        // 中の問い合わせ
        ("existing","SELECT id FROM customers c WHERE EXISTS(SELECT 1 FROM orders o WHERE o.customer=c.id AND o.total>0)"),
        ("missing","SELECT id FROM customers c WHERE NOT EXISTS(SELECT NULL FROM orders o WHERE o.customer=c.id)"),
        ("in_query","SELECT id FROM customers WHERE id IN(SELECT customer FROM orders WHERE qty>=0)"),
        ("not_in_query","SELECT id FROM customers WHERE id NOT IN(SELECT customer FROM orders WHERE customer IS NOT NULL)"),
        ("not_in_query_null","SELECT id FROM customers WHERE id NOT IN(SELECT customer FROM orders)"),
        ("scalar_query","SELECT id,(SELECT COUNT(*) FROM orders o WHERE o.customer=c.id) n,(SELECT MAX(total) FROM orders) m,(SELECT req FROM customers p WHERE p.id=c.parent)||'!' p FROM customers c"),
        ("text_in_query","SELECT id FROM customers WHERE city IN(SELECT city FROM customers WHERE name='bob')"),
        // 集計
        ("counted","SELECT COUNT(*) a,COUNT(name) b,COUNT(DISTINCT city) c,COUNT(1) d,COUNT(DISTINCT code) e FROM customers"),
        ("summed","SELECT SUM(qty) a,SUM(total) b,SUM(id) c,SUM(big) d,MIN(total) e,MAX(taken) f,SUM(DISTINCT id) g,SUM(1) h FROM orders"),
        ("summed_empty","SELECT SUM(qty) a,COUNT(*) b,MAX(id) c,ROUND(AVG(qty),2) d FROM orders WHERE id>100"),
        ("averaged","SELECT ROUND(AVG(qty),2) a,ROUND(AVG(total),4) b,ROUND(AVG(id),7) c,ROUND(AVG(total)) d,TRUNC(AVG(qty),1) e,ROUND(SUM(total)/COUNT(*),2) f,ROUND(AVG(qty)*100,1) g FROM orders"),
        ("grouped","SELECT customer,COUNT(*) n,SUM(total) st,ROUND(AVG(total),2) av,MIN(taken) f FROM orders GROUP BY customer HAVING COUNT(*)>0 AND (SUM(total)>0 OR customer IS NULL)"),
        ("grouped_expression","SELECT TRUNC(taken,'MM') m,TO_CHAR(TRUNC(taken,'MM'),'YYYY-MM') t,SUM(qty) q FROM orders GROUP BY TRUNC(taken,'MM')"),
        ("grouped_texts","SELECT city,city||'*' s,COUNT(*) n,MIN(nat) a,MAX(nat) b FROM customers GROUP BY city"),
        ("grouped_joined","SELECT name||city k,'<'||(name||city)||'>' s,COUNT(*) n FROM customers GROUP BY name||city"),
        ("grouped_months","SELECT TO_CHAR(taken,'YYYY-MM') m,COUNT(*) n,SUM(total) t FROM orders GROUP BY TO_CHAR(taken,'YYYY-MM')"),
        ("grouped_nvl","SELECT NVL(city,'none') c,COUNT(*) n FROM customers GROUP BY NVL(city,'none')"),
        ("grouped_both","SELECT city||'-'||RTRIM(code) k,COUNT(*) n FROM customers GROUP BY city||'-'||RTRIM(code)"),
        ("grouped_month_customer","SELECT customer,TO_CHAR(taken,'YYYY-MM') m,COUNT(*) n FROM orders GROUP BY customer,TO_CHAR(taken,'YYYY-MM')"),
        ("grouped_id_nvl","SELECT id,NVL(city,'none') c,COUNT(*) n FROM customers GROUP BY id,NVL(city,'none')"),
        ("grouped_id_both","SELECT id,city||'-'||RTRIM(code) k,COUNT(*) n FROM customers GROUP BY id,city||'-'||RTRIM(code)"),
        ("grouped_id_marked","SELECT id,NVL(marked,'none') k,COUNT(*) n FROM customers GROUP BY id,NVL(marked,'none')"),
        ("grouped_join_month","SELECT c.id,TO_CHAR(c.made,'YYYY-MM') m,COUNT(*) n FROM customers c LEFT JOIN orders o ON o.customer=c.id GROUP BY c.id,TO_CHAR(c.made,'YYYY-MM')"),
        ("grouped_join_nvl","SELECT c.id,NVL(c.marked,'none') m,COUNT(*) n FROM customers c LEFT JOIN orders o ON o.customer=c.id GROUP BY c.id,NVL(c.marked,'none')"),
        ("grouped_join_both","SELECT c.city||'-'||RTRIM(c.code) k,COUNT(*) n FROM customers c LEFT JOIN orders o ON o.customer=c.id GROUP BY c.city||'-'||RTRIM(c.code)"),
        ("grouped_case","SELECT CASE WHEN qty>0 THEN 'p' ELSE 'm' END k,COUNT(*) n FROM orders GROUP BY CASE WHEN qty>0 THEN 'p' ELSE 'm' END"),
        ("grouped_shares","SELECT t.customer,ROUND(t.st/a.st*100,2) p,ROUND(100*t.st/a.st,1) q FROM (SELECT customer,SUM(total) st FROM orders GROUP BY customer) t CROSS JOIN (SELECT SUM(total) st FROM orders) a"),
        ("grouped_scalar","SELECT customer,(SELECT COUNT(*) FROM customers) p FROM orders GROUP BY customer"),
        ("grouped_related","SELECT o.customer,COUNT(*) n,(SELECT c.city FROM customers c WHERE c.id=o.customer) w,SUM(o.total) t FROM orders o GROUP BY o.customer"),
        ("grouped_char","SELECT code,COUNT(*) n FROM customers GROUP BY code"),
        ("conditional_sums","SELECT SUM(CASE WHEN qty>0 THEN total ELSE 0 END) a,SUM(DECODE(customer,1,1,0)) b,COUNT(CASE WHEN qty>0 THEN 1 END) c FROM orders"),
        ("distinct_rows","SELECT DISTINCT city,parent FROM customers"),
        // 集合
        ("united","SELECT id,name FROM customers UNION SELECT id,'x' FROM orders"),
        ("united_types","SELECT id a,'a' b,total c FROM orders UNION ALL SELECT qty,'bcd',qty FROM orders UNION ALL SELECT NULL,NULL,NULL FROM dual"),
        ("left_to_right","SELECT id FROM customers UNION SELECT id FROM orders INTERSECT SELECT customer FROM orders"),
        ("minus_left","SELECT id FROM orders MINUS SELECT customer FROM orders UNION ALL SELECT 1 FROM dual"),
        ("minus_right","SELECT id FROM orders MINUS (SELECT customer FROM orders UNION SELECT 7 FROM dual)"),
    ];
    private static readonly (string Name,string Sql)[] usualViews=[
        // よくある書き方
        ("used_months","SELECT TO_CHAR(taken,'YYYY-MM') m,COUNT(*) n,NVL(SUM(total),0) st,MAX(total)-MIN(total) w FROM orders GROUP BY TO_CHAR(taken,'YYYY-MM')"),
        ("used_year","SELECT id FROM orders WHERE TO_CHAR(taken,'YYYY')='2024' AND EXTRACT(MONTH FROM taken)<=2"),
        ("used_day","SELECT id FROM orders WHERE TRUNC(taken) BETWEEN DATE'2024-01-31' AND DATE'2024-02-29'"),
        ("used_unit_price","SELECT customer,ROUND(SUM(total)/NULLIF(SUM(qty),0),2) u,SUM(total*qty) w,COUNT(*)*100 n FROM orders GROUP BY customer"),
        ("used_search","SELECT id FROM customers WHERE UPPER(name)='ALICE' OR LOWER(name) LIKE '%b%' OR INSTR(name,'ace')>0 OR UPPER(TRIM(req)) LIKE 'X%'"),
        ("used_blank","SELECT id,NVL(TRIM(name),'(none)') a,CASE WHEN TRIM(city) IS NULL THEN 'blank' ELSE TRIM(city) END b FROM customers"),
        ("used_flags","SELECT id,NVL(flag,FALSE) f,CASE WHEN flag THEN 'on' ELSE 'off' END s FROM customers"),
        ("used_signs","SELECT id,DECODE(SIGN(qty),1,'+',-1,'-',0,'0') s,DECODE(SIGN(total-2.5),-1,total,2.5) m FROM orders"),
        ("used_label","SELECT id,name||CASE WHEN city IS NOT NULL THEN ' ('||city||')' END a,CASE WHEN id>3 THEN name END||'.' b FROM customers"),
        ("used_left_constant","SELECT c.id,t.k,NVL(t.k,'none') a,CASE WHEN t.k IS NULL THEN 1 ELSE 0 END b,NVL(t.k,'none')||'!' c FROM customers c LEFT JOIN (SELECT customer,'has' k FROM orders WHERE qty>0) t ON t.customer=c.id"),
        ("used_latest","SELECT c.id,(SELECT MAX(o.taken) FROM orders o WHERE o.customer=c.id) t,(SELECT SUM(o.total) FROM orders o WHERE o.customer=c.id AND o.qty>0) s FROM customers c"),
        ("used_grouped_exists","SELECT customer FROM orders o WHERE EXISTS(SELECT 1 FROM customers c WHERE c.id=o.customer AND c.city IS NOT NULL) GROUP BY customer HAVING COUNT(*)>1"),
        ("used_inner_order","SELECT id,name FROM (SELECT id,name FROM customers ORDER BY name) WHERE name IS NOT NULL"),
        ("used_deep","SELECT m,COUNT(*) n FROM (SELECT id,CASE WHEN t>5 THEN 'big' ELSE 'small' END m FROM (SELECT id,NVL(total,0)+NVL(qty,0) t FROM orders)) GROUP BY m"),
        ("used_ages","SELECT id,TRUNC((DATE'2024-12-25'-born)/365) a,EXTRACT(YEAR FROM born) y FROM customers"),
        ("used_hours","SELECT id,ROUND((taken-TRUNC(taken))*100,2) h,TRUNC(taken-DATE'2024-01-01') t FROM orders WHERE id<>4"),
        ("used_week","SELECT id,TRUNC(taken)-TRUNC(taken,'MM')+1 d,ADD_MONTHS(TRUNC(taken,'YYYY'),12)-1 e,LAST_DAY(TRUNC(taken))-TRUNC(taken) r FROM orders"),
        ("used_quarter","SELECT id,CEIL(EXTRACT(MONTH FROM taken)/3) q,FLOOR((EXTRACT(MONTH FROM taken)-1)/6)+1 h FROM orders"),
        ("used_code","SELECT id,LPAD(id,6,'0')||'-'||RTRIM(code) c,SUBSTR('00'||id,-3) d FROM customers"),
        ("used_tax","SELECT id,TRUNC(total*1.1) a,ROUND(total*0.08,2) b,ROUND(total*1.1,-2) c,total*(1-0.15) d FROM orders WHERE total<1000"),
        // 優先順位と否定
        ("first_not","SELECT id FROM orders WHERE NOT qty=0 AND total>0 OR NOT(id<3 OR qty>5) AND NOT id=5"),
        ("first_and","SELECT id FROM orders WHERE id=1 OR id=2 AND qty=0 OR id=3 AND qty=0"),
        ("first_minus","SELECT id,-id*2 a,-(id-qty) b,id-(qty-1) c,-(-id) d,2-3-id e,-id+1 f,id*-1 g,-id*-qty h,id-(-1) i FROM orders"),
        ("first_divide","SELECT id,ROUND(id*7/3,2) a,ROUND(id/3*10,1) b,ROUND(id+1/3,2) c,ROUND((id+1)/3,2) d,100/4/5 e,2*3/4 f FROM orders"),
        ("not_between_null","SELECT id FROM orders WHERE NOT(qty BETWEEN 0 AND 5) OR NOT(total IS NULL) AND total<0"),
        ("not_like_null","SELECT id FROM customers WHERE name NOT LIKE '%a%' OR NOT(city LIKE 'T%')"),
        ("null_logic","SELECT id,CASE WHEN qty>1 AND total>1 THEN 1 WHEN NOT(qty>1 AND total>1) THEN 2 ELSE 3 END a,CASE WHEN NULL=1 OR id>0 THEN 1 END b,CASE WHEN qty=NULL THEN 1 ELSE 0 END c FROM orders"),
        // 空の文字列と NULL の、まとめ方
        ("empty_distinct","SELECT DISTINCT TRIM(req) t FROM customers"),
        ("empty_grouped","SELECT TRIM(city) t,COUNT(*) n,COUNT(TRIM(city)) m,COUNT(DISTINCT TRIM(city)) k FROM customers GROUP BY TRIM(city)"),
        ("empty_united","SELECT TRIM(req) t FROM customers UNION SELECT NULL FROM dual UNION SELECT marked FROM customers"),
        ("empty_joined","SELECT a.id,b.id b FROM customers a JOIN customers b ON TRIM(a.req)=TRIM(b.req) OR a.marked=b.marked"),
        ("empty_in","SELECT id FROM customers WHERE TRIM(req) IN('a','b','') OR TRIM(req) NOT IN('a','x_y')"),
        ("empty_not_equal","SELECT id FROM customers WHERE TRIM(name)<>'bob' OR marked<>'x' OR name||city<>'x'"),
        ("empty_case","SELECT id,CASE WHEN id>2 THEN '' ELSE name END a,NVL(CASE WHEN id>2 THEN '' ELSE name END,'z') b,DECODE(id,1,'',name)||'|' c FROM customers"),
        ("empty_replaced","SELECT id FROM customers WHERE REPLACE(name,' ','') IS NULL OR LENGTH(REPLACE(name,' ',''))=5"),
        ("char_united","SELECT 'ab' k,id FROM customers UNION ALL SELECT 'cde',id FROM orders"),
        ("char_chosen","SELECT id,CASE WHEN id>2 THEN 'ab' ELSE 'cd' END k,'<'||CASE WHEN id>2 THEN 'ab' ELSE 'c' END||'>' s,DECODE(id,1,'x','yy')||'|' t FROM customers"),
        ("wide_numbers","SELECT id,total*price a,total*qty*price b,big-1 c,big*0.5 d,total/100 e,ROUND(big/7,2) f,ROUND(price/3,6) g FROM orders"),
        // ビューを読むビュー
        ("over_views","SELECT g.customer,g.st+1 a,p.req FROM grouped g LEFT JOIN plain p ON p.id=g.customer"),
        ("over_left","SELECT c.id,g.n,NVL(g.n,0) a,u.a b,u.s FROM customers c LEFT JOIN grouped g ON g.customer=c.id LEFT JOIN (SELECT id,a,'k' s FROM used_blank WHERE id>3) u ON u.id=c.id"),
        ("member_names","SELECT c FROM rounded"),
        ("over_rounded","SELECT d+1 a,h*2 b FROM rounded WHERE b IS NOT NULL"),
        // 桁を書かない列。
        ("loose_all","SELECT * FROM loose"),
        ("loose_sums","SELECT id,n+1 a,n-0.5 b,w+1 c,NVL(k,0) d,ROUND(n,3) e,CASE WHEN n>10 THEN 'big' WHEN n IS NULL THEN 'none' ELSE 'small' END f,ABS(k) g FROM loose"),
        ("loose_totals","SELECT COUNT(n) a,SUM(ROUND(n,2)) b,MAX(n) c,MIN(k) d,MAX(w) e FROM loose"),
        ("loose_joined","SELECT l.id,o.total FROM loose l LEFT JOIN orders o ON o.id=l.k"),
    ];
    // 同じにならないので、理由を付けて断るビュー。
    private static readonly (string Name,string Sql)[] windowViews=[
        // OVER。NULL は、書かなければ一番大きい値として並ぶ。
        ("numbered","SELECT id,ROW_NUMBER() OVER(ORDER BY id) a,ROW_NUMBER() OVER(PARTITION BY customer ORDER BY total DESC,id) b,ROW_NUMBER() OVER(ORDER BY taken,id) c,ROW_NUMBER() OVER(ORDER BY taken DESC,id) d FROM orders"),
        ("numbered_nulls","SELECT id,ROW_NUMBER() OVER(ORDER BY qty NULLS FIRST,id DESC) a,ROW_NUMBER() OVER(ORDER BY qty DESC NULLS LAST,id) b,RANK() OVER(ORDER BY customer) c,DENSE_RANK() OVER(ORDER BY customer DESC) d FROM orders"),
        ("ranked","SELECT id,RANK() OVER(ORDER BY city) a,DENSE_RANK() OVER(ORDER BY city) b,RANK() OVER(PARTITION BY parent ORDER BY name) c,DENSE_RANK() OVER(PARTITION BY city ORDER BY NVL(parent,0)) d FROM customers"),
        ("ranked_parts","SELECT id,COUNT(*) OVER(PARTITION BY city) a,COUNT(*) OVER(PARTITION BY marked) b,COUNT(marked) OVER(PARTITION BY code) c,COUNT(*) OVER(PARTITION BY TRUNC(born,'YYYY'),flag) d FROM customers"),
        ("neighbors","SELECT id,LAG(total) OVER(ORDER BY id) a,LEAD(total,2) OVER(ORDER BY id) b,LAG(qty,1,0) OVER(PARTITION BY customer ORDER BY id) c,LEAD(taken) OVER(ORDER BY id) d,LEAD(id,1,-1) OVER(ORDER BY id) e,LAG(qty,1,total) OVER(ORDER BY id) f,LAG(id,0) OVER(ORDER BY id) g FROM orders"),
        ("neighbor_texts","SELECT id,LAG(name) OVER(ORDER BY id) a,LAG(req,1,'none') OVER(ORDER BY id) b,LEAD(nat,1,N'?') OVER(ORDER BY id DESC) c,LAG(marked) OVER(ORDER BY id) d,LAG(name||'x') OVER(ORDER BY id)||'y' e FROM customers"),
        ("totals","SELECT id,SUM(qty) OVER() a,SUM(total) OVER(PARTITION BY customer) b,COUNT(qty) OVER(PARTITION BY customer) c,MIN(taken) OVER() d,MAX(price) OVER(PARTITION BY customer) e,SUM(qty) OVER(PARTITION BY id) f FROM orders"),
        ("running","SELECT id,SUM(qty) OVER(ORDER BY id) a,SUM(total) OVER(PARTITION BY customer ORDER BY id DESC) b,COUNT(*) OVER(ORDER BY customer) c,MAX(total) OVER(ORDER BY taken) d,SUM(id) OVER(ORDER BY customer NULLS FIRST) e FROM orders"),
        ("framed","SELECT id,SUM(qty) OVER(ORDER BY id ROWS 1 PRECEDING) a,SUM(id) OVER(ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) b,COUNT(*) OVER(ORDER BY id ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) c,MAX(id) OVER(ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) d,MIN(total) OVER(ORDER BY id ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) e FROM orders"),
        ("ranged","SELECT id,SUM(id) OVER(ORDER BY customer RANGE UNBOUNDED PRECEDING) a,SUM(id) OVER(ORDER BY customer RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) b,SUM(id) OVER(ORDER BY customer RANGE CURRENT ROW) c,SUM(id) OVER(ORDER BY customer RANGE BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) d FROM orders"),
        ("averaged","SELECT id,ROUND(AVG(total) OVER(PARTITION BY customer),2) a,ROUND(AVG(qty) OVER(ORDER BY id),4) b,ROUND(100*total/SUM(total) OVER(),3) c,ROUND(AVG(price) OVER(ORDER BY id ROWS 2 PRECEDING),1) d FROM orders"),
        ("numbered_first","SELECT id,customer,total FROM (SELECT o.*,ROW_NUMBER() OVER(PARTITION BY customer ORDER BY id DESC) rn FROM orders o) WHERE rn=1"),
        ("numbered_groups","SELECT customer,s,RANK() OVER(ORDER BY s DESC) r FROM (SELECT customer,SUM(id) s FROM orders GROUP BY customer)"),
        ("numbered_joined","SELECT c.id,o.id o,ROW_NUMBER() OVER(PARTITION BY c.id ORDER BY o.id) n,COUNT(o.id) OVER(PARTITION BY c.id) m FROM customers c LEFT JOIN orders o ON o.customer=c.id"),
        ("numbered_computed","SELECT id,ROW_NUMBER() OVER(ORDER BY id)+10 a,CASE WHEN COUNT(*) OVER(PARTITION BY customer)>1 THEN 'many' ELSE 'one' END b,SUM(CASE WHEN qty>0 THEN qty ELSE 0 END) OVER(PARTITION BY MOD(id,2)) c FROM orders"),
        ("constant_window","SELECT id,COUNT(*) OVER(PARTITION BY 1 ORDER BY NULL) a,SUM(id) OVER(PARTITION BY 'x',customer) b FROM orders")
    ];
    private static readonly (string Name,string Sql,string Reason)[] refusedViews=[
        ("bad_division","SELECT total/3 a FROM orders","ROUND"),
        ("bad_average","SELECT AVG(total) a FROM orders","ROUND"),
        ("bad_division_compared","SELECT id FROM orders WHERE total/3>1","ROUND"),
        ("bad_thirds","SELECT ROUND(id/3*3) a FROM orders","ROUND"),
        ("bad_rownum","SELECT id FROM orders WHERE ROWNUM<3","ROWNUM"),
        ("bad_fetch","SELECT id FROM orders ORDER BY id FETCH FIRST 2 ROWS ONLY","FETCH"),
        ("bad_tree","SELECT id,LEVEL l FROM customers START WITH parent IS NULL CONNECT BY PRIOR id=parent","CONNECT BY"),
        ("bad_recursive","WITH n(i) AS(SELECT 1 FROM dual UNION ALL SELECT i+1 FROM n WHERE i<3) SELECT i FROM n",""),
        ("bad_rollup","SELECT customer,COUNT(*) n FROM orders GROUP BY ROLLUP(customer)","ROLLUP"),
        ("bad_list","SELECT LISTAGG(name,',') WITHIN GROUP(ORDER BY id) l FROM customers","LISTAGG"),
        ("bad_text_order","SELECT a.id FROM customers a JOIN customers b ON a.name<b.name","NVARCHAR2"),
        ("bad_text_max","SELECT MAX(name) m FROM customers","NVARCHAR2"),
        ("bad_char_text","SELECT code||'x' a FROM customers","RTRIM"),
        ("bad_char_compared","SELECT id FROM customers WHERE code=name","RTRIM"),
        ("bad_char_decoded","SELECT DECODE(code,'ab',1,0) a FROM customers","RTRIM"),
        ("bad_char_like","SELECT id FROM customers WHERE code LIKE 'a%'","RTRIM"),
        ("bad_float","SELECT rate*2 a FROM orders","浮動小数"),
        ("bad_float_compared","SELECT id FROM orders WHERE rate>1","浮動小数"),
        ("bad_date_text","SELECT id FROM orders WHERE taken>'01-JAN-24'","TO_DATE"),
        ("bad_date_shown","SELECT taken||'' a FROM orders","TO_CHAR"),
        ("bad_date_format","SELECT TO_CHAR(taken,'DD-MON-YYYY') a FROM orders","DD-MON-YYYY"),
        ("bad_number_shown","SELECT total||'' a FROM orders","小数"),
        ("bad_number_format","SELECT TO_CHAR(total,'999.99') a FROM orders","TO_CHAR"),
        ("bad_text_number","SELECT id FROM customers WHERE name=1","文字と数"),
        ("bad_text_sum","SELECT name+1 a FROM customers","文字を数"),
        ("bad_wide","SELECT big*big a FROM orders","28 桁"),
        ("bad_position","SELECT SUBSTR(name,id-3) a FROM customers","負の数"),
        ("bad_pad","SELECT LPAD(name,10) a FROM customers","全角"),
        ("bad_regexp","SELECT id FROM customers WHERE REGEXP_LIKE(name,'^a')","REGEXP_LIKE"),
        ("bad_user","SELECT USER u FROM dual","USER"),
        ("bad_months","SELECT MONTHS_BETWEEN(taken,taken) a FROM orders","MONTHS_BETWEEN"),
        ("bad_moment","SELECT made+1 a FROM customers","TIMESTAMP"),
        ("bad_dictionary","SELECT table_name FROM user_tables","USER_TABLES"),
        ("bad_natural","SELECT id FROM customers NATURAL JOIN (SELECT id FROM orders)","NATURAL"),
        ("bad_pairs","SELECT id FROM orders WHERE (id,qty) IN((1,3))","組"),
        ("bad_any","SELECT id FROM orders WHERE qty>ANY(SELECT id FROM customers)","ANY"),
        ("bad_minus_all","SELECT id FROM orders MINUS ALL SELECT id FROM customers","MINUS ALL"),
        ("bad_cast_number","SELECT CAST(id AS VARCHAR2(5)) a FROM orders","エラー"),
        ("bad_cast_bytes","SELECT CAST(name AS VARCHAR2(5)) a FROM customers","バイト"),
        ("bad_full_join","SELECT c.id,o.id o FROM customers c FULL OUTER JOIN orders o ON o.customer=c.id","FULL JOIN"),
        ("bad_set_in_query","SELECT id FROM customers WHERE name IN(SELECT city FROM customers UNION SELECT 'bob' FROM dual)","集合演算"),
        ("bad_moment_cast","SELECT CAST(taken AS TIMESTAMP(0)) a FROM orders","TIMESTAMP への CAST"),
        ("bad_hours","SELECT TRUNC((taken-TRUNC(taken))*1440) a FROM orders","計算の誤差"),
        ("bad_char_joined","SELECT t.k||'!' a FROM customers c LEFT JOIN (SELECT customer,'has' k FROM orders) t ON t.customer=c.id","空白を埋めた値"),
        ("bad_concat_plus","SELECT id||'-'||qty+1 a FROM orders","文字を数"),
        ("bad_divided_twice","SELECT ROUND(total/(qty/3),2) a FROM orders","ROUND"),
        ("bad_on_bad","SELECT * FROM bad_average","BAD_AVERAGE"),
    ];

    // 答えが変わりうることを知らせるビュー。
    // OVER の、同じ答えにできない形。
    private static readonly (string Name,string Sql,string Reason)[] refusedWindows=[
        ("bad_first_value","SELECT id,FIRST_VALUE(qty) OVER(ORDER BY id) r FROM orders","FIRST_VALUE の OVER"),
        ("bad_tile","SELECT id,NTILE(3) OVER(ORDER BY id) r FROM orders","NTILE の OVER"),
        ("bad_percent","SELECT id,PERCENT_RANK() OVER(ORDER BY id) r FROM orders","PERCENT_RANK の OVER"),
        ("bad_ratio","SELECT id,RATIO_TO_REPORT(id) OVER() r FROM orders","SUM(…) OVER (…) で割り"),
        ("bad_ignored","SELECT id,LAG(qty) IGNORE NULLS OVER(ORDER BY id) r FROM orders","IGNORE NULLS"),
        ("bad_range","SELECT id,SUM(qty) OVER(ORDER BY id RANGE 2 PRECEDING) r FROM orders","値の差"),
        ("bad_backward","SELECT id,SUM(qty) OVER(ORDER BY id ROWS BETWEEN 1 PRECEDING AND 2 PRECEDING) r FROM orders","終わりより後"),
        ("bad_unordered","SELECT id,ROW_NUMBER() OVER(ORDER BY NULL) r FROM orders","行の順を決める ORDER BY"),
        ("bad_distinct","SELECT id,COUNT(DISTINCT customer) OVER() r FROM orders","DISTINCT …) の OVER"),
        ("bad_kept","SELECT customer,MAX(qty) KEEP(DENSE_RANK LAST ORDER BY id) r FROM orders GROUP BY customer","KEEP"),
        ("bad_unrounded","SELECT id,AVG(total) OVER() r FROM orders","桁を決めずに"),
        ("bad_text_max","SELECT id,MAX(name) OVER() r FROM customers","絵文字などの順")
    ];
    private static readonly (string Name,string Code)[] noted=[("CASES","ORACLE_TEXT_CASE"),("PLACES","ORACLE_TEXT_LENGTH"),("LIKE_HALVES","ORACLE_LIKE_LETTER"),("ORDERED","ORACLE_VIEW_ORDER")];
    /// <summary>実物のビューと、取り込んで C# にしたビューと、それをもう一度 Oracle へ書き出したビューが、同じ行を返す。</summary>
    [ExternalOracleFact]public Task ImportedTextViewsGiveTheAnswersOfOracle()=>this.CompareViews(textViews,refusedViews[..(refusedViews.Length/2)]);
    [ExternalOracleFact]public Task ImportedNumberViewsGiveTheAnswersOfOracle()=>this.CompareViews(numberViews,refusedViews[(refusedViews.Length/2)..]);
    [ExternalOracleFact]public Task ImportedJoinedViewsGiveTheAnswersOfOracle()=>this.CompareViews(joinedViews,[]);
    [ExternalOracleFact]public Task ImportedUsualViewsGiveTheAnswersOfOracle()=>this.CompareViews(usualViews,[]);
    /// <summary>OVER の番号、順位、前後の行、集計。</summary>
    [ExternalOracleFact]public Task ImportedWindowViewsGiveTheAnswersOfOracle()=>this.CompareViews(windowViews,refusedWindows);
    /// <summary>今の時刻を読むビューは、読むたびに、その時の時刻を返す。</summary>
    [ExternalOracleFact]public async Task ImportedClocksKeepMoving(){
        await using var server=await Origin.CreateAsync("CREATE TABLE marks(id NUMBER(4) PRIMARY KEY)","INSERT INTO marks VALUES(1)","CREATE VIEW moments AS SELECT id,SYSDATE seen FROM marks",
            "CREATE VIEW later AS SELECT id,seen+1 seen FROM moments");
        using var imported=await Imported.CreateAsync(server);
        Assert.DoesNotContain(imported.Issues,Imported.IsRefusal);
        foreach(var view in new[]{"MOMENTS","LATER"}){
            var last=DateTime.MinValue;
            for(var turn=0;turn<3;turn++){
                // Oracle の SYSDATE は、秒より下を持たない。
                var before=DateTime.Now.AddSeconds(-1);
                var row=imported.Run("SELECT SEEN FROM dbo."+view).Split('\n')[1];
                output.WriteLine($"{view} C# {row}  Oracle {(await server.RunAsync("SELECT seen FROM "+view)).Split('\n')[1]}");
                var seen=DateTime.Parse(row,CultureInfo.InvariantCulture).AddDays(view=="LATER"?-1:0);
                Assert.InRange(seen,before,DateTime.Now);
                Assert.True(seen>last,$"{view} の時刻が進みません。{last:O} {seen:O}");
                last=seen;
                await Task.Delay(1100);
            }
        }
    }
    private async Task CompareViews((string Name,string Sql)[] chosen,(string Name,string Sql,string Reason)[] refused){
        // ビューが読むビューを、先に作る。
        var all=new List<(string Name,string Sql)>();
        foreach(var view in chosen.Concat(refused.Select(static view=>(view.Name,view.Sql)))){Add(view);}
        await using var server=await Origin.CreateAsync([..viewTables,..all.Select(static view=>$"CREATE VIEW {view.Name} AS {view.Sql}")]);
        using var imported=await Imported.CreateAsync(server);
        var problems=new List<string>();
        foreach(var name in chosen.Select(static view=>Named(view.Name))){
            var issues=string.Concat(imported.Issues.Where(issue=>issue.Name==name).Select(static issue=>"  "+issue.Code+" "+issue.Difference+"\n"));
            var (expected,actual)=(await server.RunAsync("SELECT * FROM "+name),imported.Run("SELECT * FROM dbo."+name));
            if(expected!=actual){problems.Add($"{name}\n  Oracle {expected.Replace("\n"," / ",StringComparison.Ordinal)}\n  C#     {actual.Replace("\n"," / ",StringComparison.Ordinal)}\n{issues}");}
        }
        foreach(var (name,_,reason) in refused){
            var issue=imported.Issues.FirstOrDefault(issue=>issue.Name==Named(name)&&Imported.IsRefusal(issue));
            if(issue?.Difference.Contains(reason,StringComparison.Ordinal)!=true){problems.Add($"{name} を断る理由が違います: {issue?.Difference}");}
        }
        problems.AddRange(noted.Where(item=>chosen.Any(view=>Named(view.Name)==item.Name)&&!imported.Issues.Any(issue=>issue.Name==item.Name&&issue.Code==item.Code)).Select(static item=>$"{item.Name} の知らせ {item.Code} がありません。"));
        var (again,different)=await imported.GoesOutAgain();
        problems.AddRange(different);
        output.WriteLine($"比べたビュー {chosen.Length}、断るビュー {refused.Length}、もう一度書き出して比べたビュー {again}、違い {problems.Count}");
        Assert.True(again>0);
        Assert.True(problems.Count==0,string.Join("\n",problems));

        static string Named(string name)=>name.Split('(')[0].ToUpperInvariant();
        void Add((string Name,string Sql) view){
            if(all.Contains(view)){return;}
            foreach(var needed in textViews.Concat(numberViews).Concat(joinedViews).Concat(usualViews).Concat(windowViews).Concat(refusedViews.Concat(refusedWindows).Select(static view=>(view.Name,view.Sql)))){
                if(needed!=view&&global::System.Text.RegularExpressions.Regex.IsMatch(view.Sql,"(?:FROM|JOIN) "+needed.Name.Split('(')[0]+"\\b")){Add(needed);}
            }
            all.Add(view);
        }
    }

    /// <summary>取り込み元の利用者。終わったら消す。</summary>
    private sealed class Origin:IAsyncDisposable{
        internal string Name{get;}="seamless_"+Guid.NewGuid().ToString("N");
        private readonly OracleConnection connection=Connect();
        private bool created;
        internal static OracleConnection Connect(bool open=true){
            var result=new OracleConnection(new OracleConnectionStringBuilder(Environment.GetEnvironmentVariable(ExternalOracleFactAttribute.Variable)!){Pooling=false}.ConnectionString);
            if(open){result.Open();}
            return result;
        }
        internal static async Task<Origin> CreateAsync(params string[] statements){
            var result=new Origin();
            try{
                await result.Run("CREATE USER \""+result.Name+"\" NO AUTHENTICATION");
                result.created=true;
                await result.Run("GRANT UNLIMITED TABLESPACE TO \""+result.Name+"\"");
                await result.Run("ALTER SESSION SET CURRENT_SCHEMA=\""+result.Name+"\"");
                foreach(var statement in statements){
                    try{await result.Run(statement);}catch(OracleException error){throw new InvalidOperationException(statement+"\n"+error.Message,error);}
                }
                await result.Run("COMMIT");
                // 表の形を変えた直後に始めた読むだけの取引は、ORA-01466 で断られる。Oracle は、変えた時刻を秒の単位で比べる。
                await Task.Delay(2000);
                return result;
            }catch{
                await result.DisposeAsync();
                throw;
            }
        }
        internal async Task Run(string sql){
            await using var command=new OracleCommand(sql,this.connection);
            await command.ExecuteNonQueryAsync();
        }
        /// <summary>答えを、行の順をそろえた文字にする。</summary>
        internal async Task<string> RunAsync(string sql){
            await using var command=new OracleCommand(sql,this.connection){InitialLOBFetchSize=-1};
            try{
                await using var reader=await command.ExecuteReaderAsync();
                var rows=new List<string>();
                // 接続の部品に型を任せると、桁の少ない小数が float になる。
                while(await reader.ReadAsync()){rows.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>Imported.Text(reader.IsDBNull(index)?null:reader.GetDataTypeName(index).StartsWith("Binary",StringComparison.Ordinal)||reader.GetProviderSpecificValue(index) is not Oracle.ManagedDataAccess.Types.OracleDecimal number?reader.GetValue(index):number.Value))));}
                return Imported.Table(Enumerable.Range(0,reader.FieldCount).Select(reader.GetName),rows);
            }catch(OracleException error){return "エラー "+error.Message.Split('\n')[0];}
        }
        /// <summary>手続きを呼ぶ。返した行、結果を受け取る引数、出力した文を、順に返す。</summary>
        internal async Task<string> CallAsync(string procedure,string written,string? schema=null){
            var types=new Dictionary<int,string>();
            await using(var asked=new OracleCommand("SELECT position,data_type FROM all_arguments WHERE owner=:owner AND object_name=:name AND package_name IS NULL AND data_level=0 AND data_type IS NOT NULL",this.connection){BindByName=true}){
                asked.Parameters.Add("owner",schema??this.Name);
                asked.Parameters.Add("name",procedure.ToUpperInvariant());
                await using var reader=await asked.ExecuteReaderAsync();
                while(await reader.ReadAsync()){types.Add((int)reader.GetDecimal(0),reader.GetString(1));}
            }
            await using var command=new OracleCommand{Connection=this.connection,BindByName=true};
            var (declared,given,after)=(new List<string>(),new List<string>(),new List<string>());
            foreach(var (text,index) in Arguments(written).Select(static (text,index)=>(text,index+1))){
                if(text=="cursor"){
                    // 書き出した手続きは、行を、受け取る引数なしで返す。
                    if(schema is not null){continue;}
                    given.Add(":r"+index);
                    command.Parameters.Add("r"+index,OracleDbType.RefCursor,System.Data.ParameterDirection.Output);
                }else if(text.StartsWith('@')){
                    var type=types[index];
                    declared.Add($"v{index} {(type is "VARCHAR2" or "NVARCHAR2"?type+(type=="VARCHAR2"?"(4000)":"(2000)"):type=="BINARY_INTEGER"?"PLS_INTEGER":type)}{(text.Length==1?"":":="+text[1..])};");
                    given.Add("v"+index);
                    after.Add($":o{index}:=v{index};");
                    command.Parameters.Add(new OracleParameter("o"+index,type switch{"VARCHAR2" or "NVARCHAR2"=>OracleDbType.Varchar2,"DATE"=>OracleDbType.Date,['T','I','M','E','S','T','A','M','P',..]=>OracleDbType.TimeStamp,_=>OracleDbType.Decimal},System.Data.ParameterDirection.Output){Size=4000});
                }else{given.Add(text);}
            }
            await this.Run("BEGIN DBMS_OUTPUT.DISABLE; DBMS_OUTPUT.ENABLE; END;");
            command.CommandText=$"DECLARE {string.Concat(declared)} BEGIN {(schema is null?"":$"\"{schema}\".")}{procedure}({string.Join(",",given)}); {string.Concat(after)} END;";
            var results=new List<string>();
            try{await command.ExecuteNonQueryAsync();}catch(OracleException error){
                // 書き出した手続きのエラーは、元の番号を文の中に持つ。
                return error.Number==20998&&global::System.Text.RegularExpressions.Regex.Match(error.Message,@"Number (\d+), State \d+: ([^\n]*)") is{Success:true} original?Meaning(int.Parse(original.Groups[1].Value,CultureInfo.InvariantCulture),original.Groups[2].Value):Meaning(error.Number,error.Message);
            }
            foreach(var cursor in command.Parameters.Cast<OracleParameter>().Where(static parameter=>parameter.OracleDbType==OracleDbType.RefCursor).Select(static parameter=>(Oracle.ManagedDataAccess.Types.OracleRefCursor)parameter.Value).Concat(command.ImplicitRefCursors??[])){
                await using var reader=cursor.GetDataReader();
                var rows=new List<string>();
                while(await reader.ReadAsync()){rows.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>Imported.Text(reader.IsDBNull(index)?null:reader.GetDataTypeName(index)=="Decimal"?reader.GetDecimal(index):reader.GetValue(index)))));}
                results.Add(string.Join(",",Enumerable.Range(0,reader.FieldCount).Select(reader.GetName))+"\n"+string.Join("\n",rows));
            }
            foreach(var parameter in command.Parameters.Cast<OracleParameter>().Where(static parameter=>parameter.OracleDbType!=OracleDbType.RefCursor)){
                results.Add(Imported.Text(parameter.Value switch{
                    Oracle.ManagedDataAccess.Types.OracleDecimal{IsNull:false} number=>number.Value,
                    Oracle.ManagedDataAccess.Types.OracleString{IsNull:false} text=>text.Value,
                    Oracle.ManagedDataAccess.Types.OracleTimeStamp{IsNull:false} moment=>moment.Value,
                    Oracle.ManagedDataAccess.Types.OracleDate{IsNull:false} day=>day.Value,
                    _=>null
                }));
            }
            await using var spoken=new OracleCommand("BEGIN DBMS_OUTPUT.GET_LINE(:line,:status); END;",this.connection){BindByName=true};
            var line=spoken.Parameters.Add(new OracleParameter("line",OracleDbType.Varchar2,System.Data.ParameterDirection.Output){Size=4000});
            var status=spoken.Parameters.Add(new OracleParameter("status",OracleDbType.Int32,System.Data.ParameterDirection.Output));
            while(true){
                await spoken.ExecuteNonQueryAsync();
                if(status.Value.ToString()!="0"){break;}
                results.Add(line.Value.ToString()!);
            }
            return string.Join("\n----\n",results);
        }
        public async ValueTask DisposeAsync(){
            if(this.created){await this.Run("DROP USER \""+this.Name+"\" CASCADE");}
            await this.connection.DisposeAsync();
        }
    }
    /// <summary>実物の Oracle から、製品と同じ道で取り込んだメモリ上の DB。ビューを SQL で読み、実物と同じ形の文字で答えを返す。</summary>
    private sealed class Imported:IDisposable{
        private readonly ManagedLoadContext context=new();
        private readonly DatabaseContainer database;
        private readonly SqlExecutionEngine engine;
        private readonly SessionContext session;
        private readonly Origin origin;
        // 取り込めたビュー。
        private readonly string[] views;
        internal IReadOnlyList<CompatibilityIssue> Issues{get;}
        private readonly string root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??Path.GetTempPath(),"oracle-imported-"+Guid.NewGuid().ToString("N"));

        internal static async Task<Imported> CreateAsync(Origin origin){
            await using var reader=Origin.Connect();
            return new(origin,await OracleCatalogReader.ReadAsync(reader,OracleVendor.Command,origin.Name));
        }
        private Imported(Origin origin,DatabaseCatalog catalog){
            this.origin=origin;
            var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog,new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=true});
            this.Issues=generated.Compatibility;
            this.views=[..catalog.Schemas.SelectMany(static schema=>schema.Views).Select(static view=>view.Name).Except(this.Issues.Where(IsRefusal).Select(static issue=>issue.Name))];
            using var build=new RuntimeCompiler().Compile(new("oracle-definitions",[..generated.Files.Select(static file=>new SourceFile(file.RelativePath,file.Content))],[]));
            Assert.True(build.AssemblyBytes.Length>0,string.Join("\n",build.Result.Diagnostics.Where(static item=>item.Severity=="Error").Select(item=>$"{item.Message} {item.Path} {generated.Files.FirstOrDefault(file=>file.RelativePath==item.Path)?.Content.Substring(item.Start,item.Length)}")));
            using var image=new MemoryStream(build.AssemblyBytes);
            var type=this.context.LoadFromStream(image).GetType(generated.TypeFullName,true)!;
            this.database=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.OnStorage(Path.Combine(this.root,"data")) with{TemporaryDirectory=Path.Combine(this.root,"temporary"),RecordSerialization=DatabaseRecordSerialization.CanonicalV1}])!;
            using(var source=new OracleImportSource(Origin.Connect(false),OracleVendor.Command,origin.Name,generated.Tables,true,default)){
                source.StageForImport(catalog,static ()=>false,static (_,_)=>{},default);
                _=GeneratedDatabaseLoader.Load(this.database,generated.Tables,source);
            }
            var published=SeamlessCatalogReader.Read(type);
            var registry=new DatabaseRegistry();
            registry.Register("imported",new InProcessDatabaseAdapter(this.database,catalog:published.Catalog),views:[..published.Views.Select(static view=>new DatabaseViewDefinition(view.Schema,view.Name,null,[]))],defaultCollation:catalog.DefaultCollation);
            this.engine=new(registry);
            this.session=new(1,"imported");
        }
        internal static bool IsRefusal(CompatibilityIssue issue)=>issue.Code=="ORACLE_VIEW"||issue.Code.StartsWith("SQLT",StringComparison.Ordinal);
        internal string Run(string sql){
            try{
                var result=this.engine.Execute(sql,this.session);
                return Table(result.Columns.Select(static column=>column.Name),result.Rows.Select(static row=>string.Join("|",row.Select(Text))));
            }catch(Exception error) when(error is SqlQueryException or SqlFunctionException){return "エラー "+error.Message;}
        }
        /// <summary>取り込んだ C# を、実物の Oracle へもう一度書き出す。書いたビューの答えを、元のビューの答えと比べる。</summary>
        internal async Task<(int Compared,string[] Problems)> GoesOutAgain(Func<string,Task>? compare=null){
            await using var target=new Server();
            var exported=SeamlessCatalogReader.Read(this.database.GetType());
            var request=new DatabaseExportOptions(vendor.Resolve(Server.Request,new Credentials()).ConnectionString,target.Name);
            var problems=new List<string>();
            // 書き出しの部品は、DB を受け取る製品の口。
#pragma warning disable SDB010
            var failures=new List<ExportFailure>();
            vendor.Exporter.Prepare(exported,request,this.database,failures,default);
            if(failures.Count!=0){return(0,[..failures.Select(static failure=>"書き出し "+failure.Object+": "+failure.Reason)]);}
            await vendor.Exporter.ExportAsync(this.database,exported,request,null,null,default);
#pragma warning restore SDB010
            var written=this.views.Where(view=>!request.ExcludedViews.Contains("dbo."+view)).ToArray();
            foreach(var view in written){
                var (expected,actual)=(await this.origin.RunAsync($"SELECT * FROM \"{view}\""),await this.origin.RunAsync($"SELECT * FROM \"{target.Name}_dbo\".\"{view}\""));
                if(expected!=actual){problems.Add($"もう一度書き出した {view}\n  元   {expected.Replace("\n"," / ",StringComparison.Ordinal)}\n  結果 {actual.Replace("\n"," / ",StringComparison.Ordinal)}\n");}
            }
            if(compare is not null){await compare(target.Name+"_dbo");}
            return(written.Length,[..problems]);
        }
        internal static string Table(IEnumerable<string> names,IEnumerable<string> rows)=>string.Join(",",names)+"\n"+string.Join("\n",rows.Order(StringComparer.Ordinal));
        internal static string Text(object? value)=>SqlServerImportSource.ToSqlValue(value) switch{
            null or DBNull=>"NULL",
            bool flag=>flag?"1":"0",
            string text=>"'"+text+"'",
            decimal number=>number.ToString("0.############################",CultureInfo.InvariantCulture),
            byte[] bytes=>"0x"+Convert.ToHexString(bytes),
            DateTime moment=>moment.ToString("yyyy-MM-ddTHH:mm:ss.ffffff",CultureInfo.InvariantCulture),
            double or float=>Convert.ToDouble(value,CultureInfo.InvariantCulture).ToString("G15",CultureInfo.InvariantCulture),
            IFormattable number=>number.ToString(null,CultureInfo.InvariantCulture),
            var other=>other.ToString()!
        };
        public void Dispose(){
            this.session.Dispose();
            this.database.Dispose();
            this.context.Unload();
            if(Directory.Exists(this.root)){Directory.Delete(this.root,true);}
        }
    }
}
