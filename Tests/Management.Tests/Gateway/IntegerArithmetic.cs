using System.Globalization;
using Microsoft.Data.SqlClient;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Gateway.Sql;
using Seamless.Database.Gateway.Tests;
using Seamless.Database.Query;
using Seamless.Database.SqlServer;
using Seamless.Transactions;
using Xunit.Abstractions;

namespace Management.Tests.Gateway;

/// <summary>
/// ゲートウェイの SQL とトリガーの中で、整数の計算の答え・型・エラーの番号が SQL Server と同じことを確かめる。
/// 使い捨てのデータベースを SQL Server に作り、同じ文を両方で動かす。
/// </summary>
public sealed class IntegerArithmetic(ITestOutputHelper output){
    private static readonly string[] schema=[
        "CREATE TABLE dbo.Items(Id int NOT NULL CONSTRAINT PK_Items PRIMARY KEY,Small tinyint NOT NULL,Other tinyint NOT NULL,Middle smallint NOT NULL,Total int NOT NULL)",
        """
        CREATE TRIGGER dbo.AddItems ON dbo.Items AFTER UPDATE AS BEGIN SET NOCOUNT ON;
            IF UPDATE(Small) UPDATE dbo.Items SET dbo.Items.Total=dbo.Items.Small+dbo.Items.Other WHERE dbo.Items.Id IN (SELECT inserted.Id FROM inserted);
            IF UPDATE(Middle) UPDATE dbo.Items SET dbo.Items.Other=dbo.Items.Other+1 WHERE dbo.Items.Id IN (SELECT inserted.Id FROM inserted);
        END
        """];
    private static readonly string[] writes=[
        "INSERT dbo.Items(Id,Small,Other,Middle,Total) VALUES(1,10,200,1,0),(2,5,255,1,0),(3,5,7,1,0)",
        "UPDATE dbo.Items SET Small=20 WHERE Id=1","UPDATE dbo.Items SET Small=100 WHERE Id=1","UPDATE dbo.Items SET Middle=2 WHERE Id=2","UPDATE dbo.Items SET Middle=2",
        "UPDATE dbo.Items SET Middle=2 WHERE Id=3","UPDATE dbo.Items SET Small=Small*Other","UPDATE dbo.Items SET Small=Small+300 WHERE Id=3","UPDATE dbo.Items SET Small=-Small WHERE Id=3",
        "UPDATE dbo.Items SET Middle=Middle*Small*30000 WHERE Id=3","UPDATE dbo.Items SET Total=Small-Other","UPDATE dbo.Items SET Total=CAST(2.5 AS money)","UPDATE dbo.Items SET Total=CAST(2.5 AS decimal(5,2)) WHERE Id=2",
        "INSERT dbo.Items(Id,Small,Other,Middle,Total) VALUES(5,CAST(3.5 AS money),CAST(3.5 AS smallmoney),CAST(-3.5 AS money),3.9)","INSERT dbo.Items(Id,Small,Other,Middle,Total) SELECT 6,CAST(3.5 AS money),1,CAST(-3.5 AS smallmoney),CAST(2.5 AS money)",
        "INSERT dbo.Items(Id,Small,Other,Middle,Total) VALUES(7,CAST(300 AS money),0,0,0)","UPDATE dbo.Items SET Total=CAST(3000000000 AS money)","INSERT dbo.Items(Id,Small,Other,Middle,Total) VALUES(4,256,0,0,0)"];

    [ExternalSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivesTheAnswersOfSqlServer(bool versioned){
        var name="SeamlessIntegers_"+Guid.NewGuid().ToString("N");
        var connection=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){InitialCatalog="master",Pooling=false};
        await using var master=new SqlConnection(connection.ConnectionString);
        await master.OpenAsync();
        await Run(master,$"CREATE DATABASE [{name}] COLLATE SQL_Latin1_General_CP1_CI_AS");
        try{
            connection.InitialCatalog=name;
            await using var real=new SqlConnection(connection.ConnectionString);
            await real.OpenAsync();
            foreach(var statement in schema){await Run(real,statement);}
            var catalog=await new SqlServerCatalogReader(connection.ConnectionString).ReadForTransferAsync();
            var options=GatewayVersionedTransactions.Options() with{ManagedMemoryLimitBytes=256L<<20};
            if(!versioned){options=options with{TransactionHistory=null,TransactionConcurrency=TransactionConcurrencyMode.Exclusive};}
            var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_TEST_DATA_ROOT")!,"integers-"+Guid.NewGuid().ToString("N"));
            using var host=await GatewayDatabaseHost.OpenAsync(Path.Combine(root,"data"),GeneratedAssemblyBuilderTests.Compiler(root,Path.Combine(root,"cache")),options,[catalog]);
            var engine=new SqlExecutionEngine(host.Databases);
            using var session=new SessionContext(327,name);
            var different=new List<string>();
            foreach(var sql in versioned?writes:[..Expressions(),..writes]){
                foreach(var statement in sql.StartsWith("SELECT",StringComparison.Ordinal)?new[]{sql}:[sql,"SELECT * FROM dbo.Items ORDER BY Id"]){
                    var (expected,actual)=(await OnSqlServer(real,statement),OnGateway(engine,session,statement));
                    if(expected!=actual){different.Add($"{statement}\n  SQL Server {expected}\n  Seamless   {actual}");}
                }
            }
            foreach(var line in different){output.WriteLine(line);}
            Assert.True(different.Count==0,string.Join("\n",different));
        }finally{
            await Run(master,$"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;DROP DATABASE [{name}]");
        }
    }
    private static IEnumerable<string> Expressions(){
        (string Name,string Least,string Most)[] types=[("bit","0","1"),("tinyint","0","255"),("smallint","-32768","32767"),("int","-2147483648","2147483647"),("bigint","-9223372036854775808","9223372036854775807")];
        foreach(var type in types){
            foreach(var value in new[]{type.Least,"1",type.Most}){
                yield return $"SELECT -CAST({value} AS {type.Name}) AS v";
                yield return $"SELECT ~CAST({value} AS {type.Name}) AS v";
            }
            foreach(var other in types){
                foreach(var operation in "+-*/%&|^"){
                    foreach(var (left,right) in new[]{(type.Most,other.Most),(type.Least,other.Least),(type.Least,"-1"),("1","1"),("1","0")}){
                        if(right=="-1"&&other.Name is "bit" or "tinyint"){continue;}
                        yield return $"SELECT CAST({left} AS {type.Name}){operation}CAST({right} AS {other.Name}) AS v";
                    }
                }
            }
        }
        foreach(var type in new[]{"tinyint","smallint","int","bigint"}){
            foreach(var source in new[]{"CAST(256 AS int)","CAST(-1 AS smallint)","CAST(40000 AS bigint)","CAST(3000000000 AS bigint)","CAST(256.5 AS decimal(9,2))","CAST(3000000000.5 AS decimal(20,2))","CAST(2.5 AS money)","CAST(-2.5 AS money)","CAST(256.5 AS money)",
                "CAST(2.7E0 AS float)","CAST(256.5E0 AS float)","CAST(9.3E18 AS float)","CAST(2.7E0 AS real)"}){yield return $"SELECT CAST({source} AS {type}) AS v";}
        }
        yield return "SELECT CAST(200 AS tinyint)+100 AS v";
        yield return "SELECT CAST(200 AS tinyint)+NULL AS v";
        foreach(var type in new[]{"tinyint","smallint","int","bigint"}){
            foreach(var source in new[]{"money","smallmoney"}){
                foreach(var value in new[]{"-0.4","-1","2.5","-2.5","255.4999","255.5","32767.5","40000"}){yield return $"SELECT CAST(CAST({value} AS {source}) AS {type}) AS v";}
            }
            yield return $"SELECT CONVERT({type},CAST(3000000000.5 AS money)) AS v";
        }
        foreach(var type in types){
            foreach(var operation in "+-*/%&|^"){yield return $"SELECT NULL{operation}CAST(1 AS {type.Name}) AS v";}
        }
    }

    private static async Task Run(SqlConnection connection,string sql){
        await using var command=new SqlCommand(sql,connection);
        await command.ExecuteNonQueryAsync();
    }
    private static async Task<string> OnSqlServer(SqlConnection connection,string sql){
        try{
            await using var command=new SqlCommand(sql,connection);
            await using var reader=await command.ExecuteReaderAsync();
            var text="";
            while(await reader.ReadAsync()){text+=string.Join("|",Enumerable.Range(0,reader.FieldCount).Select(index=>Text(reader.GetDataTypeName(index),reader.GetValue(index))))+";";}
            return text;
        }catch(SqlException error){return "エラー "+error.Number;}
    }
    private static string OnGateway(SqlExecutionEngine engine,SessionContext session,string sql){
        try{
            var text="";
            foreach(var result in engine.ExecuteBatch(sql,session)){
                foreach(var row in result.Rows){text+=string.Join("|",result.Columns.Select((column,index)=>Text(column.SqlTypeName,row[index])))+";";}
                if(result.StatementError is{} error){return "エラー "+error.Number;}
            }
            return text;
        }catch(SqlQueryException error){return "エラー "+error.Number;}
        catch(Exception error){return "例外 "+error.GetType().Name;}
    }
    private static string Text(string type,object? value)=>type+" "+(value is null or DBNull?"NULL":Convert.ToString(value,CultureInfo.InvariantCulture));
}
