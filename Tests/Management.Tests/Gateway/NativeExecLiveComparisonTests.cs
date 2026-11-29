using SqlConnection=Microsoft.Data.SqlClient.SqlConnection;
using System.Data.Common;
using MySqlConnector;
using Npgsql;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Query;

namespace Seamless.Database.Gateway.Tests;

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

public sealed class NativeExecLiveComparisonTests{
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
        using var database=new RuntimeSqlCatalogFixture(DatabaseContainerOptions.InMemory with{IndexSize=128,PageSize=4096,SegmentSize=1<<20,MemorySize=1<<20});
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

}
