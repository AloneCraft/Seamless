-- MySQL 8.4 の実物で、設計書の 4 章を確かめる。使い捨てのサーバーだけで流すこと。
-- 流し方: mysql -u root --default-character-set=utf8mb4 < check.sql
-- 最後に、見込みと違った行(0行なら全部合っている)と、合計を出す。seamless_check という DB を作り、最後に消す。
-- 同じ名前の DB があれば、最初の CREATE DATABASE で止まる(前からある物は消さない)。
CREATE DATABASE seamless_check CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
USE seamless_check;
SET SESSION sql_mode='ONLY_FULL_GROUP_BY,STRICT_TRANS_TABLES,NO_ZERO_IN_DATE,NO_ZERO_DATE,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION';
CREATE TABLE results(id int AUTO_INCREMENT PRIMARY KEY,setting varchar(20),item varchar(200),expected varchar(500),actual varchar(500)) COLLATE utf8mb4_0900_bin;
CREATE TABLE n(id int PRIMARY KEY,a int,b int,p decimal(9,2),t varchar(20),u int unsigned);
INSERT INTO n VALUES(1,7,2,10.00,'12',1),(2,-7,2,-10.00,'abc',2),(3,7,0,9901924.30,'',3),(4,-2147483648,-1,20.00,'1.5',0),(5,NULL,NULL,NULL,NULL,NULL);
CREATE TABLE w(id int PRIMARY KEY,v int);
DELIMITER //
-- 設計書 4-1 の補助の関数。上の厳しい sql_mode を覚えて作られる。
CREATE FUNCTION seamless__int(v decimal(65,0)) RETURNS int DETERMINISTIC NO SQL
BEGIN IF v>2147483647 OR v<-2147483648 THEN SIGNAL SQLSTATE '22003' SET MYSQL_ERRNO=1264,MESSAGE_TEXT='int の範囲を超えました。'; END IF; RETURN v; END//
CREATE FUNCTION seamless__nonzero(v decimal(65,20)) RETURNS decimal(65,20) DETERMINISTIC NO SQL
BEGIN IF v=0 THEN SIGNAL SQLSTATE '22012' SET MYSQL_ERRNO=1365,MESSAGE_TEXT='0 で割りました。'; END IF; RETURN v; END//
CREATE FUNCTION seamless__toint(v longtext) RETURNS int DETERMINISTIC NO SQL RETURN v//
-- 式を SELECT で1つ流し、値かエラーの番号を記録する。式の前に sql_mode を替える。
CREATE PROCEDURE note(m varchar(200),item varchar(200),expected varchar(500),stmt longtext)
BEGIN
  DECLARE e int;
  DECLARE CONTINUE HANDLER FOR SQLEXCEPTION BEGIN GET STACKED DIAGNOSTICS CONDITION 1 e=MYSQL_ERRNO; END;
  SET SESSION sql_mode=m; SET @r=NULL,@s=stmt;
  PREPARE x FROM @s;
  IF e IS NULL THEN EXECUTE x; END IF;
  SET SESSION sql_mode='STRICT_TRANS_TABLES';
  INSERT INTO results(setting,item,expected,actual) VALUES(IF(m LIKE 'ONLY_FULL%','初期値',IF(m='','空',m)),item,expected,IF(e IS NULL,IFNULL(@r,'NULL'),CONCAT('ERR ',e)));
END//
-- 3つの sql_mode で同じ答えになる物。
CREATE PROCEDURE same(item varchar(200),expected varchar(500),expr longtext)
BEGIN
  DECLARE s longtext DEFAULT CONCAT('SELECT ',expr,' INTO @r');
  CALL note(@@GLOBAL.sql_mode,item,expected,s); CALL note('',item,expected,s); CALL note('ANSI',item,expected,s);
END//
CREATE PROCEDURE keep_on_error() BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN END; INSERT INTO w VALUES(1,1); INSERT INTO w VALUES(2,2),(1,9); INSERT INTO w VALUES(3,3); END//
CREATE PROCEDURE nested() BEGIN START TRANSACTION; INSERT INTO w VALUES(20,1); COMMIT; END//
CREATE PROCEDURE twice() BEGIN CREATE TEMPORARY TABLE tt(a int); SELECT count(*) INTO @r FROM tt x JOIN tt y; END//
CREATE PROCEDURE twice_cte() BEGIN CREATE TEMPORARY TABLE IF NOT EXISTS tt(a int); WITH c AS (SELECT DISTINCT a FROM tt) SELECT count(*) INTO @r FROM c x JOIN c y; END//
CREATE PROCEDURE big_number() BEGIN SIGNAL SQLSTATE '45000' SET MYSQL_ERRNO=70000; END//
CREATE PROCEDURE clamp(a int) BEGIN SET @r=a; END//
DELIMITER ;
SET @normal=@@GLOBAL.sql_mode;

-- 1. 計算 ---------------------------------------------------------------
CALL same('整数の /','3.5000 -3.5000','CONCAT_WS('' '',7/2,-7/2)');
CALL same('DIV と MOD は 0 の方向','3 -3 -3 -1 1','CONCAT_WS('' '',7 DIV 2,-7 DIV 2,7 DIV -2,-7 MOD 2,7 MOD -2)');
CALL same('0 での割り算は NULL','4','(1/0 IS NULL)+(1 DIV 0 IS NULL)+(1 MOD 0 IS NULL)+(1e0/0 IS NULL)');
CALL same('int の桁あふれは起きない','2147483648','(SELECT -a FROM n WHERE id=4)');
CALL same('bigint の桁あふれはエラー','ERR 1690','9223372036854775807+1');
CALL same('double の桁あふれはエラー','ERR 1690','1e308*10');
CALL same('符号の無い列から引いて負になるとエラー','ERR 1690','(SELECT u-1 FROM n WHERE id=4)');
CALL same('AVG(int) は小数','1','(SELECT AVG(a)<>TRUNCATE(AVG(a),0) FROM n)');
CREATE TABLE q AS SELECT 20.00/3 v;
CALL same('小数の /、表に入れると6桁に丸める','6.666667','(SELECT v FROM q)');
CALL same('小数の /、変数に入れると9桁で切り捨て','6.666666666','20.00/3');
CALL same('小数の CAST は、入らない値を最大の値に替える','999.9','CAST(12345.67 AS DECIMAL(4,1))');
CALL same('ROUND は小数なら四捨五入、浮動小数なら偶数へ','3 -3 2 4','CONCAT_WS('' '',ROUND(2.5),ROUND(-2.5),ROUND(2.5e0),ROUND(3.5e0))');
CALL same('CAST(… AS SIGNED) は四捨五入','2 -2','CONCAT_WS('' '',CAST(1.9 AS SIGNED),CAST(-1.5 AS SIGNED))');
CALL same('CAST(文字 AS SIGNED) はエラーにならない','0 0 1','CONCAT_WS('' '',CAST(''abc'' AS SIGNED),CAST('''' AS SIGNED),CAST(''1.9'' AS SIGNED))');
CALL note(@normal,'|| は「または」','1','SELECT 1=1||0=2 INTO @r');
CALL note('ANSI','ANSI の || は文字の連結','ab','SELECT ''a''||''b'' INTO @r');
CALL same('!! は空白の有無で変わる','0 1 1','CONCAT_WS('' '',!!2,! ! 2,!(!2))');
CALL same('単項の - は ^ より先','1 0','CONCAT_WS('' '',(-1^1)=((-1)^1),(-1^1)=-(1^1))');
CALL same('^ は * より先、AND は XOR より先','9 1','CONCAT_WS('' '',2^1*3,1 XOR 1 AND 0)');
-- 2. 補助の関数 ---------------------------------------------------------
CALL same('範囲の検査','-7','(SELECT seamless__int(-a) FROM n WHERE id=1)');
CALL same('範囲の検査、超えたとき','ERR 1264','(SELECT seamless__int(-a) FROM n WHERE id=4)');
CALL same('範囲の検査、bigint も超えたとき','ERR 1264','seamless__int(99999999999999999999)');
CALL same('0 で割るとエラー','ERR 1365','(SELECT a DIV seamless__nonzero(b) FROM n WHERE id=3)');
CALL same('文字から数へ','12','(SELECT seamless__toint(t) FROM n WHERE id=1)');
CALL same('文字から数へ、読めないとき','ERR 1366','(SELECT seamless__toint(t) FROM n WHERE id=2)');
CALL same('文字から数へ、空の文字(SQL Server は 0)','ERR 1366','(SELECT seamless__toint(t) FROM n WHERE id=3)');
CALL same('文字から数へ、1.5(SQL Server はエラー)','2','(SELECT seamless__toint(t) FROM n WHERE id=4)');
CREATE VIEW negate AS SELECT id,seamless__int(-a) r FROM n;
CALL same('ビューから呼ぶ','ERR 1264','(SELECT SUM(r) FROM negate)');
CALL note('','呼ぶ側の設定が空だと、手続きの引数は黙って最大の値になる','2147483647','CALL clamp(3000000000)');
CALL note(@normal,'呼ぶ側の設定が厳しければ、引数でエラー','ERR 1264','CALL clamp(3000000000)');
SET SESSION sql_mode=@normal;
-- 3. 小数の割り算。SQL Server の答えは PostgreSQL の下調べで測った物 ------
SET @a='(SELECT ((x-MOD(x,b))/b)*0.0000000000001 FROM (SELECT CAST(9901924.30 AS DECIMAL(9,2))*10000000000000 x,24 b) q)';
SET @b='(SELECT ((x-MOD(x,b))/b)*0.0000000000001 FROM (SELECT CAST(562786474983002.75 AS DECIMAL(24,2))*10000000000000 x,687611 b) q)';
SET @c='(SELECT ((x-MOD(x,b))/b)*0.000001 FROM (SELECT CAST(1341026672.1239568961 AS DECIMAL(38,10))*1000000 x,CAST(407235551814.1381403296 AS DECIMAL(38,10)) b) q)';
SET SESSION div_precision_increment=0; CALL same('小数の割り算、増分 0','1 1 1',CONCAT('CONCAT_WS('' '',',@a,'=412580.1791666666666,',@b,'=818466363.9514242064190,',@c,'=0.003292)'));
SET SESSION div_precision_increment=30; CALL same('小数の割り算、増分 30','1 1 1',CONCAT('CONCAT_WS('' '',',@a,'=412580.1791666666666,',@b,'=818466363.9514242064190,',@c,'=0.003292)'));
SET SESSION div_precision_increment=4; CALL same('小数の割り算、増分 4','1 1 1',CONCAT('CONCAT_WS('' '',',@a,'=412580.1791666666666,',@b,'=818466363.9514242064190,',@c,'=0.003292)'));
-- 4. 文字 ---------------------------------------------------------------
CALL same('後ろの空白 bin/0900_bin/0900_as_ci','1 0 0','CONCAT_WS('' '',''a''=''a '' COLLATE utf8mb4_bin,''a''=''a '' COLLATE utf8mb4_0900_bin,''a''=''a '' COLLATE utf8mb4_0900_as_ci)');
CALL same('0900_as_ci で大文字、仮名、全角','1 1 1 0','CONCAT_WS('' '',''a''=''A'' COLLATE utf8mb4_0900_as_ci,''か''=''カ'' COLLATE utf8mb4_0900_as_ci,''A''=''Ａ'' COLLATE utf8mb4_0900_as_ci,''a''=''á'' COLLATE utf8mb4_0900_as_ci)');
CALL same('絵文字と全角の順が C# と逆','0','_utf8mb4 X''F09F9880''<_utf8mb4 X''EFBCA1'' COLLATE utf8mb4_0900_bin');
CALL same('UTF-16 のバイト列なら C# と同じ順','1','CAST(CONVERT(_utf8mb4 X''F09F9880'' USING utf16) AS BINARY)<CAST(CONVERT(_utf8mb4 X''EFBCA1'' USING utf16) AS BINARY)');
CALL same('文字数','1 2','CONCAT_WS('' '',CHAR_LENGTH(_utf8mb4 X''F09F9880''),LENGTH(CONVERT(_utf8mb4 X''F09F9880'' USING utf16)) DIV 2)');
CALL same('REPLACE は大文字と小文字を区別する','axa','REPLACE(''aAa'' COLLATE utf8mb4_0900_ai_ci,''A'',''x'')');
CALL same('SUBSTRING の 0 文字目は空','[]','CONCAT(''['',SUBSTRING(''abc'',0,2),'']'')');
CREATE TABLE f(c char(5)); INSERT INTO f VALUES('ab ');
CALL same('char は後ろの空白が消える。RPAD で戻る','[ab] [ab   ]','(SELECT CONCAT(''['',c,''] ['',RPAD(c,5,'' ''),'']'') FROM f)');
-- 5. 日時 ---------------------------------------------------------------
CREATE TABLE d(id int,a datetime(6),c datetime);
INSERT INTO d VALUES(1,'2024-02-29 12:34:56.1234567','2024-02-29 12:34:56.5'),(2,'0001-01-01','0999-01-01'),(3,'9999-12-31 23:59:59.999999',NULL);
CALL same('7桁目は丸める','2024-02-29 12:34:56.123457','(SELECT a FROM d WHERE id=1)');
CALL same('0001年も入る','0001-01-01 00:00:00.000000 1 738885','(SELECT CONCAT_WS('' '',a,YEAR(a),DATEDIFF(''2024-01-01'',a)) FROM d WHERE id=2)');
CALL same('最大の日付に1日足すと NULL','NULL','DATE_ADD(''9999-12-31'',INTERVAL 1 DAY)');
CALL note(@normal,'丸めて範囲を出る日時','ERR 1441','INSERT INTO d VALUES(4,''9999-12-31 23:59:59.9999999'',NULL)');
CALL note(@normal,'0000-00-00','ERR 1292','INSERT INTO d VALUES(4,''0000-00-00'',NULL)');
CALL note('','設定が空なら 0000-00-00 が入る','NULL','INSERT INTO d VALUES(4,''0000-00-00'',NULL)');
-- 6. 表と制約 -----------------------------------------------------------
SET SESSION sql_mode=@normal;
CALL note(@normal,'小数は30桁まで','ERR 1425','CREATE TABLE z(a decimal(38,36))');
CALL note(@normal,'長い文字の列は主キーにできない','ERR 1071','CREATE TABLE z(a varchar(800) PRIMARY KEY)');
CALL note(@normal,'varchar の合計は 65535 バイトまで','ERR 1118','CREATE TABLE z(a varchar(16000),b varchar(16000))');
CREATE TABLE k(id int PRIMARY KEY,a int,b int,UNIQUE(a)); INSERT INTO k VALUES(1,NULL,1),(2,NULL,1);
CALL same('一意の制約に NULL が2つ入る','2','(SELECT count(*) FROM k)');
CREATE TABLE k2(id int PRIMARY KEY,a int,b int,UNIQUE u((IFNULL(a,0)),(a IS NULL),(IFNULL(b,0)),(b IS NULL))); INSERT INTO k2 VALUES(1,NULL,1),(2,0,1),(3,NULL,NULL),(4,1,NULL);
CALL note(@normal,'式の索引なら2つ目の NULL を断る','ERR 1062','INSERT INTO k2 VALUES(5,NULL,1)');
CREATE TABLE e(a int CHECK(a>0),b int REFERENCES n(id)); INSERT INTO e(b) VALUES(99);
CALL same('列に書いた REFERENCES は黙って無視される','1','(SELECT count(*) FROM e)');
CALL note(@normal,'CHECK は効く','ERR 3819','INSERT INTO e VALUES(0,1)');
CALL note(@normal,'自動の番号は主キーか索引が要る','ERR 1075','CREATE TABLE z(a int AUTO_INCREMENT)');
CREATE TABLE s(a int,b int); INSERT INTO s VALUES(1,2); UPDATE s SET a=b,b=a;
CALL same('SET a=b,b=a は入れ替わらない(SQL Server は 2 1)','2 2','(SELECT CONCAT_WS('' '',a,b) FROM s)');
CALL note(@normal,'書き換える表を副問い合わせで読む','ERR 1093','DELETE FROM s WHERE a IN(SELECT b FROM s)');
-- 7. 問い合わせの形 -----------------------------------------------------
CALL note(@normal,'FULL OUTER JOIN は無い','ERR 1064','SELECT count(*) FROM n x FULL OUTER JOIN n y ON x.id=y.id INTO @r');
CALL note(@normal,'別名の無い FULL JOIN は、FULL を別名と読む','2','SELECT count(*) FROM n FULL JOIN k ON FULL.id=k.id INTO @r');
CALL note(@normal,'GROUP BY ROLLUP(…) も書ける','5','SELECT count(*) FROM (SELECT a FROM n GROUP BY ROLLUP(a)) q INTO @r');
CALL note(@normal,'LATERAL は使える','4','SELECT count(*) FROM n a JOIN LATERAL(SELECT id FROM n b WHERE b.id>a.id LIMIT 1) x ON TRUE INTO @r');
CALL note(@normal,'2行返す副問い合わせ','ERR 1242','SELECT (SELECT id FROM n) INTO @r');
-- 8. 手続きと取引 -------------------------------------------------------
CALL keep_on_error();
CALL same('失敗した文だけが戻り、前の書き込みは残る','1','(SELECT GROUP_CONCAT(id) FROM w)');
DELETE FROM w; START TRANSACTION; INSERT INTO w VALUES(10,1); CALL nested(); ROLLBACK;
CALL same('内側の START TRANSACTION が外側を確定する','10,20','(SELECT GROUP_CONCAT(id ORDER BY id) FROM w)');
DELETE FROM w; START TRANSACTION; INSERT INTO w VALUES(1,1); CREATE TABLE made(a int); ROLLBACK;
CALL same('表を作ると確定する','1','(SELECT count(*) FROM w)');
DELETE FROM w; START TRANSACTION; INSERT INTO w VALUES(1,1); CREATE TEMPORARY TABLE tmp(a int); ROLLBACK;
CALL same('一時表なら確定しない。一時表は残る','0 0','CONCAT_WS('' '',(SELECT count(*) FROM w),(SELECT count(*) FROM tmp))');
CALL note(@normal,'同じ一時表を2回読む','ERR 1137','CALL twice()');
CALL note(@normal,'CTE に替えても同じ','ERR 1137','CALL twice_cte()');
CALL note(@normal,'SIGNAL の番号は 65535 まで','ERR 1231','CALL big_number()');
SET SESSION sql_mode=@normal;

SELECT setting,item,expected,actual FROM results WHERE expected<>actual ORDER BY id;
SELECT count(*) AS total,SUM(expected=actual) AS matched,SUM(expected<>actual) AS differed FROM results;
DROP DATABASE seamless_check;
