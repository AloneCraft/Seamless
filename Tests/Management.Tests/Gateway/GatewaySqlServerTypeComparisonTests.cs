using Microsoft.Data.SqlClient;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Gateway.Tests;

public sealed class GatewaySqlServerTypeComparisonTests{
    private sealed record TypeCase(string Type,string Minimum,string Maximum);

    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GatewayAuthorTriggersObserveWholeSqlStatements(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var items=new TableCatalog("Items",[new(0,"Id",integer,false),new(1,"Amount",integer,false)],new("PK_Items",[new("Id",false)]));
        var audit=new TableCatalog("AuditRows",[new(0,"Id",integer,false),new(1,"NewCount",integer,false),new(2,"OldCount",integer,false)],new("PK_Audit",[new("Id",false)]));
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(data,"gateway-authored-trigger-"+Guid.NewGuid().ToString("N")),
            GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[new("fixture",[new("dbo",[items,audit])])]);
        var publication=Assert.Single(host.Transactions.PublishedCatalog());
        var database=$"global::{publication.DatabaseType.FullName}";
        var row=$"global::{publication.DatabaseType.Namespace}.Tables.dbo.Items";
        var changes=$"global::Seamless.Database.RowChanges<{row}>";
        var source=$$"""
            namespace {{publication.DatabaseType.Namespace}}.TableRules.dbo {
                internal static partial class Items {
                    private static class AfterInsert {
                        public static void Insert({{database}} db,{{changes}} rows)=>db.AuditChanges(rows);
                    }
                    private static class AfterUpdate {
                        public static void Update({{database}} db,{{changes}} rows)=>db.AuditChanges(rows);
                    }
                    private static class AfterDelete {
                        public static void Delete({{database}} db,{{changes}} rows)=>db.AuditChanges(rows);
                    }
                }
            }
            namespace {{publication.DatabaseType.Namespace}} {
                public sealed partial class {{publication.DatabaseType.Name}} {
                    internal void AuditChanges({{changes}} rows){
                        var number=checked((int)this.dbo.AuditRows.LongCount+1);
                        this.dbo.AuditRows.Insert(new(new(number),rows.Inserted.Count,rows.Deleted.Count));
                        foreach(var row in rows.Inserted){
                            if(row.Amount<0){throw new global::System.InvalidOperationException("authored trigger rejected the statement");}
                        }
                    }
                }
            }
            """;
        host.Transactions.ApplyAuthorSource("fixture",publication.Epoch,source,default);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(944,"fixture");
        SqlTransactionSemantics.VerifyAuthoredTriggers(engine,session,"dbo.");
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedAfterTriggerUsesWholeSqlStatementAndDurableIdentity(bool versioned){
        const string sql="""
            CREATE TRIGGER dbo.CaptureRows ON dbo.Orders AFTER INSERT,UPDATE,DELETE AS
            BEGIN
                DECLARE @Count int;
                SET @Count=@@ROWCOUNT;
                IF @Count=0 RETURN;
                SET NOCOUNT ON;
                BEGIN TRY
                    DECLARE @Minimum smallint;
                    SET @Minimum=1;
                    IF UPDATE(Revision)
                        INSERT dbo.History([Owner],RowsAffected)
                        SELECT inserted.Id,@Count FROM inserted WHERE inserted.Id>=@Minimum;
                END TRY
                BEGIN CATCH
                    EXEC dbo.ReportError;
                    IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END
                    EXEC dbo.StoreError;
                END CATCH
            END;
            """;
        var definition=SqlServerTriggerProgram.Parse("dbo","Orders","CaptureRows",false,sql);
        Assert.NotNull(definition);
        var trigger=new TriggerCatalog("CaptureRows",sql,false,false){Program=definition};
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        const string score="[Revision]+[Status]";
        var orders=new TableCatalog("Orders",[new(0,"Id",integer,false),new(2,"Revision",integer,false),new(3,"Status",integer,false),
            new ColumnCatalog(5,"Score",integer,false,ComputedDefinition:score){ComputedExpression=SqlServerConstraintExpression.ParseComputed(score)}],
            new("PK_Orders",[new("Id",false)]),triggers:[trigger]);
        const string ownerCheck="[Owner]<5";
        var history=new TableCatalog("History",[
            new ColumnCatalog(0,"Id",integer,true){IdentitySeed=10,IdentityIncrement=2},
            new(1,"Owner",integer,false),new(2,"RowsAffected",integer,false)],new("PK_History",[new("Id",false)]),
            checkConstraints:[new("CK_History_Owner",ownerCheck,false){Expression=SqlServerConstraintExpression.Parse(ownerCheck,check:true)}]);
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(data,"after-statement-"+Guid.NewGuid().ToString("N")),
            compiler,options,[new("a",[new("dbo",[orders,history])])]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(942,"a");
        var published=Assert.Single(host.Transactions.PublishedCatalog());
        var restored=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(published.DatabaseType).Catalog;
        var restoredTrigger=Assert.Single(Assert.Single(Assert.Single(restored.Schemas).Tables,table=>table.Name=="Orders").Triggers);
        Assert.True(restoredTrigger.UsesAuthoredTriggerBody);
        Assert.NotNull(restoredTrigger.Program);
        var restoredSql=restoredTrigger.Program.ToSql("dbo","Orders","CaptureRows",false);
        Assert.Contains("DECLARE @Count",restoredSql,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DECLARE @Minimum",restoredSql,StringComparison.OrdinalIgnoreCase);
        Assert.Contains(">=@Minimum",restoredSql,StringComparison.OrdinalIgnoreCase);
        var reparsed=SqlServerTriggerProgram.Parse("dbo","Orders","CaptureRows",false,restoredSql);
        Assert.NotNull(reparsed);
        Assert.Equal(definition.Events,reparsed.Events);
        void Execute(string text){
            foreach(var result in engine.ExecuteBatch(text,session)){_ = result.Rows.ToArray();}
        }
        Execute("INSERT dbo.Orders VALUES(1,10,0),(2,20,0);");
        Execute("UPDATE dbo.Orders SET Status=Status;");
        Execute("UPDATE dbo.Orders SET Revision=Revision;");
        Execute("UPDATE dbo.Orders SET Revision=Revision WHERE Id=0;");
        Execute("DELETE dbo.Orders WHERE Id=1;");
        var rows=engine.Execute("SELECT Id,[Owner],RowsAffected FROM dbo.History ORDER BY Id",session).Rows.ToArray();
        Assert.Equal(new object?[]{10,12,14,16},rows.Select(static row=>row[0]));
        Assert.All(rows,static row=>Assert.Equal(2,row[2]));
        Assert.Equal(new[]{1,2},rows.Take(2).Select(static row=>(int)row[1]!).Order());
        Assert.Equal(new[]{1,2},rows.Skip(2).Select(static row=>(int)row[1]!).Order());

        Execute("BEGIN TRANSACTION; UPDATE dbo.Orders SET Status=99 WHERE Id=2;");
        var failure=Record.Exception(()=>Execute("INSERT dbo.Orders VALUES(4,40,0),(5,50,0);"));
        Assert.NotNull(failure);
        Assert.Contains("CK_History_Owner",failure.ToString());
        Assert.False(session.IsInTransaction);
        Assert.Equal(4,engine.Execute("SELECT Id FROM dbo.History",session).Rows.Count());
        var remaining=Assert.Single(engine.Execute("SELECT Id,Status,Score FROM dbo.Orders",session).Rows);
        Assert.Equal(2,remaining[0]);
        Assert.Equal(0,remaining[1]);
        Assert.Equal(20,remaining[2]);
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedInsertProjectionRollsBackTheSourceAndDestination(bool editable){
        var catalog=InsertProjectionCatalog();
        var generated=editable
            ?CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()))
            :CSharpDatabaseGenerator.Generate(catalog);
        if(editable){
            var rule=Assert.Single(generated.Files,file=>file.RelativePath=="TableRules/dbo/Items.cs");
            Assert.Contains("Enumerable.Where(changes.Inserted",rule.Content,StringComparison.Ordinal);
            Assert.DoesNotContain(".ToArray(",rule.Content,StringComparison.Ordinal);
        }
        var source=new global::Seamless.Management.SourceSnapshot("1",
            generated.Files.Select(file=>new global::Seamless.Management.SourceFile(file.RelativePath,file.Content)).ToArray(),[]);
        using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,diagnostic=>diagnostic.Severity=="Error");
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(null,isCollectible:true);
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            var dbType=assembly.GetType("StreamingRules.DatabaseContainer",throwOnError:true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(dbType,[DatabaseContainerOptions.InMemory])!;
            dynamic db=database;
            var itemKey=assembly.GetType("StreamingRules.Keys.dbo.Items",throwOnError:true)!;
            var itemRow=assembly.GetType("StreamingRules.Tables.dbo.Items",throwOnError:true)!;
            var auditKey=assembly.GetType("StreamingRules.Keys.dbo.Audit",throwOnError:true)!;
            var auditRow=assembly.GetType("StreamingRules.Tables.dbo.Audit",throwOnError:true)!;
            object Key(Type key,int id)=>Activator.CreateInstance(key,[id])!;
            Array Items(IEnumerable<(int Id,int? Score)> input){
                var rows=input.Select(row=>Activator.CreateInstance(itemRow,[Key(itemKey,row.Id),row.Score])).ToArray();
                var result=Array.CreateInstance(itemRow,rows.Length);
                for(var index=0;index<rows.Length;index++){result.SetValue(rows[index],index);}
                return result;
            }
            db.dbo.Items.InsertRange((dynamic)Items([(1,null),(2,3),(3,4),(4,5)]));
            Assert.Equal(2,(int)db.dbo.Audit.Count);
            Assert.Equal(3,(int?)db.dbo.Audit[(dynamic)Key(auditKey,2)].Score);
            Assert.Equal(5,(int?)db.dbo.Audit[(dynamic)Key(auditKey,4)].Score);
            db.dbo.Audit.Insert((dynamic)Activator.CreateInstance(auditRow,[Key(auditKey,514),99])!);
            var failure=DatabaseAssertions.Throws<PrimaryKeyViolationException>(()=>
                db.dbo.Items.InsertRange((dynamic)Items(Enumerable.Range(5,510).Select(id=>(id,(int?)7)))));
            Assert.Equal(Key(auditKey,514),failure.Key);
            Assert.Equal(4,(int)db.dbo.Items.Count);
            Assert.Equal(3,(int)db.dbo.Audit.Count);
            Assert.Equal(99,(int?)db.dbo.Audit[(dynamic)Key(auditKey,514)].Score);
            if(editable){
                var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
                var destination=Path.Combine(data,"trigger-projection-"+Guid.NewGuid().ToString("N")+".sql");
                var export=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(dbType);
                await SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,export,destination);
                var script=File.ReadAllText(destination);
                Assert.Contains("CREATE TRIGGER [dbo].[CopyScores]",script,StringComparison.OrdinalIgnoreCase);
                Assert.Contains("WHERE",script,StringComparison.OrdinalIgnoreCase);
            }
        }finally{context.Unload();}
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GatewayInsertProjectionUsesTheWholeStatementOnce(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(data,"gateway-projection-"+Guid.NewGuid().ToString("N")),
            GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[InsertProjectionCatalog()]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(943,"StreamingRules");
        engine.Execute("INSERT dbo.Items VALUES(1,NULL),(2,3),(3,4),(4,5);",session);
        Assert.Equal(new object?[]{2,4},engine.Execute("SELECT Id FROM dbo.Audit ORDER BY Id",session).Rows.Select(row=>row[0]));
        engine.Execute("INSERT dbo.Audit VALUES(6,99);",session);
        var collision=Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>
            engine.Execute("INSERT dbo.Items VALUES(5,7),(6,7);",session));
        Assert.Equal(2627,collision.Number);
        Assert.Equal(new object?[]{1,2,3,4},engine.Execute("SELECT Id FROM dbo.Items ORDER BY Id",session).Rows.Select(row=>row[0]));
        Assert.Equal(new object?[]{2,4,6},engine.Execute("SELECT Id FROM dbo.Audit ORDER BY Id",session).Rows.Select(row=>row[0]));
    }

    [Fact,Trait("Category","Integration")]
    public void LegacyRowOperationsRunImportedAfterTriggersInTheSameTransaction(){
        const int count=256;
        const string sql="""
            CREATE TRIGGER dbo.UpdateScores ON dbo.Items AFTER UPDATE AS
            BEGIN
                INSERT dbo.Audit (Id,Score) SELECT Id,Score FROM deleted;
                INSERT dbo.Audit (Id,Score) SELECT Id+1000,Score FROM inserted;
                INSERT dbo.Audit (Id,Score) SELECT 0,1 FROM dbo.Audit WHERE Id=2000;
            END
            """;
        var catalog=InsertProjectionCatalog();
        var schema=Assert.Single(catalog.Schemas);
        var tables=schema.Tables.ToArray();
        tables[0]=tables[0] with{Triggers=[
            Trigger("UpdateScores",sql),
            Trigger("InsertScores","CREATE TRIGGER dbo.InsertScores ON dbo.Items AFTER INSERT AS INSERT dbo.Audit (Id,Score) SELECT 2001,1 FROM dbo.Audit WHERE Id=2000;"),
            Trigger("DeleteScores","CREATE TRIGGER dbo.DeleteScores ON dbo.Items AFTER DELETE AS INSERT dbo.Audit (Id,Score) SELECT 2002,1 FROM dbo.Audit WHERE Id=2000;")
        ]};
        static TriggerCatalog Trigger(string name,string definition)=>new(name,definition,false,false){
            Program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.Parse("dbo","Items",name,false,definition))
        };
        var generated=CSharpDatabaseGenerator.Generate(catalog with{Schemas=[schema with{Tables=tables}]});
        var source=new global::Seamless.Management.SourceSnapshot("1",
            generated.Files.Select(file=>new global::Seamless.Management.SourceFile(file.RelativePath,file.Content)).Append(
                new global::Seamless.Management.SourceFile("UpdateFixture.cs","""
                    namespace StreamingRules;
                    public static class UpdateFixture{
                        public static long Apply(DatabaseContainer db,int count)=>db.dbo.Items.UpdateRange(
                            global::System.Linq.Enumerable.Select(global::System.Linq.Enumerable.Range(1,count),static id=>new Keys.dbo.Items(id)),
                            static row=>new(new(row.Id),row.Score+2));
                        public static long Insert(DatabaseContainer db,int count)=>db.dbo.Items.InsertRange(
                            global::System.Linq.Enumerable.Select(global::System.Linq.Enumerable.Range(3001,count),static id=>new Tables.dbo.Items(new(id),id)));
                        public static long Delete(DatabaseContainer db,int count)=>db.dbo.Items.DeleteRange(
                            global::System.Linq.Enumerable.Select(global::System.Linq.Enumerable.Range(3001,count),static id=>new Keys.dbo.Items(id)));
                    }
                    """)).ToArray(),[]);
        using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(null,isCollectible:true);
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            var dbType=assembly.GetType("StreamingRules.DatabaseContainer",throwOnError:true)!;
            var operations=assembly.GetType("StreamingRules.UpdateFixture",throwOnError:true)!;
            using var database=(DatabaseContainer)Activator.CreateInstance(dbType,[DatabaseContainerOptions.InMemory])!;
            var adapter=new InProcessDatabaseAdapter(database);
            var engine=new SqlExecutionEngine(adapter);
            using var session=new SessionContext(945,adapter.DatabaseName);
            void Execute(string statement){foreach(var row in engine.Execute(statement,session).Rows){}}
            int Read(string statement)=>Assert.IsType<int>(Assert.Single(engine.Execute(statement,session).Rows)[0]);
            long Invoke(string operation,int length)=>Assert.IsType<long>(CompiledFixtureCall.Bind(operations.GetMethod(operation)!,wrapTargetExceptions:false).Invoke(null,[database,length]));
            Execute("INSERT dbo.Items VALUES"+string.Join(",",Enumerable.Range(1,count).Select(id=>$"({id},{id})")));
            Execute("INSERT dbo.Audit VALUES(2000,0)");
            using(var transaction=database.BeginTransaction()){
                Assert.Equal(0L,Invoke("Apply",0));
                Assert.Equal(1,Read("SELECT Score FROM dbo.Audit WHERE Id=0"));
                Execute("DELETE dbo.Audit WHERE Id=0");
                Assert.Equal((long)count,Invoke("Apply",count));
                Assert.Equal(1,Read("SELECT Score FROM dbo.Audit WHERE Id=0"));
                Assert.Equal(Enumerable.Range(1,count),engine.Execute("SELECT Score FROM dbo.Audit WHERE Id>0 AND Id<1000 ORDER BY Id",session).Rows.Select(row=>Assert.IsType<int>(row[0])));
                Assert.Equal(Enumerable.Range(3,count),engine.Execute("SELECT Score FROM dbo.Audit WHERE Id>1000 AND Id<2000 ORDER BY Id",session).Rows.Select(row=>Assert.IsType<int>(row[0])));
                DatabaseAssertions.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>Invoke("Apply",count));
                Assert.Equal(3,Read("SELECT Score FROM dbo.Items WHERE Id=1"));
                Assert.Equal(0L,Invoke("Insert",0));
                Assert.Equal(1,Read("SELECT Score FROM dbo.Audit WHERE Id=2001"));
                Execute("DELETE dbo.Audit WHERE Id=2001");
                Assert.Equal(2L,Invoke("Insert",2));
                Assert.Equal(1,Read("SELECT Score FROM dbo.Audit WHERE Id=2001"));
                Assert.Equal(0L,Invoke("Delete",0));
                Assert.Equal(1,Read("SELECT Score FROM dbo.Audit WHERE Id=2002"));
                Execute("DELETE dbo.Audit WHERE Id=2002");
                Assert.Equal(2L,Invoke("Delete",2));
                Assert.Equal(1,Read("SELECT Score FROM dbo.Audit WHERE Id=2002"));
                Execute("DELETE dbo.Audit WHERE Id=2001 OR Id=2002");
                transaction.Commit();
            }
            Assert.Equal(count+2,Read($"SELECT Score FROM dbo.Items WHERE Id={count}"));
            Assert.Equal(count*2+2,Read("SELECT COUNT(*) FROM dbo.Audit"));
        }finally{context.Unload();}
    }

    [Fact,Trait("Category","Integration")]
    public void ImportedTriggerUpdateSpillsItsPlanAndKeepsRepeatableTransitions(){
        const int rowCount=512;
        var generated=CSharpDatabaseGenerator.Generate(InsertProjectionCatalog());
        var source=new global::Seamless.Management.SourceSnapshot("1",
            generated.Files.Select(file=>new global::Seamless.Management.SourceFile(file.RelativePath,file.Content)).ToArray(),[]);
        using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(null,isCollectible:true);
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            var dbType=assembly.GetType("StreamingRules.DatabaseContainer",throwOnError:true)!;
            var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
            using var database=(DatabaseContainer)Activator.CreateInstance(dbType,
                [DatabaseContainerOptions.InMemory with{TemporaryDirectory=data}])!;
            var adapter=new InProcessDatabaseAdapter(database);
            var engine=new SqlExecutionEngine(adapter);
            using var session=new SessionContext(944,adapter.DatabaseName);
            engine.Execute("INSERT dbo.Audit VALUES"+string.Join(",",Enumerable.Range(1,rowCount).Select(id=>$"({id},{id})")),session);

            var catalog=global::Seamless.Database.Transfer.SeamlessCatalogReader.Read(dbType);
            var declarations=DatabaseTableDeclaration.Read(dbType).ToDictionary(table=>table.Path,StringComparer.Ordinal);
            var budget=database.ExecutionResources.Budget;
            var diskBefore=budget.TemporaryStorageBytes;
            var tables=new SqlServerAfterTriggerTables(database,null,catalog,declarations,"dbo","Items",
                [new object()],[],static _=>null,static ()=>{});
            var update=new SqlServerTriggerProgram.Mutation(new("Audit","dbo",null),["Id"],[new("Score")],
                "SELECT Id,Score+1 FROM dbo.Audit UNION ALL SELECT Id,Score+1 FROM dbo.Audit");
            var operation=global::Microsoft.SqlServer.TransactSql.ScriptDom.TriggerActionType.Insert;
            var plan=new SqlServerTriggerProgram.AfterPlan([operation],[],null,[execution=>
                execution.Apply(update,update.Evaluate(execution.Resources,execution.Prepare(update.Query),execution.Variables,execution.Options))],null);
            long plannedBytes=0;
            var calls=0;
            using(var transaction=database.BeginTransaction()){
                tables.Run(plan,operation,null,static (_,_)=>throw new InvalidOperationException(),static (_,error)=>throw error,change=>{
                    calls++;
                    Assert.Equal(rowCount,change.Inserted.Count);
                    Assert.Equal(rowCount,change.Deleted.Count);
                    Assert.True(budget.TemporaryStorageBytes>plannedBytes);
                    var auditType=assembly.GetType("StreamingRules.Tables.dbo.Audit",throwOnError:true)!;
                    var id=auditType.GetProperty("Id")!;
                    var score=auditType.GetProperty("Score")!;
                    var original=change.Deleted.ToDictionary(row=>(int)id.GetValue(row)!,row=>(int)score.GetValue(row)!);
                    var expected=change.Inserted.Select(row=>(Id:(int)id.GetValue(row)!,Score:(int)score.GetValue(row)!)).ToArray();
                    Assert.All(expected,row=>Assert.Equal(original[row.Id]+1,row.Score));
                    Assert.Equal(expected,change.Inserted.Select(row=>((int)id.GetValue(row)!,(int)score.GetValue(row)!)));
                },new(){MemoryLimitBytes=96<<10},_=>{
                    plannedBytes=budget.TemporaryStorageBytes;
                    Assert.True(plannedBytes>diskBefore);
                });
                transaction.Commit();
            }
            Assert.Equal(1,calls);
            Assert.Equal(diskBefore,budget.TemporaryStorageBytes);
            var result=engine.Execute("SELECT Score FROM dbo.Audit ORDER BY Id",session).Rows;
            Assert.Equal(Enumerable.Range(2,rowCount),result.Select(row=>(int)row[0]!));
        }finally{context.Unload();}
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeTruncateCommitsAndRecoversTheIdentityReset(bool versioned){
        const string sql="""
            CREATE TRIGGER dbo.CaptureNative ON dbo.Orders AFTER INSERT AS
                INSERT dbo.History(OrderId) SELECT inserted.Id FROM inserted;
            """;
        var trigger=new TriggerCatalog("CaptureNative",sql,false,false){
            Program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.Parse("dbo","Orders","CaptureNative",false,sql))
        };
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var orders=new TableCatalog("Orders",[new(0,"Id",integer,false)],new("PK_Orders",[new("Id",false)]),triggers:[trigger]);
        var history=new TableCatalog("History",[new ColumnCatalog(0,"Id",integer,true){IdentitySeed=10,IdentityIncrement=2,InitialIdentityValue=30},
            new(1,"OrderId",integer,false)],new("PK_History",[new("Id",false)]));
        var generated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("NativeReset",[new("dbo",[orders,history])]));
        var source=new global::Seamless.Management.SourceSnapshot("1",generated.Files.Select(file=>
            new global::Seamless.Management.SourceFile(file.RelativePath,file.Content)).ToArray(),[]);
        using var compiled=new global::Seamless.Management.Server.RuntimeCompiler().Compile(source);
        Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        var context=new global::System.Runtime.Loader.AssemblyLoadContext(null,isCollectible:true);
        try{
            using var image=new MemoryStream(compiled.AssemblyBytes);
            var assembly=context.LoadFromStream(image);
            var dbType=assembly.GetType("NativeReset.DatabaseContainer",throwOnError:true)!;
            var orderKey=assembly.GetType("NativeReset.Keys.dbo.Orders",throwOnError:true)!;
            var orderRow=assembly.GetType("NativeReset.Tables.dbo.Orders",throwOnError:true)!;
            var historyRow=assembly.GetType("NativeReset.Tables.dbo.History",throwOnError:true)!;
            var id=historyRow.GetProperty("Id")!;
            var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
            var directory=Path.Combine(data,"native-truncate-identity-"+Guid.NewGuid().ToString("N"));
            var options=DatabaseContainerOptions.OnStorage(directory) with{
                IndexSize=16,PageSize=4096,SegmentSize=65536,MemorySize=65536,ManagedMemoryLimitBytes=128<<20
            };
            if(versioned){options=options with{TransactionHistory=GatewayVersionedTransactions.Options().TransactionHistory};}
            DatabaseContainer Open()=>(DatabaseContainer)Activator.CreateInstance(dbType,[options])!;
            object Order(int value)=>Activator.CreateInstance(orderRow,[Activator.CreateInstance(orderKey,[value])])!;
            int[] Keys(object table)=>((global::System.Collections.IEnumerable)table).Cast<object>().Select(row=>(int)id.GetValue(row)!).Order().ToArray();
            async Task<int[]> ReadKeys(DatabaseContainer database){
                dynamic db=database;
                await using var scope=await database.BeginTransactionScopeAsync();
                return Keys((object)database.GetTransactionCollection(scope,db.dbo.History));
            }

            // Keep the data layout and omit only the IDENTITY metadata that registers the reset store.
            var oldHistory=new TableCatalog("History",[new(0,"Id",integer,false),new(1,"OrderId",integer,false)],new("PK_History",[new("Id",false)]));
            var oldGenerated=CSharpDatabaseGenerator.Generate(new DatabaseCatalog("NativeReset",[new("dbo",[orders,oldHistory])]));
            var oldSource=new global::Seamless.Management.SourceSnapshot("1",oldGenerated.Files.Select(file=>
                new global::Seamless.Management.SourceFile(file.RelativePath,file.Content)).ToArray(),[]);
            // Both versions must keep the assembly name embedded in the WAL's row codec contract.
            var oldCompilation=new global::Seamless.Management.Server.RuntimeCompiler().CompileSchemaForEditing(oldSource).WithAssemblyName(assembly.GetName().Name);
            using var oldImage=new MemoryStream();
            var emitted=oldCompilation.Emit(oldImage);
            Assert.True(emitted.Success,string.Join(Environment.NewLine,emitted.Diagnostics));
            oldImage.Position=0;
            var oldContext=new global::System.Runtime.Loader.AssemblyLoadContext(null,isCollectible:true);
            try{
                var oldAssembly=oldContext.LoadFromStream(oldImage);
                var oldType=oldAssembly.GetType("NativeReset.DatabaseContainer",throwOnError:true)!;
                var oldKey=oldAssembly.GetType("NativeReset.Keys.dbo.History",throwOnError:true)!;
                var oldRow=oldAssembly.GetType("NativeReset.Tables.dbo.History",throwOnError:true)!;
                using var oldDatabase=(DatabaseContainer)Activator.CreateInstance(oldType,[options])!;
                dynamic old=oldDatabase;
                old.dbo.History.Insert((dynamic)Activator.CreateInstance(oldRow,[Activator.CreateInstance(oldKey,[40]),0])!);
                await oldDatabase.CheckpointTransactionsAsync();
                oldDatabase.DiscardOnDispose=true;
            }finally{oldContext.Unload();}
            using(var database=Open()){
                dynamic db=database;
                Assert.Equal(new[]{40},await ReadKeys(database));
                db.dbo.Orders.Insert((dynamic)Order(1));
                Assert.Equal(new[]{40,42},await ReadKeys(database));
                if(!versioned){
                    using(var legacy=database.BeginTransaction()){
                        db.dbo.History.Truncate();
                        Assert.Empty(Keys((object)db.dbo.History));
                        legacy.Rollback();
                    }
                    Assert.Equal(new[]{40,42},await ReadKeys(database));
                }
                await using(var scope=await database.BeginTransactionScopeAsync()){
                    dynamic target=database.GetTransactionCollection(scope,db.dbo.History);
                    dynamic input=database.GetTransactionCollection(scope,db.dbo.Orders);
                    scope.CreateSavepoint("before-reset");
                    target.Truncate();
                    input.Insert((dynamic)Order(2));
                    Assert.Equal(new[]{10},Keys((object)target));
                    scope.RollbackToSavepoint("before-reset");
                    Assert.Equal(new[]{40,42},Keys((object)target));
                    input.Insert((dynamic)Order(3));
                    Assert.Equal(new[]{40,42,44},Keys((object)target));
                    await scope.CommitAsync();
                }
                if(versioned){db.dbo.History.Truncate();}
                else{
                    using var legacy=database.BeginTransaction();
                    db.dbo.History.Truncate();
                    legacy.Commit();
                }
                database.DiscardOnDispose=true;
            }
            using(var database=Open()){
                dynamic db=database;
                Assert.Empty(await ReadKeys(database));
                db.dbo.Orders.Insert((dynamic)Order(4));
                Assert.Equal(new[]{10},await ReadKeys(database));
                await using(var scope=await database.BeginTransactionScopeAsync()){
                    dynamic input=database.GetTransactionCollection(scope,db.dbo.Orders);
                    dynamic target=database.GetTransactionCollection(scope,db.dbo.History);
                    input.Insert((dynamic)Order(5));
                    Assert.Equal(new[]{10,12},Keys((object)target));
                }
                db.dbo.Orders.Insert((dynamic)Order(6));
                Assert.Equal(new[]{10,14},await ReadKeys(database));
                await using(var scope=await database.BeginTransactionScopeAsync()){
                    dynamic target=database.GetTransactionCollection(scope,db.dbo.History);
                    dynamic input=database.GetTransactionCollection(scope,db.dbo.Orders);
                    target.Truncate();
                    input.Insert((dynamic)Order(7));
                    input.Insert((dynamic)Order(8));
                    Assert.Equal(new[]{10,12},Keys((object)target));
                    await scope.CommitAsync();
                }
                database.DiscardOnDispose=true;
            }
            using(var database=Open()){
                dynamic db=database;
                Assert.Equal(new[]{10,12},await ReadKeys(database));
                db.dbo.Orders.Insert((dynamic)Order(9));
                Assert.Equal(new[]{10,12,14},await ReadKeys(database));

                using var concurrentDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var writerChanged=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var readerRequested=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var reader=Task.Run(async()=>{
                    await writerChanged.Task.WaitAsync(concurrentDeadline.Token);
                    var pending=db.BeginReadOnlyTransactionAsync(concurrentDeadline.Token);
                    readerRequested.SetResult();
                    var scope=await pending;
                    try{return Keys((object)scope.dbo.History);}
                    finally{await scope.DisposeAsync();}
                },concurrentDeadline.Token);
                await using(var writer=await database.BeginTransactionScopeAsync(concurrentDeadline.Token)){
                    dynamic target=database.GetTransactionCollection(writer,db.dbo.History);
                    dynamic input=database.GetTransactionCollection(writer,db.dbo.Orders);
                    target.Truncate();
                    input.Insert((dynamic)Order(10));
                    Assert.Equal(new[]{10},Keys((object)target));
                    writerChanged.SetResult();
                    await readerRequested.Task.WaitAsync(concurrentDeadline.Token);
                    if(versioned){Assert.Equal(new[]{10,12,14},await reader);}
                    else{Assert.False(reader.IsCompleted);}
                }
                var observed=await reader;
                Assert.Equal(new[]{10,12,14},observed);
                db.dbo.Orders.Insert((dynamic)Order(11));
                Assert.Equal(new[]{10,12,14,16},await ReadKeys(database));
            }
            using(var database=Open()){
                Assert.Equal(new[]{10,12,14,16},await ReadKeys(database));
            }
        }finally{context.Unload();}
    }

    private static DatabaseCatalog InsertProjectionCatalog(){
        const string sql="""
            CREATE TRIGGER dbo.CopyScores ON dbo.Items AFTER INSERT AS
                INSERT dbo.Audit (Id,Score) SELECT inserted.Id,inserted.Score FROM inserted WHERE inserted.Score<>4;
            """;
        var trigger=new TriggerCatalog("CopyScores",sql,false,false){
            Program=Assert.IsType<SqlServerTriggerProgram>(SqlServerTriggerProgram.Parse("dbo","Items","CopyScores",false,sql))
        };
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var score=new ColumnCatalog(1,"Score",new(DatabaseTypeKind.Int32,true,SqlTypeName:"int"),false);
        return new DatabaseCatalog("StreamingRules",[
            new("dbo",[new TableCatalog("Items",[id,score],new("PK_Items",[new("Id",false)]),triggers:[trigger]),
                new TableCatalog("Audit",[id,score],new("PK_Audit",[new("Id",false)]))])
        ],"SQL_Latin1_General_CP1_CI_AS");
    }

    [Fact,Trait("Category","Integration")]
    public async Task ImportedInsteadOfDeleteReturnsNoticeAndRollsBackTransaction(){
        const string notice="Vendors cannot be deleted. They can only be marked as not active.";
        const string sql="""
            CREATE TRIGGER dbo.KeepRows ON dbo.Vendor INSTEAD OF DELETE NOT FOR REPLICATION AS
            BEGIN
                DECLARE @Count int;
                SET @Count=@@ROWCOUNT;
                IF @Count=0 RETURN;
                SET NOCOUNT ON;
                BEGIN TRY
                    DECLARE @DeleteCount int;
                    SELECT @DeleteCount=COUNT(*) FROM deleted;
                    IF @DeleteCount>0
                    BEGIN
                        RAISERROR (N'Vendors cannot be deleted. They can only be marked as not active.',10,1);
                        IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END
                    END
                END TRY
                BEGIN CATCH
                    EXEC dbo.ReportError;
                    IF @@TRANCOUNT>0 BEGIN ROLLBACK TRANSACTION; END
                    EXEC dbo.StoreError;
                END CATCH
            END;
            """;
        var program=SqlServerTriggerProgram.Parse("dbo","Vendor","KeepRows",true,sql);
        Assert.NotNull(program);
        var trigger=new TriggerCatalog("KeepRows",sql,true,false){Program=program};
        var table=new TableCatalog("Vendor",[new(0,"Id",new(DatabaseTypeKind.Int32,false),false)],
            new("PK_Vendor",[new("Id",false)]),triggers:[trigger]);
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var root=Path.Combine(data,"instead-of-delete-"+Guid.NewGuid().ToString("N"));
        var options=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(root,compiler,options,[new("a",[new("dbo",[table])])]);
        using var server=new TdsServer(0,host.Databases.Resolve("a").Adapter,new SqlExecutionEngine(host.Databases));
        server.Start();
        var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+server.Port,InitialCatalog="a",UserID="sa",Password="local-test",
            Encrypt=false,TrustServerCertificate=true,Pooling=false,ConnectTimeout=10};
        using var connection=new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        using var command=connection.CreateCommand();
        var messages=new List<SqlError>();
        connection.InfoMessage+=(_,args)=>messages.AddRange(args.Errors.Cast<SqlError>());
        command.CommandText="INSERT dbo.Vendor VALUES(1); BEGIN TRANSACTION; INSERT dbo.Vendor VALUES(2); DELETE dbo.Vendor WHERE Id=0; COMMIT TRANSACTION;";
        await command.ExecuteNonQueryAsync();
        Assert.Empty(messages);

        command.CommandText="BEGIN TRANSACTION; INSERT dbo.Vendor VALUES(3);";
        await command.ExecuteNonQueryAsync();
        command.CommandText="DELETE dbo.Vendor WHERE Id IN(1,2);";
        connection.FireInfoMessageEventOnUserErrors=true;
        try{await command.ExecuteNonQueryAsync();}
        catch(SqlException error){messages.AddRange(error.Errors.Cast<SqlError>());}
        finally{connection.FireInfoMessageEventOnUserErrors=false;}
        Assert.Equal(notice,Assert.Single(messages,error=>error.Class<=10).Message);
        Assert.Single(messages,error=>error.Number==3609);
        command.CommandText="SELECT Id FROM dbo.Vendor ORDER BY Id;";
        await using var reader=await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1,reader.GetInt32(0));
        Assert.True(await reader.ReadAsync());
        Assert.Equal(2,reader.GetInt32(0));
        Assert.False(await reader.ReadAsync());
    }

    [SqlServerPrintFact,Trait("Category","Integration")]
    public Task ImportedAdventureWorksSalesDetailFiresTheHeaderTrigger()=>VerifyImportedAdventureWorksSalesTriggers(versioned:true);

    [SqlServerPrintFact,Trait("Category","Integration")]
    public Task ImportedAdventureWorksSalesDetailFiresTheHeaderTriggerInLegacyStorage()=>VerifyImportedAdventureWorksSalesTriggers(versioned:false);

    private static async Task VerifyImportedAdventureWorksSalesTriggers(bool versioned){
        const string survey="http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/IndividualSurvey";
        var settings=SqlServerPrintFactAttribute.SourceConnection();
        settings.InitialCatalog="AdventureWorks2016";
        settings.ApplicationIntent=ApplicationIntent.ReadOnly;
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var dbo=original.Schemas.Single(static schema=>schema.Name=="dbo");
        TableCatalog Select(string owner,string name,string[]? columns,bool useTrigger=false){
            var table=original.Schemas.Single(s=>s.Name==owner).Tables.Single(t=>t.Name==name);
            return new(table.Name,columns is null?table.Columns:table.Columns.Where(c=>columns.Contains(c.Name)).ToArray(),table.PrimaryKey,triggers:useTrigger?table.Triggers:[]);
        }
        const string quantityCheck="[Quantity]<50";
        var historyTable=Select("Production","TransactionHistory",null) with{
            CheckConstraints=[new("CK_TriggerHistory_Quantity",quantityCheck,false){Expression=SqlServerConstraintExpression.Parse(quantityCheck,check:true)}]
        };
        var fixture=new DatabaseCatalog("a",[
            new("Sales",[
                Select("Sales","SalesOrderHeader",["SalesOrderID","RevisionNumber","OrderDate","Status","SubTotal","SalesPersonID","TerritoryID","CustomerID"],true),
                Select("Sales","SalesOrderDetail",["SalesOrderID","SalesOrderDetailID","OrderQty","ProductID","UnitPrice","UnitPriceDiscount","LineTotal"],true),
                Select("Sales","Customer",["CustomerID","PersonID"]),
                Select("Sales","SalesPerson",["BusinessEntityID","SalesYTD"]),
                Select("Sales","SalesTerritory",["TerritoryID","SalesYTD"])]),
            new("Person",[Select("Person","Person",["BusinessEntityID","Demographics"])]),
            new("Production",[historyTable]),
            new("dbo",[Select("dbo","ErrorLog",null)],routines:dbo.Routines.Where(static routine=>routine.Name is
                "ufnGetAccountingStartDate" or "ufnGetAccountingEndDate" or "uspPrintError" or "uspLogError").ToArray())
        ],original.DefaultCollation){XmlSchemaCollections=[original.XmlSchemaCollections.Single(c=>c.Schema=="Person"&&c.Name=="IndividualSurveySchemaCollection")]};
        DateTime start;
        using(var connection=new SqlConnection(settings.ConnectionString)){
            await connection.OpenAsync();
            using var command=new SqlCommand("SELECT dbo.ufnGetAccountingStartDate();",connection);
            start=(DateTime)(await command.ExecuteScalarAsync())!;
        }
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=192<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(data,"adventureworks-detail-"+Guid.NewGuid().ToString("N")),GeneratedAssemblyBuilderTests.Compiler(data,cache),options,[fixture]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(946,"a");
        object?[][] Execute(string sql)=>engine.ExecuteBatch(sql,session).SelectMany(static result=>result.Rows).ToArray();
        decimal Value(string sql)=>Convert.ToDecimal(Assert.Single(Execute(sql))[0]);
        decimal Purchase(){
            var row=Assert.Single(Execute("SELECT Demographics FROM Person.Person WHERE BusinessEntityID=3"));
            var xml=Convert.ToString(row[0])!;
            var doc=global::System.Xml.Linq.XDocument.Parse(xml);
            return decimal.Parse(doc.Root!.Element(global::System.Xml.Linq.XName.Get("TotalPurchaseYTD",survey))!.Value,global::System.Globalization.CultureInfo.InvariantCulture);
        }
        void Totals(decimal subtotal,int revision,decimal ytd){
            var result=Assert.Single(Execute("SELECT SubTotal,RevisionNumber FROM Sales.SalesOrderHeader WHERE SalesOrderID=1"));
            Assert.Equal(subtotal,Convert.ToDecimal(result[0]));
            Assert.Equal(revision,Convert.ToInt32(result[1]));
            Assert.Equal(ytd,Value("SELECT SalesYTD FROM Sales.SalesPerson WHERE BusinessEntityID=1"));
            Assert.Equal(ytd,Value("SELECT SalesYTD FROM Sales.SalesTerritory WHERE TerritoryID=1"));
        }
        var date=start.ToString("yyyy-MM-ddTHH:mm:ss",global::System.Globalization.CultureInfo.InvariantCulture);
        Execute($"INSERT Person.Person(BusinessEntityID,Demographics) VALUES(3,N'<IndividualSurvey xmlns=\"{survey}\"><TotalPurchaseYTD>12.34</TotalPurchaseYTD></IndividualSurvey>');");
        Execute("SET IDENTITY_INSERT Sales.Customer ON; INSERT Sales.Customer(CustomerID,PersonID) VALUES(1,3),(2,NULL); SET IDENTITY_INSERT Sales.Customer OFF;");
        Execute("INSERT Sales.SalesPerson(BusinessEntityID,SalesYTD) VALUES(1,0);");
        Execute("SET IDENTITY_INSERT Sales.SalesTerritory ON; INSERT Sales.SalesTerritory(TerritoryID,SalesYTD) VALUES(1,0); SET IDENTITY_INSERT Sales.SalesTerritory OFF;");
        Execute("SET IDENTITY_INSERT Sales.SalesOrderHeader ON;");
        Execute($"INSERT Sales.SalesOrderHeader(SalesOrderID,CustomerID,RevisionNumber,OrderDate,Status,SubTotal,SalesPersonID,TerritoryID) VALUES(1,1,0,'{date}',5,0,1,1),(2,2,0,'{date}',1,0,NULL,NULL);");
        Execute("SET IDENTITY_INSERT Sales.SalesOrderHeader OFF;");
        Execute("INSERT Sales.SalesOrderDetail(SalesOrderID,ProductID,OrderQty,UnitPrice,UnitPriceDiscount) VALUES(1,101,2,10,0),(2,102,3,5,0);");
        Assert.Equal(32.34m,Purchase());
        Totals(20,1,20);
        Execute("UPDATE Sales.SalesOrderDetail SET UnitPrice=15 WHERE SalesOrderID=1;");
        Assert.Equal(42.34m,Purchase());
        Totals(30,2,30);
        Execute("DELETE Sales.SalesOrderDetail WHERE SalesOrderID=1;");
        Assert.Equal(12.34m,Purchase());
        Totals(30,2,30);
        Execute("INSERT Sales.SalesOrderDetail(SalesOrderID,ProductID,OrderQty,UnitPrice,UnitPriceDiscount) VALUES(1,103,1,5,0),(1,104,1,7,0);");
        var purchase=Purchase();
        Assert.Contains(purchase,new decimal[]{17.34m,19.34m});
        Totals(12,3,12);
        Execute("DELETE Sales.SalesOrderDetail WHERE SalesOrderID=1;");
        Assert.Contains(Purchase(),new[]{purchase-5,purchase-7});
        Totals(12,3,12);
        Execute("UPDATE Sales.SalesOrderDetail SET UnitPrice=999 WHERE SalesOrderID=0;");
        Totals(12,3,12);
        var history=Execute("SELECT ProductID,Quantity,ActualCost,TransactionID,TransactionDate,ModifiedDate FROM Production.TransactionHistory WHERE TransactionType='S' ORDER BY ProductID,ActualCost");
        Assert.Equal(new[]{101,101,102,103,104},history.Select(r=>Convert.ToInt32(r[0])));
        Assert.Equal(new[]{2,2,3,1,1},history.Select(r=>Convert.ToInt32(r[1])));
        Assert.Equal(new decimal[]{10,15,5,5,7},history.Select(r=>Convert.ToDecimal(r[2])));
        Assert.Equal(5,history.Select(r=>r[3]).Distinct().Count());
        Assert.All(history,static row=>Assert.Equal(Assert.IsType<DateTime>(row[4]),Assert.IsType<DateTime>(row[5])));
        Assert.Equal(history[0][4],history[2][4]);
        Assert.Equal(history[3][4],history[4][4]);

        using var tds=new TdsServer(0,host.Databases.Resolve("a").Adapter,new SqlExecutionEngine(host.Databases));
        tds.Start();
        var connectionOptions=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+tds.Port,InitialCatalog="a",UserID="sa",Password="local-test",
            Encrypt=false,TrustServerCertificate=true,Pooling=false,ConnectTimeout=10};
        await using var client=new SqlConnection(connectionOptions.ConnectionString);
        await client.OpenAsync();
        var notices=new List<SqlError>();
        client.InfoMessage+=(_,args)=>notices.AddRange(args.Errors.Cast<SqlError>());
        await using var tdsCommand=client.CreateCommand();
        tdsCommand.CommandText="BEGIN TRANSACTION; UPDATE Sales.SalesOrderHeader SET Status=1 WHERE SalesOrderID=1;";
        await tdsCommand.ExecuteNonQueryAsync();
        tdsCommand.CommandText="INSERT Sales.SalesOrderDetail(SalesOrderID,ProductID,OrderQty,UnitPrice,UnitPriceDiscount) VALUES(1,105,50,1,0);";
        client.FireInfoMessageEventOnUserErrors=true;
        try{await tdsCommand.ExecuteNonQueryAsync();}
        catch(SqlException failure){notices.AddRange(failure.Errors.Cast<SqlError>());}
        finally{client.FireInfoMessageEventOnUserErrors=false;}
        var rollbackIndex=notices.FindIndex(static item=>item.Number==3609);
        var notificationIndex=notices.FindIndex(static item=>item.Class<=10&&item.Message.Contains("CK_TriggerHistory_Quantity",StringComparison.Ordinal));
        Assert.True(notificationIndex>=0&&rollbackIndex>notificationIndex);
        tdsCommand.CommandText="SELECT @@TRANCOUNT";
        Assert.Equal(0,Convert.ToInt32(await tdsCommand.ExecuteScalarAsync()));
        Assert.Equal(5m,Value("SELECT Status FROM Sales.SalesOrderHeader WHERE SalesOrderID=1"));
        Assert.Empty(Execute("SELECT ProductID FROM Sales.SalesOrderDetail WHERE ProductID=105"));
        Assert.Equal(5m,Value("SELECT COUNT(*) FROM Production.TransactionHistory"));
        var errorLog=Assert.Single(Execute("SELECT UserName,ErrorNumber,ErrorProcedure,ErrorLine,ErrorMessage,ErrorSeverity,ErrorState FROM dbo.ErrorLog"));
        Assert.Equal("dbo",errorLog[0]);
        Assert.Equal(547,errorLog[1]);
        Assert.Equal("Sales.iduSalesOrderDetail",errorLog[2]);
        Assert.True(Convert.ToInt32(errorLog[3])>0);
        Assert.Contains("CK_TriggerHistory_Quantity",Assert.IsType<string>(errorLog[4]));
        Assert.Equal(16,errorLog[5]);
        Assert.Equal(0,errorLog[6]);
    }

    [SqlServerPrintFact,Trait("Category","Integration")]
    public async Task NorthwindConstraintScriptPreservesExistingRowValidationState(){
        var source=SqlServerPrintFactAttribute.SourceConnection();
        source.InitialCatalog="Northwind";
        var catalog=await new SqlServerCatalogReader(source.ConnectionString,false).ReadAsync();
        var script=SqlServerSchemaScript.Create(catalog);
        var foreignKeys=script.Constraints.Where(static statement=>statement.Contains(" FOREIGN KEY ",StringComparison.Ordinal)).ToArray();
        var checks=script.Constraints.Where(static statement=>statement.Contains(" CHECK (",StringComparison.Ordinal)).ToArray();
        Assert.Equal(13,foreignKeys.Length);
        Assert.Equal(8,checks.Length);
        Assert.Equal(8,foreignKeys.Count(static statement=>statement.Contains(" WITH NOCHECK ADD ",StringComparison.Ordinal)));
        Assert.All(checks,static statement=>Assert.Contains(" WITH NOCHECK ADD ",statement,StringComparison.Ordinal));
        Assert.DoesNotContain(script.Constraints,static statement=>statement.Contains(" NOCHECK CONSTRAINT ",StringComparison.Ordinal));
    }
    [SqlServerPrintFact,Trait("Category","Integration")]
    public async Task ImportedConstraintNamesAndInlineOwnersMatchSqlServer(){
        var source=SqlServerPrintFactAttribute.SourceConnection();using var connection=new SqlConnection(source.ConnectionString);await connection.OpenAsync();var name="GatewayCatalog_"+Guid.NewGuid().ToString("N");using var command=connection.CreateCommand();
        try{
            command.CommandText="CREATE TABLE dbo.["+name+"](Id int PRIMARY KEY,V int UNIQUE,N int CHECK(N>0) DEFAULT 4,Parent int NULL REFERENCES dbo.["+name+"](Id))";await command.ExecuteNonQueryAsync();
            var catalog=await new SqlServerCatalogReader(source.ConnectionString,false).ReadAsync();var table=catalog.Schemas.Single(schema=>schema.Name=="dbo").Tables.Single(table=>table.Name==name);
            Assert.True(table.PrimaryKey!.IsSystemNamed);Assert.True(Assert.Single(table.UniqueKeys).IsSystemNamed);var foreign=Assert.Single(table.ForeignKeys);Assert.True(foreign.IsSystemNamed);Assert.Equal(table.PrimaryKey.Name,foreign.ReferencedIndexName);var check=Assert.Single(table.CheckConstraints);Assert.True(check.IsSystemNamed);Assert.Equal("N",check.ParentColumn);Assert.True(table.Columns.Single(column=>column.Name=="N").IsDefaultSystemNamed);
        }finally{command.CommandText="DROP TABLE IF EXISTS dbo.["+name+"]";await command.ExecuteNonQueryAsync();}
    }
    [SqlServerPrintFact,Trait("Category","Integration")]
    public async Task StoredBoundaryValuesNullsAndWireMetadataMatchSqlServer(){
        TypeCase[] cases=[
            new("bit","0","1"),new("tinyint","0","255"),new("smallint","-32768","32767"),new("int","-2147483648","2147483647"),new("bigint","-9223372036854775808","9223372036854775807"),
            new("decimal(28,0)","-9999999999999999999999999999","9999999999999999999999999999"),new("numeric(28,12)","-9999999999999999.999999999999","9999999999999999.999999999999"),
            new("money","-922337203685477.5808","922337203685477.5807"),new("smallmoney","-214748.3648","214748.3647"),
            new("real","CAST('-3.4028234663852886E+38' AS real)","CAST('3.4028234663852886E+38' AS real)"),new("float","CAST('-1.7976931348623157E+308' AS float)","CAST('1.7976931348623157E+308' AS float)"),
            new("char(8) COLLATE Latin1_General_100_CI_AS","'a'","'12345678'"),new("varchar(8) COLLATE Latin1_General_100_CI_AS","''","N'éééééééé'"),new("varchar(8) COLLATE Japanese_CI_AS","''","N'日本日本'"),
            new("nchar(4) COLLATE Japanese_CI_AS","N'a'","N'日本語文'"),new("nvarchar(4) COLLATE Japanese_CI_AS","N''","N'日本語文'"),new("varchar(max)","''","'variable'"),new("nvarchar(max)","N''","N'日本語'"),new("text","''","'legacy'"),new("ntext","N''","N'日本語'"),
            new("binary(4)","0x00","0xFFFFFFFF"),new("varbinary(4)","0x","0xFFFFFFFF"),new("varbinary(max)","0x","0x01020304"),new("image","0x","0x01020304"),
            new("uniqueidentifier","'00000000-0000-0000-0000-000000000000'","'ffffffff-ffff-ffff-ffff-ffffffffffff'"),new("xml","N'<a />'","N'<root xml:space=\"preserve\"> </root><b><![CDATA[x<y]]></b>'"),
            new("date","'0001-01-01'","'9999-12-31'"),new("time(7)","'00:00:00.0000000'","'23:59:59.9999999'"),new("time(0)","'00:00:00.0000000'","CAST('23:59:59.9999999' AS time(0))"),
            new("datetime","'1753-01-01T00:00:00.000'","'9999-12-31T23:59:59.997'"),new("smalldatetime","'1900-01-01T00:00:00'","'2079-06-06T23:59:00'"),new("datetime2(7)","'0001-01-01T00:00:00.0000000'","'9999-12-31T23:59:59.9999999'"),new("datetime2(0)","'0001-01-01T00:00:00'","'9999-12-31T23:59:59'"),new("datetimeoffset(7)","'0001-01-01T00:00:00.0000000+00:00'","'9999-12-31T23:59:59.9999999+00:00'")];
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);var options=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(data,"sql-type-comparison-"+Guid.NewGuid().ToString("N")),compiler,options,[new("a",[new SchemaCatalog("dbo",[])],"Japanese_CI_AS")]);
        using var server=new TdsServer(0,host.Databases.Resolve("a").Adapter,new SqlExecutionEngine(host.Databases));server.Start();
        var target=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+server.Port,InitialCatalog="a",UserID="sa",Password="local-test",Encrypt=false,TrustServerCertificate=true,Pooling=false,ConnectTimeout=10};
        var source=SqlServerPrintFactAttribute.SourceConnection();
        using var expectedConnection=new SqlConnection(source.ConnectionString);using var actualConnection=new SqlConnection(target.ConnectionString);await expectedConnection.OpenAsync();await actualConnection.OpenAsync();
        static async Task Execute(SqlConnection connection,string sql){using var command=connection.CreateCommand();command.CommandText=sql;command.CommandTimeout=120;await command.ExecuteNonQueryAsync();}
        var columns="Id int NOT NULL PRIMARY KEY,"+string.Join(',',cases.Select((item,index)=>"C"+index+" "+item.Type+" NULL"));
        var rows="(0,"+string.Join(',',cases.Select(static item=>item.Minimum))+"),(1,"+string.Join(',',cases.Select(static item=>item.Maximum))+"),(2,"+string.Join(',',cases.Select(static _=>"NULL"))+")";
        await Execute(expectedConnection,"CREATE TABLE #GatewayTypeComparison("+columns+"); INSERT #GatewayTypeComparison VALUES"+rows);
        await Execute(actualConnection,"CREATE TABLE dbo.TypeComparison("+columns+"); INSERT dbo.TypeComparison VALUES"+rows);
        async Task Verify(){
            using var expectedCommand=expectedConnection.CreateCommand();using var actualCommand=actualConnection.CreateCommand();expectedCommand.CommandText="SELECT * FROM #GatewayTypeComparison ORDER BY Id";actualCommand.CommandText="SELECT * FROM dbo.TypeComparison ORDER BY Id";
            using var expected=await expectedCommand.ExecuteReaderAsync();using var actual=await actualCommand.ExecuteReaderAsync();var expectedColumns=expected.GetColumnSchema();var actualColumns=actual.GetColumnSchema();Assert.Equal(expected.FieldCount,actual.FieldCount);
            for(var index=0;index<expected.FieldCount;index++){var left=expectedColumns[index];var right=actualColumns[index];Assert.Equal((left.ColumnName,left.DataTypeName,left.ColumnSize,left.NumericPrecision,left.NumericScale,left.AllowDBNull),(right.ColumnName,right.DataTypeName,right.ColumnSize,right.NumericPrecision,right.NumericScale,right.AllowDBNull));}
            var count=0;while(await expected.ReadAsync()){Assert.True(await actual.ReadAsync());for(var index=0;index<expected.FieldCount;index++){var left=expected.GetValue(index);var right=actual.GetValue(index);if(left is byte[] bytes){Assert.Equal(bytes,Assert.IsType<byte[]>(right));}else{Assert.Equal(left,right);}}count++;}Assert.Equal(3,count);Assert.False(await actual.ReadAsync());
        }
        await Verify();await Execute(actualConnection,"ALTER TABLE dbo.TypeComparison ADD Generation int NULL");await Execute(actualConnection,"ALTER TABLE dbo.TypeComparison DROP COLUMN Generation");await Verify();
        await Execute(expectedConnection,"UPDATE #GatewayTypeComparison SET C15=N'case' WHERE C11='A'");await Execute(actualConnection,"UPDATE dbo.TypeComparison SET C15=N'case' WHERE C11='A'");await Verify();
    }
}
