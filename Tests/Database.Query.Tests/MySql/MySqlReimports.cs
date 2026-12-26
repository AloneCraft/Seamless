using Seamless.Database.MySql;
using Seamless.Database.Rdbms;
using Xunit.Abstractions;

namespace Database.Verification.Tests.MySql;

/// <summary>MySQL へ書き出した DB を、もう一度取り込んでも、元と同じ答えになることを確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlReimports(ITestOutputHelper output){
    private static MySqlAnswers.Definitions definitions=>MySqlAnswers.Definitions.Shared;
    // 書き出した手続きの1か所を書き換えた物と、断る理由。
    private static readonly (string Name,string From,string To,string Reason)[] changes=[
        ("ChangeStock","@seamless__rows+1","@seamless__rows+2","@ で始まる変数"),
        ("CursorConverted","IF `@@end1`=1 THEN","IF `@@end1`=2 THEN","カーソルは"),
        ("ExplicitNumber","MYSQL_ERRNO=544","MYSQL_ERRNO=546","決まった形と違う"),
        ("InsertDefaults","`@@step@t` decimal(38,0) DEFAULT 1","`@@step@t` decimal(38,0) DEFAULT 0","番号の数え方"),
        ("InsertTop","`@@rowcount`-1);","`@@rowcount`-2);","決まった形と違う"),
        ("MergeMovesKeys"," FOR SHARE OF c) THEN SIGNAL SQLSTATE '23000'",") THEN SIGNAL SQLSTATE '23000'","決まった形と違う"),
        ("MergeRows","MYSQL_ERRNO=8672","MYSQL_ERRNO=8673","決まった形と違う"),
        ("MergeSwap","AS SELECT `Id`,`Code`,`Amount`,`Stock` FROM `Work` LIMIT 0","AS SELECT `Id`,`Code`,`Amount` FROM `Work` LIMIT 0","途中の表の列"),
        ("MergeTable","`@@v1` decimal(9,2)","`@@v1` decimal(9,1)","途中の表の列"),
        ("MoveStock","SQLSTATE '25001'","SQLSTATE '25002'","RELEASE SAVEPOINT"),
        ("NumberLost","SET `@@identity`=NULL;","","決まった形と違う"),
        ("NumberOrder","`@@start#up`-1)","`@@start#up`-2)","決まった形と違う"),
        ("NumberWrong","`@@number1` tinyint unsigned","`@@number1` tinyint","番号の数え方"),
        ("TempNumbered","ORDER BY `@@n`;","ORDER BY `@@n` DESC;","番号の数え方"),
        ("TempTwo","CREATE TEMPORARY TABLE `TempTwo#","CREATE TEMPORARY TABLE `Other#","接続に残り"),
        ("ThrowOwn","SUBCLASS_ORIGIN=`@@state`","SUBCLASS_ORIGIN='State 4'","決まった形と違う"),
        ("UpdateFromAlone","m.`@@rule` IN (1);","m.`@@rule` IN (1,2);","決まった形と違う"),
        ("VariableRowsJoined","INSERT INTO `VariableRowsJoined@sum 2` SELECT * FROM `VariableRowsJoined@sum`;","","写し"),
        ("WithRecursion","_depth=101) */","_depth=101 */","SET_VAR"),
    ];
    // OVER は、MySQL へ書けるが、MySQL から読む変換がまだ無い。
    private static readonly string[] windows=["NeighborRows","NeighborTexts","NumberRows","PartTotals","PastTotals","RankedGroups","RankRows","RankTexts","RunningTotals","WithNumbered"];
    /// <summary>書き出した定義を、OVER を使う物のほかは全部読み、作った C# をもう一度 MySQL へ書き出して、書く手続きも含めて答えを比べる。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task WrittenDefinitionsComeBackWithTheSameAnswers(){
        await using var first=await MySqlServer.CreateAsync(CrossProductFiles.Tables(),definitions.Written,types:definitions.Types);
        Assert.Empty(first.Failures);
        var catalog=await MySqlCatalogReader.ReadAsync((sql,_)=>first.ReadText(sql));
        foreach(var issue in catalog.ImportIssues){output.WriteLine($"取り込み|{issue.Kind}|{issue.Code}|{issue.Name}|{issue.Difference}");}
        var schema=Assert.Single(catalog.Schemas);
        foreach(var routine in schema.Routines){output.WriteLine($"---- {routine.Name}\n{routine.Definition}");}
        // lower_case_table_names が 1 のサーバーは、表とビューの名前を小文字で覚える。
        var ignoresCase=StringComparer.OrdinalIgnoreCase;
        Assert.Equal(windows.Order(ignoresCase),catalog.ImportIssues.Where(static issue=>issue.Difference.Contains("ウィンドウ関数(OVER)は、まだ変換できません。",StringComparison.Ordinal)).Select(static issue=>issue.Name).Order(ignoresCase),ignoresCase);
        string[] expected=[..definitions.Written.Select(static item=>item.Name).Except(windows,ignoresCase)];
        Assert.Equal(expected.Order(ignoresCase),schema.Views.Select(static view=>view.Name).Concat(schema.Routines.Select(static routine=>routine.Name)).Order(ignoresCase),ignoresCase);
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog with{Name=CrossProductFiles.DatabaseName},new ViewImportOptions(IViewTranslator.For(catalog)){PreserveDuplicateRows=true});
        foreach(var issue in generated.Compatibility.Where(issue=>!catalog.ImportIssues.Contains(issue))){output.WriteLine($"C#|{issue.Kind}|{issue.Code}|{issue.Name}|{issue.Difference}");}
        var again=new MySqlAnswers.Definitions(generated.Files,Tables([..schema.Tables.Select(static table=>table.Name)]));
        foreach(var problem in again.Problems){output.WriteLine("書き出せない|"+problem);}
        await using var second=await MySqlServer.CreateAsync(CrossProductFiles.Tables(),again.Written,types:definitions.Types);
        foreach(var (name,reason) in second.Failures){output.WriteLine($"作れない|{name}|{reason}");}
        var (same,known,different)=(0,0,new List<string>());
        string[] written=[..again.Written.Select(static item=>item.Name).Except(second.Failures.Keys,ignoresCase)];
        output.WriteLine("戻らない|"+string.Join(",",expected.Except(written,ignoresCase)));
        var asked=from item in definitions.Cases.Where(item=>written.Contains(item.Name,ignoresCase)) from call in item.Calls select (item,call);
        // 手続きは表を初めの行へ戻してから呼ぶので、1つずつ。ほかは8つずつ同時に呼ぶ。
        foreach(var part in asked.Where(static one=>one.item.Kind!="procedure").Chunk(8).Concat(asked.Where(static one=>one.item.Kind=="procedure").Chunk(1))){
            var answers=await Task.WhenAll(part.Select(async one=>{
                var answer=one.call.Stopped??one.call.Answer;
                var ordered=answer.Results?.FirstOrDefault()?.Ordered==true;
                var actual=await second.AskAsync(one.item,first.Written(one.item.Name,one.call.Arguments),"",ordered);
                // 引数の名前には、書き出すたびに p_ が付く。
                actual=actual with{Outputs=actual.Outputs?.ToDictionary(static pair=>pair.Key[2..],static pair=>pair.Value)};
                return CrossProductFiles.Difference(answer,actual) is null?(true,null):(false,Difference:CrossProductFiles.Difference(await first.AskAsync(one.item,one.call.Arguments,"",ordered),actual));
            }));
            foreach(var ((item,call),(equal,difference)) in part.Zip(answers)){
                if(equal){same++;}
                // 初めの書き出しで SQL Server と違うと分かっている定義は、初めの書き出しと同じならよい。
                else if(difference is null){known++;}
                else{different.Add($"{item.Name} {(call.Arguments is null?"":string.Join(",",call.Arguments))}\n  {difference}");}
            }
        }
        output.WriteLine($"同じ {same}|1回目の書き出しと同じ {known}|違う {different.Count}|もう一度書き出した定義 {written.Length}/{definitions.Written.Count}");
        foreach(var item in different){output.WriteLine("違う|"+item+"\n"+string.Join("\n",again.Written.Single(written=>written.Name.Equals(item[..item.IndexOf(' ')],StringComparison.OrdinalIgnoreCase)).Statements));}
        Assert.Empty(expected.Except(written,ignoresCase));
        Assert.Empty(different);
    }
    /// <summary>書き出した手続きか補助の関数を1か所でも書き換えたら、元と同じ意味に読まないで、理由を出して断ること。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task ChangedDefinitionsAreRefused(){
        var written=definitions.Written.ToDictionary(static item=>item.Name,static item=>item.Statements);
        await using var server=await MySqlServer.CreateAsync(CrossProductFiles.Tables(),[..changes.Select(change=>{
            Assert.Contains(change.From,written[change.Name][^1],StringComparison.Ordinal);
            return (change.Name,(string[])[..written[change.Name][..^1],written[change.Name][^1].Replace(change.From,change.To,StringComparison.Ordinal)]);
        }),("AddWork",written["AddWork"]),("TaxOf",written["TaxOf"])],types:definitions.Types);
        Assert.Empty(server.Failures);
        var catalog=await MySqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql));
        foreach(var issue in catalog.ImportIssues){output.WriteLine($"{issue.Name}|{issue.Difference}");}
        Assert.Equal(["AddWork","TaxOf"],Assert.Single(catalog.Schemas).Routines.Select(static routine=>routine.Name).Order(StringComparer.Ordinal));
        foreach(var (name,_,_,reason) in changes){Assert.Contains(catalog.ImportIssues,issue=>issue.Name==name&&issue.Code=="MYSQL_ROUTINE"&&issue.Difference.Contains(reason,StringComparison.Ordinal));}
        // 補助の関数の中身を変えると、呼び出す定義を全部断る。
        await server.Run(["DROP FUNCTION seamless__utf16_fit","CREATE FUNCTION seamless__utf16_fit(value longtext,size int) RETURNS longtext DETERMINISTIC NO SQL RETURN LEFT(value,size)"]);
        catalog=await MySqlCatalogReader.ReadAsync((sql,_)=>server.ReadText(sql));
        Assert.Contains(catalog.ImportIssues,static issue=>issue.Name=="AddWork"&&issue.Difference.Contains("補助の関数 seamless__utf16_fit",StringComparison.Ordinal));
    }
    // uniqueidentifier は、MySQL では binary(16) になる。表の名前は、サーバーが覚えている名前にする。
    private static CrossTable[] Tables(string[] names)=>[..CrossProductFiles.Tables().Select(table=>table with{Name=names.Single(name=>name.Equals(table.Name,StringComparison.OrdinalIgnoreCase)),Columns=[..table.Columns.Select(static column=>column.Type=="guid"?column with{Type="bytes"}:column)],
        Rows=[..table.Rows.Select(row=>row.Select((value,index)=>value is not null&&table.Columns[index].Type=="guid"?Convert.ToHexString(Guid.Parse(value).ToByteArray()):value).ToArray())]})];
}
