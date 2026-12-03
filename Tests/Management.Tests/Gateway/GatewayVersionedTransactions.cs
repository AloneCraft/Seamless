using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
using Seamless.Transactions;
namespace Seamless.Database.Gateway.Tests;

public sealed partial class GatewayVersionedTransactions{
    [Theory,Trait("Category","Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportedTableTruncateIsIsolatedAcrossTdsConnections(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var directory=Path.Combine(data,"tds-imported-truncate-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
        var integer=new DatabaseType(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
        var identity=new ColumnCatalog(0,"Id",integer,true){IdentitySeed=10,IdentityIncrement=2};
        var items=new TableCatalog("Imported",[identity,new(1,"Amount",integer,false)],new("PK_Imported",[new("Id",false)]));
        var catalog=new DatabaseCatalog("fixture",[new("dbo",[items])]);

        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options,[catalog])){
            using var server=Start(host);
            await using var writer=await Connect(server);
            await using var observer=await Connect(server);
            await Execute(writer,"INSERT dbo.Imported(Amount) VALUES(1),(2);");
            Assert.Equal(new[]{(10,1),(12,2)},await Rows(observer));

            await Execute(writer,"BEGIN TRANSACTION; TRUNCATE TABLE dbo.Imported; INSERT dbo.Imported(Amount) VALUES(3);");
            Assert.Equal(new[]{(10,3)},await Rows(writer));
            var duringRollback=Rows(observer);
            try{await ObserveBeforeFinish(duringRollback,[(10,1),(12,2)]);}
            finally{await Execute(writer,"ROLLBACK TRANSACTION;");}
            Assert.Equal(new[]{(10,1),(12,2)},await duringRollback);
            await Execute(writer,"INSERT dbo.Imported(Amount) VALUES(4);");
            Assert.Equal(new[]{(10,1),(12,2),(14,4)},await Rows(observer));

            await Execute(writer,"BEGIN TRANSACTION; TRUNCATE TABLE dbo.Imported; INSERT dbo.Imported(Amount) VALUES(5);");
            var duringCommit=Rows(observer);
            try{await ObserveBeforeFinish(duringCommit,[(10,1),(12,2),(14,4)]);}
            finally{await Execute(writer,"COMMIT TRANSACTION;");}
            if(!versioned){Assert.Equal(new[]{(10,5)},await duringCommit);}
            Assert.Equal(new[]{(10,5)},await Rows(observer));

            async Task ObserveBeforeFinish(Task<(int Id,int Amount)[]> query,(int Id,int Amount)[] committed){
                if(versioned){Assert.Equal(committed,await query);}
                else{
                    Assert.True(SpinWait.SpinUntil(()=>host.Transactions.PendingLockRequests==1,TimeSpan.FromSeconds(10)),
                        "別接続の読み取りが書き込み取引のロック待ちに入りませんでした。");
                    Assert.False(query.IsCompleted);
                }
            }
        }

        using(var host=await GatewayDatabaseHost.OpenAsync(directory,compiler,options)){
            using var server=Start(host);
            await using var observer=await Connect(server);
            Assert.Equal(new[]{(10,5)},await Rows(observer));
            await Execute(observer,"INSERT dbo.Imported(Amount) VALUES(6);");
            Assert.Equal(new[]{(10,5),(12,6)},await Rows(observer));
        }

        static TdsServer Start(GatewayDatabaseHost host){
            var server=new TdsServer(0,host.Databases.Resolve("fixture").Adapter,new SqlExecutionEngine(host.Databases));
            server.Start();
            return server;
        }
        static async Task<SqlConnection> Connect(TdsServer server){
            var settings=new SqlConnectionStringBuilder{DataSource="127.0.0.1,"+server.Port,InitialCatalog="fixture",
                UserID="sa",Password="local-test",Encrypt=false,TrustServerCertificate=true,Pooling=false,ConnectTimeout=10};
            var connection=new SqlConnection(settings.ConnectionString);
            try{await connection.OpenAsync();return connection;}
            catch{await connection.DisposeAsync();throw;}
        }
        static async Task Execute(SqlConnection connection,string sql){
            using var command=connection.CreateCommand();
            command.CommandText=sql;
            await command.ExecuteNonQueryAsync();
        }
        static async Task<(int Id,int Amount)[]> Rows(SqlConnection connection){
            using var command=connection.CreateCommand();
            command.CommandText="SELECT Id,Amount FROM dbo.Imported ORDER BY Id;";
            await using var rows=await command.ExecuteReaderAsync();
            var result=new List<(int Id,int Amount)>();
            while(await rows.ReadAsync()){result.Add((rows.GetInt32(0),rows.GetInt32(1)));}
            return result.ToArray();
        }
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TruncateCommitsAndRecoversTheIdentityResetWithTheRows(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var path=Path.Combine(data,"mvcc-truncate-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options,[Definition("a")])){
            Assert.Equal(versioned,host.Transactions.IsVersioned);
            var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(60,"a");
            Execute(engine,session,"CREATE TABLE dbo.Generated(Id int IDENTITY(10,2) PRIMARY KEY,N int NOT NULL,ParentId int NULL REFERENCES dbo.Generated(Id))");
            host.Transactions.WaitForVersionedCollection();
            Execute(engine,session,"INSERT dbo.Generated(N)VALUES(1),(2); UPDATE dbo.Generated SET ParentId=10 WHERE Id=12");
            Execute(engine,session,"BEGIN TRANSACTION; SAVE TRANSACTION before_truncate");
            Execute(engine,session,"TRUNCATE TABLE dbo.Generated");
            Assert.Empty(engine.Execute("SELECT Id FROM dbo.Generated",session).Rows);
            Execute(engine,session,"INSERT dbo.Generated(N)VALUES(3)");
            Assert.Equal(10,Assert.Single(engine.Execute("SELECT Id FROM dbo.Generated",session).Rows)[0]);
            Execute(engine,session,"ROLLBACK TRANSACTION before_truncate; COMMIT TRANSACTION");
            Assert.Equal(new object?[]{10,12},engine.Execute("SELECT Id FROM dbo.Generated ORDER BY Id",session).Rows.Select(static row=>row[0]));
            Assert.Equal(12m,Assert.Single(engine.Execute("SELECT IDENT_CURRENT(N'dbo.Generated')",session).Rows)[0]);

            Execute(engine,session,"CREATE TABLE dbo.Child(Id int PRIMARY KEY,ParentId int REFERENCES dbo.Generated(Id))");
            host.Transactions.WaitForVersionedCollection();
            AssertTruncateBlocked();
            Assert.Empty(engine.Execute("SELECT Id FROM dbo.Child",session).Rows);
            Execute(engine,session,"INSERT dbo.Child(Id,ParentId)VALUES(1,12)");
            AssertTruncateBlocked();
            Assert.Equal(new object?[]{1,12},Assert.Single(engine.Execute("SELECT Id,ParentId FROM dbo.Child",session).Rows));
            Execute(engine,session,"DROP TABLE dbo.Child");
            host.Transactions.WaitForVersionedCollection();

            Execute(engine,session,"BEGIN TRANSACTION");
            Execute(engine,session,"TRUNCATE TABLE dbo.Generated");
            Execute(engine,session,"COMMIT TRANSACTION");

            void AssertTruncateBlocked(){
                var expected=Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>Execute(engine,session,"TRUNCATE TABLE dbo.Generated"));
                Assert.Equal(4712,expected.Number);
                var rows=engine.Execute("SELECT Id,ParentId FROM dbo.Generated ORDER BY Id",session).Rows.ToArray();
                Assert.Collection(rows,row=>Assert.Equal(new object?[]{10,null},row),row=>Assert.Equal(new object?[]{12,10},row));
                Assert.Equal(12m,Assert.Single(engine.Execute("SELECT IDENT_CURRENT(N'dbo.Generated')",session).Rows)[0]);
            }
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options)){
            var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(61,"a");
            Assert.Empty(engine.Execute("SELECT Id FROM dbo.Generated",session).Rows);
            Execute(engine,session,"INSERT dbo.Generated(N)VALUES(4)");
            Assert.Equal(10,Assert.Single(engine.Execute("SELECT Id FROM dbo.Generated",session).Rows)[0]);
            Execute(engine,session,"BEGIN TRANSACTION; TRUNCATE TABLE dbo.Generated; INSERT dbo.Generated(N)VALUES(5); COMMIT TRANSACTION");
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options)){
            var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(62,"a");
            Assert.Equal(new object?[]{10,5},Assert.Single(engine.Execute("SELECT Id,N FROM dbo.Generated",session).Rows));
            Execute(engine,session,"INSERT dbo.Generated(N)VALUES(6)");
            Assert.Equal(new object?[]{10,12},engine.Execute("SELECT Id FROM dbo.Generated ORDER BY Id",session).Rows.Select(static row=>row[0]));
        }
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DatabaseCopyPreservesCommittedAndRolledBackTruncateIdentity(bool versioned){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;
        var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;
        var path=Path.Combine(data,"truncate-copy-"+Guid.NewGuid().ToString("N"));
        var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=Options() with{ManagedMemoryLimitBytes=128<<20};
        if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
        using var source=await GatewayDatabaseHost.OpenAsync(Path.Combine(path,"source"),compiler,options,[Definition("a")]);
        Assert.Equal(versioned,source.Transactions.IsVersioned);
        var engine=new SqlExecutionEngine(source.Databases);
        using var session=new SessionContext(63,"a");
        Execute(engine,session,"""
            BEGIN TRANSACTION;
            CREATE TABLE dbo.CommittedReset(Id int IDENTITY(31,7) PRIMARY KEY,N int NOT NULL);
            CREATE TABLE dbo.RolledBackReset(Id int IDENTITY(31,7) PRIMARY KEY,N int NOT NULL);
            COMMIT TRANSACTION;
            INSERT dbo.CommittedReset(N) VALUES(1),(2);
            INSERT dbo.RolledBackReset(N) VALUES(1),(2);
            BEGIN TRANSACTION;
            TRUNCATE TABLE dbo.RolledBackReset;
            ROLLBACK TRANSACTION;
            BEGIN TRANSACTION;
            TRUNCATE TABLE dbo.CommittedReset;
            COMMIT TRANSACTION;
            """);

        var original=Assert.Single(source.Transactions.PublishedCatalog());
        var destination=Path.Combine(path,"copy");
        using(var backup=await source.CopyDatabaseAsync("a",destination,compiler,options)){
            var saved=Assert.Single(backup.Transactions.PublishedCatalog());
            Assert.Equal(original.Hash,saved.Hash);
            Assert.Equal(original.DatabaseType.Module.ModuleVersionId,saved.DatabaseType.Module.ModuleVersionId);
            Assert.Equal(saved.Hash,Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(Path.Combine(destination,"generate","a","Database.dll")))));
        }
        using var copy=await GatewayDatabaseHost.OpenAsync(destination,compiler,options);
        Assert.Equal(original.Hash,Assert.Single(copy.Transactions.PublishedCatalog()).Hash);
        Assert.Equal(versioned,copy.Transactions.IsVersioned);
        var copiedEngine=new SqlExecutionEngine(copy.Databases);
        using var copiedSession=new SessionContext(64,"a");
        Assert.Empty(copiedEngine.Execute("SELECT Id FROM dbo.CommittedReset",copiedSession).Rows);
        Assert.Equal(new object?[]{31,38},copiedEngine.Execute("SELECT Id FROM dbo.RolledBackReset ORDER BY Id",copiedSession).Rows.Select(static row=>row[0]));

        Execute(copiedEngine,copiedSession,"INSERT dbo.CommittedReset(N) VALUES(3); INSERT dbo.RolledBackReset(N) VALUES(3);");
        Assert.Equal(31,Assert.Single(copiedEngine.Execute("SELECT Id FROM dbo.CommittedReset WHERE N=3",copiedSession).Rows)[0]);
        Assert.Equal(45,Assert.Single(copiedEngine.Execute("SELECT Id FROM dbo.RolledBackReset WHERE N=3",copiedSession).Rows)[0]);
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(TransactionConcurrencyMode.Optimistic,TransactionConcurrencyMode.Optimistic)]
    [InlineData(TransactionConcurrencyMode.Optimistic,TransactionConcurrencyMode.Exclusive)]
    [InlineData(TransactionConcurrencyMode.Exclusive,TransactionConcurrencyMode.Optimistic)]
    public async Task IdentityAndRowVersionReservationsSurviveBusinessRollbackAndRecovery(TransactionConcurrencyMode initialMode,TransactionConcurrencyMode recoveredMode){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;var path=Path.Combine(data,"mvcc-values-"+Guid.NewGuid().ToString("N"));var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        var options=Options() with{ManagedMemoryLimitBytes=128<<20};
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options with{TransactionConcurrency=initialMode},[Definition("a")])){
            var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(50,"a");Execute(engine,session,"CREATE TABLE dbo.Generated(Id int IDENTITY(10,2) PRIMARY KEY,N int NOT NULL,Stamp rowversion); BEGIN TRANSACTION; INSERT dbo.Generated(N)VALUES(1)");var aborted=Assert.Single(engine.Execute("SELECT Id,Stamp FROM dbo.Generated",session).Rows);Assert.Equal(10,aborted[0]);Assert.Equal(1UL,global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian((byte[])aborted[1]!));Execute(engine,session,"ROLLBACK TRANSACTION; INSERT dbo.Generated(N)VALUES(2)");var committed=Assert.Single(engine.Execute("SELECT Id,Stamp FROM dbo.Generated",session).Rows);Assert.Equal(12,committed[0]);Assert.Equal(2UL,global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian((byte[])committed[1]!));host.Transactions.Checkpoint();
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,options with{TransactionConcurrency=recoveredMode})){var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(51,"a");Execute(engine,session,"INSERT dbo.Generated(N)VALUES(3)");var row=engine.Execute("SELECT Id,Stamp FROM dbo.Generated ORDER BY Id",session).Rows.Last();Assert.Equal(14,row[0]);Assert.Equal(3UL,global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian((byte[])row[1]!));}
    }
    [Fact,Trait("Category","Integration")]
    public async Task SqlWritersOnDifferentIntegerPrimaryKeysCommitWithoutATableWideConflict(){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(data,"mvcc-writers-"+Guid.NewGuid().ToString("N")),GeneratedAssemblyBuilderTests.Compiler(data,cache),Options(),[Definition("a")]);var engine=new SqlExecutionEngine(host.Databases);using var first=new SessionContext(30,"a");using var second=new SessionContext(31,"a");Execute(engine,first,"INSERT dbo.Items VALUES(1,100),(2,200); BEGIN TRANSACTION");Execute(engine,second,"BEGIN TRANSACTION");Execute(engine,first,"UPDATE dbo.Items SET N=N+1 WHERE Id=1");Execute(engine,second,"UPDATE dbo.Items SET N=N+2 WHERE Id=2");Execute(engine,first,"COMMIT TRANSACTION");Execute(engine,second,"COMMIT TRANSACTION");Assert.Equal(new object?[]{101,202},engine.Execute("SELECT N FROM dbo.Items ORDER BY Id",first).Rows.Select(static row=>row[0]).ToArray());
        // 同じキーは片方だけが確定し、呼び出し側へ再試行判断を返す。
        Execute(engine,first,"BEGIN TRANSACTION; UPDATE dbo.Items SET N=111 WHERE Id=1");Execute(engine,second,"BEGIN TRANSACTION; UPDATE dbo.Items SET N=999 WHERE Id=1");Execute(engine,first,"COMMIT TRANSACTION");var conflict=Assert.Throws<TransactionCommitException>(()=>Execute(engine,second,"COMMIT TRANSACTION"));Assert.Equal(TransactionOutcomeKind.Aborted,conflict.Outcome);Assert.Equal(111,Assert.Single(engine.Execute("SELECT N FROM dbo.Items WHERE Id=1",second).Rows)[0]);
        Execute(engine,second,"UPDATE dbo.Items SET N=0 WHERE Id=NULL; UPDATE dbo.Items SET N=0 WHERE Id=2147483648");Assert.Equal(111,Assert.Single(engine.Execute("SELECT N FROM dbo.Items WHERE Id=1",second).Rows)[0]);
        Assert.ThrowsAny<Exception>(()=>Execute(engine,second,"UPDATE dbo.Items SET Id=2 WHERE Id=1"));Assert.Equal(new object?[]{111,202},engine.Execute("SELECT N FROM dbo.Items ORDER BY Id",first).Rows.Select(static row=>row[0]).ToArray());
    }
    [Fact,Trait("Category","Integration")]
    public async Task DdlKeepsLateReadsOnTheOriginalGenerationAndRestoresAnEarlierGenerationAtASavepoint(){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;var path=Path.Combine(data,"mvcc-ddl-"+Guid.NewGuid().ToString("N"));var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,Options(),[Definition("a"),Definition("b")])){
            var engine=new SqlExecutionEngine(host.Databases);using var old=new SessionContext(10,"a");using var ddl=new SessionContext(11,"b");Execute(engine,ddl,"INSERT a.dbo.Items VALUES(1,100); INSERT b.dbo.Items VALUES(1,200)");Execute(engine,old,"BEGIN TRANSACTION");Assert.Equal(100,Assert.Single(engine.Execute("SELECT N FROM a.dbo.Items",old).Rows)[0]);
            Execute(engine,ddl,"ALTER TABLE dbo.Items ADD Extra int NOT NULL DEFAULT 7");Assert.Equal(200,Assert.Single(engine.Execute("SELECT N FROM b.dbo.Items",old).Rows)[0]);Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>engine.Execute("SELECT Extra FROM b.dbo.Items",old).Rows.ToArray());Execute(engine,old,"ROLLBACK TRANSACTION");Assert.Equal(7,Assert.Single(engine.Execute("SELECT Extra FROM dbo.Items",ddl).Rows)[0]);
            Execute(engine,ddl,"BEGIN TRANSACTION; SAVE TRANSACTION original; ALTER TABLE dbo.Items ADD Other int NULL; UPDATE dbo.Items SET Other=9 WHERE Id=1; ROLLBACK TRANSACTION original; UPDATE dbo.Items SET N=220 WHERE Id=1; COMMIT TRANSACTION");Assert.Equal(220,Assert.Single(engine.Execute("SELECT N FROM dbo.Items",ddl).Rows)[0]);Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>engine.Execute("SELECT Other FROM dbo.Items",ddl).Rows.ToArray());host.Transactions.Checkpoint();
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,Options())){var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(12,"b");Assert.Equal(new object?[]{220,7},Assert.Single(engine.Execute("SELECT N,Extra FROM dbo.Items",session).Rows));Assert.Throws<global::Seamless.Database.Query.SqlQueryException>(()=>engine.Execute("SELECT Other FROM dbo.Items",session).Rows.ToArray());}
    }
    // 機能試験では実ディスクへの共通チェックポイントの完了を待つ。取引開始の期限は専用の試験で検証する。
    internal static DatabaseContainerOptions Options()=>new(){TransactionConcurrency=TransactionConcurrencyMode.Optimistic,TransactionHistory=new(){MaxRetainedMemoryBytes=1<<20,MaxRetainedStorageBytes=8<<20,MaxMetadataBytes=2<<20,MaintenanceReserveMemoryBytes=64<<10,MaintenanceReserveStorageBytes=1<<20,MaintenanceWaitTimeout=TimeSpan.FromMinutes(1)},IndexSize=16,PageSize=4096,SegmentSize=65536,MemorySize=65536,ManagedMemoryLimitBytes=32<<20,TemporaryStorageLimitBytes=32<<20,TransactionMemoryLimit=1024};
    private static DatabaseCatalog Definition(string name)=>new(name,[new SchemaCatalog("dbo",[new TableCatalog("Items",[new(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false),new(1,"N",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false)],new("pk",[new("Id",false)]))])],"Japanese_CI_AS");
    private static void Execute(SqlExecutionEngine engine,SessionContext session,string sql){foreach(var result in engine.ExecuteBatch(sql,session)){foreach(var row in result.Rows){}}}
    [Theory,Trait("Category","Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqlUsesOneSnapshotAcrossDatabasesAndReplaysTheCommonDecision(bool checkpoint){
        var data=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!;var cache=Environment.GetEnvironmentVariable("SEAMLESS_TEST_CACHE_ROOT")!;var path=Path.Combine(data,"mvcc-sql-"+Guid.NewGuid().ToString("N"));var compiler=GeneratedAssemblyBuilderTests.Compiler(data,cache);Guid id;
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,Options(),[Definition("a"),Definition("b")])){
            Assert.True(host.Transactions.IsVersioned);var engine=new SqlExecutionEngine(host.Databases);using var first=new SessionContext(1,"a");using var second=new SessionContext(2,"a");Execute(engine,first,"INSERT a.dbo.Items VALUES(1,100); INSERT b.dbo.Items VALUES(1,200)");
            Execute(engine,first,"BEGIN TRANSACTION");Assert.Equal(100,Assert.Single(engine.Execute("SELECT N FROM a.dbo.Items",first).Rows)[0]);Execute(engine,second,"UPDATE b.dbo.Items SET N=250 WHERE Id=1");Assert.Equal(200,Assert.Single(engine.Execute("SELECT N FROM b.dbo.Items",first).Rows)[0]);Execute(engine,first,"ROLLBACK TRANSACTION");
            Execute(engine,first,"BEGIN TRANSACTION; UPDATE a.dbo.Items SET N=90 WHERE Id=1; SAVE TRANSACTION before_b; UPDATE b.dbo.Items SET N=10 WHERE Id=1; ROLLBACK TRANSACTION before_b; UPDATE b.dbo.Items SET N=180 WHERE Id=1");id=first.Transaction!.Id;Assert.Equal(id,first.Transaction.Scope!.Id);Execute(engine,first,"COMMIT TRANSACTION");Assert.Equal(TransactionOutcomeKind.Committed,host.Transactions.GetOutcome(id).Kind);if(checkpoint){host.Transactions.Checkpoint();}
        }
        using(var host=await GatewayDatabaseHost.OpenAsync(path,compiler,Options())){var engine=new SqlExecutionEngine(host.Databases);using var session=new SessionContext(3,"a");Assert.Equal(90,Assert.Single(engine.Execute("SELECT N FROM a.dbo.Items",session).Rows)[0]);Assert.Equal(180,Assert.Single(engine.Execute("SELECT N FROM b.dbo.Items",session).Rows)[0]);Assert.Equal(0,session.TransactionCount);Assert.Equal(TransactionOutcomeKind.Committed,host.Transactions.GetOutcome(id).Kind);}
    }
}
