using SqlParser;
using SqlParser.Dialects;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>今入っている SqlParserCS が、MySQL の文をどこまで読めるかを測る。文はこの試験のために書いた。MySQL は要らない。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlParser(ITestOutputHelper output){
    /// <summary>読めるかどうかと、読んだ木から書き直した文を並べる。書き直しが元と違う物は、読み違いか情報の落ちである。</summary>
    [Fact,Trait("Category","Unit")]
    public void Parse(){
        var totals=new SortedDictionary<string,(int Read,int All)>(StringComparer.Ordinal);
        foreach(var (group,name,sql) in Statements){
            var (state,text)=Read(sql);
            var (read,all)=totals.GetValueOrDefault(group);
            totals[group]=(read+(state=="読めない"?0:1),all+1);
            output.WriteLine($"{group}|{name}|{state}|{text.ReplaceLineEndings(" ")}");
        }
        foreach(var (group,(read,all)) in totals){output.WriteLine($"計|{group}|{read}/{all}");}
        Assert.Equal(Statements.Length,totals.Values.Sum(static total=>total.All));
    }
    private static (string State,string Text) Read(string sql){
        try{
            var statements=new SqlQueryParser().Parse(sql.AsSpan(),new MySqlDialect());
            var again=string.Join("; ",statements.Select(static statement=>statement.ToSql()));
            return (Plain(again)==Plain(sql)?"同じ":"変わる",again);
        }catch(Exception error) when(error is ParserException or TokenizeException or NotImplementedException){return ("読めない",error.Message);}
        static string Plain(string text)=>string.Concat(text.Where(static character=>!char.IsWhiteSpace(character)&&character!=';')).ToUpperInvariant();
    }
    private static readonly (string Group,string Name,string Sql)[] Statements=[
        ("1 問い合わせ","結合と並べ替え","SELECT o.Id, c.Name FROM Orders AS o INNER JOIN Customers AS c ON c.Id = o.CustomerId WHERE o.Total > 10 ORDER BY o.Id DESC LIMIT 5"),
        ("1 問い合わせ","LIMIT の古い書き方","SELECT Id FROM Orders ORDER BY Id LIMIT 10, 5"),
        ("1 問い合わせ","整数の割り算","SELECT Id DIV 2 FROM Orders"),
        ("1 問い合わせ","余り","SELECT Id MOD 2, Id % 2 FROM Orders"),
        ("1 問い合わせ","NULL を等しいとみなす比較","SELECT Id FROM Orders WHERE Note <=> NULL"),
        ("1 問い合わせ","|| は OR","SELECT Id FROM Orders WHERE Id = 1 || Id = 2"),
        ("1 問い合わせ","&& は AND","SELECT Id FROM Orders WHERE Id = 1 && Total = 2"),
        ("1 問い合わせ","XOR","SELECT Id FROM Orders WHERE (Id = 1) XOR (Total = 2)"),
        ("1 問い合わせ","! の優先順位","SELECT ! Id = 1 FROM Orders"),
        ("1 問い合わせ","二重引用符の文字","SELECT \"abc\" FROM Orders"),
        ("1 問い合わせ","逆斜線の文字","SELECT 'a\\'b' FROM Orders"),
        ("1 問い合わせ","16進の値","SELECT X'4D7953', 0x4D FROM Orders"),
        ("1 問い合わせ","文字集合つきの文字","SELECT _utf8mb4'abc' COLLATE utf8mb4_0900_as_cs"),
        ("1 問い合わせ","型変換","SELECT CAST(Total AS SIGNED), CAST(Total AS UNSIGNED), CAST(Total AS DECIMAL(10,2)), CAST(Total AS CHAR(5)) FROM Orders"),
        ("1 問い合わせ","CONVERT USING","SELECT CONVERT(Name USING utf8mb4) FROM Customers"),
        ("1 問い合わせ","CONVERT 型","SELECT CONVERT(Total, SIGNED) FROM Orders"),
        ("1 問い合わせ","日付の間隔","SELECT OrderedAt + INTERVAL 1 DAY, DATE_ADD(OrderedAt, INTERVAL 1 MONTH) FROM Orders"),
        ("1 問い合わせ","EXTRACT","SELECT EXTRACT(YEAR FROM OrderedAt) FROM Orders"),
        ("1 問い合わせ","TIMESTAMPDIFF","SELECT TIMESTAMPDIFF(DAY, OrderedAt, ShippedAt) FROM Orders"),
        ("1 問い合わせ","IF と IFNULL","SELECT IF(Total > 1, 'a', 'b'), IFNULL(Note, '') FROM Orders"),
        ("1 問い合わせ","GROUP_CONCAT","SELECT GROUP_CONCAT(DISTINCT Name ORDER BY Name DESC SEPARATOR ';') FROM Customers"),
        ("1 問い合わせ","WITH ROLLUP","SELECT CustomerId, SUM(Total) FROM Orders GROUP BY CustomerId WITH ROLLUP"),
        ("1 問い合わせ","窓関数","SELECT ROW_NUMBER() OVER (PARTITION BY CustomerId ORDER BY Id) FROM Orders"),
        ("1 問い合わせ","再帰 CTE","WITH RECURSIVE n (v) AS (SELECT 1 UNION ALL SELECT v + 1 FROM n WHERE v < 5) SELECT v FROM n"),
        ("1 問い合わせ","LATERAL","SELECT o.Id, x.m FROM Orders AS o INNER JOIN LATERAL (SELECT MAX(i.Id) AS m FROM Items AS i WHERE i.OrderId = o.Id) AS x ON TRUE"),
        ("1 問い合わせ","STRAIGHT_JOIN","SELECT o.Id FROM Orders AS o STRAIGHT_JOIN Items AS i ON i.OrderId = o.Id"),
        ("1 問い合わせ","索引の指示","SELECT Id FROM Orders USE INDEX (IX_Orders) WHERE Id = 1"),
        ("1 問い合わせ","REGEXP","SELECT Id FROM Customers WHERE Name REGEXP '^a'"),
        ("1 問い合わせ","LIKE の ESCAPE","SELECT Id FROM Customers WHERE Name LIKE 'a!%' ESCAPE '!'"),
        ("1 問い合わせ","JSON の矢印","SELECT Doc->'$.a', Doc->>'$.a' FROM Documents"),
        ("1 問い合わせ","ロック","SELECT Id FROM Orders WHERE Id = 1 FOR UPDATE"),
        ("1 問い合わせ","利用者の変数","SELECT @total := @total + Total FROM Orders"),
        ("1 問い合わせ","INTERSECT と EXCEPT","SELECT Id FROM Orders INTERSECT SELECT Id FROM Items EXCEPT SELECT Id FROM Customers"),
        ("1 問い合わせ","BINARY","SELECT Id FROM Customers WHERE BINARY Name = 'a'"),
        ("2 書き込み","複数行の追加","INSERT INTO Orders (Id, Total) VALUES (1, 2), (3, 4)"),
        ("2 書き込み","重複なら更新","INSERT INTO Orders (Id, Total) VALUES (1, 2) ON DUPLICATE KEY UPDATE Total = VALUES(Total)"),
        ("2 書き込み","追加の別名","INSERT INTO Orders (Id, Total) VALUES (1, 2) AS n ON DUPLICATE KEY UPDATE Total = n.Total"),
        ("2 書き込み","INSERT IGNORE","INSERT IGNORE INTO Orders (Id) VALUES (1)"),
        ("2 書き込み","REPLACE","REPLACE INTO Orders (Id, Total) VALUES (1, 2)"),
        ("2 書き込み","SET の追加","INSERT INTO Orders SET Id = 1, Total = 2"),
        ("2 書き込み","結合した更新","UPDATE Orders AS o INNER JOIN Customers AS c ON c.Id = o.CustomerId SET o.Total = 0 WHERE c.Name = 'a'"),
        ("2 書き込み","件数つきの更新","UPDATE Orders SET Total = 0 ORDER BY Id LIMIT 1"),
        ("2 書き込み","結合した削除","DELETE o FROM Orders AS o INNER JOIN Customers AS c ON c.Id = o.CustomerId WHERE c.Name = 'a'"),
        ("2 書き込み","件数つきの削除","DELETE FROM Orders ORDER BY Id LIMIT 1"),
        ("3 表とビュー","目録が返す形の表","CREATE TABLE `Orders` (`Id` int NOT NULL AUTO_INCREMENT, `Total` decimal(9,2) DEFAULT NULL, `Name` varchar(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_as_cs DEFAULT NULL, `At` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6) ON UPDATE CURRENT_TIMESTAMP(6), PRIMARY KEY (`Id`), KEY `IX_Orders` (`Total`), CONSTRAINT `FK_Orders` FOREIGN KEY (`Id`) REFERENCES `Customers` (`Id`)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci"),
        ("3 表とビュー","符号の無い整数と tinyint(1)","CREATE TABLE T (A int unsigned, B tinyint(1), C bigint unsigned, D tinyint unsigned)"),
        ("3 表とビュー","計算列","CREATE TABLE T (A int, B int GENERATED ALWAYS AS (A * 2) STORED, C int GENERATED ALWAYS AS (A + 1) VIRTUAL)"),
        ("3 表とビュー","検査制約","CREATE TABLE T (A int, CONSTRAINT CK_T CHECK ((A > 0)) NOT ENFORCED)"),
        ("3 表とビュー","enum と set","CREATE TABLE T (A enum('x','y'), B set('x','y'))"),
        ("3 表とビュー","式の索引","CREATE TABLE T (A int, KEY IX ((A + 1)))"),
        ("3 表とビュー","目録が返す形のビュー","CREATE ALGORITHM=UNDEFINED DEFINER=`root`@`localhost` SQL SECURITY DEFINER VIEW `V` AS select `o`.`Id` AS `Id` from `Orders` `o` where (`o`.`Total` > 10)"),
        ("3 表とビュー","ビューの本体だけ","select `o`.`Id` AS `Id`,(`o`.`Total` / 3) AS `Third` from (`shop`.`Orders` `o` join `shop`.`Customers` `c` on((`c`.`Id` = `o`.`CustomerId`))) where (`o`.`Total` > 10)"),
        ("4 手続きと関数","1文の関数","CREATE FUNCTION F (a int) RETURNS int DETERMINISTIC RETURN a + 1"),
        ("4 手続きと関数","BEGIN のある関数","CREATE FUNCTION F (a int) RETURNS int DETERMINISTIC BEGIN DECLARE b int DEFAULT 0; SET b = a + 1; RETURN b; END"),
        ("4 手続きと関数","1文の手続き","CREATE PROCEDURE P (IN a int) SELECT a"),
        ("4 手続きと関数","引数の向き","CREATE PROCEDURE P (IN a int, OUT b int, INOUT c int) BEGIN SET b = a; END"),
        ("4 手続きと関数","SELECT INTO","CREATE PROCEDURE P () BEGIN DECLARE n int; SELECT COUNT(*) INTO n FROM Orders; SELECT n; END"),
        ("4 手続きと関数","IF","CREATE PROCEDURE P (a int) BEGIN IF a > 1 THEN SELECT 1; ELSEIF a > 0 THEN SELECT 2; ELSE SELECT 3; END IF; END"),
        ("4 手続きと関数","CASE の文","CREATE PROCEDURE P (a int) BEGIN CASE a WHEN 1 THEN SELECT 1; ELSE SELECT 2; END CASE; END"),
        ("4 手続きと関数","WHILE","CREATE PROCEDURE P () BEGIN DECLARE i int DEFAULT 0; WHILE i < 3 DO SET i = i + 1; END WHILE; END"),
        ("4 手続きと関数","REPEAT","CREATE PROCEDURE P () BEGIN DECLARE i int DEFAULT 0; REPEAT SET i = i + 1; UNTIL i > 3 END REPEAT; END"),
        ("4 手続きと関数","LOOP と LEAVE","CREATE PROCEDURE P () BEGIN again: LOOP LEAVE again; END LOOP again; END"),
        ("4 手続きと関数","カーソル","CREATE PROCEDURE P () BEGIN DECLARE n int; DECLARE c CURSOR FOR SELECT Id FROM Orders; OPEN c; FETCH c INTO n; CLOSE c; END"),
        ("4 手続きと関数","エラーの受け止め","CREATE PROCEDURE P () BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN ROLLBACK; RESIGNAL; END; START TRANSACTION; DELETE FROM Orders; COMMIT; END"),
        ("4 手続きと関数","SIGNAL","CREATE PROCEDURE P () BEGIN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'x', MYSQL_ERRNO = 50001; END"),
        ("4 手続きと関数","一時表","CREATE PROCEDURE P () BEGIN CREATE TEMPORARY TABLE t (a int); DROP TEMPORARY TABLE t; END"),
        ("4 手続きと関数","CALL","CALL P (1, @b)"),
        ("4 手続きと関数","トリガー","CREATE TRIGGER G BEFORE INSERT ON Orders FOR EACH ROW SET NEW.Total = 0"),
    ];
}
