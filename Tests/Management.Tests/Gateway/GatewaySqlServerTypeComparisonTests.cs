using Microsoft.Data.SqlClient;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tds;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.Gateway.Tests;

public sealed class GatewaySqlServerTypeComparisonTests{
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
            var dbType=assembly.GetType("NativeReset.NativeReset",throwOnError:true)!;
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
                var oldType=oldAssembly.GetType("NativeReset.NativeReset",throwOnError:true)!;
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

    private sealed record TypeCase(string Type,string Minimum,string Maximum);
    [SqlServerPrintFact,Trait("Category","Integration")]
    public async Task ImportedConstraintNamesAndInlineOwnersMatchSqlServer(){
        var source=SqlServerPrintFactAttribute.SourceConnection();using var connection=new SqlConnection(source.ConnectionString);await connection.OpenAsync();var name="GatewayCatalog_"+Guid.NewGuid().ToString("N");using var command=connection.CreateCommand();
        try{
            command.CommandText="CREATE TABLE dbo.["+name+"](Id int PRIMARY KEY,V int UNIQUE,N int CHECK(N>0) DEFAULT 4,Parent int NULL REFERENCES dbo.["+name+"](Id))";await command.ExecuteNonQueryAsync();
            var catalog=await new SqlServerCatalogReader(source.ConnectionString,false).ReadAsync();var table=catalog.Schemas.Single(schema=>schema.Name=="dbo").Tables.Single(table=>table.Name==name);
            Assert.True(table.PrimaryKey!.IsSystemNamed);Assert.True(Assert.Single(table.UniqueKeys).IsSystemNamed);Assert.True(Assert.Single(table.ForeignKeys).IsSystemNamed);var check=Assert.Single(table.CheckConstraints);Assert.True(check.IsSystemNamed);Assert.Equal("N",check.ParentColumn);Assert.True(table.Columns.Single(column=>column.Name=="N").IsDefaultSystemNamed);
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
