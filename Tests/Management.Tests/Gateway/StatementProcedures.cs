using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tests;
using Seamless.Database.Query;
using Seamless.Database.SqlServer;
using Xunit.Abstractions;
namespace Management.Tests;

/// <summary>文を1つずつ実行する手続きの窓口を、手で書いた C# から使い、同じことをする SQL Server の手続きと比べる。</summary>
public sealed class StatementProcedures(ITestOutputHelper output){
    private static readonly string[] schema=["""
        CREATE TABLE dbo.Stock(Id int NOT NULL PRIMARY KEY,Name nvarchar(20) NOT NULL UNIQUE,Quantity int NOT NULL CHECK(Quantity<1000),ParentId int NULL REFERENCES dbo.Stock(Id))
        ""","""
        CREATE TABLE dbo.Incoming(No int NOT NULL PRIMARY KEY,Id int NOT NULL,NextId int NOT NULL,Name nvarchar(20) NOT NULL,Quantity int NOT NULL,ParentId int NULL)
        ""","""
        CREATE TYPE dbo.Num FROM bigint NOT NULL
        ""","""
        CREATE SEQUENCE dbo.Numbers AS int START WITH 5 INCREMENT BY 3 MINVALUE 1 MAXVALUE 40
        ""","""
        CREATE SEQUENCE dbo.Rounds AS tinyint START WITH 5 INCREMENT BY 3 MINVALUE 1 MAXVALUE 12 CYCLE
        ""","""
        CREATE SEQUENCE dbo.Backward AS decimal(10,0) START WITH 5 INCREMENT BY -3 MINVALUE 1 MAXVALUE 12 CYCLE
        ""","""
        CREATE SEQUENCE dbo.Keys AS dbo.Num START WITH 100
        ""","""
        SELECT NEXT VALUE FOR dbo.Numbers,NEXT VALUE FOR dbo.Backward
        ""","""
        CREATE TABLE dbo.Numbered(Id int NOT NULL DEFAULT (NEXT VALUE FOR dbo.Keys) PRIMARY KEY,Copy bigint NOT NULL DEFAULT (NEXT VALUE FOR dbo.Keys),Note nvarchar(20) NOT NULL)
        ""","""
        CREATE TYPE dbo.Lines AS TABLE(No int NOT NULL PRIMARY KEY,Note nvarchar(20) NULL)
        ""","""
        CREATE TABLE dbo.Log(No int IDENTITY(1,1) NOT NULL PRIMARY KEY,Note nvarchar(60) NOT NULL)
        ""","""
        CREATE TABLE dbo.Other(No int IDENTITY(1,1) NOT NULL PRIMARY KEY,Note nvarchar(60) NOT NULL)
        ""","""
        CREATE TABLE dbo.Kind(Id int NOT NULL PRIMARY KEY)
        ""","""
        CREATE TABLE dbo.Kinded(Id int NOT NULL PRIMARY KEY,KindId int NOT NULL REFERENCES dbo.Kind(Id))
        ""","""
        CREATE TRIGGER dbo.KindedInserted ON dbo.Kinded AFTER INSERT AS BEGIN SET NOCOUNT ON; INSERT INTO dbo.Kind(Id) SELECT KindId FROM inserted; END
        ""","""
        CREATE TRIGGER dbo.StockDeleted ON dbo.Stock AFTER DELETE AS BEGIN SET NOCOUNT ON; INSERT INTO dbo.Log(Note) SELECT N'削除 '+Name FROM deleted; END
        ""","""
        CREATE TRIGGER dbo.StockUpdated ON dbo.Stock AFTER UPDATE AS BEGIN SET NOCOUNT ON; INSERT INTO dbo.Log(Note) SELECT N'更新 '+Name FROM inserted; END
        ""","""
        CREATE TRIGGER dbo.StockInserted ON dbo.Stock AFTER INSERT AS BEGIN SET NOCOUNT ON; INSERT INTO dbo.Log(Note) SELECT N'追加 '+Name FROM inserted; END
        """];
    private static readonly string[] procedures=["""
        CREATE PROCEDURE dbo.MergeStock AS
        MERGE dbo.Stock AS t USING dbo.Incoming AS s ON t.Id=s.Id
        WHEN MATCHED AND s.Quantity=0 THEN DELETE
        WHEN MATCHED THEN UPDATE SET Name=s.Name,Quantity=t.Quantity+s.Quantity,ParentId=s.ParentId
        WHEN NOT MATCHED AND s.Quantity>0 THEN INSERT(Id,Name,Quantity,ParentId) VALUES(s.Id,s.Name,s.Quantity,s.ParentId)
        WHEN NOT MATCHED BY SOURCE AND t.Quantity<0 THEN UPDATE SET Quantity=0
        WHEN NOT MATCHED BY SOURCE AND t.Quantity>500 THEN DELETE;
        ""","""
        CREATE PROCEDURE dbo.MoveStock AS
        MERGE dbo.Stock AS t USING dbo.Incoming AS s ON t.Id=s.Id
        WHEN MATCHED THEN UPDATE SET Id=s.NextId,Name=s.Name;
        ""","""
        CREATE PROCEDURE dbo.PurgeStock AS
        MERGE dbo.Stock AS t USING dbo.Incoming AS s ON t.Id=s.Id
        WHEN MATCHED THEN DELETE;
        ""","""
        CREATE PROCEDURE dbo.TakeRows @lines dbo.Lines READONLY,@add int=0 AS
        BEGIN
            SET NOCOUNT ON;
            INSERT dbo.Log(Note) SELECT Note FROM @lines WHERE Note IS NOT NULL ORDER BY No;
            RETURN (SELECT COUNT(*) FROM @lines)+@add;
        END
        ""","""
        CREATE PROCEDURE dbo.PassRows AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @lines dbo.Lines,@count int;
            INSERT @lines VALUES(2,N'二'),(1,N'一'),(3,NULL);
            EXEC @count=dbo.TakeRows @lines,10;
            INSERT dbo.Log(Note) VALUES(@count);
            DELETE @lines WHERE No=1;
            EXEC @count=dbo.TakeRows @add=20,@lines=@lines;
            INSERT dbo.Log(Note) VALUES(@count);
            EXEC @count=dbo.TakeRows;
            INSERT dbo.Log(Note) VALUES(@count);
        END
        ""","""
        CREATE PROCEDURE dbo.NumberInner AS
        BEGIN
            INSERT dbo.Log(No,Note) VALUES(70,N'中の手続き');
        END
        ""","""
        CREATE PROCEDURE dbo.NumberLog @kind int AS
        BEGIN
            -- C# の手続きは、受け止めないエラーで止まる。文だけを止めて先へ進む動きは、比べない。
            SET XACT_ABORT ON;
            IF @kind=1 INSERT dbo.Log(No,Note) VALUES(5,N'宣言なし');
            SET IDENTITY_INSERT dbo.Log ON;
            INSERT dbo.Log(No,Note) VALUES(50,N'自分で決めた番号');
            IF @kind=2 INSERT dbo.Log(Note) VALUES(N'番号なし');
            IF @kind=3 SET IDENTITY_INSERT dbo.Other ON;
            IF @kind=4 SET IDENTITY_INSERT dbo.Stock ON;
            IF @kind=5 EXEC dbo.NumberInner;
            IF @kind=6 RETURN SCOPE_IDENTITY();
            SET IDENTITY_INSERT dbo.Log OFF;
            INSERT dbo.Log(Note) VALUES(N'続きの番号');
            RETURN SCOPE_IDENTITY();
        END
        ""","""
        CREATE PROCEDURE dbo.NextNumbers @kind int AS
        BEGIN
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            DECLARE @a int,@b tinyint,@c decimal(10,0),@d bigint;
            IF @kind=0 OR @kind=4 BEGIN
                DECLARE @left int=IIF(@kind=0,3,100);
                WHILE @left>0 BEGIN SET @a=NEXT VALUE FOR dbo.Numbers;INSERT dbo.Log(Note) VALUES(CONCAT(@a,N' Int32'));SET @left-=1; END;
            END;
            IF @kind=1 BEGIN BEGIN TRANSACTION;SET @a=NEXT VALUE FOR dbo.Numbers;ROLLBACK;SET @a=NEXT VALUE FOR dbo.Numbers;INSERT dbo.Log(Note) VALUES(@a); END;
            IF @kind=2 BEGIN
                SET @left=5;
                WHILE @left>0 BEGIN
                    SET @b=NEXT VALUE FOR dbo.Rounds;SET @c=NEXT VALUE FOR dbo.Backward;SET @d=NEXT VALUE FOR dbo.Keys;
                    INSERT dbo.Log(Note) VALUES(CONCAT(@b,N' Byte ',@c,N' Decimal ',@d,N' Int64'));SET @left-=1;
                END;
            END;
            IF @kind=3 BEGIN
                DELETE dbo.Numbered;
                INSERT dbo.Numbered(Note) VALUES(N'一'),(N'二');
                INSERT dbo.Numbered(Copy,Note) VALUES(0,N'三');
                INSERT dbo.Log(Note) SELECT CONCAT(Id,N' ',Copy,N' ',Note) FROM dbo.Numbered ORDER BY Id;
            END;
            IF @kind=5 INSERT dbo.Log(Note) SELECT CONVERT(nvarchar(10),NEXT VALUE FOR dbo.Rounds) FROM dbo.Incoming;
        END
        ""","""
        CREATE PROCEDURE dbo.AddIncoming AS
        BEGIN
            INSERT dbo.Incoming(No,Id,NextId,Name,Quantity) VALUES(91,1,1,N'中',1);
        END
        ""","""
        CREATE PROCEDURE dbo.LastNumber @kind int AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @first int,@scope int,@last int;
            INSERT dbo.Log(Note) VALUES(N'最初');
            SET @first=SCOPE_IDENTITY();
            IF @kind=0 INSERT dbo.Incoming(No,Id,NextId,Name,Quantity) VALUES(90,1,1,N'番号の列なし',1);
            IF @kind=1 INSERT dbo.Incoming(No,Id,NextId,Name,Quantity) SELECT No,Id,NextId,Name,Quantity FROM dbo.Incoming WHERE No<0;
            IF @kind=2 INSERT dbo.Stock(Id,Name,Quantity) VALUES(90,N'トリガーが番号を付ける',1);
            IF @kind=3 BEGIN TRY INSERT dbo.Log(Note) SELECT Name FROM dbo.Incoming UNION ALL SELECT NULL END TRY BEGIN CATCH PRINT ERROR_NUMBER() END CATCH;
            IF @kind=4 UPDATE dbo.Incoming SET Quantity=2;
            IF @kind=5 INSERT dbo.Log(Note) SELECT Name FROM dbo.Incoming WHERE No<0;
            IF @kind=6 MERGE dbo.Incoming AS t USING dbo.Stock AS s ON t.Id=s.Id WHEN MATCHED THEN DELETE;
            IF @kind=7 MERGE dbo.Incoming AS t USING dbo.Stock AS s ON t.Id=s.Id WHEN NOT MATCHED THEN INSERT(No,Id,NextId,Name,Quantity) VALUES(s.Id,s.Id,s.Id,s.Name,1);
            IF @kind=8 EXEC dbo.AddIncoming;
            SELECT @scope=SCOPE_IDENTITY()-@first,@last=@@IDENTITY-@first;
            INSERT dbo.Log(Note) VALUES(CONCAT(ISNULL(CONVERT(varchar(10),@scope),'NULL'),' ',ISNULL(CONVERT(varchar(10),@last),'NULL')));
        END
        ""","""
        CREATE PROCEDURE dbo.ParentTooLate AS
        BEGIN
            INSERT dbo.Kinded(Id,KindId) VALUES(1,50);
        END
        ""","""
        CREATE PROCEDURE dbo.TruncateRows @kind int AS
        BEGIN
            DECLARE @count int=-1,@note nvarchar(100);
            TRUNCATE TABLE dbo.Other;
            INSERT dbo.Other(Note) VALUES(N'a'),(N'b'),(N'c');
            IF @kind=0 BEGIN TRUNCATE TABLE dbo.Other; SET @count=@@ROWCOUNT; END;
            IF @kind=1 BEGIN BEGIN TRANSACTION; TRUNCATE TABLE dbo.Other; INSERT dbo.Other(Note) VALUES(N'd'); ROLLBACK; END;
            IF @kind=2 BEGIN BEGIN TRANSACTION; SAVE TRANSACTION half; TRUNCATE TABLE dbo.Other; INSERT dbo.Other(Note) VALUES(N'd'); ROLLBACK TRANSACTION half; COMMIT; END;
            IF @kind=3 BEGIN BEGIN TRANSACTION; TRUNCATE TABLE dbo.Other; INSERT dbo.Other(Note) VALUES(N'd'); COMMIT; END;
            IF @kind=4 BEGIN SET IDENTITY_INSERT dbo.Other ON; TRUNCATE TABLE dbo.Other; INSERT dbo.Other(No,Note) VALUES(20,N'd'); SET IDENTITY_INSERT dbo.Other OFF; END;
            IF @kind=5 TRUNCATE TABLE dbo.Stock;
            IF @kind=6 TRUNCATE TABLE dbo.Kind;
            IF @kind=7 BEGIN
                BEGIN TRANSACTION;
                BEGIN TRY TRUNCATE TABLE dbo.Kind; END TRY
                BEGIN CATCH SET @note=CONCAT(ERROR_NUMBER(),' ',ERROR_STATE(),' ',ERROR_SEVERITY(),' ',XACT_STATE()); END CATCH;
                ROLLBACK;
            END;
            INSERT dbo.Log(Note) VALUES(CONCAT(@count,' ',SCOPE_IDENTITY(),' ',@note));
            INSERT dbo.Other(Note) VALUES(N'e');
            INSERT dbo.Log(Note) SELECT CONCAT(No,' ',Note) FROM dbo.Other ORDER BY No;
        END
        """];

    private static string Author(string ns)=>$$"""
        using System;
        using System.Linq;
        using Seamless.Database;
        namespace {{ns}}.Procedures{
            public static class Statements{
                [Procedure]public static int MergeStock(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql){
                    sql.Merge<global::{{ns}}.Tables.dbo.Stock>("dbo","Stock").Using(q.Incoming,(row,item)=>row.Id==item.Id)
                        .WhenMatched((row,item)=>item.Quantity==0).Delete()
                        .WhenMatched().Update(("Name",(row,item)=>item.Name),("Quantity",(row,item)=>row.Quantity+item.Quantity),("ParentId",(row,item)=>item.ParentId))
                        .WhenNotMatched(item=>item.Quantity>0).Insert(["Id","Name","Quantity","ParentId"],item=>(item.Id,item.Name,item.Quantity,item.ParentId))
                        .WhenNotMatchedBySource(row=>row.Quantity<0).Update(("Quantity",row=>0))
                        .WhenNotMatchedBySource(row=>row.Quantity>500).Delete()
                        .Execute();
                    return sql.ReturnStatus;
                }
                [Procedure]public static int MoveStock(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql){
                    sql.Merge<global::{{ns}}.Tables.dbo.Stock>("dbo","Stock").Using(q.Incoming,row=>row.Id,item=>item.Id,(row,item)=>row.Id==item.Id)
                        .WhenMatched().Update(("Id",(row,item)=>item.NextId),("Name",(row,item)=>item.Name))
                        .Execute();
                    return sql.ReturnStatus;
                }
                [Procedure]public static int PurgeStock(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql){
                    sql.Merge<global::{{ns}}.Tables.dbo.Stock>("dbo","Stock").Using(q.Incoming,(row,item)=>row.Id==item.Id).WhenMatched().Delete().Execute();
                    return sql.ReturnStatus;
                }
                public readonly record struct Line(int? No,string? Note);
                [Procedure]public static int TakeRows(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql,global::Seamless.Collections.IUnorderedEnumerable<Line> lines,int add){
                    sql.SuppressRowCountNotification();
                    sql.Insert("dbo","Log",["Note"],lines.Where(row=>row.Note!=null).AsEnumerable().OrderBy(row=>row.No).Select(row=>row.Note));
                    return lines.Count()+add;
                }
                [Procedure]public static int PassRows(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql){
                    sql.SuppressRowCountNotification();
                    var lines=new global::Seamless.Database.SqlServer.Functions.TableVariable<Line>(sql,"@lines",
                        [ResultColumn.FromSql<int>("No",false,"int",null,null,null,null),ResultColumn.FromSql<string>("Note",true,"nvarchar",20,null,null,"SQL_Latin1_General_CP1_CI_AS")],
                        [["No"]],[]);
                    lines.Insert(["No","Note"],[new(2,"二"),new(1,"一"),new(3,null)]);
                    sql.Insert("dbo","Log",["Note"],[sql.Execute("dbo","TakeRows",(null,lines.Rows),(null,10)).ToString()]);
                    lines.DeleteWhere(row=>row.No==1);
                    sql.Insert("dbo","Log",["Note"],[sql.Execute("dbo","TakeRows",("add",20),("lines",lines.Rows)).ToString()]);
                    sql.Insert("dbo","Log",["Note"],[sql.Execute("dbo","TakeRows",("add",0)).ToString()]);
                    return sql.ReturnStatus;
                }
                [Procedure]public static int NumberInner(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql){
                    sql.Insert("dbo","Log",["No","Note"],[(70,"中の手続き")]);
                    return sql.ReturnStatus;
                }
                [Procedure]public static int NumberLog(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql,int kind){
                    if(kind==1){sql.Insert("dbo","Log",["No","Note"],[(5,"宣言なし")]);}
                    sql.AllowExplicitIdentity("dbo","Log",true);
                    sql.Insert("dbo","Log",["No","Note"],[(50,"自分で決めた番号")]);
                    if(kind==2){sql.Insert("dbo","Log",["Note"],["番号なし"]);}
                    if(kind==3){sql.AllowExplicitIdentity("dbo","Other",true);}
                    if(kind==4){sql.AllowExplicitIdentity("dbo","Stock",true);}
                    if(kind==5){sql.Execute("dbo","NumberInner");}
                    if(kind==6){return (int)sql.ScopeIdentity!.Value;}
                    sql.AllowExplicitIdentity("dbo","Log",false);
                    sql.Insert("dbo","Log",["Note"],["続きの番号"]);
                    return (int)sql.ScopeIdentity!.Value;
                }
                [Procedure]public static int NextNumbers(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql,int kind){
                    sql.SuppressRowCountNotification();
                    string Text<T>(string name) where T:struct{return sql.NextValue<T>("dbo",name)+" "+typeof(T).Name;}
                    void Log(string text)=>sql.Insert("dbo","Log",["Note"],[text]);
                    if(kind is 0 or 4){
                        for(var left=kind==0?3:100;left>0;left--){Log(Text<int>("Numbers"));}
                    }
                    if(kind==1){
                        sql.BeginTransaction();
                        sql.NextValue<int>("dbo","Numbers");
                        sql.RollbackTransaction();
                        Log(sql.NextValue<int>("DBO","numbers").ToString()!);
                    }
                    if(kind==2){
                        for(var left=5;left>0;left--){Log(Text<byte>("Rounds")+" "+Text<decimal>("Backward")+" "+Text<long>("Keys"));}
                    }
                    if(kind==3){
                        sql.DeleteWhere<global::{{ns}}.Tables.dbo.Numbered>("dbo","Numbered",row=>true);
                        sql.Insert("dbo","Numbered",["Note"],["一","二"]);
                        sql.Insert("dbo","Numbered",["Copy","Note"],[(0L,"三")]);
                        sql.Insert("dbo","Log",["Note"],q.Numbered.AsEnumerable().OrderBy(row=>row.Id).Select(row=>row.Id+" "+row.Copy+" "+row.Note));
                    }
                    if(kind==5){sql.Insert("dbo","Log",["Note"],q.Incoming.AsEnumerable().Select(row=>sql.NextValue<byte>("dbo","Rounds").ToString()));}
                    return sql.ReturnStatus;
                }
                [Procedure]public static int AddIncoming(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql){
                    sql.Insert("dbo","Incoming",["No","Id","NextId","Name","Quantity"],[(91,1,1,"中",1)]);
                    return sql.ReturnStatus;
                }
                [Procedure]public static int LastNumber(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql,int kind){
                    sql.SuppressRowCountNotification();
                    sql.Insert("dbo","Log",["Note"],["最初"]);
                    var first=sql.ScopeIdentity;
                    string[] columns=["No","Id","NextId","Name","Quantity"];
                    if(kind==0){sql.Insert("dbo","Incoming",columns,[(90,1,1,"番号の列なし",1)]);}
                    if(kind==1){sql.Insert("dbo","Incoming",columns,Array.Empty<(int,int,int,string,int)>());}
                    if(kind==2){sql.Insert("dbo","Stock",["Id","Name","Quantity"],[(90,"トリガーが番号を付ける",1)]);}
                    if(kind==3){
                        using(sql.EnterTry()){
                            try{sql.Insert("dbo","Log",["Note"],["入る行",null]);}
                            catch(Exception error) when(sql.CanCatch(error)){
                                using(sql.EnterCatch(error)){sql.Print(sql.Error!.Number.ToString());}
                            }
                        }
                    }
                    if(kind==4){sql.UpdateWhere<global::{{ns}}.Tables.dbo.Incoming>("dbo","Incoming",row=>true,("Quantity",row=>2));}
                    if(kind==5){sql.Insert("dbo","Log",["Note"],Array.Empty<string>());}
                    if(kind==6){sql.Merge<global::{{ns}}.Tables.dbo.Incoming>("dbo","Incoming").Using(q.Stock,(row,item)=>row.Id==item.Id).WhenMatched().Delete().Execute();}
                    if(kind==7){sql.Merge<global::{{ns}}.Tables.dbo.Incoming>("dbo","Incoming").Using(q.Stock,(row,item)=>row.Id==item.Id).WhenNotMatched().Insert(columns,item=>(item.Id,item.Id,item.Id,item.Name,1)).Execute();}
                    if(kind==8){sql.Execute("dbo","AddIncoming");}
                    string Text(decimal? value)=>value is null?"NULL":((int)(value.Value-first!.Value)).ToString();
                    var state=Text(sql.ScopeIdentity)+" "+Text(sql.LastIdentity);
                    sql.Insert("dbo","Log",["Note"],[state]);
                    return sql.ReturnStatus;
                }
                [Procedure]public static int ParentTooLate(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql){
                    sql.Insert("dbo","Kinded",["Id","KindId"],[(1,50)]);
                    return sql.ReturnStatus;
                }
                [Procedure]public static int TruncateRows(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql,int kind){
                    var count=-1;
                    string? note=null;
                    void Add(string note)=>sql.Insert("dbo","Other",["Note"],[note]);
                    sql.Truncate("dbo","Other");
                    sql.Insert("dbo","Other",["Note"],["a","b","c"]);
                    if(kind==0){sql.Truncate("dbo","Other");count=sql.LastRowCount;}
                    if(kind==1){sql.BeginTransaction();sql.Truncate("dbo","Other");Add("d");sql.RollbackTransaction();}
                    if(kind==2){sql.BeginTransaction();sql.SaveTransaction("half");sql.Truncate("dbo","Other");Add("d");sql.RollbackTransaction("half");sql.CommitTransaction();}
                    if(kind==3){sql.BeginTransaction();sql.Truncate("dbo","Other");Add("d");sql.CommitTransaction();}
                    if(kind==4){
                        sql.AllowExplicitIdentity("dbo","Other",true);
                        sql.Truncate("dbo","Other");
                        sql.Insert("dbo","Other",["No","Note"],[(20,"d")]);
                        sql.AllowExplicitIdentity("dbo","Other",false);
                    }
                    if(kind==5){sql.Truncate("dbo","Stock");}
                    if(kind==6){sql.Truncate("dbo","Kind");}
                    if(kind==7){
                        sql.BeginTransaction();
                        using(sql.EnterTry()){
                            try{sql.Truncate("dbo","Kind");}
                            catch(Exception error) when(sql.CanCatch(error)){
                                using(sql.EnterCatch(error)){note=$"{sql.Error!.Number} {sql.Error.State} {sql.Error.Severity} {sql.TransactionState}";}
                            }
                        }
                        sql.RollbackTransaction();
                    }
                    sql.Insert("dbo","Log",["Note"],[$"{count} {sql.ScopeIdentity} {note}"]);
                    Add("e");
                    sql.Insert("dbo","Log",["Note"],q.Other.AsEnumerable().OrderBy(row=>row.No).Select(row=>row.No+" "+row.Note));
                    return sql.ReturnStatus;
                }
                [Procedure]public static int KeepState(this global::{{ns}}.dbo.IReader q,IProcedureExecution sql){
                    sql.SuppressRowCountNotification();
                    var owner=new object();
                    var state="始め";
                    void Set(string next){
                        var before=state;
                        sql.RestoreOnRollback(owner,()=>state=before);
                        state=next;
                    }
                    Set("取引の前");
                    sql.BeginTransaction();
                    Set("一");
                    sql.SaveTransaction("途中");
                    Set("二");
                    Set("三");
                    sql.RollbackTransaction("途中");
                    sql.Print(state);
                    Set("四");
                    sql.Insert("dbo","Log",["Note"],["取り消す行"]);
                    Set("五");
                    using(sql.EnterTry()){
                        try{
                            sql.UpdateWhere<global::{{ns}}.Tables.dbo.Stock>("dbo","Stock",row=>true,row=>Set("失敗した文"),("Quantity",row=>5000));
                        }catch(Exception error) when(sql.CanCatch(error)){
                            using(sql.EnterCatch(error)){sql.Print(state+" "+sql.Error!.Number);}
                        }
                    }
                    sql.RollbackTransaction();
                    sql.Print(state);
                    sql.BeginTransaction();
                    Set("確定");
                    sql.CommitTransaction();
                    sql.BeginTransaction();
                    sql.RollbackTransaction();
                    sql.Print(state);
                    sql.RecordIdentity(77);
                    sql.CompleteWrite(3);
                    return (int)sql.ScopeIdentity!.Value*1000+(int)sql.LastIdentity!.Value*10+sql.LastRowCount;
                }
            }
        }
        """;

    private sealed record Case(string Name,string Stock,string Incoming,string Procedure);
    private static readonly Case[] cases=[
        new("追加・更新・削除をまとめて","(1,N'a',10,NULL),(2,N'b',20,1),(3,N'c',-5,NULL),(4,N'd',600,NULL),(5,N'e',50,NULL)","(1,1,0,N'aa',5,NULL),(2,2,0,N'b',0,NULL),(3,7,0,N'g',9,8),(4,8,0,N'h',1,NULL),(5,9,0,N'x',0,NULL)","MergeStock"),
        new("表も相手も空","","","MergeStock"),
        new("何も変わらない","(1,N'a',10,NULL)","(1,9,0,N'x',0,NULL)","MergeStock"),
        new("同じ行を2回更新","(1,N'a',10,NULL)","(1,1,0,N'a',1,NULL),(2,1,0,N'a',1,NULL)","MergeStock"),
        new("更新と削除が同じ行","(1,N'a',10,NULL)","(1,1,0,N'a',1,NULL),(2,1,0,N'a',0,NULL)","MergeStock"),
        new("2回とも削除","(1,N'a',10,NULL),(2,N'b',10,NULL)","(1,1,0,N'a',1,NULL),(2,1,0,N'a',0,NULL)","PurgeStock"),
        new("一意の値を入れ替える","(1,N'a',10,NULL),(2,N'b',20,NULL)","(1,1,0,N'b',1,NULL),(2,2,0,N'a',1,NULL)","MergeStock"),
        new("消した行の一意の値を足す","(1,N'a',10,NULL)","(1,1,0,N'a',0,NULL),(2,2,0,N'a',3,NULL)","MergeStock"),
        new("足す行の一意の値が重なる","(1,N'a',10,NULL)","(1,2,0,N'b',3,NULL),(2,3,0,N'b',3,NULL)","MergeStock"),
        new("足す行の主キーが重なる","(1,N'a',10,NULL)","(1,2,0,N'b',3,NULL),(2,2,0,N'c',3,NULL)","MergeStock"),
        new("検査に反する","(1,N'a',10,NULL)","(1,1,0,N'a',995,NULL),(2,2,0,N'b',3,NULL)","MergeStock"),
        new("親を消して子を移す","(1,N'a',10,NULL),(2,N'b',20,1),(3,N'c',30,NULL)","(1,1,0,N'a',0,NULL),(2,2,0,N'b',1,3)","MergeStock"),
        new("親を消して子が残る","(1,N'a',10,NULL),(2,N'b',20,1)","(1,1,0,N'a',0,NULL)","MergeStock"),
        new("子を親より先に足す","","(1,5,0,N'child',1,6),(2,6,0,N'parent',1,NULL)","MergeStock"),
        new("無い親を指す","","(1,5,0,N'child',1,60)","MergeStock"),
        new("主キーを入れ替える","(1,N'a',10,NULL),(2,N'b',20,NULL),(3,N'c',30,NULL)","(1,1,2,N'a',0,NULL),(2,2,1,N'b',0,NULL)","MoveStock"),
        new("主キーを入れ替えて重なる","(1,N'a',10,NULL),(2,N'b',20,NULL),(3,N'c',30,NULL)","(1,1,3,N'a',0,NULL)","MoveStock"),
        new("主キーと一意の値を入れ替える","(1,N'a',10,NULL),(2,N'b',20,NULL)","(1,1,2,N'b',0,NULL),(2,2,1,N'a',0,NULL)","MoveStock"),
        new("行の並びを渡す","","","PassRows"),
        ..Enumerable.Range(0,7).Select(static kind=>new Case("番号を自分で書く "+kind,"","","NumberLog "+kind)),
        new("トリガーが親を後から足す","","","ParentTooLate"),
        ..Enumerable.Range(0,8).Select(static kind=>new Case("全部の行を消す "+kind,"(1,N'a',10,NULL),(2,N'b',20,1)","","TruncateRows "+kind)),
        ..Enumerable.Range(0,9).Select(static kind=>new Case("最後の番号 "+kind,"","(1,1,1,N'一',1,NULL)","LastNumber "+kind)),
        ..Enumerable.Range(0,6).Select(static kind=>new Case("順序の番号 "+kind,"","(1,1,1,N'一',1,NULL),(2,1,1,N'二',1,NULL),(3,1,1,N'三',1,NULL)","NextNumbers "+kind))
    ];

    [ExternalSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GiveTheSameAnswersAsSqlServer(bool versioned){
        var name="SeamlessStatements_"+Guid.NewGuid().ToString("N");
        var connection=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(connection.ConnectionString);
        await master.OpenAsync();
        await Run(master,$"CREATE DATABASE [{name}] COLLATE SQL_Latin1_General_CP1_CI_AS");
        try{
            connection.InitialCatalog=name;
            await using var real=new SqlConnection(connection.ConnectionString);
            await real.OpenAsync();
            await Run(real,"ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
            foreach(var statement in schema){await Run(real,statement);}
            var catalog=await new SqlServerCatalogReader(connection.ConnectionString).ReadForTransferAsync();
            foreach(var statement in procedures){await Run(real,statement);}

            var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=256L<<20};
            if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
            var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"statements-"+Guid.NewGuid().ToString("N"));
            var compiler=GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache"));
            var different=new List<string>();
            using(var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options,[catalog])){
                var published=Assert.Single(host.Transactions.PublishedCatalog());
                foreach(var issue in published.Generated.Compatibility){output.WriteLine(issue.ToString());}
                host.Transactions.ApplyAuthorSource(name,published.Epoch,Author(published.Generated.TypeNamespace),default);
                var engine=new SqlExecutionEngine(host.Databases);
                using var session=new SessionContext(326,name);
                IReadOnlyList<QueryResult> Call(string procedure,params object?[] arguments)=>
                    ExternalPostgreSqlProcedures.Call(engine,host.Databases.Resolve(name).Routines.Single(routine=>routine.Name==procedure),session,arguments,[]);

                foreach(var item in cases){await Compare(engine,session,item,Call);}
                Assert.True(different.Count==0,string.Join("\n",different));
                Assert.Equal(40515,Assert.Throws<SqlQueryException>(()=>Call("TakeRows",null,0)).Number);
                Drain(engine.ExecuteBatch("INSERT dbo.Stock VALUES(100,N'z',1,NULL)",session));
                Assert.Equal(["一","五 547","取引の前","確定"],Call("KeepState").Select(static result=>result.Information).OfType<string>());
                Assert.Equal(77m,session.LastIdentity);
            }
            // 閉じて開き直しても、順序は続きの番号を出す。
            using(var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),compiler,options)){
                var engine=new SqlExecutionEngine(host.Databases);
                using var session=new SessionContext(327,name);
                await Compare(engine,session,cases.Single(static item=>item.Procedure=="NextNumbers 2"),(procedure,arguments)=>
                    ExternalPostgreSqlProcedures.Call(engine,host.Databases.Resolve(name).Routines.Single(routine=>routine.Name==procedure),session,arguments,[]));
            }
            Assert.True(different.Count==0,string.Join("\n",different));

            async Task Compare(SqlExecutionEngine engine,SessionContext session,Case item,Func<string,object?[],IReadOnlyList<QueryResult>> call){
                var expected=Ordered(await OnSqlServer(real,item));
                var actual=Ordered(OnGateway(engine,session,item,call));
                output.WriteLine($"{item.Name}\n  {expected}");
                if(expected!=actual){different.Add($"{item.Name}\n  SQL Server {expected}\n  Seamless   {actual}");}
            }
        }finally{
            await Run(master,$"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;DROP DATABASE [{name}]");
        }
    }

    // 前の行を消し、表の番号を続きから使う。実行した後の、行数・エラー番号・表の中身を1つの文字にする。
    private static string[] Prepare(Case item)=>[
        "DELETE dbo.Stock","DELETE dbo.Incoming",
        ..item.Stock.Length==0?[]:new[]{"INSERT dbo.Stock VALUES"+item.Stock},
        ..item.Incoming.Length==0?[]:new[]{"INSERT dbo.Incoming VALUES"+item.Incoming},
        "DELETE dbo.Log"
    ];
    private static async Task<string> OnSqlServer(SqlConnection connection,Case item){
        foreach(var statement in Prepare(item)){await Run(connection,statement);}
        var outcome="";
        try{
            await using var command=new SqlCommand("EXEC dbo."+item.Procedure,connection);
            var counts=new List<int>();
            command.StatementCompleted+=(_,completed)=>counts.Add(completed.RecordCount);
            await command.ExecuteNonQueryAsync();
            outcome="行数 "+string.Join(",",counts);
        }catch(SqlException error){outcome="エラー "+error.Number;}
        var text=new List<string>{outcome};
        foreach(var query in Reads){
            await using var command=new SqlCommand(query,connection);
            await using var reader=await command.ExecuteReaderAsync();
            var rows=new List<string>();
            while(await reader.ReadAsync()){rows.Add(string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>reader.IsDBNull(index)?"NULL":reader.GetValue(index).ToString())));}
            text.Add(string.Join(" ",rows));
        }
        return string.Join(" / ",text);
    }
    private static string OnGateway(SqlExecutionEngine engine,SessionContext session,Case item,Func<string,object?[],IReadOnlyList<QueryResult>> call){
        foreach(var statement in Prepare(item)){Drain(engine.ExecuteBatch(statement,session));}
        string outcome;
        try{
            var words=item.Procedure.Split(' ');
            var results=call(words[0],[..words.Skip(1).Select(static word=>(object)int.Parse(word,CultureInfo.InvariantCulture))]);
            var failure=results.FirstOrDefault(static result=>result.StatementError is not null);
            outcome=failure is null?"行数 "+string.Join(",",results.Where(static result=>result.Columns.Count==0&&result.Information is null&&!result.SuppressRowCountNotification).Select(static result=>result.RowsAffected)):"エラー "+failure.StatementError!.Number;
        }catch(SqlQueryException error){outcome="エラー "+error.Number;}
        var text=new List<string>{outcome};
        foreach(var query in Reads){text.Add(string.Join(" ",engine.Execute(query,session).Rows.Select(static row=>string.Join("|",row.Select(static value=>value?.ToString()??"NULL"))).ToArray()));}
        return string.Join(" / ",text);
    }
    // トリガーが1つの文で写す行の順は、SQL Server が約束しない。同じ操作が続く間だけ、名前の順にそろえる。
    private static string Ordered(string text)=>Regex.Replace(text,@"(追加|更新|削除) \w+( \1 \w+)+",static match=>string.Join(" ",Regex.Matches(match.Value,@"\w+ \w+").Select(static item=>item.Value).Order(StringComparer.Ordinal)));
    private static readonly string[] Reads=["SELECT Id,Name,Quantity,ParentId FROM dbo.Stock ORDER BY Id","SELECT Note FROM dbo.Log ORDER BY No"];
    private static void Drain(IEnumerable<QueryResult> results){foreach(var result in results){foreach(var _ in result.Rows){}}}
    private static async Task Run(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection);
        await command.ExecuteNonQueryAsync();
    }
}
