using System.Reflection;
using System.Runtime.Loader;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Seamless.Transactions;
using Engine=Seamless.Database.Query.SqlQueryEngine;

namespace Database.Verification.Tests;

public sealed class ImportedTriggerMutationQueries{
    [Fact]
    public void TriggerWritesXmlAndMoneyThroughTheRowTypes(){
        const string sql="""
            CREATE TRIGGER dbo.FillNote ON dbo.Notes AFTER INSERT AS BEGIN
                SET NOCOUNT ON;
                UPDATE dbo.Notes SET Body=N'<note>filled</note>',Fee=3 FROM inserted WHERE dbo.Notes.Id=inserted.Id;
            END;
            """;
        var program=SqlServerTriggerProgram.Parse("dbo","Notes","FillNote",false,sql);
        Assert.NotNull(program);
        var notes=new TableCatalog("Notes",[
            new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),
            new ColumnCatalog(1,"Body",new(DatabaseTypeKind.Xml,true,SqlTypeName:"xml"),false),
            new ColumnCatalog(2,"Fee",new(DatabaseTypeKind.Decimal,true,Precision:19,Scale:4,SqlTypeName:"money"),false)
        ],new("PK_Notes",[new("Id",false)]),triggers:[new("FillNote",sql,false,false){Program=program}]);
        var generated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("XmlTrigger",[new("dbo",[notes])],"SQL_Latin1_General_CP1_CI_AS"),
            new ViewImportOptions(new SqlServerViewTranslator()));
        const string probe="""
            using global::System.Linq;
            using global::Seamless.Database;
            public static class XmlProbe{
                public static string Run(){
                    using var db=new XmlTrigger.DatabaseContainer(DatabaseContainerOptions.InMemory);
                    db.dbo.Notes.Insert(new(new(1),null,null));
                    // 2行目を入れるときは、値の入った XML と通貨の列をトリガーが読む。
                    db.dbo.Notes.Insert(new(new(2),null,null));
                    return string.Join(",",db.dbo.Notes.AsEnumerable().OrderBy(note=>note.Id)
                        .Select(note=>$"{note.Id}{note.Body}|"+(global::System.Convert.ToDecimal(note.Fee.ToString())==3m)));
                }
            }
            """;
        var context=new AssemblyLoadContext(nameof(TriggerWritesXmlAndMoneyThroughTheRowTypes),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("XmlProbe.cs",probe)]});
            Assert.Equal("1<note>filled</note>|True,2<note>filled</note>|True",Assert.IsType<string>(assembly.GetType("XmlProbe",true)!.GetMethod("Run")!.Invoke(null,null)));
        }finally{context.Unload();}
    }

    [Fact]
    public void DirectTriggerUsesComputedValuesFromCurrentAndTransitionRows(){
        const string sql="""
            CREATE TRIGGER dbo.CaptureComputed ON dbo.Lines AFTER INSERT, UPDATE AS BEGIN
                DECLARE @Count int;
                SET @Count=@@ROWCOUNT;
                IF @Count=0 RETURN;
                SET NOCOUNT ON;
                BEGIN TRY
                    UPDATE dbo.Totals SET Amount=(SELECT SUM(Amount) FROM dbo.Lines),
                        Added=(SELECT SUM(Amount) FROM inserted)
                    WHERE dbo.Totals.Id=1;
                    IF (SELECT COUNT(*) FROM deleted)>0
                    BEGIN
                        UPDATE dbo.Totals SET Removed=(SELECT SUM(Amount) FROM deleted) WHERE dbo.Totals.Id=1;
                    END;
                END TRY
                BEGIN CATCH
                    EXEC dbo.ReportFailure;
                    IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END
                    EXEC dbo.StoreFailure;
                END CATCH
            END;
            """;
        var program=SqlServerTriggerProgram.Parse("dbo","Lines","CaptureComputed",false,sql);
        Assert.NotNull(program);
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var id=new ColumnCatalog(0,"Id",integer,false);
        var key=new PrimaryKeyCatalog("PK_Id",[new("Id",false)]);
        const string amount="([Units]*[Price])";
        const string unrelated="([Units]/(0))";
        var lines=new TableCatalog("Lines",[id,new(3,"Units",integer,false),new(5,"Price",integer,false),
            new ColumnCatalog(8,"Amount",integer,false,ComputedDefinition:amount){ComputedExpression=SqlServerConstraintExpression.ParseComputed(amount)},
            new ColumnCatalog(10,"Unrelated",integer,false,ComputedDefinition:unrelated){ComputedExpression=SqlServerConstraintExpression.ParseComputed(unrelated)}],
            key,triggers:[new("CaptureComputed",sql,false,false){Program=program}]);
        var totals=new TableCatalog("Totals",[id,new(1,"Amount",integer,false),new(2,"Added",integer,false),new(3,"Removed",integer,false)],key);
        var generated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("ComputedTrigger",[new("dbo",[lines,totals])]));
        const string probe="""
            using global::System.Linq;
            using global::Seamless.Database;
            public static class ComputedProbe{
                public static int[] Run(){
                    using var db=new ComputedTrigger.DatabaseContainer(DatabaseContainerOptions.InMemory);
                    db.dbo.Totals.Insert(new(new(1),0,0,0));
                    db.dbo.Lines.InsertRange([new(new(1),2,10,-1,0),new(new(2),3,5,-1,0)]);
                    var inserted=db.dbo.Totals.Single();
                    db.dbo.Lines.Replace(new(1),new(new(1),2,15,-1,0));
                    var updated=db.dbo.Totals.Single();
                    return [inserted.Amount,inserted.Added,inserted.Removed,updated.Amount,updated.Added,updated.Removed];
                }
            }
            """;
        var context=new AssemblyLoadContext(nameof(DirectTriggerUsesComputedValuesFromCurrentAndTransitionRows),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("ComputedProbe.cs",probe)]});
            var method=assembly.GetType("ComputedProbe",true)!.GetMethod("Run")!;
            Assert.Equal(new[]{35,35,0,45,30,20},Assert.IsType<int[]>(method.Invoke(null,null)));
        }finally{context.Unload();}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectTriggerReportsFailureAndRecordsItAfterRollback(bool explicitTransaction){
        const string sql="""
            CREATE TRIGGER dbo.OrderAudit ON dbo.Orders AFTER INSERT AS BEGIN
                DECLARE @Count int;
                SET @Count=@@ROWCOUNT;
                IF @Count=0 RETURN;
                SET NOCOUNT ON;
                BEGIN TRY
                    INSERT dbo.Pending(Id) SELECT inserted.Id FROM inserted;
                    INSERT dbo.History(Id) SELECT inserted.Id FROM inserted;
                END TRY
                BEGIN CATCH
                    EXEC dbo.ReportFailure;
                    IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END
                    EXEC dbo.StoreFailure;
                END CATCH
            END;
            """;
        var program=SqlServerTriggerProgram.Parse("dbo","Orders","OrderAudit",false,sql);
        Assert.NotNull(program);
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var id=new ColumnCatalog(0,"Id",integer,false);
        var key=new PrimaryKeyCatalog("PK_Id",[new("Id",false)]);
        var orders=new TableCatalog("Orders",[id],key,triggers:[new("OrderAudit",sql,false,false){Program=program}]);
        var history=new TableCatalog("History",[id],key,checkConstraints:[new("CK_History_Id","([Id]>(0))",false)]);
        var pending=new TableCatalog("Pending",[id],key);
        var log=new TableCatalog("ErrorLog",[id with{IsIdentity=true},new(1,"ErrorNumber",integer,false),new(2,"ErrorLine",integer,false)],key);
        var generated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("NativeCatch",[new("dbo",[orders,history,pending,log])]));
        const string code="""
            using global::System;
            using global::System.Linq;
            using global::System.Collections.Generic;
            using global::System.Threading.Tasks;
            using global::Seamless.Database;
            namespace NativeCatch.Procedures{
            public static class PublishedErrors{
                [Procedure]
                public static int ReportFailure(global::NativeCatch.DatabaseContainer.Readers.dbo.IReader reader,ISqlProcedureControl output){
                    output.SuppressRowCountNotification();
                    output.Print(output.Error!.Procedure+":"+output.Error.Number);
                    return 0;
                }
                [Procedure]
                public static int StoreFailure(global::NativeCatch.DatabaseContainer.IdboTransaction writer,ISqlProcedureWriteControl output,ref int? status){
                    if(status!=7){throw new InvalidOperationException("Wrong argument default.");}
                    output.Insert("dbo","ErrorLog",["ErrorNumber","ErrorLine"],[output.Error!.Number,output.Error.Line]);
                    status=(int?)output.LastIdentity;
                    return 0;
                }
                internal static int StoreFailure(global::NativeCatch.DatabaseContainer.IdboTransaction writer,ISqlProcedureWriteControl output,int? status=7)
                    =>StoreFailure(writer,output,ref status);
                public static async Task<int[]> Run(bool explicitTransaction){
                    using var db=new global::NativeCatch.DatabaseContainer(DatabaseContainerOptions.InMemory);
                    db.dbo.Orders.Insert(new(new(1)));
                    TableCheckException? failure=null;
                    if(explicitTransaction){
                        await using var tx=await db.BeginTransactionAsync();
                        tx.dbo.Orders.Insert(new(new(2)));
                        try{tx.dbo.Orders.Insert(new(new(-1)));}catch(TableCheckException error){failure=error;}
                    }else{
                        try{db.dbo.Orders.Insert(new(new(-1)));}catch(TableCheckException error){failure=error;}
                    }
                    if(failure?.ConstraintName!="CK_History_Id"||failure.Data["Imported trigger messages"] is not List<string> notices
                        ||!notices.SequenceEqual(new[]{"dbo.OrderAudit:547"})){
                        var detail=failure is null?"No failure":string.Join(", ",failure.Data.Keys.Cast<object>().Select(key=>key+"="+failure.Data[key]));
                        throw new InvalidOperationException("The original CHECK and procedure notice were not returned. "+detail,failure);
                    }
                    var log=db.dbo.ErrorLog.Single();
                    return [db.dbo.Orders.Single().Id,db.dbo.Pending.Single().Id,db.dbo.History.Single().Id,log.ErrorNumber,Math.Sign(log.ErrorLine)];
                }
            }
            }
            """;
        var context=new AssemblyLoadContext(nameof(DirectTriggerReportsFailureAndRecordsItAfterRollback),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("PublishedErrors.cs",code)]});
            var method=assembly.GetType("NativeCatch.Procedures.PublishedErrors",true)!.GetMethod("Run")!;
            Assert.Equal(new[]{1,1,1,547,1},await Assert.IsAssignableFrom<Task<int[]>>(method.Invoke(null,[explicitTransaction])));
        }finally{context.Unload();}
    }

    [Fact]
    public async Task NativeAfterTriggerDoesNotReuseIdentityAfterRollbackAndReopen(){
        const string sql="""
            CREATE TRIGGER dbo.CaptureNative ON dbo.Orders AFTER INSERT AS BEGIN
                DECLARE @Count int;
                SET @Count=@@ROWCOUNT;
                IF @Count=0 RETURN;
                SET NOCOUNT ON;
                BEGIN TRY
                    INSERT dbo.History(OrderId) SELECT inserted.Id FROM inserted;
                END TRY
                BEGIN CATCH
                    EXEC dbo.ReportError;
                    IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END
                    EXEC dbo.StoreError;
                END CATCH
            END;
            """;
        var program=SqlServerTriggerProgram.Parse("dbo","Orders","CaptureNative",false,sql);
        Assert.NotNull(program);
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var orders=new TableCatalog("Orders",[new(0,"Id",integer,false)],new("PK_Orders",[new("Id",false)]),
            triggers:[new("CaptureNative",sql,false,false){Program=program}]);
        var history=new TableCatalog("History",[
            new ColumnCatalog(0,"Id",integer,true){IdentitySeed=10,IdentityIncrement=2,InitialIdentityValue=30},
            new(1,"OrderId",integer,false)],new("PK_History",[new("Id",false)]));
        var generated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("NativeIdentity",[new("dbo",[orders,history])]));
        const string code="""
            using global::System.Linq;
            using global::Seamless.Database;
            public static class IdentityProbe{
                public static int[] Memory(){
                    using var db=new NativeIdentity.DatabaseContainer(DatabaseContainerOptions.InMemory);
                    db.dbo.Orders.Insert(new(new(1)));
                    return db.dbo.History.Select(r=>r.Id).ToArray();
                }
                public static async global::System.Threading.Tasks.Task<int[]> AddAndRollBack(string root){
                    using var db=Open(root);
                    db.dbo.History.Insert(new(new(40),0));
                    db.dbo.Orders.Insert(new(new(1)));
                    await using(var tx=await db.BeginTransactionAsync()){
                        tx.dbo.Orders.Insert(new(new(2)));
                        if(tx.dbo.History.Single(r=>r.OrderId==2).Id!=44){throw new global::System.InvalidOperationException("The rolled-back IDENTITY must be 44.");}
                    }
                    return db.dbo.History.Select(r=>r.Id).Order().ToArray();
                }
                public static int[] AddAfterReopen(string root){
                    using var db=Open(root);
                    if(db.dbo.Orders.Any(r=>r.Id==2)){throw new global::System.InvalidOperationException("The rolled-back row was restored.");}
                    db.dbo.Orders.InsertRange([new(new(3)),new(new(4))]);
                    return db.dbo.History.Select(r=>r.Id).Order().ToArray();
                }
                public static DatabaseContainer Empty(string root){
                    var db=Open(root);
                    db.dbo.History.Truncate();
                    return db;
                }
                public static NativeIdentity.DatabaseContainer Open(string root)=>new(DatabaseContainerOptions.OnStorage(root) with{
                    IndexSize=16,PageSize=4096,SegmentSize=65536,MemorySize=65536
                });
            }
            """;
        var context=new AssemblyLoadContext(nameof(NativeAfterTriggerDoesNotReuseIdentityAfterRollbackAndReopen),isCollectible:true);
        var directory=Path.Combine(Path.GetTempPath(),"native-trigger-identity-"+Guid.NewGuid().ToString("N"));
        try{
            var assembly=TranslatedViewImport.Compile(context,generated with{Files=[..generated.Files,new("IdentityProbe.cs",code)]});
            var probe=assembly.GetType("IdentityProbe",true)!;
            Assert.Equal(new[]{32},Assert.IsType<int[]>(probe.GetMethod("Memory")!.Invoke(null,null)));
            Assert.Equal(new[]{40,42},await Assert.IsAssignableFrom<Task<int[]>>(probe.GetMethod("AddAndRollBack")!.Invoke(null,[directory])));
            // 書き出しは、行に残っていない番号も含めて、続きの番号を読む。
            Assert.Equal(44m,Position("Open"));
            Assert.Equal(new[]{40,42,46,48},Assert.IsType<int[]>(probe.GetMethod("AddAfterReopen")!.Invoke(null,[directory])));
            Assert.Equal(48m,Position("Open"));
            Assert.Null(Position("Empty"));
            Assert.Null(Position("Open"));

            decimal? Position(string method){
                using var database=Assert.IsAssignableFrom<DatabaseContainer>(probe.GetMethod(method)!.Invoke(null,[directory]));
                return SeamlessCatalogReader.Read(database).Catalog.Schemas.Single().Tables.Single(static table=>table.Name=="History").Columns.Single(static column=>column.IsIdentity).InitialIdentityValue;
            }
        }finally{
            context.Unload();
            if(Directory.Exists(directory)){Directory.Delete(directory,recursive:true);}
        }
    }

    [Fact]
    public async Task AfterPlanReadsAndUpdatesGeneratedTablesInTheCallerTransaction(){
        static TableCatalog Table(string name,params TriggerCatalog[] triggers)=>new(name,[
            new(0,"Id",new(DatabaseTypeKind.Int32,false),false),
            new(1,"Revision",new(DatabaseTypeKind.Int32,false),false)
        ],new("PK_"+name,[new("Id",false)]),triggers:triggers);
        static TriggerCatalog Trigger(string table,string name,string body,bool disabled=false){
            var sql=$"""
                CREATE TRIGGER dbo.{name} ON dbo.{table} AFTER UPDATE AS BEGIN
                    DECLARE @Count int;
                    SET @Count=@@ROWCOUNT;
                    IF @Count=0 RETURN;
                    SET NOCOUNT ON;
                    BEGIN TRY
                        {body}
                    END TRY
                    BEGIN CATCH
                        EXEC dbo.ShowFailure;
                        IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END
                        EXEC dbo.WriteFailure;
                    END CATCH
                END;
                """;
            var program=SqlServerTriggerProgram.Parse("dbo",table,name,false,sql);
            Assert.NotNull(program);
            return new(name,sql,false,disabled){Program=program};
        }
        const string orderBody="""
            UPDATE dbo.Totals SET Revision=inserted.Revision+dbo.Orders.Revision
            FROM inserted INNER JOIN dbo.Orders ON dbo.Orders.Id=inserted.Id
            WHERE dbo.Totals.Id=inserted.Id;
            """;
        var orderTrigger=Trigger("Orders","Revised",$"""
            DECLARE @Bound datetime;
            SET @Bound=dbo.ReadBound();
            IF @Bound='20200102'
            BEGIN
                {orderBody}
            END;
            """);
        var totalsTrigger=Trigger("Totals","LogTotals","""
            IF UPDATE(Revision)
            BEGIN
                UPDATE dbo.Totals SET Revision=dbo.Totals.Revision+1
                WHERE dbo.Totals.Id IN(SELECT inserted.Id FROM inserted);
                UPDATE dbo.Audit SET Revision=inserted.Revision+1
                FROM inserted WHERE dbo.Audit.Id=inserted.Id;
            END;
            """);
        var disabledTrigger=Trigger("Totals","DisabledAudit","""
            UPDATE dbo.Audit SET Revision=0 FROM inserted WHERE dbo.Audit.Id=inserted.Id;
            """,disabled:true);
        var generated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("TriggerBridge",[
            new("dbo",[Table("Orders",orderTrigger),Table("Totals",totalsTrigger,disabledTrigger),Table("Audit")])]));
        const string routineSource="""
            namespace TriggerBridge{
                public sealed partial class DatabaseContainer{
                    internal static readonly global::Seamless.Database.SqlRoutineSignature[] RoutineRules=[
                        new("dbo","ReadBound",[],[]){ReturnValue=new(global::Seamless.Database.SqlColumnStorage.DateTime)}
                    ];
                }
            }
            namespace TriggerBridge.Functions{
            public static class TestDates{
                public static global::System.DateTime ReadBound(global::TriggerBridge.dbo.IReader reader)=>new(2020,1,2);
            }
            }
            """;
        generated=generated with{Files=[..generated.Files,new("TestDates.cs",routineSource)]};
        var load=new AssemblyLoadContext(nameof(AfterPlanReadsAndUpdatesGeneratedTablesInTheCallerTransaction),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(load,generated);
            var type=assembly.GetType(generated.TypeFullName,true)!;
            using var db=(DatabaseContainer)Activator.CreateInstance(type,[DatabaseContainerOptions.InMemory])!;
            var catalog=SeamlessCatalogReader.Read(type);
            var declarations=DatabaseTableDeclaration.Read(type).ToDictionary(static table=>table.Path,StringComparer.Ordinal);
            var table=declarations["dbo.Orders"];
            var types=table.Property.PropertyType.GenericTypeArguments;
            var shape=GeneratedRecordShape.TryCreate(types[^1])!;
            var open=typeof(DatabaseContainer).GetMethods().Single(method=>method.Name=="GetTransactionCollection"
                &&method.GetGenericArguments().Length==2&&method.GetParameters()[1].ParameterType.GetGenericTypeDefinition()==typeof(StoredTable<,>))
                .MakeGenericMethod(types);
            ValueTask<TransactionScope> Begin()=>db.BeginTransactionScopeAsync();
            SqlServerAfterTriggerTables Tables(TransactionScope tx,SqlServerAfterTriggerTables.AppliedMutation? change=null)=>
                new(db,tx,catalog,declarations,"dbo","Orders",change?.Inserted??[],change?.Deleted??[],_=>null);
            static object? Missing(SqlObjectName table,string column)=>throw new InvalidOperationException(table.Name+"."+column);
            void Insert(SqlServerAfterTriggerTables tables,string table,params (int Id,int Revision)[] values){
                var mutation=new SqlServerTriggerProgram.Mutation(new(table,"dbo",null),[],
                    [new("Id"),new("Revision")],"");
                tables.Apply(mutation,values.Select(value=>(Array.Empty<object?>(),new object?[]{value.Id,value.Revision})),Missing,static _=>{});
            }
            static object?[] Revisions(SqlServerAfterTriggerTables tables,string table)=>
                new Engine(tables).Prepare("SELECT Revision FROM dbo."+table+" ORDER BY Id",tables.DatabaseName)
                    .Execute().Rows.Select(static row=>row[0]).ToArray();
            var definition=Trigger("Orders","Revised",orderBody).Program!;
            await using(var tx=await Begin()){
                var tables=Tables(tx);
                Insert(tables,"Orders",(2,7));
                Insert(tables,"Totals",(1,3),(2,5));
                Insert(tables,"Audit",(2,0));
                var rows=CompiledFixtureCall.Invoke(open,db,[tx,table.GetTable(db)])!;
                var replace=rows.GetType().GetMethod("Replace",[types[0],types[1]])!;
                var updated=shape.Create(name=>name=="Id"?2:10);
                Assert.Equal(false,replace.Invoke(rows,[shape.CreateKey(_=>0),updated]));
                Assert.Equal(new object?[]{3,5},Revisions(tables,"Totals"));
                Assert.Equal(true,replace.Invoke(rows,[shape.CreateKey(_=>2),updated]));
                Assert.Equal(new object?[]{3,21},Revisions(tables,"Totals"));
                Assert.Equal(new object?[]{21},Revisions(tables,"Audit"));
                await tx.CommitAsync();
            }
            await using(var tx=await Begin()){
                var tables=Tables(tx);
                Insert(tables,"Orders",(3,12));
                Insert(tables,"Totals",(3,9));
                Assert.Equal(new object?[]{3,21,9},Revisions(tables,"Totals"));
                var update=new SqlServerTriggerProgram.Mutation(new("Orders","dbo",null),["Id"],[new("Revision")],"");
                var errors=new List<string>();
                var error=DatabaseAssertions.Throws<SqlQueryException>(()=>tables.Apply(update,[(new object?[]{3},new object?[]{99})],Missing,affected=>{
                    var triggerTables=Tables(tx,affected);
                    triggerTables.Run(definition.BindAfter(triggerTables.Keys),TriggerActionType.Update,affected.SetColumns,Missing,
                        (routine,_)=>errors.Add(routine.Name),_=>throw new SqlQueryException("Nested trigger failed after writing its target.",547));
                }));
                Assert.Equal(547,error.Number);
                Assert.Equal(new[]{"ShowFailure","WriteFailure"},errors);
                var commitError=await DatabaseAssertions.ExceptionAsync(async()=>{await tx.CommitAsync();});
                Assert.True(commitError is InvalidOperationException or TransactionAbortedException,commitError?.ToString());
            }
            await using(var tx=await Begin()){
                var tables=Tables(tx);
                Assert.Equal(new object?[]{3,21},Revisions(tables,"Totals"));
                Assert.Equal(new object?[]{10},Revisions(tables,"Orders"));
                Assert.Equal(new object?[]{21},Revisions(tables,"Audit"));
            }
        }finally{load.Unload();}
    }

    [Fact]
    public void AfterPlanStagesAllUpdatesAndRunsErrorProceduresAroundRollback(){
        var definition=SqlServerTriggerProgram.Parse("Sales","Header","Renamed",false,"""
            CREATE TRIGGER Sales.Renamed ON Sales.Header AFTER UPDATE AS BEGIN
                DECLARE @Count int;
                SET @Count=@@ROWCOUNT;
                IF @Count=0 RETURN;
                SET NOCOUNT ON;
                BEGIN TRY
                    IF NOT UPDATE(Status)
                        UPDATE Sales.Header SET Revision=Sales.Header.Revision+1
                        WHERE Sales.Header.OrderId IN(SELECT inserted.OrderId FROM inserted);
                END TRY
                BEGIN CATCH
                    EXEC dbo.ShowFailure;
                    IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END
                    EXEC dbo.WriteFailure;
                END CATCH
            END;
            """);
        Assert.NotNull(definition);
        var plan=definition.BindAfter(_=>["OrderId"]);
        var catalog=new TriggerQueryCatalog();
        catalog.Add("Sales","Header",[new("OrderId",SqlType.Int,false),new("Revision",SqlType.Int,false)],[[1,5],[2,7],[3,1]]);
        catalog.Add("dbo","inserted",[new("OrderId",SqlType.Int,false)],[[1],[2]]);
        var engine=new Engine(catalog);
        var columns=new global::System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase){"SubTotal"};
        var calls=new List<string>();
        var fail=false;
        using var resources=TriggerResources();
        void Run(int count)=>plan.Run(TriggerActionType.Update,count,columns,engine,"fixture",resources,(mutation,results)=>{
            Assert.Equal("Header",mutation.Target.Name);
            var staged=results.ToArray();
            Assert.Equal(2,staged.Length);
            Assert.Equal(new object?[]{6,8},staged.OrderBy(result=>result.Key[0]).Select(result=>Assert.Single(result.Values)));
            calls.Add("apply");
            if(fail){throw new SqlQueryException("test error",547);}
        },(routine,error)=>{
            Assert.Equal(547,Assert.IsType<SqlQueryException>(error).Number);
            calls.Add(routine.Name);
        },()=>calls.Add("rollback"));
        Run(0);
        Assert.Empty(calls);
        Run(2);
        Assert.Equal(new[]{"apply"},calls);
        calls.Clear();
        columns.Add("Status");
        Run(2);
        Assert.Empty(calls);
        columns.Remove("Status");
        fail=true;
        Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Run(2)).Number);
        Assert.Equal(new[]{"apply","ShowFailure","rollback","WriteFailure"},calls);
    }

    [Fact]
    public void UpdateConditionUsesTheStatementColumnsAndOperation(){
        var definition=SqlServerTriggerProgram.Parse("Sales","Header","Renamed",false,"""
            CREATE TRIGGER Sales.Renamed ON Sales.Header AFTER INSERT,UPDATE,DELETE AS
            IF UPDATE(SubTotal) AND NOT UPDATE(Status) RETURN;
            """);
        Assert.NotNull(definition);
        var predicate=Assert.Single(definition.Body).Predicate!;
        var engine=new Engine(new TriggerQueryCatalog());
        Assert.Equal(1,Evaluate(TriggerActionType.Update,"subtotal"));
        Assert.Equal(0,Evaluate(TriggerActionType.Update,"SubTotal","Status"));
        Assert.Equal(0,Evaluate(TriggerActionType.Insert));
        Assert.Equal(0,Evaluate(TriggerActionType.Delete));

        object? Evaluate(TriggerActionType operation,params string[] columns){
            var set=new global::System.Collections.Generic.HashSet<string>(columns,StringComparer.OrdinalIgnoreCase);
            var query=SqlServerTriggerProgram.BindCondition(predicate,operation,set);
            return Assert.Single(Assert.Single(engine.Prepare(query,"fixture").Execute().Rows));
        }
    }

    [Fact]
    public void SubtotalUsesInsertedMembershipAndAllCurrentDetails(){
        var mutation=Parse("""
            UPDATE Sales.Header SET SubTotal=
                (SELECT SUM(Sales.Detail.LineTotal) FROM Sales.Detail
                 WHERE Sales.Detail.OrderId=Sales.Header.OrderId)
            WHERE Sales.Header.OrderId IN(SELECT inserted.OrderId FROM inserted);
            """);
        var catalog=new TriggerQueryCatalog();
        catalog.Add("Sales","Header",[new("OrderId",SqlType.Int,false),new("SubTotal",SqlType.Decimal,false)],[[1,0m],[2,0m]]);
        catalog.Add("Sales","Detail",[new("OrderId",SqlType.Int,false),new("LineTotal",SqlType.Decimal,false)],[[1,2m],[1,3m],[2,8m]]);
        catalog.Add("dbo","inserted",[new("OrderId",SqlType.Int,false)],[[1],[1]]);
        using var resources=TriggerResources();
        var rows=mutation.Evaluate(resources,new Engine(catalog).Prepare(mutation.Query,"fixture")).ToArray();
        Assert.Equal(new object?[]{1},Assert.Single(rows).Key);
        Assert.Equal(new object?[]{5m},Assert.Single(rows).Values);
        catalog.Add("dbo","inserted",[new("OrderId",SqlType.Int,false)],[]);
        Assert.Empty(mutation.Evaluate(resources,new Engine(catalog).Prepare(mutation.Query,"fixture")));
    }

    [Fact]
    public void HistoryInsertPreservesBothMatchingRowsAndUsesStatementTime(){
        var mutation=Parse("""
            INSERT Production.History(OrderId,LineId,HappenedAt)
                SELECT inserted.OrderId,inserted.LineId,GETDATE()
                FROM inserted INNER JOIN Sales.Header ON inserted.OrderId=Sales.Header.OrderId;
            """);
        var catalog=new TriggerQueryCatalog();
        catalog.Add("dbo","inserted",[new("OrderId",SqlType.Int,false),new("LineId",SqlType.Int,false)],[[1,10],[1,11],[2,12]]);
        catalog.Add("Sales","Header",[new("OrderId",SqlType.Int,false)],[[1]]);
        var time=new DateTime(2020,1,2,3,4,5);
        using var resources=TriggerResources();
        var rows=mutation.Evaluate(resources,new Engine(catalog).Prepare(mutation.Query,"fixture"),options:new(){StatementTimestamp=time})
            .OrderBy(result=>result.Values[1]).ToArray();
        Assert.Equal(2,rows.Length);
        Assert.Equal(new object?[]{1,10,time},rows[0].Values);
        Assert.Equal(new object?[]{1,11,time},rows[1].Values);
    }

    [Fact]
    public void XmlUpdateFromUsesOneMatchingOldRowAndPreservesOtherNodes(){
        var mutation=Parse("""
            UPDATE Sales.Header SET Data.modify(
                'declare default element namespace "urn:sales";
                 replace value of (/Order/Amount)[1]
                 with data(/Order/Amount)[1] - sql:column("deleted.LineTotal")')
            FROM deleted INNER JOIN Sales.Customer AS C ON C.Id=deleted.OrderId
            WHERE C.Id=Sales.Header.OrderId;
            """);
        var catalog=new TriggerQueryCatalog();
        catalog.Add("Sales","Header",[new("OrderId",SqlType.Int,false),new("Data",new("xml",typeof(string)),false)],
            [[1,"<Order xmlns=\"urn:sales\"><Amount>12.30</Amount><Keep>note</Keep></Order>"]]);
        catalog.Add("Sales","Customer",[new("Id",SqlType.Int,false)],[[1]]);
        catalog.Add("dbo","deleted",[new("OrderId",SqlType.Int,false),new("LineTotal",SqlType.Decimal,false)],[[1,2m],[1,5m]]);
        using var resources=TriggerResources();
        var change=Assert.Single(mutation.Evaluate(resources,new Engine(catalog).Prepare(mutation.Query,"fixture")));
        Assert.Equal(new object?[]{1},change.Key);
        var xml=Assert.IsType<string>(Assert.Single(change.Values));
        Assert.Contains("<Keep>note</Keep>",xml);
        Assert.True(xml.Contains("<Amount>10.30</Amount>",StringComparison.Ordinal)||xml.Contains("<Amount>7.30</Amount>",StringComparison.Ordinal),xml);
    }

    private static global::Seamless.Execution.ExecutionScope TriggerResources(){
        var resources=new global::Seamless.Execution.ExecutionScope();
        resources.Codecs.Register<object?[]>(new SqlRowCodec());
        return resources;
    }

    private static SqlServerTriggerProgram.Mutation Parse(string statement){
        var program=SqlServerTriggerProgram.Parse("Sales","Header","Renamed",false,
            "CREATE TRIGGER Sales.Renamed ON Sales.Header AFTER UPDATE AS BEGIN "+statement+" END");
        Assert.NotNull(program);
        return SqlServerTriggerProgram.BindMutation(Assert.Single(program.Body),["OrderId"]);
    }

    private sealed class TriggerQueryCatalog:ISqlCatalog{
        private readonly Dictionary<SqlObjectName,SqlTable> tables=[];
        public long Generation=>1;
        public SqlTable? FindTable(SqlObjectName name)=>this.tables.GetValueOrDefault(name);
        internal void Add(string schema,string table,SqlColumn[] columns,object?[][] rows){
            var name=new SqlObjectName("fixture",schema,table);
            this.tables[name]=new(name,columns.Select((column,index)=>column with{Source=name,Ordinal=index}).ToArray(),_=>rows);
        }
    }
}
