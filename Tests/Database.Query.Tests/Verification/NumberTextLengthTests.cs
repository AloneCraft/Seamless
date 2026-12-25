using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>数を、長さの決まった文字の型へ変換した答えとエラーの番号を、SQL Server の実物と比べる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class NumberTextLengthTests(ITestOutputHelper output){
    private static readonly CrossTable[] tables=[new("Numbers",["Id"],[
        new("Id","int","int"),new("Price","decimal","decimal(9,2)",Nullable:true),new("Whole","decimal","decimal(9,0)",Nullable:true),new("Cash","decimal","money",Nullable:true),new("Change","decimal","smallmoney",Nullable:true),
        new("Wide","double","float",Nullable:true),new("Narrow","float","real",Nullable:true),new("Small","int","int",Nullable:true),new("Large","long","bigint",Nullable:true)
    ],[
        ["1","1.50","7","1.5","1.5","0.1","0.1","12","12"],
        ["2","12.34","1234","12.34","12.34","1234","1234","1234","1234"],
        ["3","-0.5","-12","-1.5","-1.5","-12","-12","-123","-123"],
        ["4",null,null,null,null,null,null,null,null],
        ["5","1234567.89","123456789","1234567.891","123456.78","1E+10","1E+10","2147483647","-9223372036854775808"],
        ["6","0","0","0","0","0","0","0","0"]
    ])];
    private static readonly string[] types=["varchar","nvarchar","char","nchar"];
    private static readonly (string Column,string Type)[] numbers=[
        ("Price","decimal(9,2)"),("Whole","decimal(9,0)"),("Cash","money"),("Change","smallmoney"),("Wide","float"),("Narrow","real"),("Small","int"),("Large","bigint")];

    private static IEnumerable<CrossSource> Sources(){
        var rows=tables[0].Rows.Select(static row=>new Dictionary<string,string?>{["id"]=row[0]}).ToArray();
        CrossSource Made(string name,string kind,string sql)=>new(name,"長さ",kind,"",sql,false,null,rows);
        foreach(var type in types){
            foreach(var length in new[]{3,8}){
                foreach(var (column,_) in numbers){yield return Function($"{type}{length}{column}",$"CONVERT({type}({length}),{column})");}
            }
            // 書式のある変換。
            yield return Function(type+"M1",$"CONVERT({type}(8),Cash,1)");
            yield return Function(type+"M2",$"CONVERT({type}(8),Cash,2)");
            yield return Function(type+"F1",$"CONVERT({type}(14),Wide,1)");
            yield return Function(type+"F2",$"CONVERT({type}(14),Wide,2)");
            // 変換した後で切るのは、エラーではない。
            yield return Function(type+"Cut",$"CONVERT({type}(3),CONVERT(varchar(20),Price))");
            // 文字コードに無い文字は、nvarchar と nchar にだけ残る。
            if(type is "nvarchar" or "nchar"){yield return Function(type+"Word",$"CONVERT({type}(3),NCHAR(12354)+CONVERT(nvarchar(20),Small))");}
            // 手続きと、表を返す関数の列への代入も、同じ決まりになる。
            yield return Made(type+"Read","procedure",$"CREATE PROCEDURE dbo.{type}Read(@id int) AS BEGIN SELECT CONVERT({type}(3),Price) AS Price,CONVERT({type}(8),Cash) AS Cash,CONVERT({type}(8),Wide) AS Wide FROM dbo.Numbers WHERE Id=@id; END");
            foreach(var (column,number) in numbers){
                // float と real のローカル変数を持つ関数は、T-SQL へ戻せない。
                if(number is not("float" or "real")){
                    yield return Made($"{type}Scalar{column}","function",
                        $"CREATE FUNCTION dbo.{type}Scalar{column}(@id int) RETURNS {type}(3) AS BEGIN DECLARE @v {number}; SELECT @v={column} FROM dbo.Numbers WHERE Id=@id; RETURN CONVERT({type}(3),@v); END");
                }
                yield return Made($"{type}Row{column}","function",
                    $"CREATE FUNCTION dbo.{type}Row{column}(@id int) RETURNS @r TABLE(V {type}(3) NULL) AS BEGIN INSERT @r SELECT {column} FROM dbo.Numbers WHERE Id=@id; RETURN; END");
            }
        }

        CrossSource Function(string name,string expression)=>Made(name,"function",$"CREATE FUNCTION dbo.{name}(@id int) RETURNS TABLE AS RETURN SELECT {expression} AS V FROM dbo.Numbers WHERE Id=@id");
    }

    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task NumbersThatDoNotFitStopLikeSqlServer(){
        CrossSource[] sources=[..Sources()];
        await using var server=await CrossProductServer.CreateAsync(tables,sources.Select(static source=>source.Sql));
        var catalog=await new SqlServerCatalogReader(server.ConnectionString).ReadForTransferAsync();
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog with{Name=CrossProductFiles.DatabaseName},
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        output.WriteLine(string.Join("\n",generated.Files.Select(static file=>file.Content)));
        var problems=generated.Compatibility.Select(static issue=>$"{issue.Name} {issue.Code} {issue.Difference}").ToList();
        using var csharp=new CrossProductCSharp(generated.Files,tables);
        var database=csharp.DatabaseType;
        var restored=PublishedSqlObjects.ReadObjects(database,PublishedSqlObjects.BindAuthoredTableRules(database,SeamlessCatalogReader.Read(database).Catalog,default),
            [],[..sources.Select(static source=>("dbo",source.Name))],CancellationToken.None,previewErrors:problems).Select(static item=>item.Definition).ToArray();
        foreach(var item in restored){output.WriteLine(item.Definition);}
        await using var returned=await CrossProductServer.CreateAsync(tables,restored.Select(static item=>item.Definition));
        foreach(var source in sources){
            var expected=await server.AskAsync(source);
            foreach(var call in expected){Compare("C#",call,csharp.Ask(new(source.Name,source.Group,source.Kind,source.Note,[]),call.Arguments));}
            if(restored.All(item=>item.Name!=source.Name)){
                problems.Add(source.Name+": T-SQL へ戻せません。");
                continue;
            }
            foreach(var (call,answer) in expected.Zip(await returned.AskAsync(source))){Compare("戻した T-SQL",call,answer.Answer);}

            void Compare(string side,CrossCall call,CrossAnswer? actual){
                var at=$"{source.Name}({call.Arguments!["id"]}) {side}: ";
                // 開いた取引の数と表の中身は、SQL Server の側でだけ読む。
                actual=actual is null?null:actual with{OpenTransactions=call.Answer.OpenTransactions,Tables=call.Answer.Tables};
                if(actual is null){problems.Add(at+"呼べません。");}
                else if(CrossProductFiles.Difference(call.Answer,actual) is{} difference){problems.Add(at+difference);}
                else if(call.Answer.Error?.Number!=actual.Error?.Number){problems.Add($"{at}番号 {call.Answer.Error?.Number}≠{actual.Error?.Number}");}
            }
        }
        // 戻した列と戻り値の型と長さも、元と同じ。
        var (before,after)=(await Types(server),await Types(returned));
        problems.AddRange(before.Except(after).Select(item=>"型 "+item+" ≠ "+after.FirstOrDefault(other=>other.Split(' ')[0]==item.Split(' ')[0])));
        Assert.True(problems.Count==0,problems.Count+" 件\n"+string.Join("\n",problems));
    }

    private static async Task<string[]> Types(CrossProductServer server){
        await using var connection=new Microsoft.Data.SqlClient.SqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var command=new Microsoft.Data.SqlClient.SqlCommand("""
            SELECT CONCAT(o.name,'.',c.name,' ',TYPE_NAME(c.system_type_id),'(',c.max_length,')') FROM sys.columns c JOIN sys.objects o ON o.object_id=c.object_id WHERE o.type IN('IF','TF')
            UNION ALL SELECT CONCAT(o.name,' ',TYPE_NAME(p.system_type_id),'(',p.max_length,')') FROM sys.parameters p JOIN sys.objects o ON o.object_id=p.object_id WHERE o.type='FN' AND p.parameter_id=0
            """,connection);
        await using var reader=await command.ExecuteReaderAsync();
        var result=new List<string>();
        while(await reader.ReadAsync()){result.Add(reader.GetString(0));}
        return [..result.Order(StringComparer.Ordinal)];
    }
}
