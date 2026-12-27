using System.Data;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Seamless.Authentication;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Http;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Gateway.Tests;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Management;
using Seamless.Management.Server;
using Seamless.Security;
using Xunit.Abstractions;

namespace Management.Tests.Gateway;

/// <summary>
/// 同じ手続きを、使い捨ての SQL Server のデータベースと、そこから取り込んだ SeamlessDB で動かし、
/// 結果・通知・エラー・出力引数・戻り値・取引・表の中身が同じことを確かめる。
/// さらに、取り込んだ C# だけから手続きの T-SQL を作り、別の使い捨てのデータベースで動かして、同じことを確かめる。
/// </summary>
public sealed class ProcedureComparison(ITestOutputHelper output){
    private static string Connection=>Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")??"";

    private const string Tables="""
        CREATE TABLE dbo.Item(Id int NOT NULL CONSTRAINT PK_Item PRIMARY KEY,Name nvarchar(10) NOT NULL,Price money NULL,
            Qty decimal(8,2) NULL CONSTRAINT CK_Item_Qty CHECK(Qty>=0),Code char(4) NULL,Changed datetime2(3) NULL,Day date NULL,Flag bit NULL,Small tinyint NULL);
        CREATE TABLE dbo.Child(Id int NOT NULL CONSTRAINT PK_Child PRIMARY KEY,ItemId int NOT NULL CONSTRAINT FK_Child_Item REFERENCES dbo.Item(Id));
        CREATE TABLE dbo.Trace(Id int NOT NULL CONSTRAINT PK_Trace PRIMARY KEY,Amount decimal(9,2) NULL,Old varchar(5) NULL,Name nvarchar(12) NULL,K int NULL,Fixed smallint NOT NULL);
        CREATE TABLE dbo.Log(LogId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Log PRIMARY KEY,Text nvarchar(200) NULL,Number int NULL,Line int NULL,
            Source nvarchar(200) NULL,Severity int NULL,State int NULL,Xs int NULL,Tc int NULL);
        """;
    private const string Seed="""
        INSERT dbo.Item(Id,Name,Price,Qty,Code,Changed,Day,Flag,Small) VALUES(1,N'one',10.5,1.25,'a','2026-01-02T03:04:05.678','2026-01-02',1,10),(2,N'two',20,2.5,'bb',NULL,NULL,0,20),(3,N'three',NULL,NULL,NULL,NULL,NULL,NULL,NULL);
        INSERT dbo.Child(Id,ItemId) VALUES(1,1);
        """;

    // 比べる手続きのまとまり。From があれば、手続きの定義はその実物のデータベースから読む(読むだけ)。
    private sealed record Fixture(string Name,string[] Tables,string Seed,string[] Clear,string[] Queries,Sample[] Samples,string? From=null){
        // 実物から取る組は、CURRENT_USER を使うので、所有者のいる DB で比べる。
        internal bool Owned=>this.From is not null;
    }
    // 1つの手続きと、その呼び方の組。
    private sealed record Sample(string Name,string Sql,params Call[] Calls);
    private sealed record Call(string? Before,params (string Name,object? Value,SqlDbType Type,int Size,bool Output)[] Arguments);
    private static (string,object?,SqlDbType,int,bool) Int(string name,object? value,bool output=false)=>(name,value,SqlDbType.Int,0,output);
    private static (string,object?,SqlDbType,int,bool) Text(string name,object? value,bool output=false,int size=100)=>(name,value,SqlDbType.NVarChar,size,output);
    private static Call With(params (string,object?,SqlDbType,int,bool)[] arguments)=>new(null,arguments);
    private static Call Inside(params (string,object?,SqlDbType,int,bool)[] arguments)=>new("BEGIN TRANSACTION",arguments);
    private static Call Strict(params (string,object?,SqlDbType,int,bool)[] arguments)=>new("SET XACT_ABORT ON",arguments);
    private static Call[] Each(int count,Func<int,Call> call)=>[..Enumerable.Range(1,count).Select(call)];

    private static readonly Sample[] samples=[
        new("dbo.p_variables","""
            CREATE PROCEDURE dbo.p_variables @a int,@b nvarchar(5),@c decimal(5,1),@d char(4)=NULL AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @i int=0,@sum int,@s varchar(8)='abc',@m money=1.23456,@day date='2026-02-03';
                SET @sum=ISNULL(@a,-1);
                WHILE @i<5
                BEGIN
                    SET @i+=1;
                    IF @i=2 CONTINUE;
                    IF @i=4 BREAK;
                    DECLARE @inner int=@i*10;
                    SET @sum=@sum+@inner;
                END;
                SET @s=@s+'defghij';
                SET @s=@s+@s;
                PRINT @s+'|';
                PRINT @i;
                SELECT @i AS i,@sum AS total,@s AS s,@m AS m,@b AS b,@c AS c,@d+'|' AS d,DATEADD(day,@i,@day) AS next,@inner AS [inner];
                SELECT @sum=Id,@s=Name FROM dbo.Item WHERE Id>=2;
                SELECT @s AS s;
                SELECT @s=Name FROM dbo.Item WHERE Id=99;
                SELECT @s AS s;
                SET @s=(SELECT Name FROM dbo.Item WHERE Id=99);
                SELECT @s AS s;
                RETURN @i;
            END
            """,With(Int("@a",5),Text("@b","abcdefg"),("@c",12.345m,SqlDbType.Decimal,0,false)),With(Int("@a",null),Text("@b",null),("@c",null,SqlDbType.Decimal,0,false),Text("@d","xy")),
            With(Int("@a",1),Text("@b","x"),("@c",123456.7m,SqlDbType.Decimal,0,false))),
        new("dbo.p_continue","""
            CREATE PROCEDURE dbo.p_continue @k int AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @i int=1,@t tinyint=1,@s varchar(10)='abc',@big nvarchar(50)=N'12345678901234567890';
                INSERT dbo.Log(Text) VALUES(N'before');
                IF @k=1 INSERT dbo.Item(Id,Name) VALUES(1,N'dup');
                IF @k=2 INSERT dbo.Item(Id,Name) VALUES(4,NULL);
                IF @k=3 INSERT dbo.Item(Id,Name,Qty) VALUES(4,N'check',-1);
                IF @k=4 INSERT dbo.Child(Id,ItemId) VALUES(2,99);
                IF @k=5 INSERT dbo.Item(Id,Name) VALUES(4,@big);
                IF @k=6 SET @i=1/0;
                IF @k=7 SET @t=300;
                IF @k=8 SET @i=@s;
                IF @k=9 UPDATE dbo.Item SET Small=Small*100;
                IF @k=10 DELETE FROM dbo.Item WHERE Id=1;
                IF @k=11 SET @i=(SELECT Id FROM dbo.Item);
                IF @k=12 IF 1/0=1 PRINT 'then' ELSE PRINT 'else';
                IF @k=13 WHILE 1/0=1 PRINT 'loop';
                IF @k=14 COMMIT;
                IF @k=15 ROLLBACK;
                IF @k=16 RAISERROR(N'stop %d %s',16,3,@k,N'x');
                IF @k=17 THROW 50010,N'thrown',4;
                IF @k=18 RAISERROR(N'note %5d|%-4s|%04d',5,3,@k,N'ab',7);
                IF @k=19 RAISERROR(N'eleven',11,1);
                IF @k=20 SET @i=99999999999;
                IF @k=21 INSERT dbo.Item(Id,Name,Small) VALUES(4,N'small',@k*100);
                IF @k=22 INSERT dbo.Item(Id,Name,Small,Day) VALUES(4,N'text','12','2026-02-03'),(5,@k,@k,@s);
                IF @k=23 INSERT dbo.Item(Id,Name,Qty) SELECT Id+10,Name,Price*100000 FROM dbo.Item WHERE Id<3;
                IF @k=24 UPDATE dbo.Item SET Qty=Price/3,Price=Qty/3,Changed=Day,Code=Name WHERE Id<3 AND LEN(Name)=3 AND Code IS NOT NULL;
                IF @k=25 DELETE FROM dbo.Item WHERE Id>1 AND Name LIKE N't%';
                INSERT dbo.Log(Text,Number,Tc) VALUES(N'after',@i,@@TRANCOUNT);
                PRINT 'end';
            END
            """,[..Each(25,k=>With(Int("@k",k))),..Each(25,k=>Inside(Int("@k",k))),..Each(25,k=>Strict(Int("@k",k)))]),
        new("dbo.p_try","""
            CREATE PROCEDURE dbo.p_try @k int,@again int AS
            BEGIN
                SET NOCOUNT ON;
                BEGIN TRY
                    INSERT dbo.Log(Text) VALUES(N'before');
                    DECLARE @i int,@t tinyint,@s varchar(10)='abc',@d datetime,@g uniqueidentifier;
                    IF @k=1
                        INSERT dbo.Item(Id,Name)
                            VALUES(1,N'dup');
                    IF @k=2 INSERT dbo.Item(Id,Name) VALUES(4,NULL);
                    IF @k=3 INSERT dbo.Item(Id,Name,Qty) VALUES(4,N'check',-1);
                    IF @k=4 INSERT dbo.Child(Id,ItemId) VALUES(2,99);
                    IF @k=5 SET @i=1/0;
                    IF @k=6 SET @t=300;
                    IF @k=7 SET @i=@s;
                    IF @k=8 SET @d=@s;
                    IF @k=9 SET @g=@s;
                    IF @k=10 RAISERROR(N'raised',12,9);
                    IF @k=11 THROW 50011,N'thrown',6;
                    IF @k=12 RAISERROR(N'info',10,1);
                    IF @k=13 COMMIT;
                    IF @k=14 BEGIN SELECT Id FROM dbo.Item ORDER BY Id; SET @i=1/0; END;
                    INSERT dbo.Log(Text) VALUES(N'after');
                END TRY
                BEGIN CATCH
                    SELECT ERROR_NUMBER() AS n,ERROR_SEVERITY() AS sev,ERROR_STATE() AS st,ERROR_LINE() AS line,ERROR_PROCEDURE() AS source,XACT_STATE() AS xs,@@TRANCOUNT AS tc;
                    IF XACT_STATE()=-1 ROLLBACK;
                    INSERT dbo.Log(Text,Number,Line,Source,Severity,State,Xs,Tc)
                        VALUES(N'catch',ERROR_NUMBER(),ERROR_LINE(),ERROR_PROCEDURE(),ERROR_SEVERITY(),ERROR_STATE(),XACT_STATE(),@@TRANCOUNT);
                    IF @again=1 THROW;
                    IF @again=2 INSERT dbo.Item(Id,Name) VALUES(1,N'again');
                END CATCH;
                SELECT ERROR_NUMBER() AS n;
                PRINT 'end';
            END
            """,[..Each(14,k=>With(Int("@k",k),Int("@again",0))),..Each(14,k=>Inside(Int("@k",k),Int("@again",0))),..Each(14,k=>Strict(Int("@k",k),Int("@again",0))),
                With(Int("@k",1),Int("@again",1)),With(Int("@k",5),Int("@again",2)),Inside(Int("@k",5),Int("@again",1)),Strict(Int("@k",1),Int("@again",2))]),
        new("dbo.p_transaction","""
            CREATE PROCEDURE dbo.p_transaction @k int AS
            BEGIN
                SET NOCOUNT ON;
                IF @k=6 SET XACT_ABORT ON;
                BEGIN TRY
                    BEGIN TRANSACTION;
                    UPDATE dbo.Item SET Name=N'changed',Price=Price+1,Changed='2026-05-06T07:08:09.1234' WHERE Id<=2;
                    SELECT Name,Price,Changed FROM dbo.Item ORDER BY Id;
                    IF @k=1 INSERT dbo.Item(Id,Name) VALUES(1,N'dup');
                    IF @k=2 BEGIN ROLLBACK; RETURN 5; END;
                    IF @k=3 BEGIN
                        SAVE TRANSACTION sp;
                        DELETE FROM dbo.Child;
                        SELECT COUNT(*) AS n FROM dbo.Child;
                        ROLLBACK TRANSACTION sp;
                    END;
                    IF @k=4 RETURN 6;
                    IF @k=5 BEGIN BEGIN TRANSACTION; COMMIT; END;
                    IF @k=6 INSERT dbo.Item(Id,Name) VALUES(1,N'dup');
                    COMMIT TRANSACTION;
                    SELECT COUNT(*) AS n,@@TRANCOUNT AS tc FROM dbo.Child;
                END TRY
                BEGIN CATCH
                    DECLARE @n int=ERROR_NUMBER(),@x int=XACT_STATE();
                    IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
                    INSERT dbo.Log(Number,Xs,Tc) VALUES(@n,@x,@@TRANCOUNT);
                END CATCH
            END
            """,[..Each(7,k=>With(Int("@k",k))),..Each(7,k=>Inside(Int("@k",k)))]),
        new("dbo.p_rowcount","""
            CREATE PROCEDURE dbo.p_rowcount AS
            BEGIN
                DECLARE @r int,@e int,@x int;
                UPDATE dbo.Item SET Flag=1 WHERE Id>=2;
                SET @r=@@ROWCOUNT;
                SELECT @r AS r,@@ROWCOUNT AS afterset;
                SELECT @@ROWCOUNT AS afterselect;
                SELECT @x=Id FROM dbo.Item;
                SELECT @@ROWCOUNT AS afterassign,@x AS x;
                IF @@ROWCOUNT=1 PRINT 'one';
                DELETE FROM dbo.Item WHERE Id=77;
                IF @@ROWCOUNT=0 SELECT @@ROWCOUNT AS afterif;
                INSERT dbo.Item(Id,Name) VALUES(1,N'dup');
                SELECT @e=@@ERROR,@r=@@ROWCOUNT;
                SELECT @e AS e,@r AS r;
                INSERT dbo.Item(Id,Name) VALUES(5,N'five'),(6,N'six');
                IF @@ERROR=0 PRINT 'inserted';
                UPDATE dbo.Item SET Small=@@TRANCOUNT,Qty=XACT_STATE() WHERE Id=5;
                INSERT dbo.Log(Text,Number) SELECT Name,Id FROM dbo.Item WHERE Id>4;
                SELECT @@ROWCOUNT AS copied,SCOPE_IDENTITY() AS identityvalue,@@IDENTITY AS lastvalue;
            END
            """,With()),
        new("dbo.p_output","""
            CREATE PROCEDURE dbo.p_output @a int,@b nvarchar(5) OUTPUT,@c int=7 OUTPUT,@e decimal(6,2) OUTPUT AS
            BEGIN
                SET NOCOUNT ON;
                IF @a=1 RETURN;
                SET @b=@b+N'xyz';
                SET @c=ISNULL(@c,0)+@a;
                SET @e=@a/3.0;
                IF @a=2 INSERT dbo.Item(Id,Name) VALUES(1,N'dup');
                IF @a=3 THROW 50012,N'no output',1;
            END
            """,[..Each(5,k=>With(Int("@a",k),Text("@b","abc",true),Int("@c",k==4?null:k,true),("@e",null,SqlDbType.Decimal,0,true))),
                With(Int("@a",1000),Text("@b",null,true),Int("@c",1,true),("@e",null,SqlDbType.Decimal,0,true)),
                With(Int("@a",-100000),Text("@b","a",true),Int("@c",1,true),("@e",null,SqlDbType.Decimal,0,true))]),
        new("dbo.p_caller","""
            CREATE PROCEDURE dbo.p_caller @k int AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @status int=99,@b nvarchar(5)=N'ab',@c int=1,@e decimal(6,2);
                IF @k<10 EXEC @status=dbo.p_output @k,@b OUTPUT,@c OUTPUT,@e OUTPUT;
                IF @k=10 EXEC @status=dbo.p_output @a=5,@b=@b OUTPUT,@e=@e;
                IF @k=11 BEGIN TRY EXEC @status=dbo.p_output 2,@b OUTPUT,@c OUTPUT,@e OUTPUT; END TRY
                    BEGIN CATCH SELECT ERROR_NUMBER() AS n,ERROR_PROCEDURE() AS source,ERROR_LINE() AS line; END CATCH;
                IF @k=12 EXEC @status=dbo.p_continue 1;
                IF @k=13 EXEC @status=dbo.p_continue 8;
                IF @k=14 BEGIN BEGIN TRANSACTION; EXEC @status=dbo.p_continue 15; END;
                IF @k=15 BEGIN TRY BEGIN TRANSACTION; EXEC dbo.p_continue 15; END TRY
                    BEGIN CATCH SELECT ERROR_NUMBER() AS n,ERROR_PROCEDURE() AS source,ERROR_STATE() AS st,@@TRANCOUNT AS tc; END CATCH;
                SELECT @status AS status,@b AS b,@c AS c,@e AS e,@@TRANCOUNT AS tc;
                RETURN 3;
            END
            """,Each(15,k=>With(Int("@k",k)))),
        // 引数へ入らない値と、OUTPUT で受ける変数へ入らない値。
        new("dbo.p_wide","""
            CREATE PROCEDURE dbo.p_wide @small tinyint,@c int OUTPUT,@b nvarchar(10)=NULL OUTPUT AS
            BEGIN
                SET NOCOUNT ON;
                INSERT dbo.Log(Text) VALUES(N'wide');
                SET @c=@c+@small;
                SET @b=N'abcdef';
                SELECT @c AS c;
            END
            """,With(Int("@small",10),Int("@c",250,true)),With(Int("@small",256),Int("@c",250,true)),With(Int("@small",-1),Int("@c",250,true)),
            With(Int("@small",10),("@c",(byte)240,SqlDbType.TinyInt,0,true)),With(Int("@small",10),("@c",(byte)250,SqlDbType.TinyInt,0,true)),
            With(Int("@small",10),("@c",(byte)250,SqlDbType.TinyInt,0,true)) with{Before="BEGIN TRANSACTION"},With(Int("@small",256),Int("@c",250,true)) with{Before="BEGIN TRANSACTION"}),
        new("dbo.p_narrow","""
            CREATE PROCEDURE dbo.p_narrow @k int AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @t tinyint=250,@s nvarchar(3)=N'q',@big int=300,@d decimal(4,2)=1.5;
                IF @k=1 EXEC dbo.p_wide 1,@t OUTPUT,@s OUTPUT;
                IF @k=2 EXEC dbo.p_wide 10,@t OUTPUT,@s OUTPUT;
                IF @k=3 BEGIN TRY EXEC dbo.p_wide 10,@t OUTPUT,@s OUTPUT; END TRY
                    BEGIN CATCH SELECT ERROR_NUMBER() AS n,ERROR_STATE() AS st,@@TRANCOUNT AS tc,@t AS t; END CATCH;
                IF @k=4 BEGIN BEGIN TRANSACTION; EXEC dbo.p_wide 10,@t OUTPUT,@s OUTPUT; END;
                IF @k=5 BEGIN TRY BEGIN TRANSACTION; EXEC dbo.p_wide 10,@t OUTPUT,@s OUTPUT; END TRY
                    BEGIN CATCH SELECT ERROR_NUMBER() AS n,XACT_STATE() AS x,@t AS t; ROLLBACK; END CATCH;
                IF @k=6 EXEC dbo.p_wide @big,@t OUTPUT,@s OUTPUT;
                IF @k=7 BEGIN TRY EXEC dbo.p_wide @big,@t OUTPUT,@s OUTPUT; END TRY
                    BEGIN CATCH SELECT ERROR_NUMBER() AS n,@t AS t; END CATCH;
                IF @k=8 EXEC dbo.p_wide 1,@d OUTPUT,@s OUTPUT;
                IF @k=9 BEGIN SET @d=99; EXEC dbo.p_wide 1,@d OUTPUT,@s OUTPUT; END;
                SELECT @t AS t,@s AS s,@d AS d,@@TRANCOUNT AS tc;
            END
            """,Each(9,k=>With(Int("@k",k)))),
        // 結果の行を読む途中で起きるエラー。
        new("dbo.p_deep","""
            CREATE PROCEDURE dbo.p_deep @depth int AS
            BEGIN
                SET NOCOUNT ON;
                WITH Steps(N) AS (SELECT 0 FROM dbo.Item WHERE Id=1 UNION ALL SELECT s.N+1 FROM Steps s JOIN dbo.Item i ON i.Id IN (1,2) WHERE s.N<@depth)
                SELECT N FROM Steps ORDER BY N OPTION (MAXRECURSION 2);
            END
            """,With(Int("@depth",2)),With(Int("@depth",3)),Inside(Int("@depth",3)),Strict(Int("@depth",3))),
        new("dbo.p_share","""
            CREATE PROCEDURE dbo.p_share @s nvarchar(5),@n tinyint AS
            BEGIN
                SET NOCOUNT ON;
                SELECT CONVERT(int,@s)/@n AS n;
            END
            """,[..new[]{("12",3),("x",3),("12",0),("12",300)}.SelectMany(static pair=>new[]{With(Text("@s",pair.Item1),Int("@n",pair.Item2)),Inside(Text("@s",pair.Item1),Int("@n",pair.Item2))})]),
        // TRY の中で SELECT が途中で失敗しても、列の見出しとそこまでの行は返る。並べ替えがあると、そこまでの行は実行計画で変わるので、比べない。
        new("dbo.p_part","""
            CREATE PROCEDURE dbo.p_part @at int AS
            BEGIN
                SET NOCOUNT ON;
                BEGIN TRY
                    IF @at=0 SELECT 1/@at AS n;
                    SELECT Id,10/(Id-@at) AS n FROM dbo.Item;
                    PRINT 'end';
                END TRY
                BEGIN CATCH
                    SELECT @@ROWCOUNT AS c,ERROR_NUMBER() AS n;
                END CATCH;
            END
            """,With(Int("@at",0)),With(Int("@at",1)),With(Int("@at",3)),With(Int("@at",9)),Inside(Int("@at",3)),Strict(Int("@at",3))),
        // エラーの情報の符号を変える計算。
        new("dbo.p_minus","""
            CREATE PROCEDURE dbo.p_minus @n int AS
            BEGIN
                DECLARE @code int;
                BEGIN TRY
                    SELECT 10/@n AS n;
                    THROW 50010,N'done',1;
                END TRY
                BEGIN CATCH
                    SET @code=-ERROR_NUMBER();
                    SELECT @code AS c,1-(-ERROR_SEVERITY()*2) AS s,- -ERROR_NUMBER() AS n,-(ERROR_STATE()+@n) AS t,-(@n*2) AS v;
                END CATCH;
                SELECT -ERROR_NUMBER() AS outside;
            END
            """,With(Int("@n",0)),With(Int("@n",3)),With(Int("@n",null)),Inside(Int("@n",0))),
        new("dbo.p_top","""
            CREATE PROCEDURE dbo.p_top @n int,@p float=50 AS
            BEGIN
                DECLARE @x int=-1,@name nvarchar(10)=N'none';
                INSERT dbo.Item(Id,Name,Price,Code) VALUES(4,N'Two ',20,'b'),(5,N'öne',5,NULL),(6,N'ONE',10.5,'A');
                SET @x=(SELECT TOP 1 Id FROM dbo.Item WHERE Price>7 ORDER BY Price,Id DESC);
                SELECT @x AS lowest;
                SELECT TOP(@n) Id,Name FROM dbo.Item ORDER BY Name DESC,Id;
                SELECT TOP(@n+1) Id AS Name,Name AS other FROM dbo.Item ORDER BY Name;
                SELECT TOP 1 @x=Id,@name=Name FROM (SELECT TOP 50 PERCENT Id,Name,Code FROM dbo.Item WHERE Id<>3 ORDER BY Code,Id) AS half ORDER BY Code DESC,Id DESC;
                SELECT @x AS middle,@name AS name;
                SELECT Id FROM dbo.Item WHERE Id IN(SELECT TOP(@n) Id FROM dbo.Item ORDER BY Changed DESC,Id DESC) ORDER BY Id;
                SELECT i.Id,(SELECT TOP(1) j.Name FROM dbo.Item AS j WHERE j.Id>i.Id ORDER BY j.Id) AS following FROM dbo.Item AS i ORDER BY i.Id;
                SELECT TOP(@p) PERCENT Id,Code FROM dbo.Item ORDER BY Code,Id;
                SELECT TOP(2) Id,Name FROM dbo.Item WHERE Id>=5 AND EXISTS(SELECT TOP(@n) 1 FROM dbo.Item WHERE Price=20) ORDER BY Id;
                INSERT dbo.Child(Id,ItemId) SELECT TOP(@n) Id+100,Id FROM dbo.Item ORDER BY Id DESC;
                SELECT TOP 0 Id FROM dbo.Item;
                SELECT TOP(@n) a.Id,b.Id AS other FROM dbo.Item AS a INNER JOIN dbo.Item AS b ON a.Price=b.Price AND a.Id<b.Id ORDER BY a.Id DESC,b.Id;
            END
            """,With(Int("@n",2)),With(Int("@n",0)),With(Int("@n",50),("@p",33.4,SqlDbType.Float,0,false)),With(Int("@n",1),("@p",0.0,SqlDbType.Float,0,false))),
        new("dbo.p_key","""
            CREATE PROCEDURE dbo.p_key @from int,@to int AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @n int;
                BEGIN TRY
                    IF @from IS NULL UPDATE dbo.Item SET Id=Id+@to,Name=Name+N'!' WHERE Id>1;
                    ELSE UPDATE dbo.Item SET Id=@to WHERE Id=@from;
                    SET @n=@@ROWCOUNT;
                    SELECT @n AS n;
                END TRY
                BEGIN CATCH
                    SELECT ERROR_NUMBER() AS e,ERROR_LINE() AS l;
                END CATCH;
                SELECT Id,Name FROM dbo.Item ORDER BY Id;
            END
            """,With(Int("@from",2),Int("@to",9)),With(Int("@from",2),Int("@to",2)),With(Int("@from",2),Int("@to",3)),With(Int("@from",1),Int("@to",9)),With(Int("@from",7),Int("@to",1)),
                With(Int("@from",null),Int("@to",1)),With(Int("@from",null),Int("@to",-1)),With(Int("@from",null),Int("@to",5)),Inside(Int("@from",null),Int("@to",1)),Inside(Int("@from",2),Int("@to",3))),
        new("dbo.p_topwrong","""
            CREATE PROCEDURE dbo.p_topwrong @n int,@p float,@safe bit AS
            BEGIN
                DECLARE @x int=-1;
                INSERT dbo.Log(Text) VALUES(N'before');
                IF @safe=0
                BEGIN
                    SELECT TOP(@n) @x=Id FROM dbo.Item ORDER BY Id;
                    SELECT TOP(@p) PERCENT @x=Id FROM dbo.Item ORDER BY Id;
                    SELECT @x AS x;
                END
                ELSE
                BEGIN TRY
                    BEGIN TRANSACTION;
                    SELECT TOP(@n) @x=Id FROM dbo.Item ORDER BY Id;
                    SELECT TOP(@p) PERCENT @x=Id FROM dbo.Item ORDER BY Id;
                    COMMIT;
                    SELECT @x AS x;
                END TRY
                BEGIN CATCH
                    SELECT ERROR_NUMBER() AS n,ERROR_SEVERITY() AS s,ERROR_STATE() AS st,ERROR_LINE() AS l,XACT_STATE() AS x,@@TRANCOUNT AS t;
                    IF @@TRANCOUNT>0 ROLLBACK;
                END CATCH
                INSERT dbo.Log(Text,Number) VALUES(N'after',@x);
            END
            """,[..from safe in new[]{false,true}
                from bad in new(int?,double?)[]{(2,50),(-1,50),(null,50),(1,101),(1,-1),(1,null)}
                select With(Int("@n",bad.Item1),("@p",bad.Item2,SqlDbType.Float,0,false),("@safe",safe,SqlDbType.Bit,0,false)),
                Inside(Int("@n",-1),("@p",5.0,SqlDbType.Float,0,false),("@safe",false,SqlDbType.Bit,0,false)),Strict(Int("@n",-1),("@p",5.0,SqlDbType.Float,0,false),("@safe",false,SqlDbType.Bit,0,false))]),
        new("dbo.p_failures","""
            CREATE PROCEDURE dbo.p_failures @k int,@safe bit=0 AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @i int=300,@t tinyint=1,@d datetime='2020-01-01',@s varchar(20)='2020-13-45',@f float=1e40,@m smallmoney=1,@b bigint=99999999999,@q decimal(5,2)=1,@z int=0,@w nvarchar(10)=N'-',@u uniqueidentifier='6F9619FF-8B86-D011-B42D-00C04FC964FF';
                INSERT dbo.Log(Text) VALUES(N'before');
                IF @k=1 SET @t=@i;
                IF @k=2 SET @d=CONVERT(datetime,@s);
                IF @k=3 SET @i=@f;
                IF @k=4 SET @m=@b;
                IF @k=5 SET @i=ISNULL(@b/@z,5);
                IF @k=6 SET @f=SQRT(-@f);
                IF @k=7 SET @i=CONVERT(int,'99999999999');
                IF @k=8 SET @i='abc';
                IF @k=9 SET @q=@i*10;
                IF @k=10 IF @i/@z=1 SET @i=7 ELSE SET @i=8;
                IF @k=11 SELECT Id,10/(Id-2) AS a,CASE WHEN 10/(Id-2)>0 THEN 1 ELSE 0 END AS b,Name+N'x' AS c FROM dbo.Item ORDER BY Id;
                IF @k=12 SELECT SUM(Id/(Id-2)) AS s,SUM(CAST(Id AS int)*2000000000) AS o,COUNT(10/(Id-2)) AS c FROM dbo.Item WHERE Id<>9;
                IF @k=13 UPDATE dbo.Item SET Name=Name+N'0123456789' WHERE Id<3;
                IF @k=14 INSERT dbo.Item(Id,Name,Price,Small,Qty) VALUES(4,N'12345678901234',1/@z,@i,@f),(5,@s,2,@i-100,3);
                IF @k=15 INSERT dbo.Item(Id,Name) VALUES(10/@z,N'null key');
                IF @k=16 UPDATE dbo.Item SET @w=Name,@i=Id/(Id-1),Qty=-1 WHERE Id=1;
                IF @k=17 UPDATE dbo.Item SET @w=Name,@i=Id/(Id-3),Flag=1 WHERE Id=3;
                IF @k=18 SELECT Id FROM dbo.Item WHERE 6/(Id-1)=3 OR Id=1 ORDER BY Id;
                IF @k=19 DELETE dbo.Item WHERE 2/(Id-2)=2;
                IF @k=20 SET @w=CONVERT(varchar(20),@u);
                IF @k=21 SET @w=CONVERT(nvarchar(10),@u);
                IF @k=22 SET @w=RIGHT(CONVERT(char(38),@u),6);
                IF @safe=1
                BEGIN TRY
                    BEGIN TRANSACTION;
                    SET @i=5%@z;
                    SET @t=@b;
                    COMMIT;
                END TRY
                BEGIN CATCH
                    INSERT dbo.Log(Number,Line,Severity,State,Xs,Tc) VALUES(ERROR_NUMBER(),ERROR_LINE(),ERROR_SEVERITY(),ERROR_STATE(),XACT_STATE(),@@TRANCOUNT);
                    IF @@TRANCOUNT>0 ROLLBACK;
                END CATCH
                SELECT @i AS i,@t AS t,@d AS d,@f AS f,@m AS m,@q AS q,@w AS w;
                INSERT dbo.Log(Text,Tc) VALUES(N'after',@@TRANCOUNT);
            END
            """,[..Each(22,k=>With(Int("@k",k))),With(Int("@k",0),("@safe",true,SqlDbType.Bit,0,false)),
                ..Each(22,k=>new(Outside+";SET ARITHABORT ON",Int("@k",k))),new("SET ARITHABORT ON",Int("@k",0),("@safe",true,SqlDbType.Bit,0,false))]),
        new("dbo.p_updateread","""
            CREATE PROCEDURE dbo.p_updateread @k int,@by int=1 AS
            BEGIN
                DECLARE @old money=-1,@new decimal(8,2)=-1,@name nvarchar(10)=N'-',@sum money=0,@count int,@r float=RAND();
                IF @r>=0 AND @r<1 AND CAST(100*RAND()+1 AS int) BETWEEN 1 AND 100 PRINT 'random';
                UPDATE dbo.Item SET @old=Price,Price=Price+@by,Small=Small-1 WHERE Id=@k;
                SELECT @@ROWCOUNT AS c,@old AS o;
                UPDATE dbo.Item SET @new=Qty=Qty*2+0.7,@name=Name WHERE Id=@k;
                SET @count=@@ROWCOUNT;
                SELECT @new AS w,@name AS name,@count AS c;
                UPDATE dbo.Item SET @sum=@sum+ISNULL(Price,1),Small=Id;
                UPDATE dbo.Item SET @sum+=1,Flag=1 WHERE Price IS NOT NULL;
                SELECT @sum AS total;
                UPDATE dbo.Item SET Qty=ISNULL(Qty,0)+@by,Code='zz' OUTPUT inserted.Id,inserted.Qty,deleted.Code,inserted.Name+N'!',@k,5 INTO dbo.Trace(Id,Amount,Old,Name,K,Fixed) WHERE Id>=@k;
                SET @count=@@ROWCOUNT;
                SELECT @count AS c;
                UPDATE dbo.Item SET @count=Id,Small=CASE WHEN Id=2 THEN 7 ELSE Small END OUTPUT inserted.Id+10,inserted.Small,inserted.Code,deleted.Name,NULL,1 INTO dbo.Trace WHERE Id=2;
                SELECT @count AS c;
            END
            """,With(Int("@k",1)),With(Int("@k",2),Int("@by",7)),With(Int("@k",3)),With(Int("@k",9)),With(Int("@k",null)),With(Int("@k",1),Int("@by",null)),Inside(Int("@k",1)),
                // 列に入らない値、制約違反、書き出し先のキーの重複。
                With(Int("@k",1),Int("@by",int.MaxValue)),With(Int("@k",1),Int("@by",-50)),
                new("INSERT dbo.Trace(Id,Fixed) VALUES(2,0)",Int("@k",1),Int("@by",1)),new("INSERT dbo.Trace(Id,Fixed) VALUES(2,0);SET XACT_ABORT ON",Int("@k",1),Int("@by",1)),
                new("INSERT dbo.Trace(Id,Fixed) VALUES(2,0);BEGIN TRANSACTION",Int("@k",1),Int("@by",1))),
        new("dbo.p_defaults","""
            CREATE PROCEDURE dbo.p_defaults @a int=-5,@b float=1.5,@c real=-2e3,@d decimal(9,3)=-1.25,@e datetime='2020-01-02',@f nvarchar(5)=abcdefg,@g varbinary(4)=0x0102,@h bit=1,
                @i bigint=9000000000,@j money=3,@k date='2021-03-04',@l smallmoney=2.5,@m char(4)=N'x',@n tinyint=7,@o uniqueidentifier=NULL,
                @od datetime2(3)='2022-01-02T03:04:05.678' OUTPUT,@om money=NULL OUTPUT,@on nvarchar(max)='z' OUTPUT,@oe date=NULL OUTPUT AS
            BEGIN
                SELECT @a AS a,@b AS b,@c AS c,@d AS d,@e AS e,@f AS f,@g AS g,@h AS h,@i AS i,@j AS j,@k AS k,@l AS l,@m AS m,@n AS n,@o AS o,@od AS od,@om AS om,@on AS [on],@oe AS oe;
                SET @od=DATEADD(day,1,@od);
                SET @om=@j/3+@l;
                SET @on=@on+REPLICATE(@f,3);
                SET @oe=@k;
                RETURN @a;
            END
            """,With(),With(Int("@a",3),("@l",7.25m,SqlDbType.SmallMoney,0,false),("@h",false,SqlDbType.Bit,0,false),("@om",1.5m,SqlDbType.Money,0,true),
                ("@on","q",SqlDbType.NVarChar,-1,true),Date("@k","2024-02-29"),
                ("@f","ABCDEFGHI",SqlDbType.NVarChar,20,false),("@g",new byte[]{1,2,3,4,5,6},SqlDbType.VarBinary,10,false),("@m","mnopqr",SqlDbType.VarChar,10,false))),
        new("dbo.p_clock","""
            CREATE PROCEDURE dbo.p_clock @when datetime2=NULL AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @start datetime2=SYSDATETIME(),@first datetime2(3),@second datetime2(3),@k int=0;
                SET @when=ISNULL(@when,SYSDATETIME());
                SELECT DATEDIFF(minute,@start,@when)/100000 AS late,CASE WHEN SYSDATETIME()>=@start THEN 1 ELSE 0 END AS ordered,DATEDIFF(day,GETDATE(),SYSDATETIME()) AS days;
                UPDATE dbo.Item SET Changed=SYSDATETIME();
                SELECT @first=MIN(Changed),@second=MAX(Changed) FROM dbo.Item;
                IF @first=@second PRINT 'same time in one statement';
                SET @start=SYSDATETIME();
                WHILE SYSDATETIME()<=DATEADD(millisecond,300,@start) SET @k=1;
                SELECT @k AS waited,DATENAME(year,'2026-05-06') AS y,DATEPART(week,'2026-01-04') AS w;
                UPDATE dbo.Item SET Changed=NULL,Code=CASE WHEN HASHBYTES(N'SHA2_256',Name+N'x')=HASHBYTES('SHA2_256',N'onex') THEN 'same' ELSE 'diff' END;
                SELECT HASHBYTES('MD5','abc') AS a,HASHBYTES('SHA1',N'abc') AS b,HASHBYTES('SHA2_512',CAST(NULL AS nvarchar(5))) AS c,HASHBYTES('SHA2_256',CAST(0x0102 AS varbinary(5))) AS d;
                UPDATE dbo.Item SET Name=(SELECT TOP 1 Name FROM dbo.Item WHERE Id=3) WHERE Id=1;
            END
            """,With(),With(Date("@when","2026-01-02"))),
        new("dbo.p_merge_twice","""
            CREATE PROCEDURE dbo.p_merge_twice @catch int AS
            BEGIN
                SET NOCOUNT ON;
                INSERT dbo.Log(Text) VALUES(N'before');
                IF @catch=1
                BEGIN
                    BEGIN TRY
                        MERGE dbo.Item AS t USING (SELECT 1 AS Id UNION ALL SELECT 1) AS s ON t.Id=s.Id
                        WHEN MATCHED THEN UPDATE SET Qty=5;
                    END TRY
                    BEGIN CATCH
                        DECLARE @state int=XACT_STATE(),@number int=ERROR_NUMBER();
                        PRINT CONCAT(N'catch ',@number,N' ',@state);
                    END CATCH
                END
                ELSE
                    MERGE dbo.Item AS t USING (SELECT 1 AS Id UNION ALL SELECT 1) AS s ON t.Id=s.Id
                    WHEN MATCHED THEN UPDATE SET Qty=5;
                PRINT 'end';
            END
            """,With(Int("@catch",1)),Inside(Int("@catch",1)),Strict(Int("@catch",1)),With(Int("@catch",0)),Inside(Int("@catch",0)),Strict(Int("@catch",0)))
    ];

    // AdventureWorks2016 の従業員の更新。表は、手続きが触る列と制約だけを写したもの。
    private const string EmployeeTables="""
        CREATE TABLE HumanResources.Employee(BusinessEntityID int NOT NULL CONSTRAINT PK_Employee PRIMARY KEY,NationalIDNumber nvarchar(15) NOT NULL,LoginID nvarchar(256) NOT NULL,
            OrganizationNode hierarchyid NULL,JobTitle nvarchar(50) NOT NULL,BirthDate date NOT NULL CONSTRAINT CK_Employee_BirthDate CHECK(BirthDate>='1930-01-01'),
            MaritalStatus nchar(1) NOT NULL CONSTRAINT CK_Employee_MaritalStatus CHECK(UPPER(MaritalStatus)='S' OR UPPER(MaritalStatus)='M'),
            Gender nchar(1) NOT NULL CONSTRAINT CK_Employee_Gender CHECK(UPPER(Gender)='F' OR UPPER(Gender)='M'),
            HireDate date NOT NULL CONSTRAINT CK_Employee_HireDate CHECK(HireDate>='1996-07-01'),CurrentFlag dbo.Flag NOT NULL);
        CREATE UNIQUE INDEX AK_Employee_LoginID ON HumanResources.Employee(LoginID);
        CREATE TABLE HumanResources.EmployeePayHistory(BusinessEntityID int NOT NULL CONSTRAINT FK_EmployeePayHistory_Employee REFERENCES HumanResources.Employee(BusinessEntityID),
            RateChangeDate datetime NOT NULL,Rate money NOT NULL CONSTRAINT CK_EmployeePayHistory_Rate CHECK(Rate>=6.50 AND Rate<=200.00),
            PayFrequency tinyint NOT NULL CONSTRAINT CK_EmployeePayHistory_PayFrequency CHECK(PayFrequency=2 OR PayFrequency=1),
            CONSTRAINT PK_EmployeePayHistory PRIMARY KEY(BusinessEntityID,RateChangeDate));
        CREATE TABLE dbo.ErrorLog(ErrorLogID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ErrorLog PRIMARY KEY,ErrorTime datetime NOT NULL CONSTRAINT DF_ErrorLog_ErrorTime DEFAULT GETDATE(),
            UserName sysname NOT NULL,ErrorNumber int NOT NULL,ErrorSeverity int NULL,ErrorState int NULL,ErrorProcedure nvarchar(126) NULL,ErrorLine int NULL,ErrorMessage nvarchar(4000) NOT NULL);
        """;
    private static Call Hire(int id,string? title,string hired,string changed,decimal rate,byte frequency,string? before=null)=>new(before,Int("@BusinessEntityID",id),Text("@JobTitle",title),
        Date("@HireDate",hired),Date("@RateChangeDate",changed),("@Rate",rate,SqlDbType.Money,0,false),("@PayFrequency",frequency,SqlDbType.TinyInt,0,false),("@CurrentFlag",id!=2,SqlDbType.Bit,0,false));
    private static Call Login(int id,string? node,string login,string? before=null)=>new(before,Int("@BusinessEntityID",id),
        ("@OrganizationNode",node is null?null:Microsoft.SqlServer.Types.SqlHierarchyId.Parse(node),SqlDbType.Udt,0,false),Text("@LoginID",login,size:300),Text("@JobTitle","Clerk"),
        Date("@HireDate","2011-02-03"),("@CurrentFlag",true,SqlDbType.Bit,0,false));
    private static Call Person(int id,string national,string birth,string marital,string gender,string? before=null)=>new(before,Int("@BusinessEntityID",id),Text("@NationalIDNumber",national),
        Date("@BirthDate",birth),Text("@MaritalStatus",marital),Text("@Gender",gender));
    private static (string,object?,SqlDbType,int,bool) Date(string name,string value)=>(name,DateTime.Parse(value,CultureInfo.InvariantCulture),SqlDbType.DateTime,0,false);
    private const string Outside="BEGIN TRANSACTION";
    private const string Abort="SET XACT_ABORT ON";

    private static readonly Fixture[] fixtures=[
        new("statements",[Tables],Seed,["dbo.Child","dbo.Item","dbo.Log","dbo.Trace"],["dbo.Item ORDER BY Id","dbo.Child ORDER BY Id","dbo.Log ORDER BY LogId","dbo.Trace ORDER BY Id"],samples),
        new("employees",["CREATE SCHEMA HumanResources","CREATE TYPE dbo.Flag FROM bit NOT NULL",EmployeeTables],"""
            INSERT HumanResources.Employee(BusinessEntityID,NationalIDNumber,LoginID,OrganizationNode,JobTitle,BirthDate,MaritalStatus,Gender,HireDate,CurrentFlag) VALUES(1,N'295847284',N'ken0',NULL,N'Officer','1969-01-29',N'S',N'M','2009-01-14',1),(2,N'245797967',N'terri0',0x58,N'Vice','1971-08-01',N'S',N'F','2008-01-31',1)
            INSERT HumanResources.EmployeePayHistory(BusinessEntityID,RateChangeDate,Rate,PayFrequency) VALUES(1,'2009-01-14',125.5,2)
            """,["HumanResources.EmployeePayHistory","HumanResources.Employee","dbo.ErrorLog"],
            ["HumanResources.Employee ORDER BY BusinessEntityID","HumanResources.EmployeePayHistory ORDER BY BusinessEntityID,RateChangeDate","dbo.ErrorLog ORDER BY ErrorLogID"],[
            new("dbo.uspPrintError",""),new("dbo.uspLogError",""),
            new("HumanResources.uspUpdateEmployeeHireInfo","",Hire(1,"Chief","2010-01-02","2010-01-02T03:04:05.123",130.12345m,1),Hire(2,"Chief","2010-01-02","2010-01-02",130,2),
                Hire(1,"Again","2010-01-02","2009-01-14",130,2),Hire(1,null,"2010-01-02","2010-01-02",130,2),Hire(1,new string('x',60),"2010-01-02","2010-01-02",130,2),
                Hire(9,"Nobody","2010-01-02","2010-01-02",130,2),Hire(1,"Old","1990-01-02","2010-01-02",130,2),Hire(1,"Rich","2010-01-02","2010-01-02",1000,2),
                Hire(1,"Often","2010-01-02","2010-01-02",130,7),Hire(1,"Out","2010-01-02","2010-01-02",130,2,Outside),Hire(1,"Out","2010-01-02","2009-01-14",130,2,Outside),
                Hire(1,"Abort","2010-01-02","2009-01-14",130,2,Abort)),
            new("HumanResources.uspUpdateEmployeeLogin","",Login(1,"/2/1/","ken1"),Login(1,null,"ken1"),Login(1,"/2/","terri0"),Login(9,"/2/","none"),Login(1,"/2/",new string('y',300)),
                Login(1,"/2/","terri0",Outside),Login(1,"/2/","terri0",Abort)),
            new("HumanResources.uspUpdateEmployeePersonalInfo","",Person(1,"1","1970-02-03","M","F"),Person(1,"12345678901234567890","1970-02-03","Married","Female"),Person(1,"1","1920-02-03","M","F"),
                Person(1,"1","1970-02-03","X","F"),Person(1,"1","1970-02-03","m","x"),Person(9,"1","1970-02-03","M","F"),Person(1,"1","1920-02-03","M","F",Outside))
        ],"AdventureWorks2016")
    ];

    public static TheoryData<string,bool> Modes{
        get{
            var modes=new TheoryData<string,bool>();
            foreach(var fixture in fixtures){
                modes.Add(fixture.Name,true);
                // 所有者を持てるのは、版を残す保存方式の DB だけ。
                if(!fixture.Owned){modes.Add(fixture.Name,false);}
            }
            return modes;
        }
    }

    [ExternalSqlServerTheory,Trait("Category","LiveSqlServer"),MemberData(nameof(Modes))]
    public Task ImportedProceduresBehaveLikeSqlServer(string set,bool versioned)=>ManagementTransport.WithServerCertificate(async certificate=>{
        var fixture=fixtures.Single(item=>item.Name==set);
        var samples=fixture.Samples;
        var definitions=samples.Select(static sample=>sample.Sql).ToArray();
        if(fixture.From is{} real){definitions=await Definitions(real,samples);}
        await using var source=await ThrowawayDatabase.CreateAsync(Connection,[..fixture.Tables,..definitions]);
        var original=await new SqlServerCatalogReader(source.ConnectionString).ReadForTransferAsync();
        const string name="ProcedureComparison";
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"procedures-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"),additionalReferences:typeof(Microsoft.SqlServer.Types.SqlHierarchyId).Assembly.Location);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=256L<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        using var gateway=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,fixture.Owned?[]:[ExternalTransferService.GatewayCatalog(original,name)]);
        await using var issuer=await OidcDevelopmentIssuer.StartAsync();
        using var tokens=new OidcTokenVerifier(issuer.Settings);
        var subject=new SecuritySubjectId(issuer.Id,"importer");
        var (serverId,databaseId,roleId)=(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        if(fixture.Owned){
            // CURRENT_USER は DB の所有者か登録した利用者だけが使える。本物の側の接続も所有者(dbo)なので、所有者として作る。
            using var creating=new AuthorizationManager(new(1,[new(serverId,null,SecurityResourceKind.Server,"gateway")],
                [new(roleId,"creator",[new(serverId,SecurityPermission.CreateDatabase)])],[new(subject,SecurityPrincipalKind.User,roleId)]));
            using var session=creating.CreateSession(new AuthenticatedIdentity(subject,subject.Value,[],DateTimeOffset.UtcNow.AddHours(1),DateTimeOffset.UtcNow));
            using var operation=session.BeginOperation();
            await gateway.Transactions.CreateDatabaseAsync(ExternalTransferService.GatewayCatalog(original,name),operation,serverId);
        }
        var adapter=gateway.Databases.Resolve(name).Adapter;
        var tables=adapter.GetTables().ToDictionary(table=>table.StableObjectId!.Value,table=>(table.SchemaName,table.TableName,Id:Guid.NewGuid()));
        var schemas=tables.Values.Select(static table=>table.SchemaName).Append("dbo").Distinct().ToDictionary(static schema=>schema,static _=>Guid.NewGuid());
        var procedures=samples.ToDictionary(static sample=>sample.Name,static _=>Guid.NewGuid());
        using var policy=new AuthorizationManager(new(1,[
            new(serverId,null,SecurityResourceKind.Server,"gateway"),new(databaseId,serverId,SecurityResourceKind.Database,name),
            ..schemas.Select(schema=>new SecurityResource(schema.Value,databaseId,SecurityResourceKind.Schema,schema.Key)),
            ..procedures.Select(procedure=>new SecurityResource(procedure.Value,schemas[procedure.Key.Split('.')[0]],SecurityResourceKind.Procedure,procedure.Key.Split('.')[1])),
            ..tables.Values.Select(table=>new SecurityResource(table.Id,schemas[table.SchemaName],SecurityResourceKind.Table,table.TableName))
        ],[new(roleId,"writer",[new(databaseId,SecurityPermission.Discover),
            ..procedures.Values.Select(static id=>new PermissionRule(id,SecurityPermission.Execute)),
            ..tables.Values.Select(static table=>new PermissionRule(table.Id,SecurityPermission.Read|SecurityPermission.Insert|SecurityPermission.Update|SecurityPermission.Delete))
        ])],[new(subject,SecurityPrincipalKind.User,roleId)]));
        ValueTask<AuthorizationLease?> Begin(AuthenticatedIdentity identity,CancellationToken cancellation){
            using var login=policy.CreateSession(identity);
            return ValueTask.FromResult<AuthorizationLease?>(login.BeginOperation(cancellation));
        }
        // 所有者は、所有していることだけで全部を使える。所有しない側は、表と手続きごとの許可を渡す。
        var authorization=fixture.Owned?new HttpGatewayAuthorization(tokens,Begin,static _=>null){OwnerRegistry=gateway.Databases}
            :new HttpGatewayAuthorization(tokens,Begin,id=>id==name?databaseId:null,
                (target,id)=>ReferenceEquals(target,adapter)&&tables.TryGetValue(id,out var table)?table.Id:null,
                (target,kind,schema,id)=>ReferenceEquals(target,adapter)&&kind==SecurityResourceKind.Procedure&&procedures.TryGetValue(schema+"."+id,out var procedure)?procedure:null);
        using var tds=TdsServer.CreateAuthenticated(0,new(gateway.Databases),certificate,authorization,
            (identity,_)=>ValueTask.FromResult<IAuthorizationSession>(policy.CreateSession(identity)));
        tds.Start();
        var pin=Path.Combine(root,"gateway.cer");
        await File.WriteAllBytesAsync(pin,certificate.Export(X509ContentType.Cert));
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog=name,Encrypt=SqlConnectionEncryptOption.Strict,Pooling=false,CommandTimeout=5};
        settings["Server Certificate"]=pin;
        var token=issuer.CreateToken(OidcDevelopmentIssuer.Audience,subject.Value,scope:"seamless.database");
        var imported=new SqlConnection(settings.ConnectionString){AccessToken=token};
        await imported.OpenAsync();
        await using var reference=new SqlConnection(source.ConnectionString);
        await reference.OpenAsync();
        var problems=new List<string>();
        var database=((InProcessDatabaseAdapter)adapter).Database.GetType();
        var restored=Seamless.Database.Compilation.PublishedSqlObjects.ReadObjects(database,Seamless.Database.Transfer.SeamlessCatalogReader.Read(database).Catalog,[],
            [..samples.Select(static sample=>(sample.Name.Split('.')[0],sample.Name.Split('.')[1]))],CancellationToken.None,previewErrors:problems).Select(static item=>item.Definition).ToArray();
        foreach(var problem in problems){output.WriteLine("T-SQL へ戻せない: "+problem);}
        foreach(var item in restored){output.WriteLine($"---- {item.Name}\n{item.Definition}");}
        Assert.Empty(problems);
        await using var second=await ThrowawayDatabase.CreateAsync(Connection,[..fixture.Tables,..restored.Select(static item=>item.Definition)]);
        await using var returned=new SqlConnection(second.ConnectionString);
        await returned.OpenAsync();

        var only=Environment.GetEnvironmentVariable("SEAMLESS_PROCEDURE_SAMPLE")?.Split(',',StringSplitOptions.RemoveEmptyEntries)??[];
        var different=0;
        var changed=0;
        var total=0;
        foreach(var sample in samples.Where(sample=>only.Length==0||only.Contains(sample.Name))){
            for(var index=0;index<sample.Calls.Length;index++){
                var call=sample.Calls[index];
                var expected=await Observe(reference,fixture,sample.Name,call);
                string actual;
                try{actual=await Observe(imported,fixture,sample.Name,call);}catch(Exception error) when(error is SqlException or InvalidOperationException){
                    // 手続きの外まで届いた失敗も違いとして数え、つなぎ直して次へ進む。
                    actual="exception "+error;
                    await imported.DisposeAsync();
                    imported=new(settings.ConnectionString){AccessToken=token};
                    await imported.OpenAsync();
                }
                // TRY の外のエラーの後、SQL Server は次の文へ進み、C# はそこで止まる。元の手続きを TRY で包んで呼ぶと、SQL Server でもそこで止まる。
                var stops=expected!=actual&&expected.Contains("error ",StringComparison.Ordinal);
                var stopped=stops?await Observe(reference,fixture,sample.Name,call,stopsOnError:true):expected;
                var again=await Observe(returned,fixture,sample.Name,call);
                // 採番の値がそろうように、戻した T-SQL も同じ回数だけ呼ぶ。
                if(stops){Assert.Equal(stopped,await Observe(returned,fixture,sample.Name,call,stopsOnError:true));}
                total++;
                if(IsSame(stopped,actual)&&expected==again){continue;}
                output.WriteLine($"==== {sample.Name} #{index} {call.Before} {string.Join(",",call.Arguments.Select(static argument=>argument.Name+"="+argument.Value))}");
                output.WriteLine("-- SQL Server\n"+expected);
                if(!IsSame(stopped,actual)){
                    different++;
                    if(stopped!=expected){output.WriteLine("-- SQL Server（エラーで止めたとき）\n"+stopped);}
                    output.WriteLine("-- SeamlessDB\n"+actual);
                }
                if(expected!=again){
                    changed++;
                    output.WriteLine("-- 戻した T-SQL\n"+again);
                }
            }
        }
        await imported.DisposeAsync();
        output.WriteLine($"比べた呼び出し {total} 件、違い {different} 件、戻した T-SQL の違い {changed} 件");
        Assert.Equal((0,0),(different,changed));
    });

    /// <summary>
    /// エラーの起き方の、決めておいた違いだけを同じとみなす。桁あふれは、SQL Server が型ごとに 220・232・8115 を使い分け、C# は 8115 にまとめる。
    /// 途中の行で SELECT が失敗したとき、SQL Server はそれまでの行を送り、C# は1行も送らない。
    /// </summary>
    private static bool IsSame(string expected,string actual){
        (expected,actual)=(Overflow(expected),Overflow(actual));
        return expected==actual||expected.Contains("error ",StringComparison.Ordinal)&&LastRows.Replace(expected,"",1)==actual;

        static string Overflow(string text)=>CaughtOverflow.Replace(OverflowRow.Replace(OverflowError.Replace(text,"error overflow"),"row overflow|"),"'catch'|overflow|$1|");
    }
    private static readonly Regex OverflowError=new("error (?:220|232|8115) class=16 state=[0-9]");
    private static readonly Regex OverflowRow=new(@"row (?:220|232|8115)\|16\|[0-9]\|");
    private static readonly Regex CaughtOverflow=new(@"'catch'\|(?:220|232|8115)\|([0-9]+\|'[^']*')\|16\|[0-9]\|");
    private static readonly Regex LastRows=new(@"columns [^\n]*\n(row [^\n]*\n)*(?=(error [^\n]*\n)?affected |error )",RegexOptions.RightToLeft);

    private static async Task<string[]> Definitions(string database,Sample[] samples){
        var settings=new SqlConnectionStringBuilder(Connection){InitialCatalog=database,ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false};
        await using var connection=new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        var result=new List<string>();
        foreach(var sample in samples){
            await using var command=new SqlCommand("SELECT definition FROM sys.sql_modules WHERE object_id=OBJECT_ID(@name)",connection);
            command.Parameters.AddWithValue("@name",sample.Name);
            result.Add(Assert.IsType<string>(await command.ExecuteScalarAsync()));
        }
        return [..result];
    }

    /// <summary>表を初めの状態に戻してから手続きを1回呼び、見えたことを全部文字にする。</summary>
    private static async Task<string> Observe(SqlConnection connection,Fixture fixture,string procedure,Call call,bool stopsOnError=false){
        var text=new StringBuilder();
        await Run("IF @@TRANCOUNT>0 ROLLBACK");
        await Run("SET XACT_ABORT OFF");
        await Run("SET ARITHABORT OFF");
        foreach(var statement in fixture.Clear.Select(static table=>"DELETE FROM "+table).Concat(fixture.Seed.Split('\n',StringSplitOptions.RemoveEmptyEntries))){await Run(statement);}
        foreach(var statement in call.Before?.Split(';')??[]){await Run(statement);}
        SqlInfoMessageEventHandler receive=(_,args)=>{
            foreach(SqlError error in args.Errors){
                // 3621 は「文を終了しました」という補足だけの通知。言語の違う本文は、PRINT と RAISERROR の分だけ比べる。
                if(error.Number==3621){continue;}
                // 引数へ入らない値の 8114 の state は、同じ呼び出しでも、SQL Server が 1 か 5 を返す。
                // 計算の失敗を NULL にしたときの通知。本文の言語が違うので、出たことだけを比べる。
                if(error.Number is 3606 or 3607 or 3622||error.Message is "Arithmetic overflow occurred." or "Division by zero occurred." or "Warning: An invalid floating point operation occurred."){
                    text.AppendLine("computation");
                    continue;
                }
                text.AppendLine(error.Class>10?$"error {error.Number} class={error.Class} state={(error.Number==8114&&error.State==5?1:error.State)} at={error.Procedure}{(error.Number>=50000||error.Number==40515?" "+error.Message:"")}":"message "+error.Message);
            }
        };
        connection.InfoMessage+=receive;
        connection.FireInfoMessageEventOnUserErrors=true;
        try{
            await using var command=new SqlCommand(procedure,connection){CommandType=CommandType.StoredProcedure};
            foreach(var (name,value,type,size,isOutput) in call.Arguments){
                var parameter=command.Parameters.Add(name,type);
                parameter.Value=value??DBNull.Value;
                if(size!=0){parameter.Size=size;}
                if(type==SqlDbType.Udt){parameter.UdtTypeName="hierarchyid";}
                if(type==SqlDbType.Decimal){(parameter.Precision,parameter.Scale)=isOutput?((byte)6,(byte)2):((byte)18,(byte)4);}
                if(isOutput){parameter.Direction=ParameterDirection.InputOutput;}
            }
            var status=command.Parameters.Add("@return",SqlDbType.Int);
            status.Direction=ParameterDirection.ReturnValue;
            if(stopsOnError){
                status.Direction=ParameterDirection.Output;
                command.CommandType=CommandType.Text;
                command.CommandText=$"BEGIN TRY EXEC @return={procedure} {string.Join(",",call.Arguments.Select(static argument=>$"{argument.Name}={argument.Name}{(argument.Output?" OUTPUT":"")}"))}; END TRY BEGIN CATCH THROW; END CATCH";
            }
            await using(var reader=await command.ExecuteReaderAsync()){
                do{
                    if(reader.FieldCount==0){continue;}
                    text.AppendLine("columns "+string.Join(",",Enumerable.Range(0,reader.FieldCount).Select(index=>reader.GetName(index)+":"+reader.GetDataTypeName(index))));
                    while(await reader.ReadAsync()){text.AppendLine("row "+Row(reader));}
                }while(await reader.NextResultAsync());
                text.AppendLine("affected "+reader.RecordsAffected.ToString(CultureInfo.InvariantCulture));
            }
            text.AppendLine("return "+Value(status.Value));
            foreach(SqlParameter parameter in command.Parameters){
                if(parameter.Direction==ParameterDirection.InputOutput){text.AppendLine($"output {parameter.ParameterName}={Value(parameter.Value)}");}
            }
        }finally{
            connection.InfoMessage-=receive;
            connection.FireInfoMessageEventOnUserErrors=false;
        }
        text.AppendLine("transactions "+await Scalar("SELECT @@TRANCOUNT"));
        await Run("IF @@TRANCOUNT>0 ROLLBACK");
        // 採番の値は、巻き戻しても戻らない。並び順だけを比べる。時刻・利用者・言語の違う本文も、環境で変わるので比べない。
        string[] ignored=["LogId","ErrorLogID","ErrorTime","UserName","ErrorMessage"];
        foreach(var query in fixture.Queries){
            await using var command=new SqlCommand("SELECT * FROM "+query,connection);
            await using var reader=await command.ExecuteReaderAsync();
            text.AppendLine("table "+query);
            while(await reader.ReadAsync()){
                text.AppendLine("  "+string.Join("|",Enumerable.Range(0,reader.FieldCount).Where(index=>!ignored.Contains(reader.GetName(index))).Select(index=>Value(reader.GetValue(index)))));
            }
        }
        return text.ToString();

        async Task Run(string sql){
            await using var command=new SqlCommand(sql,connection);
            await command.ExecuteNonQueryAsync();
        }
        async Task<string> Scalar(string sql){
            await using var command=new SqlCommand(sql,connection);
            return Value(await command.ExecuteScalarAsync());
        }
        static string Row(SqlDataReader reader)=>string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>Value(reader.GetValue(index))));
        static string Value(object? value)=>value switch{
            null or DBNull=>"NULL",
            DateTime date=>date.ToString("O",CultureInfo.InvariantCulture),
            byte[] bytes=>Convert.ToHexString(bytes),
            IFormattable number=>number.ToString(null,CultureInfo.InvariantCulture),
            _=>"'"+value+"'"
        };
    }

    /// <summary>試験のためだけに作り、終わったら消す SQL Server のデータベース。</summary>
    private sealed class ThrowawayDatabase(string master,string name):IAsyncDisposable{
        internal string ConnectionString{get;}=new SqlConnectionStringBuilder(master){InitialCatalog=name,Pooling=false}.ConnectionString;
        internal static async Task<ThrowawayDatabase> CreateAsync(string connection,IEnumerable<string> scripts){
            var master=new SqlConnectionStringBuilder(connection){InitialCatalog="master",Pooling=false}.ConnectionString;
            var database=new ThrowawayDatabase(master,"SeamlessProcedures_"+Guid.NewGuid().ToString("N"));
            // 長すぎる文字のエラーは、互換性レベル 150 から番号が 2628 に変わる。SeamlessDB は、それより前の 8152 に合わせている。
            await database.Master($"CREATE DATABASE [{database.Name}] COLLATE SQL_Latin1_General_CP1_CI_AS;ALTER DATABASE [{database.Name}] SET COMPATIBILITY_LEVEL=140");
            try{
                await using var target=new SqlConnection(database.ConnectionString);
                await target.OpenAsync();
                foreach(var script in scripts){
                    await using var command=new SqlCommand(script,target);
                    await command.ExecuteNonQueryAsync();
                }
                return database;
            }catch{
                await database.DisposeAsync();
                throw;
            }
        }
        private string Name=>name;
        private async Task Master(string sql){
            await using var connection=new SqlConnection(master);
            await connection.OpenAsync();
            await using var command=new SqlCommand(sql,connection);
            await command.ExecuteNonQueryAsync();
        }
        public async ValueTask DisposeAsync()=>await this.Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;DROP DATABASE [{name}]");
    }
}
