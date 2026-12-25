using System.Globalization;
using Microsoft.Data.SqlClient;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;

namespace Database.Verification.Tests;

/// <summary>入れ子の集合演算を、どの製品でも同じ順に計算し、件数の指定が書いた側だけに効くこと。</summary>
public sealed class NestedSets{
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SqlServerCalculatesNestedSetsInOrder(){
        await using var connection=new SqlConnection(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION"));
        await connection.OpenAsync();
        var different=new List<string>();
        foreach(var item in All()){
            var sql="SELECT STRING_AGG(CONVERT(varchar(5),[Value]),',') WITHIN GROUP (ORDER BY [Value]) FROM ("+Write(SqlVendor.SqlServer,item.Query)+") AS every";
            await using var command=new SqlCommand(sql,connection);
            var actual=await command.ExecuteScalarAsync() as string;
            if(actual!=item.Expected){different.Add($"{item.Name}\n  {sql}\n  正解 {item.Expected}\n  SQL Server {actual??"NULL"}");}
        }
        Assert.True(different.Count==0,string.Join("\n",different));
    }
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task PostgreSqlCalculatesNestedSetsInOrder(){
        var items=All().ToArray();
        string[] expressions=[..items.Select(static item=>"(SELECT string_agg(\"Value\"::text,',' ORDER BY \"Value\"::text) FROM ("+Write(SqlVendor.PostgreSql,item.Query)+") AS every)")];
        await using var server=await PostgreSqlServer.CreateAsync([],[],expressions);
        var different=items.Zip(expressions,await server.CalculateAsync(expressions)).Where(static item=>item.First.Expected!=item.Third)
            .Select(static item=>$"{item.First.Name}\n  {item.Second}\n  正解 {item.First.Expected}\n  PostgreSQL {item.Third??"NULL"}").ToArray();
        Assert.True(different.Length==0,string.Join("\n",different));
    }

    internal static IEnumerable<(string Name,NativeQuery Query,string Expected)> All(){
        foreach(var text in new[]{false,true}){
            var kind=text?"文字 ":"数 ";
            yield return(kind+"a EXCEPT (b UNION ALL c)",Rows([1,2,3],"Except",Rows([2,3])),"1");
            yield return(kind+"a EXCEPT (b UNION c)",Rows([1,2],"Except",With(Rows([2,3]),new NativeDistinct())),"1");
            yield return(kind+"a EXCEPT (b EXCEPT c)",Rows([1,2,3],"Except",Rows([2,3],"Except",Rows([3]))),"1,3");
            yield return(kind+"a INTERSECT (b UNION ALL c)",Rows([1,2,3],"Intersect",Rows([2,3])),"2,3");
            yield return(kind+"a UNION (b UNION ALL b)",Rows([1],"Union",Rows([2,2])),"1,2");
            yield return(kind+"a UNION ALL (b UNION ALL b)",Rows([1],"Concat",Rows([2,2])),"1,2,2");
            yield return(kind+"a UNION ALL (先頭の1行)",Rows([1,2],"Concat",With(Rows([4,3]),First())),"1,2,3");
            yield return(kind+"(先頭の1行) UNION ALL a",With(With(Rows([4,3]),First()),new NativeSetOperation(Rows([1,2]),"Concat")),"1,2,3");

            NativeQuery Rows(int[] values,string? operation=null,NativeQuery? right=null){
                var query=One(values[0]);
                foreach(var value in values[1..]){query=With(query,new NativeSetOperation(One(value),"Concat"));}
                return right is null?query:With(query,new NativeSetOperation(right,operation!));
            }
            NativeQuery One(int value)=>new(null,[new NativeSelect([new("Value",text
                ?new NativeSqlConversion("nvarchar(5)",new NativeConstantExpression(value.ToString(CultureInfo.InvariantCulture)),null):new NativeConstantExpression(value))])]){Singleton=0};
        }
        static NativeQuery With(NativeQuery query,NativeQueryStage stage)=>query with{Stages=query.Stages.Add(stage)};
        static NativeLimit First()=>new(new NativeConstantExpression(1),false,[new(new NativeColumnExpression("Value"),false)]);
    }
    private static string Write(SqlVendor vendor,NativeQuery query)=>
        SqlWriter.Create(vendor,new(null,new("","",[],[]))).SelectOf(new("Test","dbo",[],query,new("",0,0,0,0)));
}
