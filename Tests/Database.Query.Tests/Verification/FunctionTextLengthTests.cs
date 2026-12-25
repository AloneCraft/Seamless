using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>複数の文を持つ T-SQL の表を返す関数で、長さの決まった文字の列へ入れる値を、SQL Server の実物と比べる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class FunctionTextLengthTests(ITestOutputHelper output){
    private static readonly CrossTable[] tables=[new("Items",["Id"],[new("Id","int","int"),new("Word","string","nvarchar(20)",Nullable:true)],[["1","x"]])];
    private static readonly string?[] texts=[null,"","ab","abc","abcd","ab    ","    ","あ","あ ","あ   ","あい","漢a","漢a  ","aあ","aaあ","é"];
    private static readonly (string Name,string Sql)[] definitions=[
        ("ToVarchar","(@v nvarchar(20)) RETURNS @r TABLE(V varchar(3) NULL) AS BEGIN INSERT @r SELECT @v; RETURN; END"),
        ("ToChar","(@v nvarchar(20)) RETURNS @r TABLE(V char(3) NULL) AS BEGIN INSERT @r SELECT @v; RETURN; END"),
        ("ToNchar","(@v nvarchar(20)) RETURNS @r TABLE(V nchar(3) NULL) AS BEGIN INSERT @r SELECT @v; RETURN; END"),
        ("ToNvarchar","(@v nvarchar(20)) RETURNS @r TABLE(V nvarchar(3) NULL) AS BEGIN INSERT @r SELECT @v; RETURN; END"),
        ("ToName","(@v nvarchar(20)) RETURNS @r TABLE(V sysname NULL) AS BEGIN INSERT @r SELECT REPLICATE(@v,40); RETURN; END"),
        ("FromVarchar","(@v varchar(20)) RETURNS @r TABLE(V varchar(3) NULL,F char(4) NULL) AS BEGIN INSERT @r SELECT @v,@v; RETURN; END"),
        ("Required","(@v nvarchar(20)) RETURNS @r TABLE(V varchar(3) NOT NULL,F nchar(3) NOT NULL) AS BEGIN INSERT @r SELECT @v,@v; RETURN; END"),
        ("Cut","(@v nvarchar(20)) RETURNS @r TABLE(V varchar(3) NULL,F char(3) NULL) AS BEGIN INSERT @r SELECT LEFT(@v,1),CONVERT(char(2),LEFT(@v,1)); RETURN; END"),
        ("Joined","(@v nvarchar(20)) RETURNS @r TABLE(V varchar(4) NULL) AS BEGIN INSERT @r SELECT i.Word+@v FROM dbo.Items i CROSS JOIN dbo.Items j; RETURN; END"),
    ];

    [SqlServerTheory,Trait("Category","LiveSqlServer")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("Japanese_CI_AS")]
    public async Task LongTextsStopLikeSqlServer(string collation){
        var calls=texts.Select(static text=>new Dictionary<string,string?>{["v"]=text}).ToArray();
        CrossSource[] sources=[..definitions.Select(item=>new CrossSource(item.Name,"長さ","function","",$"CREATE FUNCTION dbo.{item.Name}{item.Sql}",false,null,calls))];
        await using var server=await CrossProductServer.CreateAsync(tables,sources.Select(static source=>source.Sql),collation);
        var catalog=await new SqlServerCatalogReader(server.ConnectionString).ReadForTransferAsync();
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog with{Name=CrossProductFiles.DatabaseName},
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        output.WriteLine(string.Join("\n",generated.Files.Select(static file=>file.Content)));
        Assert.Empty(generated.Compatibility.Select(static issue=>$"{issue.Name} {issue.Code} {issue.Difference}"));
        using var csharp=new CrossProductCSharp(generated.Files,tables);
        var problems=new List<string>();
        var database=csharp.DatabaseType;
        var restored=PublishedSqlObjects.ReadObjects(database,PublishedSqlObjects.BindAuthoredTableRules(database,SeamlessCatalogReader.Read(database).Catalog,default),
            [],[..sources.Select(static source=>("dbo",source.Name))],CancellationToken.None,previewErrors:problems).Select(static item=>item.Definition).ToArray();
        foreach(var item in restored){output.WriteLine(item.Definition);}
        await using var returned=await CrossProductServer.CreateAsync(tables,restored.Select(static item=>item.Definition),collation);
        foreach(var source in sources){
            var expected=await server.AskAsync(source);
            foreach(var call in expected){Compare("C#",call,csharp.Ask(new(source.Name,source.Group,source.Kind,source.Note,[]),call.Arguments));}
            if(restored.All(item=>item.Name!=source.Name)){
                problems.Add(source.Name+": T-SQL へ戻せません。");
                continue;
            }
            foreach(var (call,answer) in expected.Zip(await returned.AskAsync(source))){Compare("戻した T-SQL",call,answer.Answer);}

            void Compare(string side,CrossCall call,CrossAnswer? actual){
                if(actual is null){problems.Add($"{source.Name}: {side} で呼べません。");}
                else if(CrossProductFiles.Difference(call.Answer,actual) is{} difference){problems.Add($"{source.Name}('{call.Arguments!["v"]}') {side}: {difference}");}
            }
        }
        // 戻した列の型と長さも、元と同じ。
        var types=await Columns(server);
        Assert.Equal(definitions.Length+3,types.Length);
        Assert.Equal(types,await Columns(returned));
        Assert.True(problems.Count==0,string.Join("\n",problems));
    }

    private static async Task<string[]> Columns(CrossProductServer server){
        await using var connection=new Microsoft.Data.SqlClient.SqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var command=new Microsoft.Data.SqlClient.SqlCommand("SELECT CONCAT(o.name,'.',c.name,' ',TYPE_NAME(c.system_type_id),'(',c.max_length,') ',c.is_nullable,' ',c.collation_name) FROM sys.columns c JOIN sys.objects o ON o.object_id=c.object_id WHERE o.type='TF' ORDER BY o.name,c.column_id",connection);
        await using var reader=await command.ExecuteReaderAsync();
        var result=new List<string>();
        while(await reader.ReadAsync()){result.Add(reader.GetString(0));}
        return [..result];
    }
}
