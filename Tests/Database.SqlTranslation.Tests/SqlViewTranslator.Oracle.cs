using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;
namespace Database.SqlTranslation.Tests;
/// <summary>本物の SQL Server が無いときは飛ばす。接続文字列は環境変数 SEAMLESS_SQLSERVER_TEST_CONNECTION から読む。</summary>
public sealed class SqlServerFactAttribute:FactAttribute{
    public SqlServerFactAttribute(){
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"))){
            this.Skip="SEAMLESS_SQLSERVER_TEST_CONNECTION が未設定のため、本物の SQL Server との照合は未検証です。";
        }
    }
}
public sealed partial class SqlViewTranslator{
    private sealed record TestColumn(string Name,string SqlType,bool Nullable,SqlTypeDescriptor Type);
    private sealed record TestTable(string Name,IReadOnlyList<TestColumn> Columns,IReadOnlyList<object?[]> Rows);
    private const string Latin="SQL_Latin1_General_CP1_CI_AS";
    private static readonly TestTable customer=new("Customer",[
        new("Id","int",false,SqlTypeDescriptor.Of("int")),
        new("Name","nvarchar(50)",true,SqlTypeDescriptor.Of("nvarchar",50,null,null,Latin)),
        new("City","nvarchar(30)",true,SqlTypeDescriptor.Of("nvarchar",30,null,null,Latin)),
        new("Credit","decimal(10,2)",true,SqlTypeDescriptor.Of("decimal",null,10,2)),
        new("Joined","date",true,SqlTypeDescriptor.Of("date")),
        new("Rating","tinyint",true,SqlTypeDescriptor.Of("tinyint")),
    ],[
        [1,"Alice","Tokyo",1000.50m,new DateTime(2020,1,15),(byte)5],
        [2,"bob","Osaka",null,new DateTime(2021,6,30),(byte)3],
        [3,"Carol ",null,250.00m,null,null],
        [4,null,"tokyo",0.00m,new DateTime(2019,12,31),(byte)4],
        [5,"Dave","Kyoto",99999999.99m,new DateTime(2022,2,28),(byte)1],
    ]);
    private static readonly TestTable documents=new("Doc",[
        new("Id","int",false,SqlTypeDescriptor.Of("int")),
        new("Body","xml",true,SqlTypeDescriptor.Of("xml")),
    ],[
        [1,"<r xmlns:n=\"urn:x\"><a>1</a><n:b>first</n:b><i>p</i><i>q</i><d>12.50</d><t>2020-02-29Z</t></r>"],
        [2,"<r xmlns:n=\"urn:x\"><a>2</a><n:b>second</n:b></r>"],
        [3,"<r><i>z</i></r>"],
        [4,null],
    ]);
    private static readonly TestTable hierarchy=new("Hierarchy",[
        new("Id","int",false,SqlTypeDescriptor.Of("int")),
        new("Node","hierarchyid",true,SqlTypeDescriptor.Of("hierarchyid")),
    ],[
        [1,EncodeHierarchy("/")],
        [2,EncodeHierarchy("/1/")],
        [3,EncodeHierarchy("/1/1/")],
        [4,null],
        [5,EncodeHierarchy("/1/-1/")],
    ]);
    private static byte[] EncodeHierarchy(string path){
        using var stream=new MemoryStream();
        using var writer=new BinaryWriter(stream);
        Microsoft.SqlServer.Types.SqlHierarchyId.Parse(path).Write(writer);
        writer.Flush();
        return stream.ToArray();
    }
    private static readonly TestTable orders=new("Orders",[
        new("OrderId","int",false,SqlTypeDescriptor.Of("int")),
        new("CustomerId","int",true,SqlTypeDescriptor.Of("int")),
        new("Amount","money",false,SqlTypeDescriptor.Of("money",null,19,4)),
        new("Qty","smallint",false,SqlTypeDescriptor.Of("smallint")),
        new("OrderDate","datetime",false,SqlTypeDescriptor.Of("datetime")),
        new("Note","varchar(20)",true,SqlTypeDescriptor.Of("varchar",20,null,null,Latin)),
    ],[
        [1,1,100.00m,(short)2,new DateTime(2023,1,1,10,0,0),"first"],
        [2,1,250.25m,(short)1,new DateTime(2023,2,1),null],
        [3,2,99.99m,(short)5,new DateTime(2023,2,15,23,59,59,997),"rush"],
        [4,null,10.00m,(short)1,new DateTime(2023,3,1),null],
        [5,3,0.00m,(short)0,new DateTime(2023,3,2),"free"],
        [6,1,100.00m,(short)2,new DateTime(2023,1,1,10,0,0),"first"],
    ]);
    // 型の規則を確かめる表。範囲の端、丸めの出る値、照合順序の違う列を持つ。
    private static readonly TestTable kinds=new("Kinds",[
        new("Id","int",false,SqlTypeDescriptor.Of("int")),
        new("Ti","tinyint",true,SqlTypeDescriptor.Of("tinyint")),
        new("Si","smallint",true,SqlTypeDescriptor.Of("smallint")),
        new("I","int",true,SqlTypeDescriptor.Of("int")),
        new("Bi","bigint",true,SqlTypeDescriptor.Of("bigint")),
        new("B","bit",true,SqlTypeDescriptor.Of("bit")),
        new("D5","decimal(5,2)",true,SqlTypeDescriptor.Of("decimal",null,5,2)),
        new("D28","decimal(28,10)",true,SqlTypeDescriptor.Of("decimal",null,28,10)),
        new("D38","decimal(38,2)",true,SqlTypeDescriptor.Of("decimal",null,38,2)),
        new("D30","decimal(38,20)",true,SqlTypeDescriptor.Of("decimal",null,38,20)),
        new("M","money",true,SqlTypeDescriptor.Of("money",null,19,4)),
        new("Sm","smallmoney",true,SqlTypeDescriptor.Of("smallmoney",null,10,4)),
        new("F","float",true,SqlTypeDescriptor.Of("float")),
        new("R","real",true,SqlTypeDescriptor.Of("real")),
        new("Dt","date",true,SqlTypeDescriptor.Of("date")),
        new("Dti","datetime",true,SqlTypeDescriptor.Of("datetime")),
        new("Dt23","datetime2(3)",true,SqlTypeDescriptor.Of("datetime2",null,null,3)),
        new("Dt27","datetime2(7)",true,SqlTypeDescriptor.Of("datetime2",null,null,7)),
        new("Sdt","smalldatetime",true,SqlTypeDescriptor.Of("smalldatetime")),
        new("Vc","varchar(20)",true,SqlTypeDescriptor.Of("varchar",20,null,null,Latin)),
        new("G","uniqueidentifier",true,SqlTypeDescriptor.Of("uniqueidentifier")),
        new("K","nvarchar(20)",true,SqlTypeDescriptor.Of("nvarchar",20,null,null,"Latin1_General_100_CS_AS")),
        new("V","nvarchar(20)",true,SqlTypeDescriptor.Of("nvarchar",20,null,null,Latin)),
        new("W","nvarchar(20)",true,SqlTypeDescriptor.Of("nvarchar",20,null,null,"Latin1_General_100_CI_AS")),
        new("Bn","nvarchar(20)",true,SqlTypeDescriptor.Of("nvarchar",20,null,null,"Latin1_General_100_BIN2")),
    ],[
        [1,(byte)1,(short)300,70000,5000000000L,true,999.99m,0.0000000005m,0.00m,1.25m,1.0000m,1.5000m,1.5,1.5f,new DateTime(9999,12,31),T("2024-02-29T12:30:15.123"),T("2024-02-29T12:30:15.123"),T("2024-02-29T12:30:15.1234567"),new DateTime(2020,1,1),"5",Guid.Parse("6F9619FF-8B86-D011-B42D-00C04FC964FF"),"a","A","a","A"],
        [2,(byte)200,(short)-5,7,-3L,false,-12.35m,2.5m,2.50m,0.00000000000000000001m,-1.2345m,2.2500m,-2.5,0.1f,new DateTime(1,1,1),T("2020-01-01T00:00:00.997"),T("2020-01-01T00:00:00.997"),T("9999-12-31T23:59:59.9999999"),new DateTime(2079,6,6,23,59,0),"1.50",Guid.Parse("00000000-0000-0000-0000-000000000001"),"A","a","A","a"],
        [3,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null,null],
        [4,(byte)0,(short)0,0,0L,false,0.00m,0m,1.00m,1m,0.0000m,0.0000m,0d,0f,new DateTime(2020,1,1),T("2020-01-01T00:00:00.007"),T("2020-01-01T00:00:00.007"),T("2020-01-01T00:00:00.0066667"),new DateTime(2020,1,1),"0",Guid.Empty,"b","B","B","b"],
    ]);
    private static DateTime T(string text)=>DateTime.Parse(text,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind);
    // {表} は SQL Server では一時表(#表)、翻訳では dbo の表になる。
    private static readonly string[] queries=[
        "SELECT CAST(7 AS int) AS Value WHERE 1=1",
        "SELECT CAST(7 AS int) AS Value WHERE 1=0",
        "SELECT Id, Name FROM {Customer} WHERE City = 'tokyo'",
        "SELECT Id FROM {Customer} WHERE Name = 'Carol'",
        "SELECT Id FROM {Customer} WHERE NOT (Credit > 100)",
        "SELECT Id FROM {Customer} WHERE Credit > 100 OR City IS NULL",
        "SELECT Id, Name FROM {Customer} WHERE Name LIKE '%a%'",
        "SELECT Id FROM {Customer} WHERE Rating IN (1, 3, NULL)",
        "SELECT Id FROM {Customer} WHERE Rating NOT IN (1, NULL)",
        "SELECT Id FROM {Customer} WHERE Joined BETWEEN '2020-01-01' AND '2021-12-31'",
        "SELECT Id, CASE WHEN Credit IS NULL THEN 'none' WHEN Credit > 500 THEN 'high' ELSE 'low' END AS Level FROM {Customer}",
        "SELECT Id, COALESCE(City, Name, 'unknown') AS Place, ISNULL(Rating, 0) AS R, NULLIF(City, 'Osaka') AS C FROM {Customer}",
        "SELECT OrderId, Amount * Qty AS Total, Amount / 3 AS Third, Qty / 2 AS Half, Qty % 2 AS Odd FROM {Orders}",
        "SELECT Id, Credit / 3 AS D, Credit * 1.5 AS M, Credit + Rating AS P, -Credit AS N FROM {Customer}",
        "SELECT Id, Name + ' (' + City + ')' AS Label FROM {Customer}",
        "SELECT Id, CAST(Id AS varchar(10)) + 'x' AS S, CONVERT(varchar(20), Joined, 112) AS J, CAST(Credit AS int) AS CI, CAST(Rating AS decimal(5,2)) AS RD FROM {Customer}",
        "SELECT OrderId, CONVERT(varchar(30), OrderDate, 121) AS D, CONVERT(varchar(30), Amount) AS A, DATEADD(day, 1, OrderDate) AS N, DATEDIFF(month, OrderDate, '2023-12-31') AS M, YEAR(OrderDate) AS Y FROM {Orders}",
        "SELECT Id, LEFT(Name, 2) AS L, UPPER(Name) AS U, LEN(Name) AS N, REPLACE(Name, 'A', 'x') AS R FROM {Customer}",
        "SELECT c.Id, o.OrderId FROM {Customer} AS c INNER JOIN {Orders} AS o ON o.CustomerId = c.Id",
        "SELECT c.Id, o.OrderId, o.Amount FROM {Customer} c LEFT JOIN {Orders} o ON o.CustomerId = c.Id AND o.Amount > 50",
        "SELECT c.Id, o.OrderId FROM {Orders} o RIGHT JOIN {Customer} c ON o.CustomerId = c.Id",
        "SELECT c.Id, o.OrderId FROM {Customer} c, {Orders} o WHERE o.CustomerId = c.Id AND o.Qty > 1",
        "SELECT CustomerId, COUNT(*) AS N, SUM(Amount) AS S, AVG(Qty) AS A, MIN(OrderDate) AS F, MAX(Note) AS MN FROM {Orders} GROUP BY CustomerId",
        "SELECT CustomerId, COUNT(DISTINCT Amount) AS D FROM {Orders} GROUP BY CustomerId HAVING COUNT(*) > 1",
        "SELECT UPPER(City) AS C, COUNT(*) AS N, SUM(Credit) AS S, AVG(Credit) AS A FROM {Customer} GROUP BY UPPER(City)",
        "SELECT Id FROM {Customer} c WHERE EXISTS (SELECT 1 FROM {Orders} o WHERE o.CustomerId = c.Id)",
        "SELECT Id FROM {Customer} c WHERE NOT EXISTS (SELECT * FROM {Orders} o WHERE o.CustomerId = c.Id)",
        "SELECT Id FROM {Customer} WHERE Id IN (SELECT CustomerId FROM {Orders})",
        "SELECT Id FROM {Customer} WHERE Id NOT IN (SELECT CustomerId FROM {Orders})",
        "SELECT Id, (SELECT MAX(Amount) FROM {Orders} o WHERE o.CustomerId = c.Id) AS MaxAmount, (SELECT COUNT(*) FROM {Orders} o WHERE o.CustomerId = c.Id) AS Cnt FROM {Customer} c",
        "SELECT Id, (SELECT o.Note FROM {Orders} o WHERE o.OrderId = c.Id) AS Note FROM {Customer} c",
        "SELECT Id, (SELECT o.OrderId FROM {Orders} o WHERE o.CustomerId = c.Id) AS Only FROM {Customer} c",
        "SELECT Id FROM {Customer} WHERE City = 'Tokyo' UNION SELECT CustomerId FROM {Orders} WHERE Qty > 1",
        "SELECT Id FROM {Customer} EXCEPT SELECT CustomerId FROM {Orders}",
        "SELECT Id FROM {Customer} INTERSECT SELECT CustomerId FROM {Orders}",
        "SELECT DISTINCT CustomerId, Amount FROM {Orders}",
        "SELECT OrderId, Amount / (Qty - Qty) AS X FROM {Orders}",
        "SELECT Id, CAST(Credit AS decimal(5,1)) AS X FROM {Customer}",
        "SELECT Id, CAST(Name AS char(8)) AS Fixed, CONVERT(char(2), Id * 100) AS Star FROM {Customer}",
        // 識別子は、36文字が入らない型へ変換すると、切らずにエラーになる。
        "SELECT Id, CONVERT(char(38), CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)) AS A, CONVERT(nchar(37), CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)) AS B, CONVERT(nvarchar(36), CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)) AS C, CAST(CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier) AS varchar(max)) AS D FROM {Customer}",
        "SELECT Id, CONVERT(varchar(35), CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)) AS A FROM {Customer}",
        "SELECT Id, CONVERT(char(8), CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)) AS A FROM {Customer}",
        "SELECT Id, CONVERT(nvarchar(35), CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)) AS A FROM {Customer}",
        "SELECT Id, CONVERT(nchar(8), CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)) AS A FROM {Customer}",
        "SELECT o.OrderId, c.Name, c2.Name AS Other FROM {Orders} o LEFT JOIN {Customer} c ON c.Id = o.CustomerId LEFT JOIN {Customer} c2 ON c2.Id = o.Qty",
        "SELECT Id, DATENAME(month, Joined) AS M, DATEPART(week, Joined) AS W, EOMONTH(Joined) AS E FROM {Customer}",
        "SELECT * FROM {Customer} WHERE Credit IS NOT NULL",
        "SELECT o.CustomerId, SUM(o.Amount * o.Qty) AS Total FROM {Orders} o INNER JOIN {Customer} c ON c.Id = o.CustomerId WHERE c.City IS NOT NULL GROUP BY o.CustomerId",
        // GROUP BY の無い集約(表が空でも1行)。
        "SELECT COUNT(*) AS N, MAX(Credit) AS M, AVG(Credit) AS A, SUM(Rating) AS R FROM {Customer}",
        "SELECT COUNT(*) AS N, SUM(Amount) AS S, MIN(Note) AS F FROM {Orders} WHERE 1 = 0",
        "SELECT COUNT(DISTINCT CustomerId) AS C FROM {Orders} HAVING COUNT(*) > 3",
        // 左外部結合: 文字列のキー(照合順序で等しいもの)、複数のキー、= で結べない条件(総当たり)。
        "SELECT c.Id, o.OrderId FROM {Customer} c LEFT JOIN {Orders} o ON o.Note = c.City",
        "SELECT c.Id, c2.Id AS Other FROM {Customer} c LEFT JOIN {Customer} c2 ON c2.City = c.City AND c2.Rating = c.Rating",
        "SELECT c.Id, c2.Id AS Other FROM {Customer} c LEFT JOIN {Customer} c2 ON c2.City = c.City AND c2.Id <> c.Id",
        "SELECT c.Id, o.OrderId FROM {Customer} c LEFT JOIN {Orders} o ON o.Amount > c.Credit",
        // 派生表と PIVOT。
        "SELECT x.CustomerId, x.Total, c.Name FROM (SELECT CustomerId, SUM(Amount) AS Total FROM {Orders} GROUP BY CustomerId) AS x INNER JOIN {Customer} c ON c.Id = x.CustomerId",
        "SELECT t.N FROM (SELECT COUNT(*) AS N FROM {Orders}) t",
        "SELECT d.Id, d.Doubled FROM (SELECT Id, Rating * 2 AS Doubled FROM {Customer}) AS d (Id, Doubled) WHERE d.Doubled > 4",
        "SELECT pvt.CustomerId, pvt.[1], pvt.[2], pvt.[5] FROM (SELECT CustomerId, Qty, Amount FROM {Orders}) AS src PIVOT (SUM(Amount) FOR Qty IN ([1], [2], [5])) AS pvt",
        "SELECT pvt.* FROM (SELECT Note, Qty FROM {Orders}) AS src PIVOT (COUNT(Qty) FOR Note IN ([first], [rush], [none])) AS pvt",
        // xml のメソッドと APPLY。
        "SELECT Id, Body.value('(/r/a)[1]', 'int') AS A, Body.value('declare namespace n=\"urn:x\"; (/r/n:b)[1]', 'nvarchar(20)') AS B, Body.value('(/r/d)[1]', 'decimal(10,1)') AS D, Body.value('(/r/d)[1]', 'money') AS M FROM {Doc}",
        "SELECT Id, Body.value('(/r/a)[1]', 'bit') AS B, CONVERT(datetime, REPLACE(Body.value('(/r/t)[1]', 'nvarchar(20)'), 'Z', ''), 101) AS T FROM {Doc}",
        "SELECT d.Id, x.ref.value('.', 'nvarchar(10)') AS V FROM {Doc} d CROSS APPLY d.Body.nodes('/r/i') AS x(ref)",
        "SELECT d.Id, x.ref.value('.', 'nvarchar(10)') AS V FROM {Doc} d OUTER APPLY d.Body.nodes('/r/i') AS x(ref)",
        "WITH XMLNAMESPACES ('urn:x' AS n) SELECT Id, Body.value('(/r/n:b)[1]', 'nvarchar(20)') AS B FROM {Doc}",
        "SELECT Id FROM {Doc} WHERE Body.exist('/r/i') = 1",
        "SELECT Id, CAST(Body.query('/r/a') AS nvarchar(100)) AS Q FROM {Doc}",
        "SELECT Id, Body.value('count(/r/i)', 'int') AS N FROM {Doc}",
        "SELECT Id, Node.ToString() AS Path FROM {Hierarchy}",
        "SELECT child.Id, parent.Id AS ParentId FROM {Hierarchy} child JOIN {Hierarchy} parent ON child.Node.GetAncestor(1) = parent.Node",
        "SELECT earlier.Id, later.Id AS LaterId FROM {Hierarchy} earlier JOIN {Hierarchy} later ON earlier.Node < later.Node",
        "SELECT Id FROM {Hierarchy} WHERE Node.GetAncestor(0) = Node",
        "SELECT Id FROM {Hierarchy} WHERE Node.GetAncestor(NULL) IS NULL",
        "SELECT Id FROM {Hierarchy} WHERE Node.GetAncestor(-1) IS NULL",
        // 普通の C# の比較と計算。NULL の否定、両方が NULL の比較、切り捨て、丸め、桁あふれ。
        "SELECT a.Id, b.Id AS Other FROM {Customer} a, {Customer} b WHERE a.City = b.City",
        "SELECT a.Id, b.Id AS Other FROM {Customer} a, {Customer} b WHERE a.City <> b.City",
        "SELECT a.Id, b.Id AS Other FROM {Customer} a, {Customer} b WHERE a.City < b.City",
        "SELECT a.Id, b.Id AS Other FROM {Customer} a, {Customer} b WHERE NOT (a.City >= b.City)",
        "SELECT a.Id, b.Id AS Other FROM {Customer} a, {Customer} b WHERE a.Rating = b.Rating",
        "SELECT a.Id, b.Id AS Other FROM {Customer} a, {Customer} b WHERE NOT (a.Rating = b.Rating AND a.Credit > b.Credit)",
        "SELECT a.Id, b.Id AS Other FROM {Customer} a, {Customer} b WHERE a.Rating + 1 = b.Rating * 1",
        "SELECT Id FROM {Customer} WHERE NOT (City = 'tokyo' OR Credit IS NULL)",
        "SELECT Id FROM {Customer} WHERE City NOT IN ('tokyo', 'KYOTO')",
        "SELECT Id FROM {Customer} WHERE NOT (Rating IN (1, NULL))",
        "SELECT Id FROM {Customer} WHERE City = NULL OR NOT (City = NULL)",
        "SELECT Id FROM {Customer} WHERE Rating NOT IN (SELECT Qty FROM {Orders} WHERE Qty > 2)",
        "SELECT Id FROM {Customer} WHERE City NOT IN (SELECT Note FROM {Orders} WHERE Note IS NOT NULL)",
        "SELECT Id FROM {Customer} WHERE NOT (Id IN (SELECT CustomerId FROM {Orders} WHERE CustomerId IS NOT NULL))",
        "SELECT Id FROM {Customer} WHERE Name NOT LIKE '%a%'",
        "SELECT Id FROM {Customer} WHERE NOT (Name LIKE 'a%') AND NOT (Rating BETWEEN 2 AND 4)",
        "SELECT Id FROM {Customer} WHERE Joined = '2020-01-15' OR Joined > CONVERT(datetime, '2021-12-31T12:30:00.000', 126)",
        "SELECT Id FROM {Customer} WHERE Name = N'ALICE ' OR Name = ''",
        "SELECT Id, -Credit / 7 AS D, Credit / -7.00 AS E, CAST(20 AS decimal(9,2)) / 3 AS F, Credit % 7 AS G FROM {Customer}",
        "SELECT Id, ROUND(Credit, 1) AS R1, ROUND(-Credit, 0) AS R0, ROUND(Credit / 3, 2) AS R2, ROUND(Credit, -2) AS RN, ROUND(Credit, 1, 1) AS RT FROM {Customer} WHERE Id < 5",
        "SELECT Id, CAST(-Credit AS int) AS I, CAST(Credit AS bigint) AS B, CAST(Rating AS smallint) AS S, CAST(Id AS tinyint) AS T FROM {Customer}",
        "SELECT OrderId, CAST(Amount AS int) AS I, CAST(-Amount AS bigint) AS B, Amount * 1.05 AS P, Amount - 0.5 AS Q, -Qty AS N, Qty + Qty AS W FROM {Orders}",
        "SELECT Id, 2147483647 + Id AS X FROM {Customer}",
        "SELECT Id, 2147483647 * CAST(Id AS bigint) AS X, 7 / 2 AS H, -7 / 2 AS HN, -7 % 3 AS M FROM {Customer}",
        "SELECT Id, Id / 0 AS X FROM {Customer}",
        "SELECT Id, Id % (Id - Id) AS X FROM {Customer}",
        "SELECT Id, CAST(Credit * 100 AS int) AS X FROM {Customer}",
        "SELECT Id, CAST(Credit * 1000 AS int) AS X FROM {Customer}",
        "SELECT Id, CAST(Id * 100 AS tinyint) AS X FROM {Customer}",
        "SELECT Id, ISNULL(Credit, 0) + ISNULL(Rating, 1) AS X, ISNULL(City, Name) AS Y, COALESCE(Rating, Id) AS Z FROM {Customer}",
        "SELECT Id, CASE WHEN City = 'Tokyo' AND NOT Rating > 4 THEN Credit ELSE Rating END AS X, CASE Rating WHEN 5 THEN 'a' WHEN 4 THEN 'b' END AS Y FROM {Customer}",
        "SELECT Id, YEAR(Joined) * 100 + MONTH(Joined) AS YM, DAY(Joined) AS D FROM {Customer}",
        "SELECT Id, Credit * Credit AS X FROM {Customer} WHERE Id < 5",
        "SELECT Id, CAST(Credit * 1.23456789012345678901234567 AS decimal(28,10)) AS X FROM {Customer}",
        "SELECT Id, CAST(Credit / 0.0000000001 AS decimal(28,6)) AS X FROM {Customer} WHERE Id = 3",
        "SELECT OrderId, Amount / 7 AS A, Qty * 1.5 / 7 AS B FROM {Orders}",
        "SELECT OrderId FROM {Orders} WHERE Qty > 1.5 AND Amount >= 99.99 AND OrderDate < '2023-02-15T23:59:59.998'",
        "SELECT OrderId FROM {Orders} WHERE Qty * 0.5 = 1 OR Amount = Qty",
        // 精度が38を超える + と - は、小数の桁を残して38に収める。
        "SELECT Id, D38 + 1 AS A, D38 - D38 AS B, D38 + Ti AS C, D30 + D5 AS D, D30 - I AS E FROM {Kinds}",
        "SELECT SUM(D5) + 0.05 AS A, SUM(D5) - SUM(D5) / 3 AS B FROM {Kinds}",
        // NULLIF は、2つの値の共通の型で比べ、1つ目をそのまま返す。
        "SELECT Id, NULLIF(Ti, -1) AS A, NULLIF(Ti, 0.5) AS B, NULLIF(Ti, 1.0) AS C, NULLIF(Ti, 1e0) AS D, NULLIF(B, 2) AS E, NULLIF(I, 7.5e0) AS F FROM {Kinds}",
        "SELECT Id, NULLIF(Dt23, Dti) AS A, NULLIF(Dt, Dti) AS B, NULLIF(Vc, 5) AS C FROM {Kinds} WHERE Id <> 2",
        "SELECT Id, NULLIF(M, 1.00001) AS A, NULLIF(D5, 999.991) AS B, NULLIF(Ti, '1') AS C, NULLIF(B, 1) AS D, NULLIF(V, 'a') AS E FROM {Kinds}",
        // money と整数は money、decimal と整数の定数は、書いた桁数の decimal で型が決まる。
        "SELECT Id, COALESCE(M, 0) / 3 AS A, CASE WHEN I = 7 THEN 1 ELSE M END / 7 AS B, IIF(Id = 1, Sm, Bi) / 7 AS C FROM {Kinds}",
        "SELECT Id, COALESCE(D5, 0) / 3 AS A, COALESCE(0, D5) / 3 AS B, CASE WHEN Id = 1 THEN D5 WHEN Id = 2 THEN 12345 ELSE 0 END / 3 AS C, COALESCE(D5, I) / 3 AS D FROM {Kinds}",
        "SELECT Id, COALESCE(M, D5) / 3 AS A, COALESCE(D5, 0, M) / 3 AS B, COALESCE(D38, D30) AS C FROM {Kinds}",
        "SELECT Id, COALESCE(Sm, Bi) AS A FROM {Kinds} WHERE Id = 1",
        // IN は、値ごとに比べる。
        "SELECT Id FROM {Kinds} WHERE I IN ('70000', 2.5)",
        "SELECT Id FROM {Kinds} WHERE Id <> 2 AND Vc IN ('x', 5)",
        "SELECT Id FROM {Kinds} WHERE Ti NOT IN (0, 2.5, 200)",
        "SELECT Id FROM {Kinds} WHERE NOT (Ti IN (0, 2.5, NULL))",
        "SELECT Id FROM {Kinds} WHERE Dt23 IN ('2024-02-29 12:30:15.1234', '2020-01-01T00:00:00.007')",
        "SELECT Id FROM {Kinds} WHERE Dt IN ('9999-12-31', Dti)",
        "SELECT Id FROM {Kinds} WHERE D5 IN (1, 2, 999.99, 999.991)",
        "SELECT Id FROM {Kinds} WHERE I IN (SELECT D28 FROM {Kinds}) OR Dt IN (SELECT Dti FROM {Kinds})",
        // datetime2 どうしは桁の多い方にそろえ、datetime は 1/300 秒の端数を残して比べる。
        "SELECT Id FROM {Kinds} WHERE Dt23 = Dt27",
        "SELECT Id FROM {Kinds} WHERE Dt23 < Dt27",
        "SELECT Id FROM {Kinds} WHERE Dti = Dt23",
        "SELECT Id FROM {Kinds} WHERE Dti > Dt23",
        "SELECT Id FROM {Kinds} WHERE Dti = CAST(Dt27 AS datetime2(6)) OR Dti = CAST(Dt23 AS datetime2(2))",
        "SELECT Id FROM {Kinds} WHERE Dti <> CAST(Dti AS datetime2(3))",
        "SELECT Id FROM {Kinds} WHERE Dt23 = '2024-02-29 12:30:15.1234567' OR Dt23 = '2020-01-01T00:00:00.997'",
        "SELECT a.Id, b.Id AS Other FROM {Kinds} a JOIN {Kinds} b ON a.Dt23 = b.Dti",
        "SELECT a.Id, b.Id AS Other FROM {Kinds} a LEFT JOIN {Kinds} b ON a.Dt23 = b.Dt27",
        "SELECT Id, COALESCE(Dt23, Dt27) AS A, COALESCE(Dti, Dt27) AS B, COALESCE(Dti, Dt23) AS C, CAST(Dti AS datetime2(4)) AS D, CAST(Dti AS datetime2) AS E FROM {Kinds}",
        "SELECT Id, DATEPART(millisecond, Dti) AS A, DATEPART(microsecond, Dti) AS B, DATENAME(millisecond, Dti) AS C, DATEDIFF(millisecond, '2020-01-01', Dti) AS D FROM {Kinds} WHERE Id = 2 OR Id = 4",
        // date と datetime・smalldatetime は、範囲の外の日付でもエラーにせずに比べる。
        "SELECT Id FROM {Kinds} WHERE Dt < Dti",
        "SELECT Id FROM {Kinds} WHERE Dt = Sdt",
        "SELECT Id FROM {Kinds} WHERE Dt <> Dti",
        "SELECT Id FROM {Kinds} WHERE Dti BETWEEN '0001-01-01T00:00:00' AND Dt",
        "SELECT Id FROM {Kinds} WHERE Dt23 >= Dti AND Dt27 > Sdt",
        "SELECT Id FROM {Kinds} WHERE Sdt < Dti OR Sdt = Dt",
        "SELECT a.Id, b.Id AS Other FROM {Kinds} a JOIN {Kinds} b ON a.Dt = b.Sdt",
        "SELECT Id, CASE WHEN Id = 1 THEN Dti ELSE Dt END AS X FROM {Kinds}",
        // 桁の違う decimal は、丸めずに比べる。
        "SELECT Id FROM {Kinds} WHERE D28 = D38",
        "SELECT Id FROM {Kinds} WHERE D38 = D30",
        "SELECT Id FROM {Kinds} WHERE B = 0.5 OR B = 1.0",
        "SELECT Id FROM {Kinds} WHERE B = D5 OR B = 70000",
        "SELECT Id FROM {Kinds} WHERE B = M",
        "SELECT Id FROM {Kinds} WHERE Sm < 300000 AND M < Bi",
        "SELECT Id FROM {Kinds} WHERE M = 1.00001 OR Sm = 1.500001",
        "SELECT Id FROM {Kinds} WHERE NOT (I > D30)",
        "SELECT a.Id, b.Id AS Other FROM {Kinds} a JOIN {Kinds} b ON a.I = b.D30",
        "SELECT a.Id, b.Id AS Other FROM {Kinds} a JOIN {Kinds} b ON a.Bi = b.M",
        "SELECT a.Id, b.Id AS Other FROM {Kinds} a JOIN {Kinds} b ON a.B = b.D5",
        // 数学の関数の結果の型は、1つ目の引数の型で決まる。
        "SELECT Id, CEILING(D5) / 3 AS A, FLOOR(D5) / 3 AS B, CEILING(M) / 3 AS C, FLOOR(Sm) / 7 AS D, CEILING(I) / 2 AS E, FLOOR(Bi) / 2 AS F, CEILING(F) AS G FROM {Kinds}",
        "SELECT Id, ABS(D5) / 3 AS A, ABS(Sm) / 7 AS B, ABS(Ti) / 2 AS C, ABS(Bi) / 2 AS D, ABS(B) / 2 AS E, SIGN(D5) / 3 AS F, SIGN(Sm) / 3 AS G, ABS(R) AS H FROM {Kinds}",
        "SELECT Id, SIGN(CAST(D5 / 10000 AS decimal(2,2))) / 3 AS X, SIGN(D28 - D28) AS Y FROM {Kinds}",
        "SELECT Id, POWER(D5, 2) AS A, POWER(D5, 2) / 3 AS B, POWER(M, 3) AS C, POWER(Sm, 2) / 7 AS D, POWER(Ti, 2) / 3 AS E, POWER(I, 2.5) AS F FROM {Kinds} WHERE Id = 2",
        "SELECT Id, POWER(2.0, 0.5) AS A, POWER(0.5, 2) AS B, POWER(0.55, 2) AS C, POWER(Bi, 2) AS D, POWER(F, 2) AS E, POWER(B, 2) / 2 AS G FROM {Kinds} WHERE Id = 1 OR Id = 4",
        "SELECT Id, RADIANS(D5) AS A, DEGREES(D5) AS B, RADIANS(M) AS C, DEGREES(Sm) AS D, DEGREES(Ti) AS E, RADIANS(Bi) AS F, RADIANS(180.0) AS G, DEGREES(1.0) AS H FROM {Kinds}",
        "SELECT Id, RADIANS(D30) AS A, DEGREES(D30) / 3 AS B, RADIANS(F) AS C, DEGREES(-0.05) AS D FROM {Kinds}",
        "SELECT Id, ROUND(F, -1) AS A, CAST(ROUND(F, -1) AS varchar(9)) AS B, CAST(CEILING(F / 10) AS varchar(9)) AS C FROM {Kinds}",
        "SELECT Id, ROUND(Bi, 0) AS A, ROUND(Bi, -2) AS B, ROUND(Sm, 1) / 7 AS C, ROUND(Ti, -1) / 3 AS D FROM {Kinds}",
        "SELECT Id, -Ti AS A, -Ti * CAST(100 AS smallint) AS B FROM {Kinds} WHERE Id = 1",
        "SELECT Id, -Ti * CAST(200 AS smallint) AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, POWER(Ti, -1) AS X FROM {Kinds} WHERE Id = 4",
        "SELECT Id, POWER(F, -1) AS X FROM {Kinds} WHERE Id = 4",
        "SELECT Id, POWER(D5, 20) AS X FROM {Kinds} WHERE Id = 1",
        "SELECT Id, POWER(Bi, 3) AS X FROM {Kinds} WHERE Id = 1",
        "SELECT Id, POWER(I, 3) AS X FROM {Kinds} WHERE Id = 1",
        "SELECT Id, POWER(D5, 0.5) AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, DEGREES(I * 10000) AS X FROM {Kinds} WHERE Id = 1",
        "SELECT Id, ROUND(CAST(9223372036854775807 AS bigint), -1) AS X FROM {Kinds} WHERE Id = 1",
        // -2147483648 は int。$ の定数は小数4桁に丸める。
        "SELECT Id, -2147483648 AS A, -(2147483648) / 5000000 AS B FROM {Kinds}",
        "SELECT Id, -2147483648 - Id AS X FROM {Kinds}",
        "SELECT Id, ABS(-2147483648) AS X FROM {Kinds}",
        "SELECT Id, $0.55555 AS A, $1.23455 * 10 AS B, -$2.00005 AS C FROM {Kinds} WHERE M = $1.00001",
        // 符号の - は、* / % より後に計算する。
        "SELECT Id, 10 * -3 / 2 AS A, 100 / -7 * 2 AS B, 10 * (-3) / 2 AS C, 100 / -7 / -2 * 3 AS D, I * -Ti / 3 AS E, D5 * -7 % 4 AS F FROM {Kinds}",
        "SELECT Id, 100 / -7 * 2 * 3 AS A, 1000 / +I / 3 * 2 AS B, 1000 * 3 / -7 * 2 % 5 / 3 AS C, 7 * -3 * -I / 2 / 5 AS D FROM {Kinds} WHERE Id = 2",
        "SELECT Id, -1 * CAST(I + 1073741817 AS int) * 2 AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, -Si * 1000 AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, -Ti * CAST(100 AS tinyint) AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, -(I / 7) * 2 AS A, -2 * I AS B, -1 * I AS C FROM {Kinds} WHERE Id = 2",
        "SELECT Id, -(I - 6) * 1073741824 * 2 AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, -2 * CAST(I + 1073741817 AS int) AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, (-2) * CAST(I + 1073741817 AS int) AS X FROM {Kinds} WHERE Id = 2",
        // 日付の関数の範囲と、文字の日付の読み方。
        "SELECT Id, DATEADD(day, -1, Dt) AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, DATEADD(day, 1, Dt27) AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, DATEADD(millisecond, -1, '1753-01-01') AS X FROM {Kinds}",
        "SELECT Id, DATEDIFF(nanosecond, '2020-01-01', Dt27) AS X FROM {Kinds} WHERE Id = 1",
        "SELECT Id, YEAR('0001-01-01') AS A, DATEDIFF(day, '0001-01-01', Dt) AS B, DATEDIFF(millisecond, '2020-01-01', '2020-01-01 00:00:00.007') AS C, EOMONTH('0001-01-05') AS D FROM {Kinds}",
        "SELECT Id, YEAR('2020-13-01') AS X FROM {Kinds}",
        "SELECT Id, DATEADD(second, 31, Sdt) AS A, DATEADD(day, 2.9, Dt23) AS B FROM {Kinds} WHERE Id = 1",
        "SELECT Id, DATENAME(tzoffset, Dt23) AS A, DATEPART(tzoffset, Dt23) AS B FROM {Kinds}",
        "SELECT Id, CAST(Dt27 AS smalldatetime) AS X FROM {Kinds} WHERE Id = 2",
        "SELECT Id, CONVERT(varchar(30), Sdt, 126) AS A, CONVERT(varchar(30), CAST(Dt AS datetime2(3)), 127) AS B, CONVERT(varchar(30), Dt23, 126) AS C FROM {Kinds}",
        // 日付と整数の文字への変換。
        "SELECT Id, CAST(Dt AS varchar(30)) AS A, CAST(Dt27 AS varchar(30)) AS B, CAST(Dt23 AS nvarchar(30)) AS C, CAST(Dti AS varchar(30)) AS D, CONVERT(varchar(30), Dt27) AS E, CONVERT(varchar(30), Dt27, 0) AS F, CONVERT(varchar(30), Dt, 0) AS G FROM {Kinds}",
        "SELECT Id, CONVERT(varchar(30), Dt, 120) AS A, CONVERT(varchar(30), Dt, 121) AS B, CONVERT(varchar(30), Dt, 126) AS C, CONVERT(varchar(30), Dt, 113) AS D, CONVERT(varchar(30), Dt, 109) AS E, CONVERT(varchar(30), Dt, 22) AS F, CONVERT(varchar(30), Dt, 101) AS G FROM {Kinds}",
        "SELECT Id, LEFT(Dt27, 12) AS A, LEN(Dt) AS B, CAST(Dt AS char(12)) AS C, CAST(Dt27 AS varchar(10)) AS D, CAST(CAST(Dt27 AS datetime2(0)) AS varchar(30)) AS E FROM {Kinds} WHERE Id <> 2",
        "SELECT Id, CONVERT(varchar(30), Dt, 108) AS X FROM {Kinds}",
        "SELECT Id, CONVERT(varchar(30), Dt, 114) AS X FROM {Kinds}",
        "SELECT Id, CAST(Bi AS varchar(5)) AS X FROM {Kinds}",
        "SELECT Id, CAST(I AS varchar(3)) AS A, CAST(Si AS varchar(1)) AS B FROM {Kinds}",
        // 文字から数・日付への変換。
        "SELECT Id, CAST('' AS float) AS A, CAST('- 5' AS int) AS B, CAST('+' AS int) AS C, CAST('' AS bit) AS D, CAST('- 5' AS decimal(9,2)) AS E, CAST('1d3' AS float) AS F, CAST('12:30' AS datetime) AS G, CAST('1:30PM' AS datetime) AS H, CAST('2020' AS datetime2) AS J FROM {Kinds}",
        "SELECT Id, CAST('1e3' AS decimal(9,2)) AS X FROM {Kinds}",
        "SELECT Id, CAST('0.5' AS bit) AS X FROM {Kinds}",
        // ISNULL は、2つ目の値を1つ目の型の長さと桁へ合わせる。
        "SELECT Id, ISNULL(CAST(Vc AS varchar(3)), 'abcdef') AS A, ISNULL(CAST(V AS nvarchar(2)), V + N'xyz') AS B, ISNULL(CAST(Vc AS varchar(3)), 123456) AS C, ISNULL(D5, 1.23456) AS D FROM {Kinds}",
        "SELECT Id, ISNULL(D5, D38 + 99999) AS X FROM {Kinds} WHERE Id = 1",
        "SELECT a.Id, ISNULL(a.D5, b.D38 + 99999) AS X FROM {Kinds} a JOIN {Kinds} b ON b.Id = 1 WHERE a.Id = 3",
        "SELECT Id, CAST('1e400' AS float) AS X FROM {Kinds}",
        "SELECT Id, CAST('NaN' AS float) AS X FROM {Kinds}",
        "SELECT Id, CAST('99999999999999999999' AS bigint) AS X FROM {Kinds}",
        "SELECT Id, CAST(CHAR(123) + '6F9619FF-8B86-D011-B42D-00C04FC964FF' + CHAR(125) + 'x' AS uniqueidentifier) AS X FROM {Kinds}",
        "SELECT Id, CAST('6F9619FF8B86D011B42D00C04FC964FF' AS uniqueidentifier) AS X FROM {Kinds}",
        // 明示の COLLATE は、列の照合順序より先に使う。
        "SELECT Id FROM {Kinds} WHERE V COLLATE Latin1_General_100_CS_AS = 'A'",
        "SELECT Id FROM {Kinds} WHERE V = 'A' COLLATE Latin1_General_100_CS_AS",
        "SELECT Id FROM {Kinds} WHERE V COLLATE Latin1_General_100_BIN2 IN ('A', 'zz')",
        "SELECT Id FROM {Kinds} WHERE V IN ('A' COLLATE Latin1_General_100_BIN2, 'b')",
        "SELECT a.Id, b.Id AS Other FROM {Kinds} a JOIN {Kinds} b ON a.V COLLATE Latin1_General_100_BIN2 = b.W",
        "SELECT V COLLATE Latin1_General_100_CS_AS AS A, COUNT(*) AS N FROM {Kinds} GROUP BY V COLLATE Latin1_General_100_CS_AS",
        "SELECT Id FROM {Kinds} WHERE V LIKE 'a' COLLATE Latin1_General_100_CS_AS",
        "SELECT Id, CASE V COLLATE Latin1_General_100_CS_AS WHEN 'a' THEN 1 WHEN 'A' THEN 2 END AS A, REPLACE(V COLLATE Latin1_General_100_CS_AS, 'a', 'x') AS B, CHARINDEX('a' COLLATE Latin1_General_100_CS_AS, V) AS C FROM {Kinds}",
        "SELECT q.Id FROM (SELECT Id, V COLLATE Latin1_General_100_CS_AS AS X FROM {Kinds}) q WHERE q.X = 'a'",
        "SELECT q.Id FROM (SELECT Id, V COLLATE Latin1_General_100_CS_AS AS X, W FROM {Kinds}) q WHERE q.X = q.W",
        "SELECT q.X COLLATE Latin1_General_100_CS_AS AS X FROM (SELECT V AS X FROM {Kinds} UNION ALL SELECT K FROM {Kinds}) q",
        "SELECT Id FROM {Kinds} WHERE K COLLATE DATABASE_DEFAULT = 'a'",
        "SELECT Id FROM {Kinds} WHERE (V + W) COLLATE Latin1_General_100_CS_AS = 'Aa'",
        // 照合順序は、列が定数と変数より先。順番にはよらない。
        "SELECT Id FROM {Kinds} WHERE 'A' = K",
        "SELECT Id FROM {Kinds} WHERE N'A' < Bn",
        "SELECT Id FROM {Kinds} WHERE 'x' + K = 'xA'",
        "SELECT Id FROM {Kinds} WHERE 'A' IN (K, 'zz')",
        "SELECT Id FROM {Kinds} WHERE 'A' IN (V, K)",
        "SELECT Id, CHARINDEX('A', K) AS A, CASE 'A' WHEN K THEN 1 WHEN V THEN 2 ELSE 3 END AS B, NULLIF('A', K) AS C FROM {Kinds}",
        "SELECT Id FROM {Kinds} WHERE CONCAT('', K) = 'A'",
        "SELECT Id FROM {Kinds} WHERE 'A' LIKE K",
        "SELECT Id FROM {Kinds} WHERE 'A' IN (SELECT K FROM {Kinds} WHERE Id = 1)",
        "SELECT Id FROM {Kinds} WHERE CASE WHEN Id = 1 THEN 'a' ELSE K END = 'A'",
        "SELECT Id FROM {Kinds} WHERE COALESCE(NULL, K) = 'A' OR ISNULL(K, 'x') = 'X'",
        "SELECT a.Id FROM {Kinds} a JOIN (SELECT 'A' AS X) q ON q.X = a.K",
        "SELECT a.Id FROM {Kinds} a JOIN (SELECT 'A' AS X UNION ALL SELECT 'b') q ON q.X = a.K",
        // 派生表の UNION ALL は、同じ値の行を残す。件数と合計に出る。
        "SELECT COUNT(*) AS N, SUM(q.X) AS S FROM (SELECT Id % 2 AS X FROM {Kinds} UNION ALL SELECT Id % 2 FROM {Kinds} UNION ALL SELECT 1) q",
        "SELECT q.X, COUNT(*) AS N FROM (SELECT Id % 2 AS X FROM {Kinds} WHERE Id > 1 UNION ALL SELECT Id % 2 FROM {Kinds}) q GROUP BY q.X",
        // 型を書いた NULL の集約。
        "SELECT Id % 2 AS X, MIN(CAST(NULL AS decimal(9,2))) AS A, SUM(CAST(NULL AS int)) AS B, MAX(CAST(NULL AS datetime)) AS C, COUNT(CAST(NULL AS int)) AS D FROM {Kinds} GROUP BY Id % 2",
        "SELECT MIN(CAST(NULL AS int)) AS A, AVG(CAST(NULL AS int)) AS B, MAX(CAST(NULL AS nvarchar(5))) AS C, COUNT(DISTINCT CAST(NULL AS bigint)) AS D FROM {Kinds}",
        // date から変えた日時の書式と、時刻の部分。
        "SELECT Id, CONVERT(varchar(40), CAST(Dt AS datetime2(3)), 121) AS A, CONVERT(varchar(40), CAST(Dt AS smalldatetime), 100) AS B, DATEPART(hour, CAST(Dt AS datetime2)) AS C, DATEADD(hour, 5, CAST(Dt AS datetime2)) AS D FROM {Kinds} WHERE Id = 4",
        "SELECT q.X FROM (SELECT 'A' AS X UNION SELECT K FROM {Kinds}) q",
        "SELECT Id FROM {Kinds} WHERE (SELECT 'A') = K",
        "SELECT Id FROM {Kinds} WHERE CAST(K AS varchar(10)) = 'A' OR UPPER(K) = 'b'",
        "SELECT Id FROM {Kinds} WHERE CAST(Id AS varchar(9)) + K = '2A' OR CAST('A' AS varchar(9)) = K",
    ];
    /// <summary>
    /// 同じデータを本物の SQL Server(一時表)と、訳してコンパイルした C# の両方で問い合わせ、結果の行の集合とエラー番号が一致することを確かめる。
    /// ビューは ISet を返すので、本物の結果も重複を除いて比べる。
    /// </summary>
    [SqlServerFact,Trait("Category","SqlServer")]public void MatchesSqlServer(){
        var tables=new[]{customer,orders,documents,hierarchy,kinds};
        var relations=tables.Select(table=>new CatalogRelation("dbo",table.Name,$"Database.dbo.{table.Name}",$"global::Oracle.Tables.dbo.{table.Name}",table.Columns.Select(column=>new CatalogColumn(column.Name,column.Name,column.Type,column.Nullable)).ToList())).ToList();
        var catalog=new TranslationCatalog("Oracle","global::Oracle.Container","Japanese_CI_AS",relations);
        var translator=new Seamless.Database.SqlTranslation.SqlViewTranslator(catalog);
        var translations=queries.Select((query,index)=>translator.Translate("dbo",$"Q{index}",query.Replace("{","",StringComparison.Ordinal).Replace("}","",StringComparison.Ordinal))).ToList();
        var failures=new List<string>();
        foreach(var (translation,index) in translations.Select((translation,index)=>(translation,index)).Where(static pair=>!pair.translation.Succeeded)){
            failures.Add($"Q{index} 訳せない: {queries[index]}\n    {string.Join("; ",translation.Diagnostics)}");
        }
        var compiled=TranslationCompiler.Compile("Oracle",TranslationCompiler.StubSource(catalog,relations,translations),translator.SourceFile(translations,textRules:true));
        Assert.True(compiled.Assembly is not null,"コンパイルできない:\n"+string.Join("\n",compiled.Errors.Take(20)));
        var assembly=compiled.Assembly!;
        StubData.Set(tables.ToDictionary(table=>$"dbo.{table.Name}",table=>Rows(assembly,table)));
        var reader=Activator.CreateInstance(assembly.GetType("Oracle.StubReader")!)!;
        var views=assembly.GetType("Oracle.Queries.dboViews")!;
        using var connection=new SqlConnection(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"));
        connection.Open();
        Execute(connection,"SET LANGUAGE us_english; SET DATEFIRST 7; SET DATEFORMAT mdy;");
        foreach(var table in tables){
            CreateTemporaryTable(connection,table);
        }
        for(var index=0;index<queries.Length;index++){
            if(!translations[index].Succeeded){
                continue;
            }
            var expected=QueryServer(connection,queries[index].Replace("{","#",StringComparison.Ordinal).Replace("}","",StringComparison.Ordinal));
            var actual=QueryTranslation(views,reader,$"Q{index}");
            if(!expected.Equals(actual)){
                failures.Add($"Q{index}: {queries[index]}\n    本物: {expected}\n    訳 : {actual}\n    C#: {translations[index].MemberSource}");
            }
        }
        Assert.True(failures.Count==0,$"{failures.Count}/{queries.Length} 件が本物と違う:\n"+string.Join("\n",failures));
    }
    // 同じ結果にできないので、理由を出して断る形。番号は本物のエラー(null は、本物では動く)。
    private static readonly (string Query,string Code,int? Error)[] refused=[
        ("SELECT F % 2 AS X FROM {Kinds}","SQLT068",402),
        ("SELECT I % R AS X FROM {Kinds}","SQLT068",402),
        ("SELECT -B AS X FROM {Kinds}","SQLT065",8117),
        ("SELECT -Vc AS X FROM {Kinds}","SQLT065",8117),
        ("SELECT NULLIF(NULL, I) AS X FROM {Kinds}","SQLT077",4151),
        ("SELECT $922337203685477.5808 AS X FROM {Kinds}","SQLT076",151),
        ("SELECT DATEADD(hour, 1, Dt) AS X FROM {Kinds}","SQLT097",9810),
        ("SELECT DATEPART(minute, Dt) AS X FROM {Kinds}","SQLT097",9810),
        ("SELECT DATENAME(millisecond, Dt) AS X FROM {Kinds}","SQLT097",9810),
        ("SELECT DATEADD(microsecond, 1, Dti) AS X FROM {Kinds}","SQLT097",9810),
        ("SELECT DATEADD(nanosecond, 1, Sdt) AS X FROM {Kinds}","SQLT097",9810),
        ("SELECT DATEADD(microsecond, 1, '2020-05-06') AS X FROM {Kinds}","SQLT097",9810),
        ("SELECT DATEADD(iso_week, 1, Dt27) AS X FROM {Kinds}","SQLT097",9810),
        ("SELECT DATEPART(tzoffset, Dti) AS X FROM {Kinds}","SQLT097",9810),
        ("SELECT DATEDIFF(iso_week, Dt, Dti) AS X FROM {Kinds}","SQLT097",9806),
        ("SELECT DATEDIFF_BIG(tzoffset, Dt, Dti) AS X FROM {Kinds}","SQLT097",9806),
        ("SELECT DATEPART(nanosecond, Dti) AS X FROM {Kinds}","SQLT097",null),
        ("SELECT Id FROM {Kinds} WHERE Dti = Dt27","SQLT064",null),
        ("SELECT Id FROM {Kinds} WHERE Dt27 IN ('2020-01-01', Dti)","SQLT064",null),
        ("SELECT CAST(G AS varchar(10)) AS X FROM {Kinds}","SQLT110",8170),
        ("SELECT CAST(G AS nvarchar(10)) AS X FROM {Kinds}","SQLT110",8115),
        ("SELECT Id FROM {Kinds} WHERE V COLLATE French_CI_AS = 'a'","SQLT078",null),
        ("SELECT Id FROM {Kinds} WHERE V COLLATE No_Such_Collation = 'a'","SQLT078",448),
        ("SELECT I COLLATE Latin1_General_100_CS_AS AS X FROM {Kinds}","SQLT078",447),
        ("SELECT Id FROM {Kinds} WHERE V = W","SQLT079",468),
        ("SELECT Id FROM {Kinds} WHERE V LIKE K","SQLT079",468),
        ("SELECT Id FROM {Kinds} WHERE V IN ('a', K)","SQLT079",468),
        ("SELECT Id FROM {Kinds} WHERE V IN (SELECT K FROM {Kinds})","SQLT079",468),
        ("SELECT Id FROM {Kinds} WHERE V BETWEEN 'a' AND K","SQLT079",468),
        ("SELECT CHARINDEX(V, K) AS X FROM {Kinds}","SQLT079",468),
        ("SELECT NULLIF(V, K) AS X FROM {Kinds}","SQLT079",468),
        ("SELECT V AS X FROM {Kinds} UNION SELECT K FROM {Kinds}","SQLT079",468),
        ("SELECT a.Id FROM {Kinds} a JOIN {Kinds} b ON a.V = b.W","SQLT079",468),
        ("SELECT V AS X FROM {Kinds} UNION ALL SELECT K FROM {Kinds}","SQLT079",451),
        ("SELECT V + K AS X FROM {Kinds}","SQLT079",451),
        ("SELECT CASE WHEN Id = 1 THEN V ELSE W END AS X FROM {Kinds}","SQLT079",451),
        ("SELECT COUNT(DISTINCT V + K) AS X FROM {Kinds}","SQLT079",446),
        ("SELECT Id FROM {Kinds} WHERE V COLLATE Latin1_General_100_CS_AS = W COLLATE Latin1_General_100_BIN2","SQLT079",468),
        ("SELECT Id FROM {Kinds} WHERE V + W = 'aa'","SQLT079",4191),
        ("SELECT Id FROM {Kinds} WHERE CASE WHEN Id = 1 THEN V ELSE K END = 'a'","SQLT079",4191),
        ("SELECT Id FROM {Kinds} WHERE CONCAT(V, K) = 'aa'","SQLT079",4191),
    ];
    [Fact,Trait("Category","Unit")]public void RefusesWithReason(){
        var relation=new CatalogRelation("dbo",kinds.Name,"Database.dbo.Kinds","global::Oracle.Tables.dbo.Kinds",kinds.Columns.Select(column=>new CatalogColumn(column.Name,column.Name,column.Type,column.Nullable)).ToList());
        var translator=new Seamless.Database.SqlTranslation.SqlViewTranslator(new TranslationCatalog("Oracle","global::Oracle.Container","Japanese_CI_AS",[relation]));
        var failures=new List<string>();
        foreach(var (query,code,_) in refused){
            var translation=translator.Translate("dbo","Q",query.Replace("{","",StringComparison.Ordinal).Replace("}","",StringComparison.Ordinal));
            if(translation.Succeeded||!translation.Diagnostics.Any(diagnostic=>diagnostic.ToString().Contains(code,StringComparison.Ordinal))){
                failures.Add($"{query}\n    {(translation.Succeeded?translation.MemberSource:string.Join("; ",translation.Diagnostics))}");
            }
        }
        Assert.True(failures.Count==0,$"{failures.Count}/{refused.Length} 件が、決めた理由で断られない:\n"+string.Join("\n",failures));
    }
    /// <summary>断る理由に書いたエラー番号が、本物と合っているか。</summary>
    [SqlServerFact,Trait("Category","SqlServer")]public void RefusedErrorsMatchSqlServer(){
        using var connection=new SqlConnection(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"));
        connection.Open();
        Execute(connection,"SET LANGUAGE us_english; SET DATEFIRST 7; SET DATEFORMAT mdy;");
        CreateTemporaryTable(connection,kinds);
        var failures=refused.Select(item=>(item.Query,item.Error,Actual:QueryServer(connection,item.Query.Replace("{","#",StringComparison.Ordinal).Replace("}","",StringComparison.Ordinal)).Error))
            .Where(static item=>item.Error!=item.Actual).Select(static item=>$"{item.Query}: {item.Error} のはずが {item.Actual}").ToList();
        Assert.True(failures.Count==0,string.Join("\n",failures));
    }
    [SqlServerFact]public void GeographyMembersMatchSqlServer(){
        using var connection=new SqlConnection(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"));
        connection.Open();
        Execute(connection,"CREATE TABLE #Locations(Id int, Location geography, Destination geography);"+
            "INSERT #Locations VALUES(1,geography::Point(35,139,4326),geography::Point(34,135,4326)),"+
            "(2,NULL,geography::Point(34,135,4326)),(3,geography::Point(35,139,4326),NULL),"+
            "(4,geography::Point(35,139,4326),geography::Point(34,135,4269)),"+
            "(5,geography::STGeomFromText('LINESTRING(139 35,135 34)',4326),geography::Point(34,136,4326));");
        var rows=new List<object?[]>();
        using(var command=connection.CreateCommand()){
            command.CommandText="SELECT Id,CONVERT(varbinary(max),Location),CONVERT(varbinary(max),Destination) FROM #Locations";
            using var data=command.ExecuteReader();
            while(data.Read()){rows.Add([data.GetInt32(0),data.IsDBNull(1)?null:data.GetValue(1),data.IsDBNull(2)?null:data.GetValue(2)]);}
        }
        var geo=SqlTypeDescriptor.Of("geography");
        var table=new TestTable("Locations",[new("Id","int",false,SqlTypeDescriptor.Of("int")),new("Location","geography",true,geo),new("Destination","geography",true,geo)],rows);
        var relation=new CatalogRelation("dbo",table.Name,"Database.dbo.Locations","global::Oracle.Tables.dbo.Locations",table.Columns.Select(c=>new CatalogColumn(c.Name,c.Name,c.Type,c.Nullable)).ToList());
        var catalog=new TranslationCatalog("Oracle","global::Oracle.Container",Latin,[relation]);
        var translator=new Seamless.Database.SqlTranslation.SqlViewTranslator(catalog);
        const string query="SELECT p.Id,p.Location,p.Location.Lat AS Latitude,p.Location.Long AS Longitude,p.Location.STSrid AS Srid,p.Location.STDistance(p.Destination) AS Distance FROM Locations p";
        var view=translator.Translate("dbo","Spatial",query);
        Assert.True(view.Succeeded,string.Join("\n",view.Diagnostics));
        var compiled=TranslationCompiler.Compile("Oracle",TranslationCompiler.StubSource(catalog,[relation],[view]),translator.SourceFile([view],textRules:true));
        Assert.True(compiled.Assembly is not null,string.Join("\n",compiled.Errors));
        try{
            var assembly=compiled.Assembly!;
            StubData.Set(new Dictionary<string,object>{{"dbo.Locations",Rows(assembly,table)}});
            var actual=QueryTranslation(assembly.GetType("Oracle.Queries.dboViews")!,Activator.CreateInstance(assembly.GetType("Oracle.StubReader")!)!,"Spatial");
            var expected=QueryServer(connection,query.Replace("FROM Locations","FROM #Locations",StringComparison.Ordinal));
            Assert.NotNull(expected.Rows);
            Assert.Equal(5,expected.Rows.Count);
            Assert.NotNull(actual.Rows);
            Assert.Equal(expected.Rows.Count,actual.Rows.Count);
            // 空間ライブラリの版で倍精度の末尾が異なる。距離だけを 1 nm の絶対誤差で比べる。
            foreach(var (server,translated) in expected.Rows.Zip(actual.Rows)){
                var a=server.Split(',');var b=translated.Split(',');
                Assert.Equal(a[..^1],b[..^1]);
                if(a[^1]=="∅"){Assert.Equal(a[^1],b[^1]);}
                else{Assert.Equal(double.Parse(a[^1],CultureInfo.InvariantCulture),double.Parse(b[^1],CultureInfo.InvariantCulture),1e-9);}
            }
        }finally{StubData.Set([]);compiled.Unload();}
    }
    private sealed record Outcome(SortedSet<string>? Rows,int? Error){
        /// <summary>同じ値の行があるために、Rows に入らなかった行の数。</summary>
        internal int Repeated{get;init;}
        /// <summary>整数をより狭い整数型へ変えたときの桁あふれか。番号は本物が 220、普通の C# の計算は 8115 で、どちらもエラーで止まるので同じとみなす。</summary>
        public bool NarrowedInteger{get;init;}
        /// <summary>番号の無い例外。本物の結果とは、いつも違うとみなす。</summary>
        public string? Unexpected{get;init;}
        public override string ToString(){
            if(this.Unexpected is not null){return this.Unexpected;}
            if(this.Error is{} number){
                return "エラー "+number.ToString(CultureInfo.InvariantCulture);
            }
            return "{"+string.Join(" | ",this.Rows!)+"}";
        }
        public bool Equals(Outcome? other)=>other is not null&&this.Unexpected is null&&other.Unexpected is null&&(this.Error==other.Error||this.NarrowedInteger&&other.NarrowedInteger)&&(this.Rows is null&&other.Rows is null||this.Rows is not null&&other.Rows is not null&&this.Rows.SetEquals(other.Rows));
        public override int GetHashCode()=>0;
    }
    private static Outcome QueryServer(SqlConnection connection,string sql){
        using var command=connection.CreateCommand();
        command.CommandText=sql;
        try{
            using var reader=command.ExecuteReader();
            var rows=new SortedSet<string>(StringComparer.Ordinal);
            var repeated=0;
            while(reader.Read()){
                var values=new object?[reader.FieldCount];
                for(var i=0;i<values.Length;i++){
                    values[i]=reader.IsDBNull(i)?null:reader.GetDataTypeName(i).Split('.')[^1]=="geography"?reader.GetSqlBytes(i).Value:reader.GetValue(i);
                }
                if(!rows.Add(Key(values))){repeated++;}
            }
            return new(rows,null){Repeated=repeated};
        }catch(SqlException error){
            // money からの変換も 220 になるが、文面の値に小数が付く。
            return new(null,error.Number){NarrowedInteger=error.Number==220&&IntegerValue.IsMatch(error.Message)};
        }
    }
    private static Outcome QueryTranslation(Type views,object reader,string name){
        var getter=views.GetMethods(BindingFlags.Public|BindingFlags.Static).Single(method=>method.Name=="get_"+name&&method.GetParameters().Length==1);
        try{
            var set=(System.Collections.IEnumerable)getter.Invoke(null,[reader])!;
            var rows=new SortedSet<string>(StringComparer.Ordinal);
            var repeated=0;
            foreach(var row in set){
                var values=row!.GetType().GetProperties().Where(static property=>property.Name!="EqualityContract").Select(property=>property.GetValue(row)).ToArray();
                if(!rows.Add(Key(values))){repeated++;}
            }
            return new(rows,null){Repeated=repeated};
        }catch(Exception error){
            var actual=Unwrap(error);
            return ErrorNumber(actual) is{} number?new(null,number){NarrowedInteger=actual is OverflowException}:new(null,null){Unexpected=$"番号の無い例外 {actual.GetType().Name}: {actual.Message}"};
        }
    }
    [GeneratedRegex(@"value = -?[0-9]+\.\z")]
    private static partial Regex IntegerValue{get;}
    // 普通の C# の計算は、.NET の例外で失敗する。実行側は、これを SQL Server の番号にして返す。
    internal static int? ErrorNumber(Exception error)=>error switch{
        SqlFunctionException function=>function.Number,
        DivideByZeroException=>8134,
        OverflowException=>8115,
        ArgumentOutOfRangeException{TargetSite.DeclaringType:var owner} when owner==typeof(DateTime)||owner==typeof(DateOnly)=>517,
        _=>null
    };
    private static Exception Unwrap(Exception error){
        while(error is TargetInvocationException{InnerException:{} inner}){
            error=inner;
        }
        return error;
    }
    // 行を、型の違い(DateOnly と DateTime、float と double、decimal の桁の0)を吸収した文字列にする。
    // 空間の値は、文字にすると測地系の番号が落ちるので、SQL Server と同じバイナリー形式で比べる。
    private static string Key(object?[] values)=>string.Join(",",values.Select(static value=>(value is Microsoft.SqlServer.Types.SqlGeography or Microsoft.SqlServer.Types.SqlGeometry?SqlServerUdtBinary.ToBinary(value):value) switch{
        null=>"∅",
        DateOnly date=>date.ToDateTime(TimeOnly.MinValue).ToString("o",CultureInfo.InvariantCulture),
        DateTime date=>date.ToString("o",CultureInfo.InvariantCulture),
        decimal number=>(number/1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
        double number=>number.ToString("R",CultureInfo.InvariantCulture),
        float number=>((double)number).ToString("R",CultureInfo.InvariantCulture),
        byte or short or int or long=>System.Convert.ToInt64(value,CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        bool flag=>flag?"1":"0",
        string text=>"'"+text+"'",
        TimeOnly time=>time.ToTimeSpan().ToString("c",CultureInfo.InvariantCulture),
        TimeSpan time=>time.ToString("c",CultureInfo.InvariantCulture),
        DateTimeOffset offset=>offset.ToString("o",CultureInfo.InvariantCulture),
        byte[] bytes=>"0x"+System.Convert.ToHexString(bytes),
        _=>value!.ToString()!
    }));
    private static void Execute(SqlConnection connection,string sql){
        using var command=connection.CreateCommand();
        command.CommandText=sql;
        command.ExecuteNonQuery();
    }
    private static void CreateTemporaryTable(SqlConnection connection,TestTable table){
        var columns=table.Columns.Select(static column=>{
            var collation="";
            if(column.Type.Collation is{} name){
                collation=" COLLATE "+name;
            }
            var nullable=" NOT NULL";
            if(column.Nullable){
                nullable=" NULL";
            }
            return $"{column.Name} {column.SqlType}{collation}{nullable}";
        });
        Execute(connection,$"CREATE TABLE #{table.Name}({string.Join(",",columns)})");
        foreach(var row in table.Rows){
            using var command=connection.CreateCommand();
            var parameters=table.Columns.Select((column,i)=>{
                var name="@p"+i.ToString(CultureInfo.InvariantCulture);
                return column.SqlType=="hierarchyid"?$"CONVERT(hierarchyid,CONVERT(varbinary(892),{name}))":name;
            });
            command.CommandText=$"INSERT INTO #{table.Name} VALUES({string.Join(",",parameters)})";
            for(var i=0;i<row.Length;i++){
                var parameter=command.Parameters.AddWithValue("@p"+i.ToString(CultureInfo.InvariantCulture),row[i]??DBNull.Value);
                if(row[i] is DateTime&&table.Columns[i].Type.Name is "datetime2" or "date"){parameter.SqlDbType=System.Data.SqlDbType.DateTime2;}
            }
            command.ExecuteNonQuery();
        }
    }
    // 試験のデータを、コンパイルした仮のコンテナの行の型の ISet にする。
    private static object Rows(Assembly assembly,TestTable table){
        var rowType=assembly.GetType($"Oracle.Tables.dbo.{table.Name}")!;
        var parameters=rowType.GetConstructors().Single(static constructor=>constructor.GetParameters().Length>1).GetParameters();
        var array=Array.CreateInstance(rowType,table.Rows.Count);
        for(var r=0;r<table.Rows.Count;r++){
            var values=table.Rows[r].Select((value,i)=>{
                if(value is DateTime date&&(Nullable.GetUnderlyingType(parameters[i].ParameterType)??parameters[i].ParameterType)==typeof(DateOnly)){
                    return (object)DateOnly.FromDateTime(date);
                }
                if(value is byte or short&&(Nullable.GetUnderlyingType(parameters[i].ParameterType)??parameters[i].ParameterType)==typeof(int)){
                    return System.Convert.ToInt32(value,CultureInfo.InvariantCulture);
                }
                return value;
            }).ToArray();
            array.SetValue(Activator.CreateInstance(rowType,values),r);
        }
        return Activator.CreateInstance(typeof(ListSet<>).MakeGenericType(rowType),array)!;
    }
}
