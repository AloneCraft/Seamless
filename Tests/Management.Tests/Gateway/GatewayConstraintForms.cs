using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Gateway.Tests;

public sealed class GatewayConstraintForms{
    [Fact,Trait("Category","Integration")]
    public async Task CompositeForeignKeySkipsPartialNullsAndUsesTheColumnCollation(){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(data,"composite-fk-"+Guid.NewGuid().ToString("N")),compiler,
            new(){IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20},[new("a",[new SchemaCatalog("dbo",[])],"Japanese_CI_AS")]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(974,"a");
        void Execute(string sql){foreach(var result in engine.ExecuteBatch(sql,session)){foreach(var row in result.Rows){}}}
        void Reject(string sql)=>Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Execute(sql)).Number);

        Execute("CREATE TABLE dbo.Parent(Id int PRIMARY KEY,K nvarchar(10) NULL,N int NULL,CONSTRAINT UQ_Parent UNIQUE(K,N)); "
            +"CREATE TABLE dbo.Child(Id int PRIMARY KEY,K nvarchar(10) NULL,N int NULL,CONSTRAINT FK_Child FOREIGN KEY(K,N) REFERENCES dbo.Parent(K,N)); "
            +"INSERT dbo.Child VALUES(1,NULL,99),(2,N'Missing',NULL);");
        Reject("INSERT dbo.Child VALUES(3,N'a',1)");
        Execute("INSERT dbo.Parent VALUES(1,N'a',1),(2,N'A',2),(3,NULL,4); INSERT dbo.Child VALUES(3,N'A ',1),(4,N'a',2),(5,N'A',1);");
        Reject("INSERT dbo.Child VALUES(6,N'a',4)");
        Reject("INSERT dbo.Child VALUES(7,N'z',1)");
        Reject("DELETE dbo.Parent WHERE Id=1");
        Assert.Equal(5,engine.Execute("SELECT Id FROM dbo.Child",session).Rows.Count());
    }

    [Fact,Trait("Category","Integration")]
    public async Task UntrustedForeignKeyChecksBothSidesAtStatementEnd(){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(data,"untrusted-fk-"+Guid.NewGuid().ToString("N")),compiler,
            new(){IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20},[new("a",[new SchemaCatalog("dbo",[])],"Japanese_CI_AS")]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(973,"a");
        void Execute(string sql){foreach(var result in engine.ExecuteBatch(sql,session)){foreach(var row in result.Rows){}}}
        void Reject(string sql)=>Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Execute(sql)).Number);
        object?[] State()=>Assert.Single(engine.Execute("SELECT is_disabled,is_not_trusted FROM sys.foreign_keys",session).Rows);

        Execute("CREATE TABLE dbo.Tree(Id int PRIMARY KEY, Pid int NULL, Note int NULL); INSERT dbo.Tree VALUES(1,99,NULL),(2,NULL,NULL),(3,2,NULL)");
        Execute("ALTER TABLE dbo.Tree WITH NOCHECK ADD CONSTRAINT FK_Tree FOREIGN KEY(Pid) REFERENCES dbo.Tree(Id); ALTER TABLE dbo.Tree CHECK CONSTRAINT FK_Tree");
        Assert.Equal(new object?[]{false,true},State());
        Execute("UPDATE dbo.Tree SET Note=7 WHERE Id=1; UPDATE dbo.Tree SET Id=Id WHERE Id=2; INSERT dbo.Tree VALUES(4,5,NULL),(5,NULL,NULL)");
        Reject("UPDATE dbo.Tree SET Pid=Pid WHERE Id=1");
        Reject("INSERT dbo.Tree VALUES(6,98,NULL),(7,NULL,NULL)");
        Reject("DELETE dbo.Tree WHERE Id=2");
        Assert.Empty(engine.Execute("SELECT Id FROM dbo.Tree WHERE Id>=6",session).Rows);
        Reject("ALTER TABLE dbo.Tree WITH CHECK CHECK CONSTRAINT FK_Tree");
        Assert.Equal(new object?[]{false,true},State());
        Execute("ALTER TABLE dbo.Tree NOCHECK CONSTRAINT FK_Tree; INSERT dbo.Tree VALUES(6,98,NULL)");
        Assert.Equal(new object?[]{true,true},State());
        Execute("ALTER TABLE dbo.Tree CHECK CONSTRAINT FK_Tree; UPDATE dbo.Tree SET Pid=NULL WHERE Id IN(1,6); ALTER TABLE dbo.Tree WITH CHECK CHECK CONSTRAINT FK_Tree");
        Assert.Equal(new object?[]{false,false},State());
        Reject("UPDATE dbo.Tree SET Pid=99 WHERE Id=1");
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UntrustedCheckValidatesWritesAndCanBeRevalidated(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var root=Path.Combine(data,"untrusted-check-"+Guid.NewGuid().ToString("N"));
        var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=global::Seamless.Transactions.TransactionConcurrencyMode.Exclusive};}
        else{options=options with{TransactionHistory=options.TransactionHistory! with{MaxRetainedMemoryBytes=16<<20,MaxRetainedStorageBytes=64<<20,MaxMetadataBytes=8<<20}};}
        using var host=await GatewayDatabaseHost.OpenAsync(root,compiler,options,[new("a",[new SchemaCatalog("dbo",[])],"Japanese_CI_AS")]);
        var engine=new SqlExecutionEngine(host.Databases);
        using var session=new SessionContext(972,"a");
        void Execute(string sql){foreach(var result in engine.ExecuteBatch(sql,session)){foreach(var row in result.Rows){}}}
        void Reject(string sql)=>Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Execute(sql)).Number);
        bool IsNotTrusted()=>Assert.IsType<bool>(Assert.Single(engine.Execute("SELECT is_not_trusted FROM sys.check_constraints",session).Rows)[0]);
        void Publish(string sql){
            Execute(sql);
            // この試験は制約を検査する。次の文は旧世代の回収と競合させずに実行する。
            if(versioned){host.Transactions.Checkpoint();}
        }

        Publish("CREATE TABLE dbo.Items(Id int PRIMARY KEY, Qty int NULL, Note int NULL)");
        Execute("INSERT dbo.Items VALUES(1,-1,NULL)");
        Publish("ALTER TABLE dbo.Items WITH NOCHECK ADD CONSTRAINT CK_Qty CHECK(Qty>0)");
        Publish("ALTER TABLE dbo.Items CHECK CONSTRAINT CK_Qty");
        Assert.True(IsNotTrusted());
        Execute("UPDATE dbo.Items SET Note=7 WHERE Id=1; INSERT dbo.Items VALUES(2,NULL,NULL)");
        Reject("UPDATE dbo.Items SET Qty=Qty WHERE Id=1");
        Reject("INSERT dbo.Items VALUES(3,-2,NULL)");
        Reject("INSERT dbo.Items VALUES(3,1,NULL),(4,-2,NULL)");
        Assert.Equal(2,Assert.Single(engine.Execute("SELECT COUNT(*) FROM dbo.Items",session).Rows)[0]);
        Reject("ALTER TABLE dbo.Items WITH CHECK CHECK CONSTRAINT CK_Qty");
        if(versioned){host.Transactions.Checkpoint();}
        Assert.True(IsNotTrusted());
        Assert.Equal(new object?[]{-1,7},Assert.Single(engine.Execute("SELECT Qty,Note FROM dbo.Items WHERE Id=1",session).Rows));
        Execute("UPDATE dbo.Items SET Qty=1 WHERE Id=1");
        Publish("ALTER TABLE dbo.Items WITH CHECK CHECK CONSTRAINT CK_Qty");
        Assert.False(IsNotTrusted());
        Reject("UPDATE dbo.Items SET Qty=0 WHERE Id=1");
        Publish("ALTER TABLE dbo.Items NOCHECK CONSTRAINT CK_Qty");
        Execute("INSERT dbo.Items VALUES(3,-1,NULL)");
        Assert.True(Assert.IsType<bool>(Assert.Single(engine.Execute("SELECT is_disabled FROM sys.check_constraints",session).Rows)[0]));
        Publish("ALTER TABLE dbo.Items CHECK CONSTRAINT CK_Qty");
        Assert.True(IsNotTrusted());
        Reject("UPDATE dbo.Items SET Qty=Qty WHERE Id=3");
    }

    [Fact,Trait("Category","Integration")]
    public async Task OmittedReferencedColumnsUseThePrimaryKeyAndExistingDefaultWithValuesDoesNotRewriteNulls(){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")??throw new InvalidOperationException("Missing isolated data root.");var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")??throw new InvalidOperationException("Missing isolated cache root.");var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);var root=Path.Combine(data,"constraint-forms-"+Guid.NewGuid().ToString("N"));var options=new DatabaseContainerOptions{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20};
        using(var host=await GatewayDatabaseHost.OpenAsync(root,compiler,options,[new("a",[new SchemaCatalog("dbo",[])],"Japanese_CI_AS")])){
            var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(970,"a");
            void Execute(string sql){foreach(var result in engine.ExecuteBatch(sql,session)){foreach(var row in result.Rows){}}}
            Execute("CREATE TABLE dbo.Parent(Id int NOT NULL PRIMARY KEY); CREATE TABLE dbo.Child(Id int NOT NULL PRIMARY KEY,Pid int NULL,Value int NULL); INSERT dbo.Parent VALUES(1); INSERT dbo.Child VALUES(1,1,NULL); ALTER TABLE dbo.Child ADD CONSTRAINT FK_Child FOREIGN KEY(Pid) REFERENCES dbo.Parent");
            Execute("ALTER TABLE dbo.Child ADD CONSTRAINT DF_Child_Value DEFAULT(7) FOR Value WITH VALUES; INSERT dbo.Child(Id,Pid) VALUES(2,1)");
            Assert.Equal(new object?[]{null,7},engine.Execute("SELECT Value FROM dbo.Child ORDER BY Id",session).Rows.Select(static row=>row[0]));
            Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Execute("INSERT dbo.Child(Id,Pid) VALUES(3,99)")).Number);
            Execute("CREATE TABLE dbo.Tree(Id int PRIMARY KEY,Pid int NULL REFERENCES dbo.Tree); INSERT dbo.Tree VALUES(1,NULL),(2,1)");
            Execute("CREATE TABLE dbo.Checked(Id int PRIMARY KEY,N int CONSTRAINT CK_N CHECK(N>0),Unused int NULL); INSERT dbo.Checked VALUES(1,7,8); ALTER TABLE dbo.Checked DROP COLUMN Unused");Assert.Equal(7,Assert.Single(engine.Execute("SELECT N FROM dbo.Checked",session).Rows)[0]);Assert.Equal(5074,Assert.Throws<SqlQueryException>(()=>Execute("ALTER TABLE dbo.Checked DROP COLUMN N")).Number);
            Execute("BEGIN TRANSACTION; SAVE TRANSACTION constraints; ALTER TABLE dbo.Child DROP CONSTRAINT FK_Child; INSERT dbo.Child(Id,Pid) VALUES(3,99); ROLLBACK TRANSACTION constraints; COMMIT TRANSACTION");
            Assert.Equal(547,Assert.Throws<SqlQueryException>(()=>Execute("INSERT dbo.Child(Id,Pid) VALUES(3,99)")).Number);
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(root,compiler,options)){
            var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(971,"a");Assert.Equal(new object?[]{null,7},engine.Execute("SELECT Value FROM dbo.Child ORDER BY Id",session).Rows.Select(static row=>row[0]));Assert.Equal(2,engine.Execute("SELECT Id FROM dbo.Tree",session).Rows.Count());
        }
    }
}
