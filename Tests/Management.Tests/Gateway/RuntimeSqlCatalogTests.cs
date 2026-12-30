using SqlConnection=Microsoft.Data.SqlClient.SqlConnection;
using System.Data.Common;
using MySqlConnector;
using Seamless.Database.Gateway.Tests.手書きのDB;
using Npgsql;
using Seamless.Database;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Tests;

internal sealed partial class RuntimeSqlGeneratedRoot:RuntimeSqlDatabaseContainer{
    public RuntimeSqlGeneratedRoot(DatabaseContainerOptions options):base(options,"generated-root-v1"){this.EnsureTablesCreated();}
    private dbo? dboSchema;
    // [名前] SQL Server と同じく、試験の表は dbo スキーマに置く。基底の構築中に表を作ることがあるので、初めて使う時に作る。
    public dbo dbo=>this.dboSchema??=new(this);
}
// スキーマ名は型名で決まり、プロパティ名も型名とそろえる(SDB012)ので、SQL Server と同じ dbo を型名にする。小文字だけの型名の警告だけを止める。
#pragma warning disable CS8981
internal sealed partial class dbo(DatabaseContainer database):DatabaseSchema(database){
#pragma warning restore CS8981
    public Table<RuntimeTypedKey,RuntimeTypedRecord> TypedOrders=>this.Table<RuntimeTypedKey,RuntimeTypedRecord>(static value=>new(value.ObjectId));
}

public sealed class NativeExecLiveFactAttribute:FactAttribute{
    public NativeExecLiveFactAttribute(string variable){
        if(Environment.GetEnvironmentVariable("SEAMLESS_REQUIRE_NATIVE_EXEC_LIVE_TESTS")!="1"
            &&string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable))){
            this.Skip=variable+" に比較専用DBの接続文字列を指定してください。";
        }
    }

    internal static string ConnectionString(string variable)=>Environment.GetEnvironmentVariable(variable)
        ??throw new InvalidOperationException(variable+" is required for the live comparison.");
}

public sealed class RuntimeSqlCatalogTests{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BackupPreservesDataNamedLikeStorageFiles(bool pinned){
        var options=Options() with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
        var source=options.StorageDirectory!;
        var destination=source+"-backup";
        using var database=new RuntimeSqlCatalogFixture(options);
        var catalog=database.RuntimeSql;
        var attachments=Directory.CreateDirectory(Path.Combine(source,"attachments")).FullName;
        if(pinned&&Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_PIN")=="1"){
            for(var i=0;i<128;i++){File.WriteAllText(Path.Combine(attachments,$"item-{i:D4}.txt"),"data");}
            global::Management.Tests.ThreadMeasurement.Run("Pin",()=>{
                using var point=catalog.PinStorageBackup(CancellationToken.None);
            });
        }
        var pending=Path.Combine(Directory.CreateDirectory(Path.Combine(source,"imported-identities-v1")).FullName,
            new string('A',64)+".json."+Guid.NewGuid().ToString("N")+".pending");
        File.WriteAllText(pending,"incomplete");
        var temporary=Directory.CreateDirectory(options.TemporaryDirectory!).FullName;
        File.WriteAllText(Path.Combine(temporary,"work.txt"),"temporary");
        string[] names=["store.lock","wal.lock","owner.lock","store.json.placement.tmp","notes.pending"];
        foreach(var name in names){File.WriteAllText(Path.Combine(attachments,name),name);}
        if(pinned){
            using var snapshot=catalog.PinStorageBackup(CancellationToken.None);
            snapshot.CopyTo(destination,CancellationToken.None);
        }else{
            catalog.BackupTo(destination);
        }
        Assert.False(File.Exists(Path.Combine(destination,"store-v2","store.lock")));
        Assert.False(File.Exists(Path.Combine(destination,"wal-v2","wal.lock")));
        var copied=Path.Combine(destination,"attachments");
        Assert.Equal(names,names.Where(name=>File.Exists(Path.Combine(copied,name))).ToArray());
        Assert.False(File.Exists(Path.Combine(destination,"imported-identities-v1",Path.GetFileName(pending))));
        Assert.False(File.Exists(Path.Combine(destination,"scratch","work.txt")));
        foreach(var name in names){Assert.Equal(name,File.ReadAllText(Path.Combine(copied,name)));}
    }

    [Fact]
    public async Task PinnedBackupRestoresTheStateBeforeLaterWritesAndSchemaChanges(){
        var options=Options() with{RecordSerialization=DatabaseRecordSerialization.CanonicalV1};
        var source=options.StorageDirectory!;
        var destination=source+"-backup";
        using var database=new RuntimeSqlCatalogFixture(options);
        var catalog=database.RuntimeSql;
        using(var transaction=catalog.BeginTransaction()){
            catalog.CreateTable("dbo","Orders",[new("Id","int",false,IsPrimaryKey:true)]);
            catalog.InsertRow("dbo","Orders",[1]);
            transaction.Commit();
        }
        using var snapshot=catalog.PinStorageBackup(CancellationToken.None);
        await Task.Run(async()=>{
            using(var transaction=catalog.BeginTransaction()){
                catalog.AddNullableColumn("dbo","Orders",new("Note","nvarchar",true,Length:20));
                catalog.InsertRow("dbo","Orders",[2,"later"]);
                transaction.Commit();
            }
            await database.CheckpointTransactionsAsync();
        }).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2,catalog.ReadRows("dbo","Orders",catalog.SchemaRevision).Count());
        snapshot.CopyTo(destination,CancellationToken.None);
        using var restored=new RuntimeSqlCatalogFixture(options with{StorageDirectory=destination,TemporaryDirectory=Path.Combine(destination,"scratch")});
        var restoredCatalog=restored.RuntimeSql;
        Assert.Equal(1,Assert.Single(restoredCatalog.ReadRows("dbo","Orders",restoredCatalog.SchemaRevision)).Values.Single());
        Assert.Equal(snapshot.Position,restored.RuntimeBackupPosition);
    }

    [NativeExecLiveFact("SEAMLESS_MYSQL_TEST_CONNECTION"),Trait("Category","Integration")]
    public async Task NativeExecMatchesLiveMySql(){
        using var connection=new MySqlConnection(NativeExecLiveFactAttribute.ConnectionString("SEAMLESS_MYSQL_TEST_CONNECTION"));
        await VerifyNativeExec(connection,SqlDialect.MySql);
    }

    [NativeExecLiveFact("SEAMLESS_POSTGRESQL_TEST_CONNECTION"),Trait("Category","Integration")]
    public async Task NativeExecMatchesLivePostgreSql(){
        using var connection=new NpgsqlConnection(NativeExecLiveFactAttribute.ConnectionString("SEAMLESS_POSTGRESQL_TEST_CONNECTION"));
        await VerifyNativeExec(connection,SqlDialect.PostgreSql);
    }

    [SqlServerPrintFact,Trait("Category","Integration")]
    public async Task NativeExecMatchesLiveSqlServer(){
        using var connection=new SqlConnection(SqlServerPrintFactAttribute.SourceConnection().ConnectionString);
        await VerifyNativeExec(connection,SqlDialect.SqlServer);
    }

    private static async Task VerifyNativeExec(DbConnection connection,SqlDialect dialect){
        var table="native_exec_"+Guid.NewGuid().ToString("N");
        using var database=new RuntimeSqlCatalogFixture(Options());
        using(var setup=database.RuntimeSql.BeginTransaction()){
            database.RuntimeSql.CreateTable("dbo",table,[new("id","int",false,IsPrimaryKey:true),new("points","int",true)]);
            setup.Commit();
        }
        var registry=new DatabaseRegistry();
        registry.Register("scores",new InProcessDatabaseAdapter(database));
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"scores");
        await connection.OpenAsync();
        using var transaction=dialect==SqlDialect.MySql?null:connection.BeginTransaction();
        using var command=connection.CreateCommand();
        command.Transaction=transaction;
        command.CommandText=$"CREATE TABLE {table} (id int NOT NULL PRIMARY KEY, points int NULL)";
        await command.ExecuteNonQueryAsync();
        try{
            (string Sql,bool Read)[] statements=[
                ($"INSERT INTO {table} (id,points) VALUES (1,NULL),(2,30),(3,40)",false),
                ($"UPDATE {table} SET points=points+2 WHERE id=2",false),
                ($"INSERT INTO {table} (id,points) SELECT id+10,points FROM {table} WHERE id=2",false),
                ($"DELETE FROM {table} WHERE id=3",false),
                ($"SELECT id,points FROM {table} ORDER BY id DESC",true),
                ($"SELECT a.id,MAX(b.points) AS maximum FROM {table} AS a INNER JOIN {table} AS b ON a.id=b.id WHERE a.id>=1 GROUP BY a.id ORDER BY a.id",true)
            ];
            using var actual=engine.Exec(string.Join("; ",statements.Select(item=>item.Sql)),session,dialect:dialect).GetEnumerator();
            foreach(var (sql,read) in statements){
                Assert.True(actual.MoveNext());
                command.CommandText=sql;
                if(!read){Assert.Equal(await command.ExecuteNonQueryAsync(),actual.Current.RowsAffected);continue;}
                using var expected=await command.ExecuteReaderAsync();
                Assert.Equal(Enumerable.Range(0,expected.FieldCount).Select(expected.GetName),actual.Current.Columns.Select(column=>column.Name));
                using var rows=actual.Current.Rows.GetEnumerator();
                while(await expected.ReadAsync()){
                    Assert.True(rows.MoveNext());
                    for(var index=0;index<expected.FieldCount;index++){
                        object? value=null;
                        if(!expected.IsDBNull(index)){value=expected.GetValue(index);}
                        Assert.Equal(value,rows.Current[index]);
                    }
                }
                Assert.False(rows.MoveNext());
            }
            Assert.False(actual.MoveNext());
        }finally{
            if(transaction is not null){transaction.Rollback();}
            else{
                command.CommandText=$"DROP TABLE {table}";
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(SqlDialect.MySql,"?","?","?","?","?1","?2","?3","?4")]
    [InlineData(SqlDialect.PostgreSql,"$1","$2","$3","$4","$1","$2","$3","$4")]
    public void NativeExecMutatesInOrderAndReportsTheUnsupportedStatement(SqlDialect dialect,string insert,string update,
        string copy,string delete,string first,string second,string third,string fourth){
        using var database=new RuntimeSqlCatalogFixture(Options());
        using(var transaction=database.RuntimeSql.BeginTransaction()){
            database.RuntimeSql.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true),new("Points","int",false)]);
            transaction.Commit();
        }
        var registry=new DatabaseRegistry();
        registry.Register("scores",new InProcessDatabaseAdapter(database));
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"scores");
        var parameters=new SqlParameter[]{new(first,SqlType.Int),new(second,SqlType.Int),new(third,SqlType.Int),new(fourth,SqlType.Int)};
        var values=new Dictionary<string,object?>{{first,7},{second,7},{third,7},{fourth,8}};
        var unsupported="INSERT IGNORE INTO dbo.Scores VALUES (99,0)";
        if(dialect==SqlDialect.PostgreSql){unsupported="INSERT INTO dbo.Scores VALUES (99,0) RETURNING Id";}
        using(var results=engine.Exec(
            $"INSERT INTO dbo.Scores (Id,Points) VALUES ({insert},40),(8,90); "+
            $"UPDATE dbo.Scores SET Points=Points+2 WHERE Id={update}; "+
            $"INSERT INTO dbo.Scores (Id,Points) SELECT Id+10,Points FROM dbo.Scores WHERE Id={copy}; "+
            $"DELETE FROM dbo.Scores WHERE Id={delete}; SELECT Id,Points FROM dbo.Scores ORDER BY Id; "+
            $"{unsupported}; DELETE FROM dbo.Scores;",session,parameters,values,dialect).GetEnumerator()){
            Assert.True(results.MoveNext());
            Assert.Equal(SqlCommandKind.Insert,results.Current.StatementKind);
            Assert.Equal(2,results.Current.RowsAffected);
            Assert.True(results.MoveNext());
            Assert.Equal(1,results.Current.RowsAffected);
            Assert.True(results.MoveNext());
            Assert.Equal(1,results.Current.RowsAffected);
            Assert.True(results.MoveNext());
            Assert.Equal(SqlCommandKind.Delete,results.Current.StatementKind);
            Assert.Equal(1,results.Current.RowsAffected);
            Assert.True(results.MoveNext());
            Assert.Equal(new object?[]{7,42,17,42},results.Current.Rows.SelectMany(row=>row));
            var error=Assert.Throws<SqlQueryException>(()=>results.MoveNext());
            Assert.Contains("statement 6 (Insert)",error.Message);
            Assert.Contains("Unsupported",error.Message);
        }
        var adapter=registry.Resolve("scores").Adapter;
        session.Run(()=>{adapter.BeginTransaction(session);return 0;});
        try{
            using var results=engine.Exec(
                "INSERT INTO dbo.Scores VALUES (25,5); INSERT INTO dbo.Scores VALUES (26,6),(7,0); DELETE FROM dbo.Scores;",
                session,dialect:dialect).GetEnumerator();
            Assert.True(results.MoveNext());
            Assert.Equal(1,results.Current.RowsAffected);
            var error=Assert.Throws<SqlQueryException>(()=>results.MoveNext());
            Assert.Contains("statement 2 (Insert)",error.Message);
            Assert.Contains("Duplicate primary key",error.Message);
            var pending=Assert.Single(engine.Exec("SELECT Id FROM dbo.Scores ORDER BY Id;",session,dialect:dialect));
            Assert.Equal(new object?[]{7,17,25},pending.Rows.Select(row=>row[0]));
        }finally{
            if(session.IsInTransaction){session.Run(()=>{adapter.RollbackTransaction(session);return 0;});}
        }
        var final=Assert.Single(engine.Exec("SELECT Id,Points FROM dbo.Scores ORDER BY Id;",session,dialect:dialect));
        Assert.Equal(new object?[]{7,42,17,42},final.Rows.SelectMany(row=>row));
    }

    [Fact,Trait("Category","Integration")]
    public void NativeExecSelectBindsMySqlAndPostgreSqlParametersAndOrdering(){
        using var database=new RuntimeSqlCatalogFixture(Options());
        using(var transaction=database.RuntimeSql.BeginTransaction()){
            database.RuntimeSql.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true),new("Points","int",true)]);
            database.RuntimeSql.InsertRow("dbo","Scores",[1,null]);
            database.RuntimeSql.InsertRow("dbo","Scores",[2,10]);
            transaction.Commit();
        }
        var registry=new DatabaseRegistry();
        registry.Register("scores",new InProcessDatabaseAdapter(database));
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"scores");
        using(var results=engine.Exec("SELECT Id FROM `dbo`.`Scores` WHERE Id >= ? ORDER BY Points; SELECT Id FROM dbo.Scores WHERE Id = ?;",
            session,[new("?1",SqlType.Int),new("?2",SqlType.Int)],new Dictionary<string,object?>{{"?1",1},{"?2",2}},SqlDialect.MySql).GetEnumerator()){
            Assert.True(results.MoveNext());
            Assert.Equal(new object?[]{1,2},results.Current.Rows.Select(row=>row[0]));
            Assert.True(results.MoveNext());
            Assert.Equal(2,Assert.Single(results.Current.Rows)[0]);
            Assert.False(results.MoveNext());
        }
        var postgres=Assert.Single(engine.Exec("SELECT \"Id\" FROM \"dbo\".\"Scores\" WHERE \"Id\">=$1 ORDER BY \"Points\";",
            session,[new("$1",SqlType.Int)],new Dictionary<string,object?>{{"$1",1}},SqlDialect.PostgreSql));
        Assert.Equal(new object?[]{2,1},postgres.Rows.Select(row=>row[0]));
    }

    [Theory,Trait("Category","Integration")]
    [InlineData(SqlDialect.SqlServer,"[Import DB]","@id","@id")]
    [InlineData(SqlDialect.MySql,"`Import DB`","?","?1")]
    [InlineData(SqlDialect.PostgreSql,"\"Import DB\"","$1","$1")]
    public void NativeExecUsesTheImportedDialectAndResolvesTheOriginalDatabaseName(SqlDialect dialect,string origin,string marker,string parameter){
        using var database=new RuntimeSqlCatalogFixture(Options());
        using(var transaction=database.RuntimeSql.BeginTransaction()){
            database.RuntimeSql.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true),new("Points","int",false)]);
            transaction.Commit();
        }
        using var other=new RuntimeSqlCatalogFixture(Options());
        var registry=new DatabaseRegistry();
        registry.Register("scores",new InProcessDatabaseAdapter(database),new Seamless.Database.Rdbms.ImportedSqlOrigin("Import DB",dialect));
        registry.Register("unrelated",new InProcessDatabaseAdapter(other));
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"scores");
        var args=new SqlParameter[]{new(parameter,SqlType.Int)};
        var values=new Dictionary<string,object?>{{parameter,1}};
        Assert.Equal(1,Assert.Single(engine.Exec($"INSERT INTO {origin}.dbo.Scores VALUES ({marker},40)",session,args,values)).RowsAffected);
        Assert.Equal(1,Assert.Single(engine.Exec($"UPDATE {origin}.dbo.Scores SET Points=Points+2 WHERE Id={marker}",session,args,values)).RowsAffected);
        Assert.Equal(42,Assert.Single(Assert.Single(engine.Exec($"SELECT Points FROM {origin}.dbo.Scores WHERE Id={marker}",session,args,values)).Rows)[0]);
        Assert.Equal(42,Assert.Single(Assert.Single(engine.Exec("SELECT [Points] FROM [Import DB].dbo.Scores WHERE Id=@id",session,
            [new("@id",SqlType.Int)],new Dictionary<string,object?>{{"@id",1}},SqlDialect.SqlServer)).Rows)[0]);
        Assert.Equal(40515,Assert.Throws<SqlQueryException>(()=>engine.Exec("DELETE FROM unrelated.dbo.Scores",session).ToArray()).Number);

        using var batch=engine.Exec("INSERT INTO dbo.Scores VALUES (2,77);\nSELECT ( FROM;\nDELETE FROM dbo.Scores;",session).GetEnumerator();
        Assert.True(batch.MoveNext());
        Assert.Equal(1,batch.Current.RowsAffected);
        var parseError=Assert.Throws<SqlQueryException>(()=>batch.MoveNext());
        Assert.Equal(102,parseError.Number);
        Assert.Contains("statement 2",parseError.Message,StringComparison.Ordinal);
        Assert.Equal(new object?[]{1,2},Assert.Single(engine.Exec("SELECT Id FROM dbo.Scores ORDER BY Id",session)).Rows.Select(row=>row[0]));
        using var lexicalBatch=engine.Exec("INSERT INTO dbo.Scores VALUES (3,77);\nSELECT 'unterminated",session).GetEnumerator();
        Assert.True(lexicalBatch.MoveNext());
        Assert.Equal(1,lexicalBatch.Current.RowsAffected);
        var lexicalError=Assert.Throws<SqlQueryException>(()=>lexicalBatch.MoveNext());
        Assert.Equal(102,lexicalError.Number);
        Assert.Contains("statement 2",lexicalError.Message,StringComparison.Ordinal);
        Assert.Equal(new object?[]{1,2,3},Assert.Single(engine.Exec("SELECT Id FROM dbo.Scores ORDER BY Id",session)).Rows.Select(row=>row[0]));
    }

    [Fact,Trait("Category","Integration")]
    public void NativeExecUsesOneDatabaseAndStopsAfterTheFailedStatement(){
        using var database=new RuntimeSqlCatalogFixture(Options());
        using(var transaction=database.RuntimeSql.BeginTransaction()){
            database.RuntimeSql.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true),new("Points","int",false)]);
            transaction.Commit();
        }
        using var other=new RuntimeSqlCatalogFixture(Options());
        var registry=new DatabaseRegistry();
        registry.Register("scores",new InProcessDatabaseAdapter(database));
        registry.Register("other",new InProcessDatabaseAdapter(other));
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"scores");
        var parameters=new SqlParameter[]{new("@id",SqlType.Int,false)};
        var values=new Dictionary<string,object?>{{"@id",7}};
        using(var results=engine.Exec(
            "INSERT INTO dbo.Scores (Id,Points) VALUES (@id,120); "+
            "UPDATE dbo.Scores SET Points=Points+1 WHERE Id=@id; "+
            "SELECT Points FROM dbo.Scores WHERE Id=@id; "+
            "SELECT * FROM other.dbo.Scores; DELETE FROM dbo.Scores;",session,parameters,values).GetEnumerator()){
            Assert.True(results.MoveNext());
            Assert.Equal(1,results.Current.RowsAffected);
            Assert.True(results.MoveNext());
            Assert.Equal(1,results.Current.RowsAffected);
            Assert.True(results.MoveNext());
            Assert.Equal(121,Assert.Single(results.Current.Rows)[0]);
            var error=Assert.Throws<SqlQueryException>(()=>results.MoveNext());
            Assert.Contains("statement 4 (SelectStatement)",error.Message);
            Assert.Contains("other",error.Message);
        }
        var final=Assert.Single(engine.Exec("SELECT Points FROM dbo.Scores WHERE Id=@id;",session,parameters,values));
        Assert.Equal(121,Assert.Single(final.Rows)[0]);
    }

    [Fact,Trait("Category","Integration")]
    public void NativeExecDepthLimitPreservesCompletedStatements(){
        using var database=new RuntimeSqlCatalogFixture(Options());
        using(var transaction=database.RuntimeSql.BeginTransaction()){
            database.RuntimeSql.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true)]);
            transaction.Commit();
        }
        var registry=new DatabaseRegistry();
        registry.Register("scores",new InProcessDatabaseAdapter(database));
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(1,"scores");
        var nested="SELECT "+new string('(',257)+"7"+new string(')',257);
        using(var batch=engine.Exec("INSERT INTO dbo.Scores VALUES (1);\n"+nested+";\nDELETE FROM dbo.Scores;",session).GetEnumerator()){
            Assert.True(batch.MoveNext());
            Assert.Equal(1,batch.Current.RowsAffected);
            var error=Assert.Throws<SqlQueryException>(()=>batch.MoveNext());
            Assert.Equal(102,error.Number);
            Assert.Equal(2,error.Line);
            Assert.Contains("statement 2",error.Message,StringComparison.Ordinal);
            Assert.Contains("parenthesis nesting",error.Message,StringComparison.Ordinal);
        }
        Assert.Equal(1,Assert.Single(Assert.Single(engine.Exec("SELECT Id FROM dbo.Scores",session)).Rows)[0]);
    }

    [Fact,Trait("Category","Integration")]
    public void NativeExecRebindsCompiledSelectsAfterSameNameDdlAcrossDialects(){
        using var database=new RuntimeSqlCatalogFixture(Options());
        var registry=new DatabaseRegistry();
        registry.Register("scores",new InProcessDatabaseAdapter(database));
        var execution=new SqlExecutionEngine(registry);
        var plans=new SqlQueryEngine(registry);
        using var session=new SessionContext(1,"scores");
        var commands=new[]{
            (SqlDialect.SqlServer,"@delta","@delta"),
            (SqlDialect.MySql,"?","?1"),
            (SqlDialect.PostgreSql,"$1","$1")
        };
        execution.Execute("CREATE TABLE dbo.Scores (Id int NOT NULL PRIMARY KEY, Points int NOT NULL)",session);
        Assert.Equal(1,execution.Execute("INSERT INTO dbo.Scores (Id,Points) VALUES (1,7)",session).RowsAffected);

        var previous=commands.Select(command=>Verify(command,typeof(int),7)).ToArray();
        var id=database.RuntimeSql.FindTable("dbo","Scores")!.ObjectId;
        execution.Execute("DROP TABLE dbo.Scores",session);
        execution.Execute("CREATE TABLE dbo.Scores (Id int NOT NULL PRIMARY KEY, Points bigint NOT NULL)",session);
        Assert.True(database.RuntimeSql.FindTable("dbo","Scores")!.ObjectId>id);
        Assert.Equal(1,execution.Execute("INSERT INTO dbo.Scores (Id,Points) VALUES (1,3000000000)",session).RowsAffected);
        for(var index=0;index<commands.Length;index++){
            var current=Verify(commands[index],typeof(long),3000000000);
            Assert.False(previous[index].IsCurrent);
            Assert.NotSame(previous[index],current);
        }
        using(var statements=execution.Exec(
            "SELECT Points FROM dbo.Scores; INSERT INTO dbo.Scores (Id, Points) SELECT Id + 1, Points - @delta FROM dbo.Scores;",
            session,[new("@delta",SqlType.Int,false)],new Dictionary<string,object?>{{"@delta",5}}).GetEnumerator()){
            Assert.True(statements.MoveNext());
            Assert.Equal(3000000000L,Assert.Single(statements.Current.Rows)[0]);
            Assert.True(statements.MoveNext());
            Assert.Equal(1,statements.Current.RowsAffected);
            Assert.False(statements.MoveNext());
        }
        var copied=Assert.Single(execution.Exec("SELECT Points FROM dbo.Scores WHERE Id=2",session));
        Assert.Equal(2999999995L,Assert.Single(copied.Rows)[0]);

        SqlQueryPlan Verify((SqlDialect Dialect,string Marker,string Parameter) command,Type resultType,long points){
            var sql="SELECT Points, Points + "+command.Marker+" AS Adjusted FROM dbo.Scores";
            SqlParameter[] parameters=[new(command.Parameter,SqlType.Int,false)];
            var first=Prepare(parameters);
            Assert.Contains("operations[0](leaves[1](row), leaves[2](row))",first.GeneratedCSharp);
            var nested=Prepare(parameters,sql.Replace(" AS Adjusted"," + Points AS Adjusted",StringComparison.Ordinal));
            Assert.Contains("operations[0](operations[1]",nested.GeneratedCSharp);
            Assert.NotEqual(first.GeneratedCSharp,nested.GeneratedCSharp);
            foreach(var delta in new[]{4,9}){
                var values=new Dictionary<string,object?>{{command.Parameter,delta}};
                var result=Assert.Single(execution.Exec(sql,session,parameters,values,command.Dialect));
                Assert.Equal(resultType,result.Columns[0].ClrType);
                var row=Assert.Single(result.Rows);
                Assert.Equal(points,Convert.ToInt64(row[0],global::System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(points+delta,Convert.ToInt64(row[1],global::System.Globalization.CultureInfo.InvariantCulture));
                Assert.Same(first,Prepare(parameters));
            }
            SqlParameter[] different=[new(command.Parameter,SqlType.BigInt,false)];
            Assert.NotSame(first,Prepare(different));
            const string aggregateSql="SELECT Id, SUM(Points) AS Total FROM dbo.Scores GROUP BY Id";
            // 行を並べ替えずに集計できる文は、生成した C# を使わない。重複を除く集計は、並べ替えた行を生成した C# で集計する
            Assert.Null(Prepare([],aggregateSql).GeneratedCSharp);
            Assert.Contains("SqlGrouping",Prepare([],"SELECT Id, SUM(DISTINCT Points) AS Total FROM dbo.Scores GROUP BY Id").GeneratedCSharp,StringComparison.Ordinal);
            var aggregated=Assert.Single(Assert.Single(execution.Exec(aggregateSql,session,dialect:command.Dialect)).Rows);
            Assert.Equal(points,Convert.ToInt64(aggregated[1],global::System.Globalization.CultureInfo.InvariantCulture));
            return first;

            SqlQueryPlan Prepare(SqlParameter[] inputs,string? statement=null){
                statement??=sql;
                if(command.Dialect==SqlDialect.SqlServer){return plans.PrepareExecCSharp(statement,"scores",inputs);}
                var syntax=Assert.IsType<SqlSelectStatementSyntax>(Assert.Single(new SqlParserCsAdapter().Parse(statement,command.Dialect).Statements));
                return plans.PrepareExecSelect(statement,"scores",command.Dialect,inputs,syntax.Query,1);
            }
        }
    }

    [Fact,Trait("Category","Integration")]
    public void AdapterCanReadOneRuntimeTableWithoutMaterializingTheCatalog(){
        using var database=new RuntimeSqlGeneratedRoot(Options());
        const int tableCount=256;
        var runtime=database.RuntimeSql;
        using(var transaction=runtime.BeginTransaction()){
            var columns=Columns();
            for(var index=0;index<tableCount;index++){runtime.CreateTable("dbo",$"Runtime_{index}",columns);}
            transaction.Commit();
        }
        var adapter=new InProcessDatabaseAdapter(database);
        static bool IsRuntime(TableMetadata table)=>table.TableName.StartsWith("Runtime_",StringComparison.Ordinal);
        _=adapter.EnumerateTables().First(IsRuntime);
        _=adapter.GetTables();
        var beforeFirst=GC.GetAllocatedBytesForCurrentThread();
        var first=adapter.EnumerateTables().First(IsRuntime);
        var firstBytes=GC.GetAllocatedBytesForCurrentThread()-beforeFirst;
        var beforeAll=GC.GetAllocatedBytesForCurrentThread();
        var all=adapter.GetTables();
        var allBytes=GC.GetAllocatedBytesForCurrentThread()-beforeAll;
        Assert.Contains(all,table=>table.TableName=="TypedOrders");
        Assert.Equal(tableCount,all.Count(IsRuntime));
        Assert.Equal(all.First(IsRuntime).TableName,first.TableName);
        Assert.Equal(all.Select(table=>table.IdentifierKey),adapter.EnumerateTables().Select(table=>table.IdentifierKey).ToArray());
        Assert.True(firstBytes*4<allBytes,$"First runtime table allocated {firstBytes} bytes; full catalog allocated {allBytes} bytes.");
    }

    [Fact,Trait("Category","Integration")]
    public void RuntimeScopeSharesGeneratedTypedTransactionAndRecovery(){
        var options=Options();using(var first=new RuntimeSqlGeneratedRoot(options)){}using(var db=new RuntimeSqlGeneratedRoot(options)){
            var api=db.RuntimeSql;using(var tx=api.BeginTransaction()){db.dbo.TypedOrders.Insert(new(11,"typed",1));api.CreateTable("dbo","t",[..Columns(),new("required","nvarchar",false,Length:8)]);api.InsertRow("dbo","t",[7,"seven",12.34m,"value"]);tx.Commit();Assert.Throws<InvalidOperationException>(()=>api.DropTable("dbo","t"));}
            using(var tx=api.BeginTransaction()){Assert.True(db.dbo.TypedOrders.Update(new(11),static _=>new(11,"rollback",2)));api.DropTable("dbo","t");tx.Rollback();}
            using var read=db.BeginReadSession();Assert.Equal("typed",db.dbo.TypedOrders[new(11)].Name);Assert.Single(api.ReadRows("dbo","t",api.SchemaRevision));
            var definitions=db.DefinitionSchema.Columns;
            Assert.Contains(definitions,column=>column.Schema=="dbo"&&column.TableName=="TypedOrders"&&column.MemberName=="Name"&&column.ClrType==typeof(string));
            Assert.Contains(definitions,column=>column.Schema=="dbo"&&column.TableName=="t"&&column.ColumnName=="id"&&column.OrdinalPosition==1&&column.ClrType==typeof(int));
            Assert.Contains(definitions,column=>column.TableName=="t"&&column.ColumnName=="title"&&column.IsNullable);
        }
        using(var reopened=new RuntimeSqlGeneratedRoot(options)){
            using var read=reopened.BeginReadSession();
            Assert.Equal("typed",reopened.dbo.TypedOrders[new(11)].Name);
            Assert.Single(reopened.RuntimeSql.ReadRows("dbo","t",reopened.RuntimeSql.SchemaRevision));
            var rowType=reopened.RuntimeSql.FindTable("dbo","t")!.RowType;
            var nullability=new global::System.Reflection.NullabilityInfoContext();
            Assert.Equal(global::System.Reflection.NullabilityState.Nullable,nullability.Create(rowType.GetProperty("title")!).ReadState);
            Assert.Equal(global::System.Reflection.NullabilityState.NotNull,nullability.Create(rowType.GetProperty("required")!).ReadState);
            Assert.Contains(reopened.DefinitionSchema.Columns,column=>column.TableName=="t"&&column.ColumnName=="required"&&!column.IsNullable);
        }
    }
    [Fact]
    public void StandaloneDropRejectsRegisteredSqlDependenciesAndIgnoresCteNames(){
        using var database=new RuntimeSqlCatalogFixture(DatabaseContainerOptions.InMemory with{
            IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20
        });
        var catalog=database.RuntimeSql;
        using(var change=catalog.BeginTransaction()){
            catalog.CreateTable("dbo","Scores",[new("Id","int",false,IsPrimaryKey:true)]);
            catalog.CreateTable("dbo","Shadow",[new("Id","int",false,IsPrimaryKey:true)]);
            change.Commit();
        }
        var adapter=new InProcessDatabaseAdapter(database);
        var registry=new DatabaseRegistry();
        var columns=new[]{new SqlColumn("Id",new SqlType("int",typeof(int)),false,null,0)};
        registry.Register("fixture",adapter,views:[
            new("dbo","Dependents","CREATE VIEW dbo.Dependents AS SELECT Id FROM Scores",columns),
            new("dbo","CteOnly","CREATE VIEW dbo.CteOnly AS WITH Shadow AS (SELECT 7 AS Id) SELECT Id FROM Shadow",columns)
        ],routines:[new("dbo","Reader","CREATE PROCEDURE dbo.Reader AS SELECT Id FROM fixture.dbo.Scores")]);
        var engine=new SqlExecutionEngine(registry);
        using var session=new SessionContext(364,"fixture");
        var denied=Assert.Throws<SqlQueryException>(()=>engine.Execute("DROP TABLE dbo.Scores",session));
        Assert.Equal(3729,denied.Number);
        Assert.Contains("fixture.dbo.Dependents",denied.Message);
        Assert.Contains("fixture.dbo.Reader",denied.Message);
        Assert.NotNull(catalog.FindTable("dbo","Scores"));
        _=engine.Execute("DROP TABLE dbo.Shadow",session);
        Assert.Null(catalog.FindTable("dbo","Shadow"));
    }

    [Fact,Trait("Category","Integration")]
    public void RuntimeTextInputUsesTypedParsersAndPreservesRowsAfterInvalidInput(){
        var options=Options();long rowId;
        using(var database=new RuntimeSqlCatalogFixture(options)){
            var api=database.RuntimeSql;
            using var transaction=api.BeginTransaction();
            var table=api.CreateTable("dbo","t",[.. Columns(),new("enabled","bit",true),new("bytes","varbinary",true,Length:8),new("total","bigint",true)]);
            Assert.Equal(typeof(int),table.RowType.GetMethod("ParseText_0")!.ReturnType);
            Assert.Equal(typeof(bool?),table.RowType.GetMethod("ParseText_3")!.ReturnType);
            rowId=api.InsertRowFromText("dbo","t",["7","","12.34","true","AQI=","2147483648"]);
            Assert.Throws<InvalidOperationException>(()=>api.InsertRowFromText("dbo","t",["7","","99.99",null,null,null]));
            var error=Assert.Throws<InvalidOperationException>(()=>api.UpdateRowFromText("dbo","t",rowId,["7","changed","",null,null,null]));
            Assert.Contains("price",error.Message);
            var original=api.ReadRow("dbo","t",rowId,api.SchemaRevision);
            Assert.Equal("",original.GetValue(1));
            Assert.Equal(12.34m,original.GetValue(2));
            Assert.Equal(true,original.GetValue(3));
            Assert.Equal(new byte[]{1,2},Assert.IsType<byte[]>(original.GetValue(4)));
            Assert.Equal(2147483648L,original.GetValue(5));
            transaction.Commit();
        }
        using(var database=new RuntimeSqlCatalogFixture(options)){
            var api=database.RuntimeSql;
            using var transaction=api.BeginTransaction();
            api.UpdateRowFromText("dbo","t",rowId,["7",null,"2.50",null,null,null]);
            var updated=api.ReadRow("dbo","t",rowId,api.SchemaRevision);
            Assert.Null(updated.GetValue(1));
            Assert.Equal(2.50m,updated.GetValue(2));
            Assert.Null(updated.GetValue(3));
            transaction.Commit();
        }
    }

    [Fact,Trait("Category","Integration")]
    public async Task SchemaAndRowsBecomeVisibleTogetherOnCommit(){
        using var db=new RuntimeSqlCatalogFixture(Options());var api=db.RuntimeSql;var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);Task<(long Revision,int Count)> reader;
        using(var tx=api.BeginTransaction()){
            api.CreateTable("dbo","t",Columns());api.InsertRow("dbo","t",[1,"a",1m]);
            using(ExecutionContext.SuppressFlow()){reader=Task.Run(()=>{started.SetResult();var revision=api.SchemaRevision;return(revision,api.ReadRows("dbo","t",revision).Count());});}
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));Assert.NotSame(reader,await Task.WhenAny(reader,Task.Delay(200)));tx.Commit();
        }
        var observed=await reader.WaitAsync(TimeSpan.FromSeconds(10));Assert.Equal(1,observed.Revision);Assert.Equal(1,observed.Count);
    }
    [Fact,Trait("Category","Integration")]
    public void CorruptRowPayloadIsRejected(){
        using var db=new RuntimeSqlCatalogFixture(Options());var api=db.RuntimeSql;long id,objectId;
        using(var tx=api.BeginTransaction()){objectId=api.CreateTable("dbo","t",Columns()).ObjectId;id=api.InsertRow("dbo","t",[1,"a",1m]);tx.Commit();}
        var field=typeof(RuntimeSqlCatalog).GetField("rows",global::System.Reflection.BindingFlags.Instance|global::System.Reflection.BindingFlags.NonPublic)!;var table=field.GetValue(api)!;var types=table.GetType().GetGenericArguments();var key=Activator.CreateInstance(types[0],objectId,id)!;var item=table.GetType().GetProperty("Item")!;var record=item.GetValue(table,[key])!;var original=((byte[])types[1].GetProperty("Payload")!.GetValue(record)!).ToArray();
        var wrongVersion=original.ToArray();wrongVersion[0]=2;var wrongTag=original.ToArray();wrongTag[8]=2;
        foreach(var invalid in new[]{wrongVersion,wrongTag,original[..^1],original.Concat(new byte[]{0}).ToArray()}){
            using(var tx=db.BeginTransaction()){item.SetValue(table,Activator.CreateInstance(types[1],key,invalid),[key]);tx.Commit();}
            Assert.Throws<InvalidDataException>(()=>api.ReadRows("dbo","t",api.SchemaRevision).ToArray());
            using(var tx=db.BeginTransaction()){item.SetValue(table,Activator.CreateInstance(types[1],key,original),[key]);tx.Commit();}
        }
        Assert.Equal(new object?[]{1,"a",1m},Assert.Single(api.ReadRows("dbo","t",api.SchemaRevision)).Values);
    }

    [Fact,Trait("Category","Integration")]
    public void ExplicitLegacyMigrationBacksUpAndPreservesTheTableAndRows(){
        var options=Options();
        var backup=options.StorageDirectory+"-backup";
        var currentBackup=options.StorageDirectory+"-current-backup";
        var retry=options.StorageDirectory+"-retry";
        long tableId,rowId;
        Guid migratedModule;
        using(var db=new RuntimeSqlCatalogFixture(options)){
            var api=db.RuntimeSql;
            using(var transaction=api.BeginTransaction()){
                tableId=api.CreateTable("dbo","Legacy",Columns()).ObjectId;
                rowId=api.InsertRow("dbo","Legacy",[7,"seven",12.34m]);
                api.CreateTable("dbo","Current",Columns());
                transaction.Commit();
            }
            using(var transaction=api.BeginTransaction()){
                api.AddNullableColumn("dbo","Current",new("note","nvarchar",true,Length:5));
                transaction.Commit();
            }
            RewriteWithoutAssembly(db,tableId);
            var oldType=api.FindTable("dbo","Legacy")!.RowType;
            Assert.True(oldType.Assembly.IsDynamic);
            Assert.Throws<IOException>(()=>api.MigrateLegacyRowTypes(options.StorageDirectory!));
            Assert.Same(oldType,api.FindTable("dbo","Legacy")!.RowType);
            Assert.Equal(1,api.MigrateLegacyRowTypes(backup));
            Assert.Equal(0,api.MigrateLegacyRowTypes(retry));
            Assert.False(Directory.Exists(retry));
            var table=api.FindTable("dbo","Legacy")!;
            Assert.Equal(tableId,table.ObjectId);
            Assert.False(table.RowType.Assembly.IsDynamic);
            migratedModule=table.RowType.Module.ModuleVersionId;
            var row=Assert.Single(api.ReadRows("dbo","Legacy",api.SchemaRevision));
            Assert.Equal(rowId,row.RowId);
            Assert.Equal(new object?[]{7,"seven",12.34m},row.Values);
            api.BackupTo(currentBackup);
        }
        Assert.False(File.Exists(Path.Combine(backup,"dbo.Legacy.dll")));
        Assert.True(File.Exists(Path.Combine(backup,"dbo.Current.dll")));
        Assert.False(Directory.Exists(Path.Combine(backup,"generations")));
        using(var restored=new RuntimeSqlCatalogFixture(options with{StorageDirectory=backup,TemporaryDirectory=Path.Combine(backup,"scratch")})){
            var api=restored.RuntimeSql;
            Assert.Equal(tableId,api.FindTable("dbo","Legacy")!.ObjectId);
            Assert.True(api.FindTable("dbo","Legacy")!.RowType.Assembly.IsDynamic);
            Assert.Equal(new object?[]{7,"seven",12.34m},Assert.Single(api.ReadRows("dbo","Legacy",api.SchemaRevision)).Values);
        }
        using(var restored=new RuntimeSqlCatalogFixture(options with{StorageDirectory=currentBackup,TemporaryDirectory=Path.Combine(currentBackup,"scratch")})){
            var api=restored.RuntimeSql;
            Assert.Equal(migratedModule,api.FindTable("dbo","Legacy")!.RowType.Module.ModuleVersionId);
            Assert.Equal(rowId,Assert.Single(api.ReadRows("dbo","Legacy",api.SchemaRevision)).RowId);
        }
        using var reopened=new RuntimeSqlCatalogFixture(options);
        Assert.Equal(migratedModule,reopened.RuntimeSql.FindTable("dbo","Legacy")!.RowType.Module.ModuleVersionId);

        static void RewriteWithoutAssembly(RuntimeSqlCatalogFixture database,long id){
            var legacy=database.RuntimeSql.Tables.Single(table=>table.ObjectId==id);
            var field=typeof(RuntimeSqlCatalog).GetField("catalog",global::System.Reflection.BindingFlags.Instance|global::System.Reflection.BindingFlags.NonPublic)!;
            var table=field.GetValue(database.RuntimeSql)!;
            var types=table.GetType().GetGenericArguments();
            var key=Activator.CreateInstance(types[0],id)!;
            var item=table.GetType().GetProperty("Item")!;
            var record=item.GetValue(table,[key])!;
            var payload=(byte[])types[1].GetProperty("Payload")!.GetValue(record)!;
            Assert.Equal(0x32445253,global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload));
            var json=global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{
                Version=1,legacy.ObjectId,legacy.Schema,legacy.Name,legacy.Columns,Dropped=false
            });
            var stateKey=Activator.CreateInstance(types[0],0L)!;
            var stateRecord=item.GetValue(table,[stateKey])!;
            var state=(byte[])types[1].GetProperty("Payload")!.GetValue(stateRecord)!;
            Assert.Equal(0x32535253,global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(state));
            var legacyState=global::System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{
                Version=1,
                NextObjectId=global::System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(state.AsSpan(4)),
                NextRowId=global::System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(state.AsSpan(12)),
                Revision=global::System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(state.AsSpan(20))
            });
            using var transaction=database.BeginTransaction();
            item.SetValue(table,Activator.CreateInstance(types[1],key,json),[key]);
            item.SetValue(table,Activator.CreateInstance(types[1],stateKey,legacyState),[stateKey]);
            transaction.Commit();
        }
    }

    [Fact,Trait("Category","Integration")]
    public async Task CheckpointCollectsRetiredDllAfterRuntimeReferencesEnd(){
        var options=Options();
        var backup=options.StorageDirectory+"-before-alter";
        var (unload,archive,module)=RetireWhileReadersHoldTheType(options,backup);
        for(var attempt=0;attempt<10&&unload.IsAlive;attempt++){
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Assert.False(unload.IsAlive);
        using(var database=new RuntimeSqlCatalogFixture(options)){
            await database.CheckpointTransactionsAsync();
            Assert.False(File.Exists(archive));
            var api=database.RuntimeSql;
            Assert.Equal(new object?[]{7,"seven",12.34m,null},Assert.Single(api.ReadRows("dbo","t",api.SchemaRevision)).Values);
        }
        using var restored=new RuntimeSqlCatalogFixture(options with{StorageDirectory=backup,TemporaryDirectory=Path.Combine(backup,"scratch")});
        Assert.Equal(module,restored.RuntimeSql.FindTable("dbo","t")!.RowType.Module.ModuleVersionId);
        Assert.Equal(new object?[]{7,"seven",12.34m},Assert.Single(restored.RuntimeSql.ReadRows("dbo","t",restored.RuntimeSql.SchemaRevision)).Values);
    }

    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Unload,string Archive,Guid Module) RetireWhileReadersHoldTheType(DatabaseContainerOptions options,string backup){
        Type type;
        RuntimeSqlRow row;
        WeakReference unload;
        string archive;
        using(var database=new RuntimeSqlCatalogFixture(options)){
            var api=database.RuntimeSql;
            using(var transaction=api.BeginTransaction()){
                api.CreateTable("dbo","t",Columns());
                api.InsertRow("dbo","t",[7,"seven",12.34m]);
                transaction.Commit();
            }
            type=api.FindTable("dbo","t")!.RowType;
            row=Assert.Single(api.ReadRows("dbo","t",api.SchemaRevision));
            unload=new(global::System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(type.Assembly)!,trackResurrection:true);
            var generation=type.Assembly.GetName().Name!.Split('.')[^1];
            archive=Path.Combine(options.StorageDirectory!,"generations",generation,"dbo.t.dll");
            api.BackupTo(backup);
            using(var transaction=api.BeginTransaction()){
                api.AddNullableColumn("dbo","t",new("note","nvarchar",true,Length:5));
                transaction.Commit();
            }
            database.CheckpointTransactionsAsync().AsTask().GetAwaiter().GetResult();
            Assert.True(File.Exists(archive));
        }
        using(var database=new RuntimeSqlCatalogFixture(options)){
            database.CheckpointTransactionsAsync().AsTask().GetAwaiter().GetResult();
            Assert.True(File.Exists(archive));
            Assert.Equal(7,row.GetValue(0));
        }
        GC.KeepAlive(row);
        return(unload,archive,type.Module.ModuleVersionId);
    }

    [Fact]
    public void DefinitionSchemaReadsTheActiveRuntimeType(){
        using var db=new RuntimeSqlCatalogFixture(Options());
        var catalog=db.RuntimeSql;
        using var transaction=catalog.BeginTransaction();
        var table=catalog.CreateTable("dbo","t",Columns());
        var columns=db.DefinitionSchema.Columns.Where(column=>column.TableName=="t").ToArray();
        Assert.Equal(new[]{"id","title","price"},columns.Select(column=>column.ColumnName));
        Assert.Equal(table.RowType.GetProperty("title")!.PropertyType,columns[1].ClrType);
        Assert.True(columns[1].IsNullable);
        Assert.False(columns[0].IsNullable);
        transaction.Rollback();
        transaction.Dispose();
        Assert.DoesNotContain(db.DefinitionSchema.Columns,column=>column.TableName=="t");
    }

    private static DatabaseContainerOptions Options(){var root=Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT");if(string.IsNullOrWhiteSpace(root)||!Path.IsPathFullyQualified(root)||(OperatingSystem.IsWindows()&&!(root.StartsWith("D:\\",StringComparison.OrdinalIgnoreCase)||root.StartsWith("F:\\",StringComparison.OrdinalIgnoreCase)))){throw new InvalidOperationException("An absolute D: or F: test root is required.");}var path=Path.Combine(root,"runtime-sql-api-"+Guid.NewGuid().ToString("N"));return DatabaseContainerOptions.OnStorage(path) with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20,TemporaryDirectory=Path.Combine(path,"scratch")};}
    private static RuntimeSqlColumn[] Columns()=>[new("id","int",false,IsPrimaryKey:true),new("title","nvarchar",true,Length:8,Collation:"Japanese_CI_AS"),new("price","decimal",false,Precision:5,Scale:2)];
    [Fact,Trait("Category","Integration")]
    public void TransactionsRecoveryAlterAndRecreate(){
        var options=Options();long objectId,rowId,revision;
        Guid committedModule;
        string committedAssembly,committedGeneration,initialGeneration;
        using(var db=new RuntimeSqlCatalogFixture(options)){
            var api=db.RuntimeSql;Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","t",Columns()));
            using(var legacy=db.BeginTransaction()){Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","t",Columns()));legacy.Rollback();}
            using(var transaction=api.BeginTransaction()){
                objectId=api.CreateTable("dbo","t",Columns()).ObjectId;rowId=api.InsertRow("dbo","t",[7,"seven",12.34m]);Assert.Equal(1,api.SchemaRevision);transaction.Commit();
            }
            revision=api.SchemaRevision;Assert.Equal(1,revision);Assert.Equal("Japanese_CI_AS",api.FindTable("dbo","t")!.Columns[1].Collation);Assert.Equal(objectId,api.FindTable("DBO","T")!.ObjectId);Assert.Single(api.Tables);
            var first=Assert.Single(api.ReadRows("dbo","t",revision));Assert.Equal(rowId,first.RowId);Assert.Equal(new object?[]{7,"seven",12.34m},first.Values);
            var rowType=api.FindTable("dbo","t")!.RowType;
            initialGeneration=rowType.Assembly.GetName().Name!.Split('.')[^1];
            var initialAssembly=Path.Combine(options.StorageDirectory!,"dbo.t.dll");
            Assert.True(File.Exists(initialAssembly));
            Assert.IsType(rowType,first.Record);
            Assert.Equal(typeof(int),rowType.GetProperty("id")!.PropertyType);
            Assert.Equal(7,rowType.GetProperty("id")!.GetValue(first.Record));
            using(var tx=api.BeginTransaction()){using var cursor=api.ReadRows("dbo","t",revision).GetEnumerator();Assert.True(cursor.MoveNext());api.AddNullableColumn("dbo","t",new("note","nvarchar",true,Length:5));Assert.Throws<InvalidOperationException>(()=>cursor.MoveNext());api.UpdateRow("dbo","t",rowId,[7,"changed",12.34m,"x"]);tx.Rollback();}
            Assert.Equal(revision,api.SchemaRevision);Assert.Equal(new object?[]{7,"seven",12.34m},Assert.Single(api.ReadRows("dbo","t",revision)).Values);
            using(var tx=api.BeginTransaction()){api.AddNullableColumn("dbo","t",new("note","nvarchar",true,Length:5));tx.Commit();}
            Assert.Throws<InvalidOperationException>(()=>api.ReadRows("dbo","t",revision).ToArray());revision=api.SchemaRevision;Assert.Equal(new object?[]{7,"seven",12.34m,null},Assert.Single(api.ReadRows("dbo","t",revision)).Values);
            committedModule=api.FindTable("dbo","t")!.RowType.Module.ModuleVersionId;
            committedGeneration=api.FindTable("dbo","t")!.RowType.Assembly.GetName().Name!.Split('.')[^1];
            committedAssembly=initialAssembly;
            Assert.True(File.Exists(Path.Combine(options.StorageDirectory!,"generations",initialGeneration,"dbo.t.dll")));
        }
        // 配置を確定する前に停止した状態を、試験用DBのファイルで再現する。
        var registration=Path.Combine(options.StorageDirectory!,"generations",committedGeneration,"published.ref");
        if(OperatingSystem.IsWindows()){Assert.True(File.Exists(registration));File.Delete(registration);}
        var stagedDirectory=Path.Combine(options.StorageDirectory!,"staging",committedGeneration);
        Directory.CreateDirectory(stagedDirectory);
        var stagedAssembly=Path.Combine(stagedDirectory,"Row_"+objectId+".dll");
        File.Move(committedAssembly,stagedAssembly,overwrite:true);
        File.Copy(Path.Combine(options.StorageDirectory!,"generations",initialGeneration,"dbo.t.dll"),committedAssembly);
        var stagedBackup=options.StorageDirectory+"-staged-backup";
        using(var db=new RuntimeSqlCatalogFixture(options)){
            var api=db.RuntimeSql;
            api.BackupTo(stagedBackup);
            Assert.Equal(revision,api.SchemaRevision);Assert.Equal(objectId,api.FindTable("dbo","t")!.ObjectId);Assert.Equal(new object?[]{7,"seven",12.34m,null},Assert.Single(api.ReadRows("dbo","t",revision)).Values);
            Assert.Equal(committedModule,api.FindTable("dbo","t")!.RowType.Module.ModuleVersionId);
            Assert.True(File.Exists(committedAssembly));
            if(OperatingSystem.IsWindows()){Assert.True(File.Exists(registration));Assert.False(File.Exists(stagedAssembly));}
        }
        using(var restored=new RuntimeSqlCatalogFixture(options with{StorageDirectory=stagedBackup,TemporaryDirectory=Path.Combine(stagedBackup,"scratch")})){
            var api=restored.RuntimeSql;
            Assert.Equal(committedModule,api.FindTable("dbo","t")!.RowType.Module.ModuleVersionId);
            Assert.Equal(new object?[]{7,"seven",12.34m,null},Assert.Single(api.ReadRows("dbo","t",api.SchemaRevision)).Values);
        }
        if(OperatingSystem.IsWindows()){
            File.Copy(committedAssembly,stagedAssembly,overwrite:true);
            File.Delete(registration);
        }
        // DB直下を置き換えた後、登録先の切替前に止まった状態も同じ世代から復旧する。
        using(var db=new RuntimeSqlCatalogFixture(options)){
            var api=db.RuntimeSql;
            Assert.Equal(committedModule,api.FindTable("dbo","t")!.RowType.Module.ModuleVersionId);
            if(OperatingSystem.IsWindows()){Assert.True(File.Exists(registration));Assert.False(File.Exists(stagedAssembly));}
            using(var tx=api.BeginTransaction()){api.DropTable("dbo","t");var replacement=api.CreateTable("dbo","t",Columns());Assert.True(replacement.ObjectId>objectId);tx.Commit();}
            Assert.Empty(api.ReadRows("dbo","t",api.SchemaRevision));
        }
        using(var reopened=new RuntimeSqlCatalogFixture(options)){Assert.Empty(reopened.RuntimeSql.ReadRows("dbo","t",reopened.RuntimeSql.SchemaRevision));Assert.True(reopened.RuntimeSql.FindTable("dbo","t")!.ObjectId>objectId);}
    }
    [Fact,Trait("Category","Integration")]
    public void UnsafeAndReservedIdentifiersKeepTheirSqlNameAndUseIdPaths(){
        var options=Options();
        using var db=new RuntimeSqlCatalogFixture(options);
        var api=db.RuntimeSql;
        var collision=Path.Combine(options.StorageDirectory!,"Occupied.dll");
        File.WriteAllText(collision,"another file");
        var names=new[]{"abc def","a/b","CON","Database","Occupied"};
        var ids=new List<long>();
        using(var transaction=api.BeginTransaction()){
            foreach(var name in names){ids.Add(api.CreateTable("",name,Columns()).ObjectId);}
            api.CreateTable("dbo","注文",Columns());
            transaction.Commit();
        }
        foreach(var (name,id) in names.Zip(ids)){
            Assert.Equal(name,api.FindTable("",name)!.Name);
            Assert.True(File.Exists(Path.Combine(options.StorageDirectory!,"RuntimeRow."+id+".dll")));
        }
        Assert.False(File.Exists(Path.Combine(options.StorageDirectory!,"Database.dll")));
        Assert.Equal("another file",File.ReadAllText(collision));
        Assert.True(File.Exists(Path.Combine(options.StorageDirectory!,"dbo.注文.dll")));
    }

    [Fact,Trait("Category","Integration")]
    public void ConstraintsAndNoPrimaryKeyDuplicates(){
        using var db=new RuntimeSqlCatalogFixture(Options());var api=db.RuntimeSql;
        using(var tx=api.BeginTransaction()){
            api.CreateTable("dbo","t",Columns());var id=api.InsertRow("dbo","t",[1,"a",1.23m]);
            Assert.Throws<InvalidOperationException>(()=>api.InsertRow("dbo","t",[1,"b",1.23m]));Assert.Throws<InvalidOperationException>(()=>api.InsertRow("dbo","t",[null,"b",1.23m]));
            Assert.Throws<InvalidOperationException>(()=>api.InsertRow("dbo","t",[2,"123456789",1.23m]));Assert.Throws<InvalidOperationException>(()=>api.InsertRow("dbo","t",[2,"a",1.234m]));Assert.Throws<InvalidOperationException>(()=>api.InsertRow("dbo","t",[2,"a",1000m]));
            Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","T",Columns()));Assert.Throws<InvalidOperationException>(()=>api.AddNullableColumn("dbo","t",new("ID","int",true)));Assert.Throws<InvalidOperationException>(()=>api.AddNullableColumn("dbo","t",new("required","int",false)));
            Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","bad",[new("x","date",false)]));Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","bad",[new("x","nvarchar",true,Length:4001)]));Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","bad",[new("x","varbinary",true,Length:8001)]));Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","bad",[new("x","int",false,Collation:"Japanese_CI_AS")]));Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","bad",[new("x","nvarchar",true,Length:8,Collation:"unsupported")]));Assert.Throws<InvalidOperationException>(()=>api.CreateTable("dbo","bad",[new("x","nvarchar",false,Length:8,IsPrimaryKey:true)]));
            api.CreateTable("dbo","duplicates",[new("x","int",true)]);api.InsertRow("dbo","duplicates",[1]);api.InsertRow("dbo","duplicates",[1]);api.InsertRow("dbo","duplicates",[null]);
            api.UpdateRow("dbo","t",id,[1,"ok",2.00m]);tx.Commit();
        }
        Assert.Equal(3,api.ReadRows("dbo","duplicates",api.SchemaRevision).Count());Assert.Equal("ok",Assert.Single(api.ReadRows("dbo","t",api.SchemaRevision)).Values[1]);
        var deleteId=api.ReadRows("dbo","duplicates",api.SchemaRevision).First().RowId;using(var tx=api.BeginTransaction()){api.DeleteRow("dbo","duplicates",deleteId);tx.Rollback();}Assert.Equal(3,api.ReadRows("dbo","duplicates",api.SchemaRevision).Count());
        using(var tx=api.BeginTransaction()){api.DeleteRow("dbo","duplicates",deleteId);tx.Commit();}Assert.Equal(2,api.ReadRows("dbo","duplicates",api.SchemaRevision).Count());
    }
    [Fact,Trait("Category","Integration")]
    public void PartialBackingRegistrationReleasesStorageAfterFailure(){
        var options=Options();
        using(var first=new RuntimeSqlCatalogFixture(options)){using var tx=first.RuntimeSql.BeginTransaction();first.RuntimeSql.CreateTable("dbo","t",Columns());first.RuntimeSql.InsertRow("dbo","t",[1,"a",1m]);tx.Commit();}
        // 2 つ目の表(行)の保存したファイルをなくす。表は最初に使うときに開くので、そこで失敗し、行が黙って消えることはない
        var root=Path.Combine(options.StorageDirectory!,"store-v2");
        var rows=Path.Combine(root,"data","%7Eruntime-sql-v1.rows");
        var saved=Directory.GetFiles(rows,"*",SearchOption.AllDirectories).ToDictionary(static file=>file,File.ReadAllBytes);
        Assert.NotEmpty(saved);
        foreach(var file in saved.Keys){File.Delete(file);}
        Exception? failure=null;
        try{
            using var broken=new RuntimeSqlCatalogFixture(options);
            _=broken.RuntimeSql.ReadRows("dbo","t",broken.RuntimeSql.SchemaRevision).Count();
        }catch(InvalidDataException error){
            failure=error;
        }
        Assert.NotNull(failure);
        using(var handle=new FileStream(Path.Combine(root,"store.lock"),FileMode.Open,FileAccess.Read,FileShare.None)){}
        foreach(var pair in saved){File.WriteAllBytes(pair.Key,pair.Value);}
        using(var reopened=new RuntimeSqlCatalogFixture(options)){Assert.Single(reopened.RuntimeSql.ReadRows("dbo","t",reopened.RuntimeSql.SchemaRevision));}
    }
    [Fact,Trait("Category","Integration")]
    public void GeneratedRootDisposedBeforeFirstTransactionCanReopen(){
        var options=Options();using(var first=new RuntimeGeneratedFixture(options)){}using(var reopened=new RuntimeGeneratedFixture(options)){using(var tx=reopened.BeginTransaction()){tx.dbo.TypedOrders.Insert(new(7,"after-reopen",1));tx.Commit();}using var read=reopened.BeginReadSession();Assert.Equal("after-reopen",reopened.dbo.TypedOrders[new(7)].Name);}
    }
    [Fact,Trait("Category","Integration")]
    public void RejectsLegacyAndMismatchedStorageBeforeOpening(){
        var options=Options();Directory.CreateDirectory(options.StorageDirectory!);File.WriteAllText(Path.Combine(options.StorageDirectory!,"existing.bin"),"unchanged");
        Assert.Throws<InvalidDataException>(()=>new RuntimeSqlCatalogFixture(options));Assert.Equal("unchanged",File.ReadAllText(Path.Combine(options.StorageDirectory!,"existing.bin")));Assert.False(File.Exists(Path.Combine(options.StorageDirectory!,"runtime-sql-v1.profile")));
        var fresh=Options();using(var db=new RuntimeSqlCatalogFixture(fresh)){}Assert.Throws<InvalidDataException>(()=>new RuntimeSqlCatalogFixture(fresh,"different-schema"));
        // [保存先] メモリ上の DB は保存先の検査をせずに開ける(比較ホストも実行時 SQL をメモリで開く)。
        using(var memory=new RuntimeSqlCatalogFixture(DatabaseContainerOptions.InMemory)){}
    }
}
