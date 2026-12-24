using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>製品をまたぐ試験の答えを SQL Server で作り、C# の答えと比べる。使い方は README.md。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class CrossProductAnswers(ITestOutputHelper output){
    // C# に変換できるが、C# から T-SQL へはまだ戻せない定義。戻せるようになったら、ここから外す。
    private static readonly string[] notReturned=[];
    /// <summary>元の組(null)と、表を変えた組。</summary>
    public static TheoryData<string?> Sets=>new((string?[])[null,..CrossProductFiles.Sets().Select(static set=>set.Name)]);

    /// <summary>答えと C# を、新しい DB で2回作る。2回が同じで、保存してあるファイルとも同じこと。</summary>
    [SqlServerTheory,Trait("Category","LiveSqlServer"),MemberData(nameof(Sets))]
    public async Task SqlServerGivesTheSameAnswersAgain(string? set){
        var made=await Task.WhenAll(Task.Run(()=>Make(set)),Task.Run(()=>Make(set)));
        var (first,second)=(made[0],made[1]);
        this.NoteEnvironment(set,first.MadeBy);
        Assert.Equal(first.Answers,second.Answers);
        Assert.Equal(first.Files,second.Files);
        if(Environment.GetEnvironmentVariable("SEAMLESS_CROSS_PRODUCT_WRITE")=="1"){CrossProductFiles.Write(set,first.Answers,first.Files);}
        // 版が違う SQL Server でも、答えは同じはずなので、版の行は比べない。
        Assert.Equal(CrossProductFiles.Serialize(CrossProductFiles.Answers(set).Cases),CrossProductFiles.Serialize(first.Cases));
        Assert.Equal(CrossProductFiles.CSharp(set),first.Files);
    }

    /// <summary>元の定義・答え・C# がそろっていること。</summary>
    [Theory,Trait("Category","Unit"),MemberData(nameof(Sets))]
    public void FilesDescribeTheSameCases(string? set){
        var cases=CrossProductFiles.Answers(set).Cases;
        Assert.Equal(CrossProductFiles.Sources(set).Select(static source=>(source.Name,source.Group,source.Kind,source.Note,source.Differs,Calls:source.Calls.Length)),
            cases.Select(static item=>(item.Name,item.Group,item.Kind,item.Note,item.Differs,Calls:item.Calls.Length)));
        Assert.All(CrossProductFiles.Tables(set),static table=>Assert.All(table.Rows,row=>Assert.Equal(table.Columns.Length,row.Length)));
    }

    /// <summary>保存してある C# を SQL Server なしで動かし、答えと比べる。違うと分かっている物は、比べた結果を出すだけにする。</summary>
    [Theory,Trait("Category","Unit"),MemberData(nameof(Sets))]
    public void CSharpGivesTheAnswersOfSqlServer(string? set){
        using var csharp=new CrossProductCSharp([..CrossProductFiles.CSharp(set).Select(static file=>new GeneratedSourceFile(file.Path,file.Content))],CrossProductFiles.Tables(set));
        var (same,different,known,refused,gateway)=(0,new List<string>(),0,0,0);
        foreach(var item in CrossProductFiles.Answers(set).Cases){
            if(item.Refused is not null){refused++;output.WriteLine($"断る|{item.Name}|{item.Refused}");continue;}
            foreach(var call in item.Calls){
                var actual=csharp.Ask(item,call.Arguments);
                if(actual is null){gateway++;continue;}
                // ここで動かす手続きは読むだけなので、取引の数と表の行は比べない。
                var difference=CrossProductFiles.Difference(call.Answer with{OpenTransactions=null,Tables=null},actual);
                if(item.Differs is not null){
                    known++;
                    output.WriteLine($"違うと分かっている|{item.Name}|{item.Differs}|{difference??"今回は同じ"}");
                }else if(difference is null){same++;}else{different.Add($"{item.Name} {(call.Arguments is null?"":string.Join(",",call.Arguments))}\n  {difference}");}
            }
        }
        output.WriteLine($"同じ {same}|違う {different.Count}|違うと分かっている {known}|変換できない定義 {refused}|ゲートウェイが要る {gateway}");
        Assert.True(different.Count==0,$"{different.Count} 件が SQL Server の答えと違います。\n"+string.Join("\n",different));
    }

    /// <summary>保存してある C# だけから T-SQL へ戻し、別の DB で同じ答えになること。書く手続きも、ここで確かめる。</summary>
    /// <param name="exported">文字の列を、書き出したときと同じ nvarchar にするか。C# は、元が varchar だったかを列に持たない。</param>
    [SqlServerTheory,Trait("Category","LiveSqlServer"),InlineData(null,false),InlineData(null,true),InlineData("TextsWithoutEmpty",true),InlineData("TextsRequired",true)]
    public async Task ReturnedSqlGivesTheSameAnswers(string? set,bool exported){
        var sources=CrossProductFiles.Sources(set).ToDictionary(static source=>source.Name);
        var cases=CrossProductFiles.Answers(set).Cases.Where(static item=>item.Refused is null).ToArray();
        var problems=new List<string>();
        (string Name,string Sql)[] restored;
        using(var csharp=new CrossProductCSharp([..CrossProductFiles.CSharp(set).Select(static file=>new GeneratedSourceFile(file.Path,file.Content))],CrossProductFiles.Tables(set))){
            restored=[..PublishedSqlObjects.ReadObjects(csharp.DatabaseType,PublishedSqlObjects.BindAuthoredTableRules(csharp.DatabaseType,SeamlessCatalogReader.Read(csharp.DatabaseType).Catalog,default),
                [..cases.Where(static item=>item.Kind=="view").Select(static item=>("dbo",item.Name))],[..cases.Where(static item=>item.Kind!="view").Select(static item=>("dbo",item.Name))],
                CancellationToken.None,previewErrors:problems).Select(static item=>(item.Definition.Name,item.Definition.Definition))];
        }
        foreach(var problem in problems){output.WriteLine("戻せない|"+problem);}
        Assert.Equal(notReturned,cases.Select(static item=>item.Name).Except(restored.Select(static item=>item.Name)).Order(StringComparer.Ordinal));
        foreach(var item in restored){output.WriteLine($"---- {item.Name}\n{item.Sql}");}
        var tables=CrossProductFiles.Tables(set);
        if(exported){
            tables=[..tables.Select(static table=>table with{Columns=[..table.Columns.Select(static column=>column.Type=="string"&&!column.SqlServer.StartsWith('n')
                ?column with{SqlServer="nvarchar"+column.SqlServer[column.SqlServer.IndexOf('(',StringComparison.Ordinal)..]}:column)]})];
        }
        await using var server=await CrossProductServer.CreateAsync(tables,restored.Select(static item=>item.Sql));
        this.NoteEnvironment(set,await server.EnvironmentAsync());
        var different=new List<string>();
        var (same,known)=(0,0);
        foreach(var item in cases.Where(item=>restored.Any(definition=>definition.Name==item.Name))){
            foreach(var (expected,actual) in item.Calls.Zip(await server.AskAsync(sources[item.Name]))){
                // C# はエラーの所で止まる。戻した T-SQL は、元と同じに進んでも、そこで止まってもよい。
                var difference=CrossProductFiles.Difference(expected.Answer,actual.Answer);
                if(difference is not null&&expected.Stopped is not null&&CrossProductFiles.Difference(expected.Stopped,actual.Stopped??actual.Answer) is null){difference=null;}
                if(item.Differs is not null){
                    known++;
                    output.WriteLine($"違うと分かっている|{item.Name}|{item.Differs}|{difference??"今回は同じ"}");
                }else if(difference is null){same++;}else{different.Add($"{item.Name} {(expected.Arguments is null?"":string.Join(",",expected.Arguments))}\n  {difference}");}
            }
        }
        output.WriteLine($"同じ {same}|違う {different.Count}|違うと分かっている {known}|戻せた定義 {cases.Count(item=>restored.Any(definition=>definition.Name==item.Name))}/{cases.Length}");
        Assert.True(different.Count==0,string.Join("\n",different));
    }

    // 本体の照合順序は、照合順序を書いていない一時表の比べ方を変える。答えが違ったときの手がかりになるように、正解を作ったときとの違いを書く。
    private void NoteEnvironment(string? set,CrossEnvironment used){
        var made=CrossProductFiles.Answers(set).MadeBy;
        output.WriteLine($"SQL Server {used.Version} {used.Platform}|本体の照合順序 {used.ServerCollation}{(used.ServerCollation==made.ServerCollation?"":$"(正解を作ったときは {made.ServerCollation})")}");
    }

    private static async Task<(string Answers,CrossCase[] Cases,CrossEnvironment MadeBy,(string Path,string Content)[] Files)> Make(string? set){
        await using var server=await CrossProductServer.CreateAsync(CrossProductFiles.Tables(set),CrossProductFiles.Sources().Select(static source=>source.Sql));
        var catalog=await new SqlServerCatalogReader(server.ConnectionString).ReadForTransferAsync();
        // 使い捨ての DB の名前を、生成物に残さない。
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(catalog with{Name=CrossProductFiles.DatabaseName},new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var refused=generated.Compatibility.Where(static issue=>issue.Schema=="dbo"&&issue.Code!="PROCEDURE_STOPS_ON_ERROR").GroupBy(static issue=>issue.Name)
            .ToDictionary(static group=>group.Key,static group=>string.Join(" / ",group.Select(static issue=>issue.Code+" "+issue.Difference).Distinct()));
        var cases=new List<CrossCase>();
        foreach(var source in CrossProductFiles.Sources(set)){
            cases.Add(new(source.Name,source.Group,source.Kind,source.Note,await server.AskAsync(source),source.Differs,refused.GetValueOrDefault(source.Name)));
        }
        var environment=await server.EnvironmentAsync();
        return (CrossProductFiles.Serialize(new CrossAnswers(environment,[..cases])),[..cases],environment,
            [..generated.Files.Select(static file=>(Path.GetFileName(file.RelativePath),file.Content.ReplaceLineEndings("\n"))).OrderBy(static file=>file.Item1,StringComparer.Ordinal)]);
    }
}
