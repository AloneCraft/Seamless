using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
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
        SameFiles(first.Files,second.Files);
        if(Environment.GetEnvironmentVariable("SEAMLESS_CROSS_PRODUCT_WRITE")=="1"){CrossProductFiles.Write(set,first.Answers,first.Files);}
        // 版が違う SQL Server でも、答えは同じはずなので、版の行は比べない。
        Assert.Equal(CrossProductFiles.Serialize(CrossProductFiles.Answers(set).Cases),CrossProductFiles.Serialize(first.Cases));
        SameFiles(CrossProductFiles.CSharp(set),first.Files);
    }
    // ファイルが長いので、最初に違う行を出す。
    private static void SameFiles((string Path,string Content)[] expected,(string Path,string Content)[] actual){
        Assert.Equal(expected.Select(static file=>file.Path),actual.Select(static file=>file.Path));
        foreach(var (left,right) in expected.Zip(actual)){
            var (before,after)=(left.Content.Split('\n'),right.Content.Split('\n'));
            var line=before.Zip(after).TakeWhile(static pair=>pair.First==pair.Second).Count();
            Assert.True(line==before.Length&&line==after.Length,$"{left.Path} の{line+1}行目が違う。\n前: {before.ElementAtOrDefault(line)}\n後: {after.ElementAtOrDefault(line)}");
        }
    }

    /// <summary>元の定義・答え・C# がそろっていること。</summary>
    [Theory,Trait("Category","Unit"),MemberData(nameof(Sets))]
    public void FilesDescribeTheSameCases(string? set){
        var cases=CrossProductFiles.Answers(set).Cases;
        Assert.Equal(CrossProductFiles.Sources(set).Select(static source=>(source.Name,source.Group,source.Kind,source.Note,source.Differs,Calls:source.Calls.Length)),
            cases.Select(static item=>(item.Name,item.Group,item.Kind,item.Note,item.Differs,Calls:item.Calls.Length)));
        Assert.All(CrossProductFiles.Tables(set),static table=>Assert.All(table.Rows,row=>Assert.Equal(table.Columns.Length,row.Length)));
    }

    /// <summary>保存してある C# に、公開するときの検査の指摘が無いこと。</summary>
    [Fact,Trait("Category","Unit")]
    public async Task CSharpPassesTheAnalyzersUsedWhenPublishing(){
        Assert.Empty(await RowRepetitionTests.AnalyzerProblems([..CrossProductFiles.CSharp().Select(static file=>new GeneratedSourceFile(file.Path,file.Content))]));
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

    /// <summary>保存してある C# が、手直しなしで組み立てと、公開前の DB アクセスの検査を通ること。</summary>
    [Theory,Trait("Category","Unit"),MemberData(nameof(Sets))]
    public async Task CSharpPassesTheAccessCheck(string? set){
        global::Test.SourceGenerator.GeneratorTestHelpers.CreateDatabaseDriver().RunGeneratorsAndUpdateCompilation(
            global::Test.SourceGenerator.GeneratorTestHelpers.CreateCompilation(CrossProductFiles.CSharp(set).Select(static file=>(file.Path,file.Content))),out var compilation,out _);
        Assert.Empty(compilation.GetDiagnostics().Where(static item=>item.Severity==DiagnosticSeverity.Error).Take(5));
        var found=await new CompilationWithAnalyzers(compilation,[new global::Seamless.Database.Generator.DatabaseAccessPolicyAnalyzer()],(AnalyzerOptions?)null).GetAnalyzerDiagnosticsAsync();
        Assert.True(found.IsEmpty,string.Join("\n",found.Select(static item=>{
            var node=item.Location.SourceTree!.GetRoot().FindNode(item.Location.SourceSpan);
            var method=node.Ancestors().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
            return $"{item.Id} {method}: {node}";
        })));
    }

    /// <summary>保存してある C# だけから T-SQL へ戻し、別の DB で同じ答えになること。書く手続きも、ここで確かめる。</summary>
    /// <param name="exported">文字の列を、書き出したときと同じ nvarchar にするか。C# は、元が varchar だったかを列に持たない。</param>
    [SqlServerTheory,Trait("Category","LiveSqlServer"),InlineData(null,false),InlineData(null,true),InlineData("TextsWithoutEmpty",true),InlineData("TextsRequired",true)]
    public async Task ReturnedSqlGivesTheSameAnswers(string? set,bool exported){
        var sources=CrossProductFiles.Sources(set).ToDictionary(static source=>source.Name);
        var cases=CrossProductFiles.Answers(set).Cases.Where(static item=>item.Refused is null).ToArray();
        var problems=new List<string>();
        var restored=Restore(CrossProductFiles.CSharp(set),CrossProductFiles.Tables(set),
            cases.Where(static item=>item.Kind=="view").Select(static item=>item.Name),cases.Where(static item=>item.Kind!="view").Select(static item=>item.Name),problems);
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

    /// <summary>直す1行に、違う値の相手が2つある UPDATE … FROM は、戻した T-SQL ではエラーで止まり、1行も変わらないこと。</summary>
    /// <remarks>元の SQL Server は、どれか1つの値を入れる。どれになるかは約束されていないので、共通の正解には入れない。</remarks>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task UpdateWithTwoValuesStops(){
        CrossSource source=new("UpdateDisagrees","","procedure","",
            "CREATE PROCEDURE dbo.UpdateDisagrees AS BEGIN SET NOCOUNT ON; UPDATE w SET Stock=o.Id FROM dbo.Work w JOIN dbo.Orders o ON o.CustomerId=w.Id; END",false,null,[[]]);
        var tables=CrossProductFiles.Tables();
        await using var original=await CrossProductServer.CreateAsync(tables,[source.Sql]);
        Assert.Null(Assert.Single(await original.AskAsync(source)).Answer.Error);
        await using var server=await CrossProductServer.CreateAsync(tables,(await ReturnAsync(original,tables,[source])).Restored.Select(static item=>item.Sql));
        var answer=Assert.Single(await server.AskAsync(source)).Answer;
        Assert.Equal("manyRows",answer.Error?.Kind);
        // 4番目の列が Stock。
        Assert.Equal(tables.Single(static table=>table.Name=="Work").Rows.Select(static row=>row[3]),answer.Tables!["Work"].Select(static row=>row[3]));
    }

    /// <summary>本物の表への SET IDENTITY_INSERT を、C# を通して T-SQL へ戻しても、番号とエラーが同じになること。</summary>
    /// <remarks>番号の列を持つ表は、ほかの製品の試験も使う共通の表に無い。番号の続きは DB に残るので、手続きごとに別の表を使う。</remarks>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task TableNumbersAreTheSameAfterReturning(){
        CrossTable[] tables=[..CrossProductFiles.Tables(),..new[]{"Numbered","Wrong","First","Second"}.Select(static name=>
            new CrossTable(name,["Id"],[new("Id","int","int IDENTITY(10,5)"),new("V","int","int")],[]))];
        CrossSource[] sources=[
            new("WriteNumbers","","procedure","",
                """
                CREATE PROCEDURE dbo.WriteNumbers AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @a int,@b int,@c int;
                    SET IDENTITY_INSERT dbo.Numbered ON;
                    INSERT dbo.Numbered(Id,V) VALUES(3,1);
                    SET @a=SCOPE_IDENTITY();
                    SET IDENTITY_INSERT dbo.Numbered OFF;
                    INSERT dbo.Numbered(V) VALUES(2);
                    SET @b=SCOPE_IDENTITY();
                    SET IDENTITY_INSERT Numbered ON;
                    INSERT dbo.Numbered(Id,V) SELECT Id+100,Id FROM dbo.Orders WHERE Id<3;
                    SET @c=@@IDENTITY;
                    SET IDENTITY_INSERT dbo.Numbered OFF;
                    INSERT dbo.Numbered(V) VALUES(5);
                    SELECT @a AS A,@b AS B,@c AS C,Id,V FROM dbo.Numbered;
                END
                """,false,null,[[]]),
            new("WriteWrongNumbers","","procedure","",
                """
                CREATE PROCEDURE dbo.WriteWrongNumbers AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @a int,@b int;
                    BEGIN TRY INSERT dbo.Wrong(Id,V) VALUES(3,1); END TRY BEGIN CATCH SET @a=ERROR_NUMBER(); END CATCH
                    SET IDENTITY_INSERT dbo.Wrong ON;
                    BEGIN TRY INSERT dbo.Wrong(V) VALUES(1); END TRY BEGIN CATCH SET @b=ERROR_NUMBER(); END CATCH
                    SET IDENTITY_INSERT dbo.Wrong OFF;
                    SELECT @a AS A,@b AS B,(SELECT COUNT(*) FROM dbo.Wrong) AS N;
                END
                """,false,null,[[]]),
            new("AllowTwoTables","","procedure","",
                "CREATE PROCEDURE dbo.AllowTwoTables AS BEGIN SET NOCOUNT ON; SET IDENTITY_INSERT dbo.First ON; SET IDENTITY_INSERT dbo.Second ON; END",false,null,[[]])];
        await this.CompareReturned(tables,[],sources);
    }

    /// <summary>列を1つも書かない INSERT DEFAULT VALUES を、C# を通して T-SQL へ戻しても、入る行とエラーが同じになること。</summary>
    /// <remarks>既定値の列を持つ表は、ほかの製品の試験も使う共通の表に無い。</remarks>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task DefaultRowsAreTheSameAfterReturning(){
        CrossTable[] tables=[..CrossProductFiles.Tables(),..new[]{"Plain","Listed","Merged"}.Select(static name=>
            new CrossTable(name,["Id"],[new("Id","int","int IDENTITY(10,5)"),new("Stock","int","int DEFAULT 7"),new("Note","string","nvarchar(5)",true)],[]))];
        CrossSource[] sources=[
            new("AddDefaults","","procedure","",
                """
                CREATE PROCEDURE dbo.AddDefaults AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @n int,@id int;
                    INSERT dbo.Plain DEFAULT VALUES;
                    SELECT @n=@@ROWCOUNT,@id=SCOPE_IDENTITY();
                    INSERT INTO dbo.Plain DEFAULT VALUES;
                    SELECT @n AS N,@id AS First,Id,Stock,Note FROM dbo.Plain;
                END
                """,false,null,[[]]),
            new("AddListedDefaults","","procedure","",
                """
                CREATE PROCEDURE dbo.AddListedDefaults AS
                BEGIN
                    SET NOCOUNT ON;
                    INSERT dbo.Listed(Note,Stock) VALUES(DEFAULT,DEFAULT);
                    SELECT Id,Stock,Note FROM dbo.Listed;
                END
                """,false,null,[[]]),
            new("MergeDefaults","","procedure","",
                """
                CREATE PROCEDURE dbo.MergeDefaults AS
                BEGIN
                    SET NOCOUNT ON;
                    MERGE dbo.Merged AS m USING dbo.Customers AS c ON m.Id=c.Id
                    WHEN NOT MATCHED AND c.Id<3 THEN INSERT DEFAULT VALUES;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Stock,Note FROM dbo.Merged;
                END
                """,false,null,[[]]),
            new("MissDefaults","","procedure","","CREATE PROCEDURE dbo.MissDefaults AS BEGIN SET NOCOUNT ON; INSERT dbo.Work DEFAULT VALUES; END",false,null,[[]])];
        await this.CompareReturned(tables,[],sources);
    }

    /// <summary>文字から time への変換と、桁の違う time どうしの変換を、C# を通して T-SQL へ戻しても、丸め方とエラーが同じになること。</summary>
    /// <remarks>time の列を持つ表は、ほかの製品の試験も使う共通の表に無い。</remarks>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task TimesAreTheSameAfterReturning(){
        string?[] texts=["09:30","1PM","12AM"," 9:05:07.1234567 pm ","23:59:59.9999999","12:34:56.12345674","12:34:56:789","2024-02-29T12:34:56.7895","Feb 29 2024 1:02PM","2024-02-29","2024 February 29 1:02",
            "1:02:03 +09:00","",null];
        CrossTable[] tables=[..CrossProductFiles.Tables(),new("Clocks",["Id"],[new("Id","int","int"),new("Said","string","nvarchar(40)",true)],
            [..texts.Select(static (text,index)=>new[]{index.ToString(System.Globalization.CultureInfo.InvariantCulture),text})])];
        await this.CompareReturned(tables,[],[
            new("ReadClocks","","procedure","",
                """
                CREATE PROCEDURE dbo.ReadClocks AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT Id,CAST(Said AS time) AS Full7,CONVERT(time(3),Said) AS Milli,CAST(Said AS time(0)) AS Whole,CAST(CAST(Said AS time(4)) AS time(1)) AS Twice FROM dbo.Clocks;
                    SELECT Id FROM dbo.Clocks WHERE CAST(Said AS time(2))>='12:00' AND CAST(Said AS time)<CAST('23:59:59.9999' AS time(4));
                    SELECT Id,CASE WHEN Id<3 THEN CAST(Said AS time(0)) ELSE CAST(Said AS time(5)) END AS Longer,ISNULL(CAST(Said AS time(1)),'8:07:06.55') AS Filled FROM dbo.Clocks;
                END
                """,false,null,[[]]),
            new("KeepClocks","","procedure","",
                """
                CREATE PROCEDURE dbo.KeepClocks AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @a time='1:02:03.4567891',@b time(0),@c time(2)='23:59:59.999',@s nvarchar(20)=N'10:20:30.55',@n int=0;
                    SET @b=@a;
                    IF @b>@a SET @n+=1;
                    SELECT @b AS B,@c AS C,@n AS N;
                    SET @b=@s;
                    SET @c=@b;
                    SELECT @a AS A,@b AS B,@c AS C;
                END
                """,false,null,[[]]),
            new("StyledClocks","","procedure","",
                """
                CREATE PROCEDURE dbo.StyledClocks AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @a time(3)=CONVERT(time(3),'29/02/2024 1:02:03.4567',103),@s varchar(40)='02/29/24 3PM';
                    SELECT @a,CONVERT(time(0),@s,1),CONVERT(time,'2024/2/29 23:59',111),CONVERT(time,N'12:34:56:789',114);
                    SELECT Id,CONVERT(time(0),Said,108) FROM dbo.Clocks WHERE Said NOT LIKE '%-%';
                    BEGIN TRY SELECT CONVERT(time,@s,108); END TRY BEGIN CATCH SELECT ERROR_NUMBER(); END CATCH;
                    BEGIN TRY SELECT CONVERT(time,@s,101); END TRY BEGIN CATCH SELECT ERROR_NUMBER(); END CATCH;
                END
                """,false,null,[[]]),
            ..new[]{"25:00","0PM","1:02:03.1234567891","2024-02-30 1:02","noon"}.Select(static (text,index)=>new CrossSource("MissClock"+index.ToString(System.Globalization.CultureInfo.InvariantCulture),"","procedure","",
                $"CREATE PROCEDURE dbo.MissClock{index.ToString(System.Globalization.CultureInfo.InvariantCulture)} AS BEGIN SET NOCOUNT ON; DECLARE @s nvarchar(40)=N'{text}'; SELECT CAST(@s AS time(3)) AS T; END",false,null,[[]]))]);
        // イスラム暦の日付を読む番号は変換しない。
        await using var server=await CrossProductServer.CreateAsync(tables,["CREATE PROCEDURE dbo.StyledClock AS BEGIN SET NOCOUNT ON; SELECT CONVERT(time(0),Said,130) AS T FROM dbo.Clocks; END"]);
        Assert.Contains("書式の番号 130 を付けた、文字から time",Assert.Single((await GenerateAsync(server)).Compatibility,static issue=>issue.Name=="StyledClock").Difference,StringComparison.Ordinal);
    }

    /// <summary>ほかの表と結び付けて消す DELETE … FROM と、WITH の名前から消す DELETE を、C# を通して T-SQL へ戻しても、同じ行が1回だけ消えること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task DeletesFromJoinsAreTheSameAfterReturning()=>this.CompareReturned([..CrossProductFiles.Tables(),
        new("Facts",["[Fact Key]","[Day Key]"],[new("Fact Key","long","bigint IDENTITY(1,1)"),new("Day Key","date","date"),new("Source ID","int","int")],[]),
        new("Staged",["[Staging Key]"],[new("Staging Key","long","bigint"),new("Source ID","int","int",true)],[["1","20"],["2","20"],["3","40"],["4",null]])],
        ["INSERT dbo.Facts([Day Key],[Source ID]) VALUES('2024-01-01',10),('2024-01-01',20),('2024-01-02',20),('2024-01-03',30)"],[
            new("DeleteTwiceFrom","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteTwiceFrom AS
                BEGIN
                    SET NOCOUNT ON;
                    DELETE dbo.Journal;
                    DELETE FROM dbo.Work FROM dbo.Work AS w INNER JOIN dbo.Orders AS o ON o.CustomerId=w.Id WHERE o.Total>0;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id FROM dbo.Work;
                END
                """,false,null,[[]]),
            new("DeleteOther","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteOther AS
                BEGIN
                    SET NOCOUNT ON;
                    DELETE dbo.Work FROM dbo.Orders o WHERE o.Id=Work.Id AND o.Total<100;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id FROM dbo.Work;
                END
                """,false,null,[[]]),
            new("DeleteMissing","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteMissing AS
                BEGIN
                    SET NOCOUNT ON;
                    DELETE w FROM dbo.Work w LEFT JOIN dbo.Orders o ON o.CustomerId=w.Id WHERE o.Id IS NULL;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id FROM dbo.Work;
                END
                """,false,null,[[]]),
            new("DeleteOptional","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteOptional AS
                BEGIN
                    SET NOCOUNT ON;
                    DELETE w FROM dbo.Work w LEFT JOIN dbo.Orders o ON o.CustomerId=w.Id WHERE w.Id>1;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id FROM dbo.Work;
                END
                """,false,null,[[]]),
            new("DeleteJoinedRows","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteJoinedRows AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t AS TABLE(Id int PRIMARY KEY,Least int);
                    INSERT @t VALUES(1,0),(3,1);
                    DELETE dbo.Journal;
                    DELETE w FROM dbo.Work w JOIN @t t ON t.Id=w.Id AND w.Stock>=t.Least;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id FROM dbo.Work;
                END
                """,false,null,[[]]),
            new("DeleteRanked","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteRanked AS
                BEGIN
                    SET NOCOUNT ON;
                    WITH r(Item,Rest) AS(SELECT TOP(1) Id,Stock FROM dbo.Work ORDER BY Id DESC) DELETE FROM r WHERE Item>0;
                    SELECT @@ROWCOUNT AS N;
                    WITH s AS(SELECT * FROM dbo.Work WHERE Id>1) DELETE s FROM s JOIN dbo.Customers c ON c.Id=s.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id FROM dbo.Work;
                END
                """,false,null,[[]]),
            new("DeleteSelf","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteSelf AS
                BEGIN
                    SET NOCOUNT ON;
                    DELETE dbo.Journal;
                    DELETE a FROM dbo.Work a JOIN dbo.Work b ON b.Id=a.Id+1;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id FROM dbo.Work;
                END
                """,false,null,[[]]),
            new("DeleteDated","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteDated AS
                BEGIN
                    SET NOCOUNT ON;
                    DELETE FROM dbo.Facts FROM dbo.Facts AS f INNER JOIN dbo.Staged AS s ON f.[Source ID]=s.[Source ID];
                    SELECT @@ROWCOUNT AS N;
                    SELECT [Fact Key],[Source ID] FROM dbo.Facts;
                END
                """,false,null,[[]]),
            new("DeleteNothing","","procedure","",
                """
                CREATE PROCEDURE dbo.DeleteNothing AS
                BEGIN
                    SET NOCOUNT ON;
                    DELETE w FROM dbo.Work w JOIN dbo.Orders o ON o.Id=w.Id WHERE 1=0;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id FROM dbo.Work;
                END
                """,false,null,[[]])
        ]);

    /// <summary>一時表と表変数の行を、ほかの表と結び付けて直す文と消す文を、C# を通して T-SQL へ戻しても、同じ行になること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task JoinedWorkRowsAreTheSameAfterReturning()=>this.CompareReturned(CrossProductFiles.Tables(),[],[
            new("WorkJoined","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoined AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    UPDATE c SET Total=o.Total+c.Total,City=o.City FROM #c c JOIN dbo.Orders o ON o.Id=c.Id WHERE o.City IS NOT NULL;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c;
                END
                """,false,null,[[]]),
            new("WorkJoinedNamed","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoinedNamed AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    UPDATE #c SET Total=o.Total*2 FROM dbo.Orders o WHERE o.Id=#c.Id AND #c.Total<3;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c;
                END
                """,false,null,[[]]),
            new("WorkJoinedVariable","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoinedVariable AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,N int NOT NULL);
                    INSERT @t VALUES(1,10),(2,20),(3,30),(91,40);
                    UPDATE t SET N+=c.Id FROM @t t JOIN dbo.Customers c ON c.Id=t.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t;
                END
                """,false,null,[[]]),
            new("WorkJoinedPlain","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoinedPlain AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,N int NOT NULL);
                    INSERT @t VALUES(1,10),(2,20),(3,30),(91,40);
                    UPDATE @t SET N=c.Id*3 FROM @t JOIN dbo.Customers c ON c.Id=[@t].Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t;
                END
                """,false,null,[[]]),
            new("WorkJoinedEach","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoinedEach AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,N int NOT NULL);
                    INSERT @t VALUES(1,10),(2,20),(3,30),(91,40);
                    UPDATE c SET Total=t.N FROM #c c JOIN @t t ON t.Id=c.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c;
                    DELETE t FROM @t t JOIN #c c ON c.Id=t.Id AND c.Total>10;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t;
                END
                """,false,null,[[]]),
            new("WorkJoinedOptional","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoinedOptional AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    UPDATE c SET Total=o.Total FROM #c c LEFT JOIN dbo.Orders o ON o.Id=c.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c;
                END
                """,false,null,[[]]),
            new("WorkJoinedRequired","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoinedRequired AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,N int NOT NULL);
                    INSERT @t VALUES(1,10),(2,20),(3,30),(91,40);
                    UPDATE t SET N=o.CustomerId FROM @t t LEFT JOIN dbo.Orders o ON o.Id=t.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t;
                END
                """,false,null,[[]]),
            new("WorkJoinedLong","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoinedLong AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    UPDATE c SET City=REPLICATE(N'あ',c.Id+o.Id) FROM #c c JOIN dbo.Orders o ON o.Id=c.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c;
                END
                """,false,null,[[]]),
            new("WorkRepeated","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkRepeated AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,N int NOT NULL);
                    INSERT @t VALUES(1,10),(2,20),(3,30),(91,40);
                    UPDATE t SET N=o.CustomerId FROM @t t JOIN dbo.Orders o ON o.CustomerId=t.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t;
                END
                """,false,null,[[]]),
            new("WorkFollowing","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkFollowing AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #v([Item ID] int,[Valid From] datetime2(7),[Valid To] datetime2(7) NULL);
                    INSERT #v([Item ID],[Valid From]) VALUES(1,'2024-01-01'),(1,'2024-02-01'),(1,'2024-03-01'),(2,'2024-01-05');
                    UPDATE v SET [Valid To]=COALESCE((SELECT MIN([Valid From]) FROM #v AS w WHERE w.[Item ID]=v.[Item ID] AND w.[Valid From]>v.[Valid From]),'99991231 23:59:59.9999999') FROM #v AS v;
                    SELECT [Item ID],[Valid From],[Valid To] FROM #v ORDER BY [Item ID],[Valid From];
                END
                """,false,null,[[]]),
            new("WorkReadsTables","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkReadsTables AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,N int NOT NULL);
                    INSERT @t VALUES(1,10),(2,20),(3,30),(91,40);
                    UPDATE #c SET Total=(SELECT SUM(o.Total) FROM dbo.Orders o WHERE o.CustomerId=#c.Id) WHERE Id IN(SELECT CustomerId FROM dbo.Orders);
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c;
                    DELETE @t WHERE NOT EXISTS(SELECT 1 FROM dbo.Customers c WHERE c.Id=[@t].Id);
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t;
                END
                """,false,null,[[]]),
            new("WorkDeleteMissing","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkDeleteMissing AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    DELETE c FROM #c c LEFT JOIN dbo.Orders o ON o.CustomerId=c.Id WHERE o.Id IS NULL;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c;
                END
                """,false,null,[[]]),
            new("WorkDeleteTwice","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkDeleteTwice AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    DELETE FROM #c FROM #c AS c INNER JOIN dbo.Orders o ON o.CustomerId=c.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c;
                END
                """,false,null,[[]]),
            new("WorkJoinedUndone","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkJoinedUndone AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2),City nvarchar(3) COLLATE DATABASE_DEFAULT NOT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(3,3),(4,4),(90,90);
                    DECLARE @t TABLE(Id int NOT NULL PRIMARY KEY,N int NOT NULL);
                    INSERT @t VALUES(1,10),(2,20),(3,30),(91,40);
                    BEGIN TRAN;
                    UPDATE c SET Total=o.Total FROM #c c JOIN dbo.Orders o ON o.Id=c.Id;
                    DELETE t FROM @t t JOIN dbo.Orders o ON o.Id=t.Id;
                    ROLLBACK;
                    SELECT Id,Total,City FROM #c;
                    SELECT Id,N FROM @t;
                END
                """,false,null,[[]])
        ]);

    /// <summary>一時表と表変数へ書く MERGE を、C# を通して T-SQL へ戻しても、同じ行とエラーになること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task WorkMergesAreTheSameAfterReturning()=>this.CompareReturned(CrossProductFiles.Tables(),[],[
            new("WorkMerged","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMerged AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    MERGE #c AS c USING dbo.Orders AS o ON o.Id=c.Id
                    WHEN MATCHED AND o.City IS NULL THEN DELETE
                    WHEN MATCHED THEN UPDATE SET Total+=o.Total,City=o.City
                    WHEN NOT MATCHED THEN INSERT(Id,Total) VALUES(o.Id,o.Total)
                    WHEN NOT MATCHED BY SOURCE AND c.Id>90 THEN DELETE
                    WHEN NOT MATCHED BY SOURCE THEN UPDATE SET City=DEFAULT,Total=c.Total/2;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedVariable","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedVariable AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(Id int NOT NULL,N int NULL);
                    INSERT @t VALUES(1,10),(1,10),(2,20),(91,40);
                    MERGE @t AS t USING(SELECT CustomerId,COUNT(*) AS C FROM dbo.Orders GROUP BY CustomerId) AS s ON s.CustomerId=t.Id
                    WHEN MATCHED THEN UPDATE SET N=t.N*s.C
                    WHEN NOT MATCHED BY TARGET THEN INSERT VALUES(s.CustomerId,NULL)
                    WHEN NOT MATCHED BY SOURCE THEN DELETE;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t ORDER BY Id,N;
                END
                """,false,null,[[]]),
            new("WorkMergedPlain","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedPlain AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(Id int NOT NULL,N int NULL);
                    INSERT @t VALUES(1,10),(1,10),(2,20),(91,40);
                    MERGE @t USING dbo.Customers AS s ON [@t].Id=s.Id WHEN MATCHED THEN UPDATE SET N+=s.Id;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t ORDER BY Id,N;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    MERGE INTO #c USING @t AS s ON #c.Id=s.Id AND s.Id>1 WHEN MATCHED THEN UPDATE SET Total-=s.N;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedItself","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedItself AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(Id int NOT NULL,N int NULL);
                    INSERT @t VALUES(1,10),(1,10),(2,20),(91,40);
                    MERGE @t AS t USING(SELECT DISTINCT Id,N FROM @t) AS s ON t.Id=s.Id+1 WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT(N,Id) VALUES(s.Id,s.N);
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,N FROM @t ORDER BY Id,N;
                END
                """,false,null,[[]]),
            new("WorkMergedSwap","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedSwap AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    BEGIN TRY
                        MERGE #c AS c USING(VALUES(1,2,20,N'x'),(2,1,10,N'y'),(90,95,1,N'z'),(7,90,1,N'w')) s(I,K,V,S) ON c.Id=s.I WHEN MATCHED THEN UPDATE SET Id=s.K,Total=s.V,City=s.S WHEN NOT MATCHED THEN INSERT(Id,Total,City) VALUES(s.K,s.V,s.S);
                        SELECT 0;
                    END TRY
                    BEGIN CATCH
                        SELECT ERROR_NUMBER();
                    END CATCH;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedTwice","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedTwice AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    BEGIN TRY
                        MERGE #c AS c USING(VALUES(1,1,1,N'x'),(1,1,1,N'x')) s(I,K,V,S) ON c.Id=s.I WHEN MATCHED THEN UPDATE SET Id=s.K,Total=s.V,City=s.S;
                        SELECT 0;
                    END TRY
                    BEGIN CATCH
                        SELECT ERROR_NUMBER();
                    END CATCH;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                    MERGE #c AS c USING(VALUES(1),(1)) s(Id) ON c.Id=s.Id WHEN MATCHED THEN DELETE;
                    SELECT @@ROWCOUNT AS N;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedSameKey","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedSameKey AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    BEGIN TRY
                        MERGE #c AS c USING(VALUES(1,1,5,N'x'),(9,9,1,N'x'),(9,9,1,N'x')) s(I,K,V,S) ON c.Id=s.I WHEN MATCHED THEN UPDATE SET Id=s.K,Total=s.V,City=s.S WHEN NOT MATCHED THEN INSERT(Id,Total,City) VALUES(s.K,s.V,s.S);
                        SELECT 0;
                    END TRY
                    BEGIN CATCH
                        SELECT ERROR_NUMBER();
                    END CATCH;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedCheck","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedCheck AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    BEGIN TRY
                        MERGE #c AS c USING(VALUES(1,1,5,N'x'),(8,8,2000,N'x')) s(I,K,V,S) ON c.Id=s.I WHEN MATCHED THEN UPDATE SET Id=s.K,Total=s.V,City=s.S WHEN NOT MATCHED THEN INSERT(Id,Total,City) VALUES(s.K,s.V,s.S);
                        SELECT 0;
                    END TRY
                    BEGIN CATCH
                        SELECT ERROR_NUMBER();
                    END CATCH;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedNull","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedNull AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    BEGIN TRY
                        MERGE #c AS c USING(VALUES(9,9,20,N'x'),(1,1,NULL,N'x')) s(I,K,V,S) ON c.Id=s.I WHEN MATCHED THEN UPDATE SET Id=s.K,Total=s.V,City=s.S WHEN NOT MATCHED THEN INSERT(Id,Total,City) VALUES(s.K,s.V,s.S);
                        SELECT 0;
                    END TRY
                    BEGIN CATCH
                        SELECT ERROR_NUMBER();
                    END CATCH;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedLong","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedLong AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    BEGIN TRY
                        MERGE #c AS c USING(VALUES(1,1,20,N'x'),(2,2,1,N'long')) s(I,K,V,S) ON c.Id=s.I WHEN MATCHED THEN UPDATE SET Id=s.K,Total=s.V,City=s.S WHEN NOT MATCHED THEN INSERT(Id,Total,City) VALUES(s.K,s.V,s.S);
                        SELECT 0;
                    END TRY
                    BEGIN CATCH
                        SELECT ERROR_NUMBER();
                    END CATCH;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedNumbers","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedNumbers AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #n(No int IDENTITY(10,5),Id int UNIQUE,V int NOT NULL DEFAULT 7);
                    INSERT #n(Id,V) VALUES(1,1);
                    MERGE #n AS n USING dbo.Customers AS s ON n.Id=s.Id WHEN NOT MATCHED THEN INSERT(Id) VALUES(s.Id) WHEN MATCHED THEN UPDATE SET V=DEFAULT;
                    SELECT @@ROWCOUNT,SCOPE_IDENTITY();
                    MERGE #n AS n USING(VALUES(1)) s(Id) ON n.Id=s.Id WHEN NOT MATCHED THEN INSERT(Id) VALUES(s.Id);
                    SELECT @@ROWCOUNT,SCOPE_IDENTITY();
                    SELECT COUNT(*),MIN(No),MAX(No),SUM(V) FROM #n;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    MERGE #c AS c USING(VALUES(1)) s(Id) ON c.Id=s.Id WHEN MATCHED THEN DELETE;
                    SELECT SCOPE_IDENTITY();
                    MERGE #c AS c USING(VALUES(2)) s(Id) ON c.Id=s.Id WHEN NOT MATCHED THEN INSERT(Id,Total) VALUES(3,3);
                    SELECT SCOPE_IDENTITY();
                END
                """,false,null,[[]]),
            new("WorkMergedUndone","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedUndone AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c(Id int NOT NULL PRIMARY KEY,Total decimal(9,2) NOT NULL CHECK(Total<1000),City nvarchar(3) COLLATE DATABASE_DEFAULT NULL DEFAULT N'-');
                    INSERT #c(Id,Total) VALUES(1,1),(2,2),(90,90),(91,91);
                    DECLARE @t TABLE(Id int NOT NULL,N int NULL);
                    INSERT @t VALUES(1,10),(1,10),(2,20),(91,40);
                    BEGIN TRAN;
                    MERGE #c AS c USING dbo.Orders AS o ON o.Id=c.Id WHEN MATCHED THEN UPDATE SET Total=0 WHEN NOT MATCHED THEN INSERT(Id,Total) VALUES(o.Id,1) WHEN NOT MATCHED BY SOURCE THEN DELETE;
                    MERGE @t AS t USING dbo.Customers AS s ON t.Id=s.Id WHEN MATCHED THEN DELETE;
                    ROLLBACK;
                    SELECT Id,Total,City FROM #c ORDER BY Id;
                    SELECT Id,N FROM @t ORDER BY Id;
                END
                """,false,null,[[]]),
            new("WorkMergedNames","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedNames AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #v([Item ID] int NOT NULL,[Valid From] date NULL,[class] bigint NULL,Raw varbinary(4) NULL);
                    INSERT #v VALUES(1,'2024-01-01',5,0x01);
                    MERGE #v AS v USING(VALUES(1),(2)) s([Item ID]) ON v.[Item ID]=s.[Item ID]
                    WHEN MATCHED THEN UPDATE SET [Valid From]=DATEADD(DAY,1,v.[Valid From]),[class]+=1,Raw=NULL
                    WHEN NOT MATCHED THEN INSERT([class],[Item ID],[Valid From],Raw) VALUES(9,s.[Item ID],'2024-05-05',0x0203);
                    SELECT * FROM #v ORDER BY [Item ID];
                END
                """,false,null,[[]]),
            new("WorkMergedDefaults","","procedure","",
                """
                CREATE PROCEDURE dbo.WorkMergedDefaults AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(Id int DEFAULT 4,N nvarchar(5) COLLATE DATABASE_DEFAULT DEFAULT N'abc',X int);
                    MERGE @t AS t USING(VALUES(1),(2)) s(Id) ON 1=0 WHEN NOT MATCHED THEN INSERT(X,Id) VALUES(s.Id,DEFAULT);
                    MERGE @t AS t USING(VALUES(1),(2)) s(Id) ON t.X=s.Id+1 WHEN NOT MATCHED THEN INSERT DEFAULT VALUES;
                    SELECT @@ROWCOUNT;
                    SELECT Id,N,X FROM @t ORDER BY X;
                END
                """,false,null,[[]])
        ]);

    /// <summary>一時表の TRUNCATE TABLE を、C# を通して T-SQL へ戻しても、行と番号が同じになること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WorkTruncatesAreTheSameAfterReturning(){
        var code=await this.CompareReturned(CrossProductFiles.Tables(),[],[
                new("WorkTruncated","","procedure","",
                    """
                    CREATE PROCEDURE dbo.WorkTruncated AS
                    BEGIN
                        CREATE TABLE #t(N int IDENTITY(3,2),V int UNIQUE);
                        INSERT #t(V) VALUES(1),(2),(3);
                        TRUNCATE TABLE #t;
                        SELECT @@ROWCOUNT,@@ERROR,SCOPE_IDENTITY();
                        INSERT #t(V) VALUES(1);
                        SELECT N,V FROM #t ORDER BY N;
                        TRUNCATE TABLE #t;
                        TRUNCATE TABLE #t;
                        SELECT COUNT(*) FROM #t;
                    END
                    """,false,null,[[]]),
                new("WorkTruncatedUndone","","procedure","",
                    """
                    CREATE PROCEDURE dbo.WorkTruncatedUndone AS
                    BEGIN
                        CREATE TABLE #t(N int IDENTITY(3,2),V int UNIQUE);
                        INSERT #t(V) VALUES(1),(2),(3);
                        BEGIN TRAN;
                        INSERT #t(V) VALUES(4);
                        TRUNCATE TABLE #t;
                        INSERT #t(V) VALUES(2),(5),(6),(7),(8),(9),(10);
                        TRUNCATE TABLE #t;
                        ROLLBACK;
                        INSERT #t(V) VALUES(11);
                        SELECT N,V FROM #t ORDER BY N;
                    END
                    """,false,null,[[]]),
                new("WorkTruncatedSaved","","procedure","",
                    """
                    CREATE PROCEDURE dbo.WorkTruncatedSaved AS
                    BEGIN
                        CREATE TABLE #t(N int IDENTITY(3,2),V int UNIQUE);
                        INSERT #t(V) VALUES(1),(2),(3);
                        BEGIN TRAN;
                        SAVE TRAN one;
                        TRUNCATE TABLE #t;
                        INSERT #t(V) VALUES(5);
                        ROLLBACK TRAN one;
                        INSERT #t(V) VALUES(7);
                        TRUNCATE TABLE #t;
                        SAVE TRAN two;
                        INSERT #t(V) VALUES(5);
                        ROLLBACK TRAN two;
                        INSERT #t(V) VALUES(8);
                        SELECT N,V FROM #t ORDER BY N;
                        COMMIT;
                        INSERT #t(V) VALUES(9);
                        SELECT N,V FROM #t ORDER BY N;
                    END
                    """,false,null,[[]]),
                new("WorkTruncatedExplicit","","procedure","",
                    """
                    CREATE PROCEDURE dbo.WorkTruncatedExplicit AS
                    BEGIN
                        CREATE TABLE #t(N int IDENTITY(3,2),V int UNIQUE);
                        INSERT #t(V) VALUES(1),(2),(3);
                        SET IDENTITY_INSERT #t ON;
                        TRUNCATE TABLE #t;
                        INSERT #t(N,V) VALUES(20,1);
                        SET IDENTITY_INSERT #t OFF;
                        INSERT #t(V) VALUES(7);
                        SELECT N,V FROM #t ORDER BY N;
                    END
                    """,false,null,[[]]),
                new("WorkTruncatedDoomed","","procedure","",
                    """
                    CREATE PROCEDURE dbo.WorkTruncatedDoomed AS
                    BEGIN
                        DECLARE @x int;
                        CREATE TABLE #t(N int IDENTITY(3,2),V int UNIQUE);
                        INSERT #t(V) VALUES(1),(2),(3);
                        SET XACT_ABORT ON;
                        BEGIN TRY
                            BEGIN TRAN;
                            SET @x=1/0;
                        END TRY
                        BEGIN CATCH
                            BEGIN TRY
                                TRUNCATE TABLE #t;
                            END TRY
                            BEGIN CATCH
                                SELECT ERROR_NUMBER();
                                ROLLBACK;
                            END CATCH;
                        END CATCH;
                        SELECT N,V FROM #t ORDER BY N;
                    END
                    """,false,null,[[]])
            ]);
        Assert.Contains("sql.Complete(t.Truncate());",code,StringComparison.Ordinal);
    }

    /// <summary>本物の表の TRUNCATE TABLE を、C# を通して T-SQL へ戻しても、行と番号が同じになること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task TruncatesAreTheSameAfterReturning(){
        var code=await this.CompareReturned([new("Numbered",["No"],[new("No","int","int IDENTITY(10,5)"),new("V","int","int",true)],[])],["INSERT dbo.Numbered(V) VALUES(1),(2),(3)"],[
            new("Emptied","","procedure","",
                """
                CREATE PROCEDURE dbo.Emptied AS
                BEGIN
                    BEGIN TRANSACTION;
                    TRUNCATE TABLE dbo.Numbered;
                    SELECT @@ROWCOUNT,@@ERROR;
                    INSERT dbo.Numbered(V) VALUES(4);
                    SELECT No,V FROM dbo.Numbered ORDER BY No;
                    ROLLBACK;
                    INSERT dbo.Numbered(V) VALUES(5);
                    SELECT No,V FROM dbo.Numbered ORDER BY No;
                    TRUNCATE TABLE Numbered;
                    INSERT dbo.Numbered(V) VALUES(6);
                    SELECT No,V FROM dbo.Numbered ORDER BY No;
                END
                """,false,null,[[]])
            ]);
        Assert.Contains("sql.Truncate(\"dbo\",\"Numbered\");",code,StringComparison.Ordinal);
    }

    /// <summary>C# の名前にできない列の名前を持つ一時表と表変数を、C# を通して T-SQL へ戻しても、同じ名前の列と同じ行になること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task NamedWorkColumnsAreTheSameAfterReturning(){
        var code=await this.CompareReturned(CrossProductFiles.Tables(),[],[
            new("NamedColumns","","procedure","",
                """
                CREATE PROCEDURE dbo.NamedColumns AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #c([Source City ID] int PRIMARY KEY,[Source_City_ID] int,[City Name] nvarchar(9) COLLATE DATABASE_DEFAULT,[2nd] int DEFAULT 5,[class] int,[ToString] int,[a]]b] int IDENTITY(3,2));
                    INSERT #c([Source City ID],[Source_City_ID],[City Name],[class]) SELECT Id,Id*2,City,Id*3 FROM dbo.Customers;
                    UPDATE #c SET [Source_City_ID]=[Source City ID]+100,[City Name]=[City Name]+N'!' WHERE [Source City ID]<3;
                    UPDATE #c SET [class]=[2nd]*[Source_City_ID] WHERE [ToString] IS NULL AND [a]]b]>3;
                    DELETE #c WHERE [Source City ID]=2;
                    SELECT [Source City ID],c.[Source_City_ID],[City Name] AS [Name of City],[2nd],[class],[ToString],[a]]b] FROM #c AS c;
                END
                """,false,null,[[]]),
            new("NamedInto","","procedure","",
                """
                CREATE PROCEDURE dbo.NamedInto AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT Id AS [Order ID],Total*2 AS [Twice The Total],City AS [City Name] INTO #o FROM dbo.Orders WHERE Id<4;
                    DECLARE @t AS TABLE([Order ID] int NOT NULL PRIMARY KEY,[Row] int,CHECK([Order ID]<100));
                    INSERT @t([Order ID],[Row]) SELECT [Order ID],10-[Order ID] FROM #o;
                    SELECT o.[Order ID],t.[Row],o.[Twice The Total] FROM #o o JOIN @t t ON t.[Order ID]=o.[Order ID];
                    SELECT [City Name],COUNT(*) AS [Number of Rows] FROM #o GROUP BY [City Name];
                    INSERT @t VALUES(1,1);
                END
                """,false,null,[[]]),
            new("NamedMissing","","procedure","",
                """
                CREATE PROCEDURE dbo.NamedMissing AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE([No Null] int NOT NULL);
                    INSERT @t SELECT CustomerId FROM dbo.Orders;
                END
                """,false,null,[[]]),
            new("NamedMerge","","procedure","",
                """
                CREATE PROCEDURE dbo.NamedMerge AS
                BEGIN
                    SET NOCOUNT ON;
                    CREATE TABLE #m([Item No] int PRIMARY KEY,[In Stock] int);
                    INSERT #m VALUES(1,10),(99,1);
                    MERGE dbo.Work AS w USING #m AS m ON m.[Item No]=w.Id
                    WHEN MATCHED THEN UPDATE SET Stock=m.[In Stock]+w.Stock
                    WHEN NOT MATCHED THEN INSERT(Id,Stock) VALUES(m.[Item No],m.[In Stock])
                    WHEN NOT MATCHED BY SOURCE THEN DELETE;
                    SELECT Id,Stock FROM dbo.Work;
                END
                """,false,null,[[]])
        ]);
        // 使える名前は、そのまま。使えない名前と重なる名前だけを変える。
        string[] parts=["int? Order_ID,int? Row)","[property:global::Seamless.Database.SqlName(\"Source City ID\")]int? Source_City_ID_,int? Source_City_ID,","[property:global::Seamless.Database.SqlName(\"2nd\")]int? _nd,int? @class,",
            "[property:global::Seamless.Database.SqlName(\"ToString\")]int? ToString_,"];
        Assert.All(parts,part=>Assert.Contains(part,code,StringComparison.Ordinal));
    }

    /// <summary>途中で値を返すか、くり返しのあるスカラー関数が、C# でも、C# から戻した T-SQL でも、同じ値とエラーになること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SteppedFunctionsAreTheSameAfterReturning(){
        static Dictionary<string,string?>[] Calls(string name,params string?[] values)=>[..values.Select(value=>new Dictionary<string,string?>{[name]=value})];
        static CrossSource Function(string name,string sql,Dictionary<string,string?>[] calls)=>new(name,"","function","",sql,false,null,calls);
        CrossSource[] sources=[
            Function("Letters",
                """
                CREATE FUNCTION dbo.Letters(@n int) RETURNS nvarchar(12) AS
                BEGIN
                    DECLARE @s varchar(5)='',@i int;
                    IF @n IS NULL RETURN N'なし';
                    SET @i=0;
                    WHILE 1=1
                    BEGIN
                        SET @i+=1;
                        IF @i>@n BREAK;
                        IF @i%3=0 CONTINUE;
                        DECLARE @part varchar(3)=CAST(@i AS varchar(3)),@kept int;
                        SET @kept=ISNULL(@kept,100)+1;
                        SET @s=@s+@part;
                        IF LEN(@s)=5 BEGIN RETURN @s+N'/'+CAST(@kept AS nvarchar(9)); SET @s='x'; END
                    END;
                    RETURN @s;
                END
                """,Calls("n",null,"0","1","4","99")),
            Function("IsPrime",
                """
                CREATE FUNCTION dbo.IsPrime(@n int) RETURNS bit AS
                BEGIN
                    DECLARE @d int=2;
                    IF @n<2 RETURN 0;
                    IF @n IS NULL RETURN NULL;
                    WHILE @d*@d<=@n
                    BEGIN
                        IF @n%@d=0 RETURN 0;
                        SET @d=@d+1;
                    END
                    RETURN 1;
                END
                """,Calls("n",null,"-3","2","49","97","2147483647")),
            Function("Grade",
                """
                CREATE FUNCTION dbo.Grade(@p decimal(9,4)) RETURNS varchar(6) AS
                BEGIN
                    DECLARE @r decimal(5,1);
                    SET @r=@p;
                    IF @r>=90 RETURN 'excellent';
                    ELSE IF @r>=60 BEGIN SET @p=@p-60; IF @p>5 RETURN CONVERT(varchar(9),@p); END
                    ELSE RETURN CONVERT(varchar(9),@r);
                    RETURN 'plain';
                END
                """,Calls("p",null,"89.95","89.9499","61.5","70.25","3.14159","99999.9")),
            Function("CityOrCount",
                """
                CREATE FUNCTION dbo.CityOrCount(@n int) RETURNS nvarchar(20) AS
                BEGIN
                    IF @n<0 RETURN (SELECT COUNT(*) FROM dbo.Orders WHERE Id>-@n);
                    IF @n=0 RETURN dbo.Grade(95);
                    RETURN (SELECT City FROM dbo.Orders WHERE Id=@n);
                END
                """,Calls("n",null,"-3","0","1","999")),
            Function("SplitEvenly",
                """
                CREATE FUNCTION dbo.SplitEvenly(@n int) RETURNS bigint AS
                BEGIN
                    DECLARE @t smallint=3,@sum bigint=0;
                    WHILE @t>=@n
                    BEGIN
                        SELECT @sum=@sum+12/@t,@t=@t-1;
                    END;
                    IF @sum>20 RETURN @sum*1000000000;
                    RETURN @sum;
                END
                """,Calls("n",null,"4","2","1","0")),
            Function("NextWorkday",
                """
                CREATE FUNCTION dbo.NextWorkday(@d date) RETURNS date AS
                BEGIN
                    IF @d IS NULL RETURN NULL;
                    SET @d=DATEADD(day,1,@d);
                    WHILE DATEDIFF(day,'1900-01-01',@d)%7>4 SET @d=DATEADD(day,1,@d);
                    RETURN @d;
                END
                """,Calls("d",null,"2024-02-29","2024-03-01","2024-03-02","9999-12-31")),
            Function("ClockOf",
                """
                CREATE FUNCTION dbo.ClockOf(@s nvarchar(30)) RETURNS time(1) AS
                BEGIN
                    DECLARE @t time(3)=@s;
                    IF @t<'06:00' RETURN '06:00';
                    WHILE @t>'22:00' SET @t='21:59:59.96';
                    RETURN @t;
                END
                """,Calls("s",null,"5:59:59.9999","7:08:09.25","11pm","25:00"))];
        var tables=CrossProductFiles.Tables();
        await this.CompareReturned(tables,[],sources);
        // 戻す前の C# も、同じ答えになる。
        await using var server=await CrossProductServer.CreateAsync(tables,[..sources.Select(static source=>source.Sql),
            "CREATE FUNCTION dbo.ReadsRows(@n int) RETURNS int AS BEGIN DECLARE @c int; IF @n=0 RETURN 0; SELECT @c=COUNT(*) FROM dbo.Orders WHERE Id<@n; RETURN @c; END"]);
        var generated=await GenerateAsync(server);
        Assert.Contains("表を読む SELECT",Assert.Single(generated.Compatibility,static issue=>issue.Name=="ReadsRows").Difference,StringComparison.Ordinal);
        using var csharp=new CrossProductCSharp(generated.Files,tables);
        foreach(var source in sources){
            foreach(var call in await server.AskAsync(source)){
                var actual=csharp.Ask(new(source.Name,"","function","",[]),call.Arguments)!;
                Assert.True(CrossProductFiles.Difference(call.Answer,actual) is null,$"{source.Name} {string.Join(",",call.Arguments!)}\n  {CrossProductFiles.Difference(call.Answer,actual)}");
            }
        }
    }

    /// <summary>順序から番号を出す NEXT VALUE FOR を、C# を通して T-SQL へ戻しても、番号とエラーが同じになること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task SequencesAreTheSameAfterReturning(){
        string[] sequences=["CREATE SEQUENCE dbo.Fives AS int START WITH 10 INCREMENT BY 5","CREATE SEQUENCE dbo.Plain START WITH 1",
            "CREATE SEQUENCE dbo.Exact AS decimal(5,0) START WITH 7","CREATE SEQUENCE dbo.Short AS tinyint START WITH 254 NO CACHE"];
        await this.CompareReturned(CrossProductFiles.Tables(),sequences,[
            new("NumbersInVariables","","procedure","",
                """
                CREATE PROCEDURE dbo.NumbersInVariables AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @a int=NEXT VALUE FOR dbo.Fives,@b varchar(9),@c int,@d bigint,@e datetime2(0);
                    SET @b=NEXT VALUE FOR Fives;
                    SELECT @c=NEXT VALUE FOR dbo.Fives,@d=1+NEXT VALUE FOR dbo.Plain;
                    SET @a+=NEXT VALUE FOR dbo.Fives;
                    BEGIN TRANSACTION;
                    SET @e=DATEADD(day,NEXT VALUE FOR dbo.Fives,'2000-01-01');
                    ROLLBACK;
                    SELECT @a AS A,@b AS B,@c AS C,@d AS D,@e AS E;
                END
                """,false,null,[[]]),
            new("NumbersInResults","","procedure","",
                """
                CREATE PROCEDURE dbo.NumbersInResults AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT NEXT VALUE FOR dbo.Fives AS N,NEXT VALUE FOR dbo.Plain AS P,1+NEXT VALUE FOR dbo.Exact AS E;
                    SELECT NEXT VALUE FOR dbo.Plain AS N FROM dbo.Orders WHERE Id<4;
                    SELECT CONCAT('N',NEXT VALUE FOR dbo.Fives) AS N,COUNT(*) AS C FROM dbo.Orders;
                END
                """,false,null,[[]]),
            new("NumbersInRows","","procedure","",
                """
                CREATE PROCEDURE dbo.NumbersInRows AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @t TABLE(N int NOT NULL,V int NULL);
                    INSERT dbo.Journal(Id,WorkId,Note) VALUES(NEXT VALUE FOR dbo.Fives,1,CONCAT('A',NEXT VALUE FOR dbo.Plain)),(NEXT VALUE FOR dbo.Fives,2,NULL);
                    INSERT @t(N,V) SELECT NEXT VALUE FOR dbo.Fives,NEXT VALUE FOR dbo.Plain FROM dbo.Orders WHERE Id<4;
                    SELECT NEXT VALUE FOR dbo.Fives AS N INTO #x FROM dbo.Orders WHERE Id<3;
                    INSERT dbo.Journal(Id,WorkId) SELECT N,1 FROM #x;
                    UPDATE dbo.Work SET Stock=NEXT VALUE FOR dbo.Fives WHERE Id=2;
                    UPDATE @t SET V=V+NEXT VALUE FOR dbo.Exact WHERE N>(SELECT MIN(N) FROM @t);
                    SELECT N,V FROM @t;
                END
                """,false,null,[[]]),
            new("NumbersRunOut","","procedure","",
                """
                CREATE PROCEDURE dbo.NumbersRunOut AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @a int,@b int,@c int,@error int;
                    SET @a=NEXT VALUE FOR dbo.Short;
                    SET @b=NEXT VALUE FOR dbo.Short;
                    BEGIN TRY SET @c=NEXT VALUE FOR dbo.Short; END TRY BEGIN CATCH SET @error=ERROR_NUMBER(); END CATCH
                    SELECT @a AS A,@b AS B,@c AS C,@error AS E;
                END
                """,false,null,[[]])]);
        // 出す番号の数か順番が元と変わりうる形は、理由を出して断る。
        (string Body,string Reason)[] refused=[
            ("IF NEXT VALUE FOR dbo.Fives>1 PRINT 'x';","条件の中の NEXT VALUE FOR"),
            ("SELECT NEXT VALUE FOR dbo.Fives OVER(ORDER BY Id) AS N FROM dbo.Orders;","順番を OVER で決める"),
            ("DECLARE @a int; SELECT @a=NEXT VALUE FOR dbo.Fives FROM dbo.Orders;","表を読む SELECT で、NEXT VALUE FOR を変数へ入れる"),
            ("SELECT NEXT VALUE FOR dbo.Fives AS A,NEXT VALUE FOR fives AS B;","同じ順序 dbo.Fives の番号を2回使う")];
        await using var server=await CrossProductServer.CreateAsync(CrossProductFiles.Tables(),[..sequences,..refused.Select(static (item,index)=>
            $"CREATE PROCEDURE dbo.Refused{index.ToString(System.Globalization.CultureInfo.InvariantCulture)} AS BEGIN SET NOCOUNT ON; {item.Body} END")]);
        var issues=(await GenerateAsync(server)).Compatibility;
        for(var index=0;index<refused.Length;index++){
            var name="Refused"+index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains(refused[index].Reason,string.Join("\n",issues.Where(issue=>issue.Name==name).Select(static issue=>issue.Difference)),StringComparison.Ordinal);
        }
    }

    /// <summary>1つの式にまとめられない分岐のある関数が、T-SQL へ戻しても、同じ値になること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task BranchedFunctionsAreTheSameAfterReturning()=>this.CompareReturned(CrossProductFiles.Tables(),[],[
        new("Graded","","function","",
            """
            CREATE FUNCTION dbo.Graded(@n int) RETURNS nvarchar(20) AS
            BEGIN
                DECLARE @grade nvarchar(20)=N'低い',@bonus int=0;
                IF @n>=80 BEGIN SET @grade=N'高い'; SET @bonus=@n-80; END
                ELSE IF @n>=50 SET @grade=N'普通';
                IF @bonus>10 BEGIN SET @grade=@grade+N'+'+CAST(@bonus AS nvarchar(5)); END
                RETURN @grade;
            END
            """,false,null,[..new[]{null,"0","50","80","90","91"}.Select(static value=>new Dictionary<string,string?>{["n"]=value})])
    ]);

    /// <summary>番号と計算列のある表へ、列を書かずに入れる INSERT を、C# を通して T-SQL へ戻しても、同じ列へ入ること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task UnlistedColumnsAreTheSameAfterReturning()=>this.CompareReturned(
        [..CrossProductFiles.Tables(),new("Counted",["Id"],[new("V","int","int",true),new("Id","int","int IDENTITY(10,5)"),new("S","string","nvarchar(9)",true)],[])],
        ["ALTER TABLE dbo.Counted ADD W AS V*2","ALTER TABLE dbo.Counted ADD Z int NULL"],
        [new("WriteUnlisted","","procedure","",
            """
            CREATE PROCEDURE dbo.WriteUnlisted AS
            BEGIN
                SET NOCOUNT ON;
                INSERT dbo.Counted VALUES(1,N'a',3),(2,NULL,4);
                INSERT dbo.Counted SELECT Id,N'b',CustomerId FROM dbo.Orders WHERE Id=3;
                INSERT dbo.Counted VALUES(5,DEFAULT,6);
                MERGE dbo.Counted AS t USING(SELECT 7 AS a) AS s ON t.V=s.a WHEN NOT MATCHED THEN INSERT VALUES(s.a,N'm',NULL);
                SELECT Id,V,S,W,Z FROM dbo.Counted;
            END
            """,false,null,[[]])]);

    /// <summary>照合順序を書いていない一時表の文字の列は、データベースではなく、サーバーの照合順序で比べること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task TemporaryTextIsTheSameAfterReturning()=>this.CompareReturned(CrossProductFiles.Tables(),[],
        [new("CompareTemporaryText","","procedure","",
            """
            CREATE PROCEDURE dbo.CompareTemporaryText AS
            BEGIN
                SET NOCOUNT ON;
                CREATE TABLE #t(Id int NOT NULL PRIMARY KEY,A nvarchar(9) NULL,B char(3) NOT NULL UNIQUE,C varchar(9) COLLATE DATABASE_DEFAULT NULL);
                DECLARE @v TABLE(A nvarchar(9) NULL);
                DECLARE @error int;
                INSERT #t VALUES(1,N'abc','x','abc'),(2,N'ABC','y','ABC');
                INSERT @v(A) VALUES(N'abc'),(N'ABC');
                BEGIN TRY INSERT #t(Id,A,B) VALUES(3,NULL,'X'); END TRY BEGIN CATCH SET @error=ERROR_NUMBER(); END CATCH
                SELECT (SELECT COUNT(*) FROM #t WHERE A=N'abc') AS Temporary,(SELECT COUNT(*) FROM #t WHERE C='abc') AS Written,
                    (SELECT COUNT(*) FROM @v WHERE A=N'abc') AS Variable,@error AS Error;
            END
            """,false,null,[[]])],"Latin1_General_BIN2");

    /// <summary>表の型の列 (照合順序、番号、既定値) と索引を使う手続きと、受け取った表を別の手続きへ渡す手続きを、C# を通して T-SQL へ戻しても、同じ結果になること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task TableTypesAreTheSameAfterReturning()=>this.CompareReturned(CrossProductFiles.Tables(),
        ["""
            CREATE TYPE dbo.Marks AS TABLE(No int IDENTITY(10,5) PRIMARY KEY,Code varchar(9) COLLATE Latin1_General_BIN2 NOT NULL UNIQUE,Name nvarchar(5) NULL,
                Price decimal(9,2) NOT NULL DEFAULT(1.5),At date NULL,INDEX ByName(Name))
            """],
        [new("CountMarks","","procedure","",
            """
            CREATE PROCEDURE dbo.CountMarks @least int,@marks dbo.Marks READONLY,@name nvarchar(5) AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @copy dbo.Marks;
                INSERT @copy(Code,Name) SELECT Code,Name FROM @marks WHERE No>=@least ORDER BY No;
                SELECT m.No,m.Code,m.Name,m.Price,m.At,c.No AS CopyNo,c.Price AS CopyPrice FROM @marks m LEFT JOIN @copy c ON c.Code=m.Code;
                SELECT COUNT(*) AS Upper FROM @marks WHERE Code='A';
                SELECT COUNT(*) AS Named FROM @marks WHERE Name=@name AND EXISTS(SELECT 1 FROM @copy c WHERE c.Name=@name);
            END
            """,false,null,[]),
        new("PassMarks","","procedure","",
            """
            CREATE PROCEDURE dbo.PassMarks @marks dbo.Marks READONLY,@name nvarchar(5) AS
            BEGIN
                SET NOCOUNT ON;
                EXEC dbo.CountMarks @name=@name,@marks=@marks,@least=15;
            END
            """,false,null,[]),
        new("MakeMarks","","procedure","",
            """
            CREATE PROCEDURE dbo.MakeMarks AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @error int,@marks dbo.Marks;
                INSERT @marks(Code,Name,Price,At) VALUES('a',N'x',2.25,'2024-02-29');
                INSERT @marks(Code,Name) VALUES('A',N'X'),('b',NULL);
                BEGIN TRY INSERT @marks(Code) VALUES('b'); END TRY BEGIN CATCH SET @error=ERROR_NUMBER(); END CATCH
                SELECT @error AS Error;
                IF @error IS NOT NULL
                BEGIN
                    DECLARE @none dbo.Marks;
                    EXEC dbo.PassMarks @none,N'x';
                END
                EXEC dbo.PassMarks @marks,N'x';
                EXEC dbo.PassMarks @name=N'x';
                UPDATE @marks SET Price=Price*2 WHERE Name=N'x';
                DELETE @marks WHERE Code='b';
                EXEC dbo.CountMarks 0,@marks,N'x';
            END
            """,false,null,[[]])]);

    /// <summary>手続きと別のスキーマにある表の型。スキーマには表が無く、名前は C# の名前にそのままではできない。</summary>
    private static readonly string[] otherSchema=["CREATE SCHEMA [in put]","CREATE TYPE [in put].Label FROM nvarchar(6) NOT NULL",
        """
        CREATE TYPE [in put].Codes AS TABLE(Code varchar(9) COLLATE Latin1_General_BIN2 NOT NULL,Name sysname NOT NULL,Label [in put].Label NOT NULL,Rate numeric(5,2) NULL,
            At datetime2 NULL,Clock time(3) NULL,Rough float NULL,Half real NULL,Mark uniqueidentifier NULL,Data varbinary(max) NULL,Price money NULL,Flag bit NOT NULL,PRIMARY KEY(Name,Code),UNIQUE(Label))
        """];
    private static readonly CrossSource[] otherSchemaUsers=[
        new("CountCodes","","procedure","",
            """
            CREATE PROCEDURE dbo.CountCodes @codes [in put].Codes READONLY AS
            BEGIN
                SET NOCOUNT ON;
                SELECT Code,Name,Label,Rate,At,Rough,Half,Data,Price,Flag FROM @codes;
            END
            """,false,null,[]),
        new("MakeCodes","","procedure","",
            """
            CREATE PROCEDURE dbo.MakeCodes AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @error int,@codes [in put].Codes,@label [in put].Label=N'七文字を切る形';
                DECLARE @work TABLE(Label [in put].Label);
                INSERT @work VALUES(@label);
                INSERT @codes(Code,Name,Label,Rate,At,Rough,Half,Data,Price,Flag) VALUES('a',N'x',N'一',1.25,'2024-02-29 12:34:56.1234567',1.5,2.5,0x0102,3.25,1);
                INSERT @codes(Code,Name,Label,Flag) VALUES('A',N'x',N'二',0);
                BEGIN TRY INSERT @codes(Code,Name,Label,Flag) VALUES('b',N'y',N'二',0); END TRY BEGIN CATCH SET @error=ERROR_NUMBER(); END CATCH
                SELECT @error AS Error,@label AS Label;
                BEGIN TRY INSERT @work VALUES(NULL); END TRY BEGIN CATCH SELECT ERROR_NUMBER() AS Missing; END CATCH
                SELECT Label FROM @work;
                EXEC dbo.CountCodes @codes;
            END
            """,false,null,[[]])];

    /// <summary>手続きと別のスキーマにある表の型を使う手続きも、C# を通して T-SQL へ戻すと、同じ結果になること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task TableTypesOfOtherSchemasAreTheSameAfterReturning()=>this.CompareReturned(CrossProductFiles.Tables(),otherSchema,otherSchemaUsers);

    /// <summary>C# の行の型の列・キー・型の名前を書き換えて、書き出す表の型と違う物にすると、手続きを戻す前に断ること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task ChangedTableTypeRowsAreRefused(){
        var tables=CrossProductFiles.Tables();
        await using var server=await CrossProductServer.CreateAsync(tables,[..otherSchema,..otherSchemaUsers.Select(static source=>source.Sql)]);
        var files=(await GenerateAsync(server)).Files.Select(static file=>(Path.GetFileName(file.RelativePath),file.Content)).ToArray();
        (string Written,string Changed,string Reason)[] changes=[
            ("\"Rate\",true,\"decimal\",null,5,2,null","\"Rate\",true,\"decimal\",null,5,1,null","列 Rate の型は decimal(5,2) ですが、C# では decimal(5,1) です。"),
            ("\"Flag\",false,\"bit\"","\"Flag\",true,\"bit\"","列 Flag が NULL を許すかどうかが違います。"),
            ("\"varchar\",9,null,null,\"Latin1_General_BIN2\"","\"varchar\",9,null,null,\"Latin1_General_CI_AS\"","列 Code の照合順序は Latin1_General_BIN2 ですが"),
            ("[\"Label\"]]","[\"Rate\"]]","キーは "),
            ("SqlName(\"Codes\")","SqlName(\"Kinds\")","手続きが使う表の型 in put.Kinds を復元できません。")];
        foreach(var (written,changed,reason) in changes){
            Assert.True(files.Any(file=>file.Content.Contains(written,StringComparison.Ordinal)),written);
            var problems=new List<string>();
            Restore(files.Select(file=>(file.Item1,file.Content.Replace(written,changed,StringComparison.Ordinal))),tables,[],otherSchemaUsers.Select(static source=>source.Name),problems);
            var text=string.Join("\n",problems);
            output.WriteLine(text);
            Assert.Contains("dbo.CountCodes",text,StringComparison.Ordinal);
            Assert.Contains(reason,text,StringComparison.Ordinal);
        }
    }

    /// <summary>同じ結果にできない表の型は、理由を出して断ること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task TableTypesThatDifferAreRefused(){
        (string Name,string Sql,string Reason)[] refused=[
            ("Checked","CREATE PROCEDURE dbo.Checked @rows dbo.CheckedRows READONLY AS SELECT Id FROM @rows;","表の型 dbo.CheckedRows は変換できません。"),
            ("Twice","CREATE PROCEDURE dbo.Twice AS BEGIN DECLARE @rows Rows; SELECT Id FROM @rows; END","表の型 Rows が2つ以上あり")];
        await using var server=await CrossProductServer.CreateAsync(CrossProductFiles.Tables(),[
            "CREATE TYPE dbo.CheckedRows AS TABLE(Id int NOT NULL,CHECK(Id>0))","CREATE SCHEMA other","CREATE TYPE other.Rows AS TABLE(Id int NOT NULL)",
            "CREATE TYPE dbo.Rows AS TABLE(Id int NOT NULL)",..refused.Select(static item=>item.Sql)]);
        var issues=(await GenerateAsync(server)).Compatibility;
        foreach(var item in refused){
            Assert.Contains(item.Reason,string.Join("\n",issues.Where(issue=>issue.Name==item.Name).Select(static issue=>issue.Difference)),StringComparison.Ordinal);
        }
    }

    /// <summary>OVER を使う関数を、C# を通して T-SQL へ戻しても、番号・前後の行の値・集計が同じになること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public Task WindowsAreTheSameAfterReturning()=>this.CompareReturned(CrossProductFiles.Tables(),[],[
            new("OverNumbers","","procedure","",
                """
                CREATE PROCEDURE dbo.OverNumbers AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT Id,ROW_NUMBER() OVER(ORDER BY Id DESC) AS N,ROW_NUMBER() OVER(PARTITION BY CustomerId ORDER BY Total DESC,Id) AS P,RANK() OVER(ORDER BY Total) AS R,DENSE_RANK() OVER(PARTITION BY City ORDER BY Total DESC) AS D FROM dbo.Orders;
                    SELECT Id,ROW_NUMBER() OVER(ORDER BY Id)-3 AS Low,CAST(RANK() OVER(ORDER BY City) AS int)*2 AS Twice,CASE WHEN ROW_NUMBER() OVER(ORDER BY Id)%2=0 THEN N'偶数' ELSE N'奇数' END AS Even FROM dbo.Orders WHERE Total IS NOT NULL;
                    SELECT * FROM (SELECT Id,CustomerId,Total,ROW_NUMBER() OVER(PARTITION BY CustomerId ORDER BY Total DESC,Id) AS N FROM dbo.Orders) AS o WHERE o.N=1;
                    WITH ranked AS (SELECT Id,City,RANK() OVER(PARTITION BY City ORDER BY Total) AS R FROM dbo.Orders) SELECT c.Name,r.Id,r.R FROM ranked AS r JOIN dbo.Customers AS c ON c.City=r.City WHERE r.R<=2;
                END
                """,false,null,[[]]),
            new("OverTexts","","procedure","",
                """
                CREATE PROCEDURE dbo.OverTexts AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT Id,Name,RANK() OVER(ORDER BY Name) AS N,RANK() OVER(ORDER BY Code DESC) AS C,DENSE_RANK() OVER(ORDER BY Fixed) AS F,RANK() OVER(ORDER BY Exact) AS E,COUNT(*) OVER(PARTITION BY Name) AS Same,COUNT(*) OVER(PARTITION BY Exact) AS Strict FROM dbo.Texts;
                    SELECT Id,LAG(Name) OVER(ORDER BY Id) AS Back,LEAD(Code,2,'none at all') OVER(ORDER BY Id) AS Ahead,MIN(Name) OVER(PARTITION BY Code) AS Least,MAX(Code) OVER() AS Most,LAG(Fixed,1,'x') OVER(ORDER BY Id) AS Padded FROM dbo.Texts;
                    SELECT Id,LEN(LAG(Exact,1,N'?') OVER(ORDER BY Id)) AS Size,N'<'+LAG(Name) OVER(ORDER BY Id DESC)+N'>' AS Around FROM dbo.Texts;
                END
                """,false,null,[[]]),
            new("OverNeighbors","","procedure","",
                """
                CREATE PROCEDURE dbo.OverNeighbors AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT Id,LAG(A) OVER(ORDER BY Id) AS A1,LAG(A,2,-1) OVER(ORDER BY Id) AS A2,LEAD(P,1,0) OVER(ORDER BY Id) AS P1,LAG(M,1,1.23456) OVER(PARTITION BY B ORDER BY Id) AS M1,LEAD(X,3) OVER(ORDER BY Id DESC) AS X3,LAG(A,0,99) OVER(ORDER BY A) AS Self,A-LAG(A,1,0) OVER(ORDER BY Id) AS Step FROM dbo.Operands;
                    SELECT Id,LAG(Tiny) OVER(ORDER BY Id) AS T,LAG(Small,1,7) OVER(ORDER BY Id) AS S,LEAD(Flag) OVER(ORDER BY Id) AS F,LAG(FloatSmall) OVER(ORDER BY Id) AS R,LAG(Big,1,Whole) OVER(ORDER BY Id) AS B FROM dbo.Numbers;
                    SELECT Id,LAG(Day) OVER(ORDER BY Id) AS D,LEAD(Moment,1,'2024-01-02') OVER(ORDER BY Id) AS M FROM dbo.Dates;
                END
                """,false,null,[[]]),
            new("OverTotals","","procedure","",
                """
                CREATE PROCEDURE dbo.OverTotals AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT Id,COUNT(*) OVER() AS N,COUNT(A) OVER(PARTITION BY B) AS C,COUNT_BIG(*) OVER(PARTITION BY B) AS Big,SUM(A) OVER() AS S,AVG(A) OVER(PARTITION BY B) AS V,SUM(P) OVER(PARTITION BY B) AS Ps,AVG(P) OVER() AS Pa,SUM(M) OVER() AS Ms,AVG(M) OVER(PARTITION BY B) AS Ma,SUM(X) OVER(PARTITION BY B) AS Xs,MIN(P) OVER(PARTITION BY B) AS Least,MAX(X) OVER() AS Most FROM dbo.Operands;
                    SELECT Id,Total,CAST(Total/SUM(Total) OVER(PARTITION BY CustomerId) AS decimal(9,4)) AS Share,Total-AVG(Total) OVER() AS Gap FROM dbo.Orders;
                    SELECT Id,SUM(CAST(Tiny AS int)) OVER(PARTITION BY Flag) AS T,MAX(Tiny) OVER() AS Mt,MIN(Small) OVER(PARTITION BY Flag) AS Ms FROM dbo.Numbers;
                END
                """,false,null,[[]]),
            new("OverRunning","","procedure","",
                """
                CREATE PROCEDURE dbo.OverRunning AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT Id,SUM(A) OVER(ORDER BY A) AS Tied,SUM(A) OVER(ORDER BY Id) AS Whole,SUM(A) OVER(ORDER BY Id ROWS UNBOUNDED PRECEDING) AS Rows1,COUNT(*) OVER(PARTITION BY B ORDER BY A DESC) AS C,AVG(P) OVER(ORDER BY Id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) AS Near,MAX(A) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) AS High FROM dbo.Operands;
                    SELECT Id,COUNT(*) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING) AS C,SUM(A) OVER(ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING) AS S,MIN(P) OVER(ORDER BY Id ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING) AS L,SUM(M) OVER(ORDER BY Id ROWS BETWEEN 1 FOLLOWING AND UNBOUNDED FOLLOWING) AS M FROM dbo.Operands;
                    SELECT Id,SUM(A) OVER(ORDER BY A RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) AS Rest,SUM(A) OVER(ORDER BY A RANGE BETWEEN CURRENT ROW AND CURRENT ROW) AS Peers,SUM(A) OVER(ORDER BY A ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) AS Entire FROM dbo.Operands;
                END
                """,false,null,[[]]),
            new("OverGroups","","procedure","",
                """
                CREATE PROCEDURE dbo.OverGroups AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT CustomerId,SUM(Total) AS S,RANK() OVER(ORDER BY SUM(Total) DESC) AS R,SUM(SUM(Total)) OVER() AS T,COUNT(*) OVER() AS N,ROW_NUMBER() OVER(ORDER BY CustomerId) AS No FROM dbo.Orders GROUP BY CustomerId HAVING COUNT(*)>0;
                    SELECT City,CustomerId,COUNT(*) AS N,LAG(COUNT(*)) OVER(PARTITION BY City ORDER BY CustomerId) AS Back FROM dbo.Orders WHERE Total>0 GROUP BY City,CustomerId;
                    SELECT COUNT(*) AS N,ROW_NUMBER() OVER(ORDER BY COUNT(*)) AS One FROM dbo.Orders;
                    SELECT DISTINCT City,COUNT(*) OVER(PARTITION BY City) AS N FROM dbo.Orders;
                END
                """,false,null,[[]]),
            new("OverTop","","procedure","",
                """
                CREATE PROCEDURE dbo.OverTop AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT TOP(2) Id,ROW_NUMBER() OVER(ORDER BY Id DESC) AS R,COUNT(*) OVER() AS N FROM dbo.Orders ORDER BY Id;
                    SELECT TOP(3) Id,RANK() OVER(ORDER BY Total) AS R FROM dbo.Orders ORDER BY R DESC,Id;
                    SELECT Id,SUM(Total) OVER(ORDER BY Id) AS S FROM dbo.Orders ORDER BY ROW_NUMBER() OVER(PARTITION BY City ORDER BY Id),Id;
                    SELECT o.Id FROM (SELECT TOP(2) Id,COUNT(*) OVER() AS N FROM dbo.Orders ORDER BY Id DESC) AS o WHERE o.N=6;
                END
                """,false,null,[[]]),
            new("OverJoins","","procedure","",
                """
                CREATE PROCEDURE dbo.OverJoins AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT o.Id,c.Name,ROW_NUMBER() OVER(PARTITION BY c.Id ORDER BY o.Id) AS N,LAG(c.Name) OVER(ORDER BY o.Id) AS Back FROM dbo.Orders AS o LEFT JOIN dbo.Customers AS c ON c.Id=o.CustomerId;
                    SELECT c.Name,(SELECT MAX(x.R) FROM (SELECT RANK() OVER(ORDER BY o.Total) AS R FROM dbo.Orders AS o WHERE o.CustomerId=c.Id) AS x) AS Deep FROM dbo.Customers AS c;
                    SELECT x.CustomerId,x.N,ROW_NUMBER() OVER(ORDER BY x.CustomerId) AS R FROM (SELECT CustomerId,COUNT(*) AS N FROM dbo.Orders GROUP BY CustomerId) AS x;
                END
                """,false,null,[[]]),
            new("OverWrites","","procedure","",
                """
                CREATE PROCEDURE dbo.OverWrites AS
                BEGIN
                    SET NOCOUNT ON;
                    DECLARE @last int,@count bigint;
                    INSERT dbo.Journal(Id,WorkId,Note) SELECT 100+ROW_NUMBER() OVER(ORDER BY Id DESC),Id,LAG(Code) OVER(ORDER BY Id) FROM dbo.Work;
                    SELECT Id,WorkId,Note FROM dbo.Journal;
                    WITH numbered AS (SELECT Id,ROW_NUMBER() OVER(ORDER BY Stock DESC,Id) AS N FROM dbo.Work) UPDATE w SET Stock=n.N FROM dbo.Work AS w JOIN numbered AS n ON n.Id=w.Id;
                    SELECT Id,Stock FROM dbo.Work;
                    SELECT @count=MAX(x.N) FROM (SELECT ROW_NUMBER() OVER(ORDER BY Id) AS N FROM dbo.Work) AS x;
                    DELETE dbo.Journal;
                    DELETE dbo.Work WHERE Id IN (SELECT x.Id FROM (SELECT Id,ROW_NUMBER() OVER(ORDER BY Id) AS N FROM dbo.Work) AS x WHERE x.N>1);
                    SELECT Id,@count AS C FROM dbo.Work;
                END
                """,false,null,[[]]),
            new("OverNamedWrites","","procedure","",
                """
                CREATE PROCEDURE dbo.OverNamedWrites AS
                BEGIN
                    SET NOCOUNT ON;
                    DELETE dbo.Journal;
                    INSERT dbo.Work(Id,Code,Amount,Stock) VALUES(4,N'four',1,5),(5,N'five',2,3),(6,N'six',3,5);
                    WITH same AS (SELECT Id,Stock,ROW_NUMBER() OVER(PARTITION BY Stock ORDER BY Id) AS N FROM dbo.Work) DELETE same WHERE N>1;
                    SELECT @@ROWCOUNT AS Gone;
                    WITH a AS (SELECT Stock,Id,ROW_NUMBER() OVER(ORDER BY Stock DESC,Id) AS R,SUM(Stock) OVER() AS T FROM dbo.Work WHERE Stock>0) UPDATE a SET Stock=R*100+T;
                    SELECT @@ROWCOUNT AS Changed;
                    SELECT Id,Code,Stock FROM dbo.Work;
                    MERGE dbo.Work AS w USING (SELECT Id,ROW_NUMBER() OVER(ORDER BY Id DESC) AS N FROM dbo.Customers) AS c ON w.Id=c.Id
                    WHEN MATCHED THEN UPDATE SET Stock=c.N WHEN NOT MATCHED THEN INSERT(Id,Code,Stock) VALUES(c.Id,N'new',c.N);
                    SELECT Id,Code,Stock FROM dbo.Work;
                    DECLARE @t TABLE(Id int PRIMARY KEY,R bigint);
                    INSERT @t SELECT Id,RANK() OVER(ORDER BY Stock) FROM dbo.Work;
                    SELECT Id,R,LEAD(R) OVER(ORDER BY Id) AS Following FROM @t;
                END
                """,false,null,[[]]),
            new("OverLayers","","procedure","",
                """
                CREATE PROCEDURE dbo.OverLayers AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT x.Id,ROW_NUMBER() OVER(ORDER BY x.Id) AS N,COUNT(*) OVER() AS C FROM (SELECT TOP(2) Id FROM dbo.Orders ORDER BY Id DESC) AS x;
                    SELECT x.City,ROW_NUMBER() OVER(ORDER BY x.City) AS N FROM (SELECT DISTINCT City FROM dbo.Orders) AS x;
                    SELECT x.City,ROW_NUMBER() OVER(ORDER BY x.City DESC) AS N FROM (SELECT City FROM dbo.Orders UNION SELECT City FROM dbo.Customers) AS x;
                    SELECT x.R,COUNT(*) AS C,MAX(x.Id) AS Last FROM (SELECT Id,RANK() OVER(ORDER BY Total) AS R FROM dbo.Orders) AS x GROUP BY x.R;
                    SELECT y.Id,y.N,SUM(y.N) OVER(ORDER BY y.N) AS S FROM (SELECT x.Id,ROW_NUMBER() OVER(ORDER BY x.R,x.Id) AS N FROM (SELECT Id,RANK() OVER(ORDER BY Total) AS R FROM dbo.Orders) AS x) AS y;
                    SELECT Id,1 AS Kind,ROW_NUMBER() OVER(ORDER BY Id) AS N FROM dbo.Work UNION ALL SELECT Id,2,COUNT(*) OVER() FROM dbo.Customers;
                    IF EXISTS(SELECT x.N FROM (SELECT ROW_NUMBER() OVER(ORDER BY Id) AS N FROM dbo.Work) AS x WHERE x.N=3) SELECT N'3行ある' AS Found;
                    SELECT Id FROM dbo.Orders AS o WHERE o.Id IN (SELECT x.Id FROM (SELECT Id,ROW_NUMBER() OVER(PARTITION BY City ORDER BY Id) AS N FROM dbo.Orders) AS x WHERE x.N=2);
                    DECLARE @id int,@n bigint,@all nvarchar(100)=N'';
                    DECLARE c CURSOR LOCAL STATIC FOR SELECT Id,ROW_NUMBER() OVER(ORDER BY Stock DESC,Id) FROM dbo.Work ORDER BY Id;
                    OPEN c;
                    FETCH NEXT FROM c INTO @id,@n;
                    WHILE @@FETCH_STATUS=0
                    BEGIN
                        SET @all=@all+CAST(@id AS nvarchar(10))+N':'+CAST(@n AS nvarchar(20))+N' ';
                        FETCH NEXT FROM c INTO @id,@n;
                    END
                    CLOSE c;
                    DEALLOCATE c;
                    SELECT @all AS Listed;
                END
                """,false,null,[[]]),
            new("PlacedOrders","","function","",
                """
                CREATE FUNCTION dbo.PlacedOrders(@least decimal(9,2)) RETURNS TABLE AS RETURN
                    SELECT Id,City,RANK() OVER(PARTITION BY City ORDER BY Total DESC) AS Place,SUM(Total) OVER(PARTITION BY City) AS S FROM dbo.Orders WHERE Total>=@least
                """,false,null,[new(){["least"]="50"},new(){["least"]="100"},new(){["least"]=null}]),
            new("PlaceOf","","function","",
                """
                CREATE FUNCTION dbo.PlaceOf(@id int) RETURNS int AS
                BEGIN
                    DECLARE @n int;
                    SELECT @n=x.N FROM (SELECT Id,ROW_NUMBER() OVER(ORDER BY Total DESC,Id) AS N FROM dbo.Orders) AS x WHERE x.Id=@id;
                    RETURN @n;
                END
                """,false,null,[new(){["id"]="1"},new(){["id"]="6"},new(){["id"]="99"}]),
            new("OverOverflow","","procedure","",
                """
                CREATE PROCEDURE dbo.OverOverflow AS
                BEGIN
                    SET NOCOUNT ON;
                    SELECT Id,SUM(Whole) OVER(ORDER BY Id DESC) AS S FROM dbo.Numbers;
                END
                """,false,null,[[]]),
            new("OverView","","view","","CREATE VIEW dbo.OverView AS SELECT Id,City,ROW_NUMBER() OVER(PARTITION BY City ORDER BY Id) AS N,SUM(Total) OVER(PARTITION BY City) AS S,LAG(Total,1,0) OVER(ORDER BY Id) AS Back FROM dbo.Orders",false,null,[[]]),
            new("OverGroupView","","view","","CREATE VIEW dbo.OverGroupView AS SELECT City,COUNT(*) AS N,DENSE_RANK() OVER(ORDER BY COUNT(*) DESC) AS R FROM dbo.Orders GROUP BY City",false,null,[[]])
    ],again:true);

    /// <summary>答えが1つに決まらない OVER と、まだ変換できない OVER は、理由を出して断ること。</summary>
    [SqlServerFact,Trait("Category","LiveSqlServer")]
    public async Task WindowsThatAreNotSettledAreRefused(){
        (string Body,string Reason)[] refused=[
            ("SELECT Id,ROW_NUMBER() OVER(ORDER BY Total) AS N FROM dbo.Orders;","行の順番が1つに決まらない"),
            ("SELECT Id,LAG(Id) OVER(PARTITION BY City ORDER BY Total) AS N FROM dbo.Orders;","行の順番が1つに決まらない"),
            ("SELECT Id,SUM(Total) OVER(ORDER BY City ROWS UNBOUNDED PRECEDING) AS N FROM dbo.Orders;","行の順番が1つに決まらない"),
            ("SELECT o.Id,ROW_NUMBER() OVER(ORDER BY o.Id) AS N FROM dbo.Orders o JOIN dbo.Customers c ON c.City=o.City;","行の順番が1つに決まらない"),
            ("SELECT o.Id,ROW_NUMBER() OVER(ORDER BY c.Id) AS N FROM dbo.Orders o LEFT JOIN dbo.Customers c ON c.Id=o.CustomerId;","行の順番が1つに決まらない"),
            ("SELECT City,ROW_NUMBER() OVER(ORDER BY COUNT(*)) AS N FROM dbo.Orders GROUP BY City;","行の順番が1つに決まらない"),
            ("SELECT Id,ROW_NUMBER() OVER(ORDER BY Id) AS N FROM (SELECT Id FROM dbo.Orders UNION ALL SELECT Id FROM dbo.Work) x;","行の順番が1つに決まらない"),
            ("SELECT Id,ROW_NUMBER() OVER(ORDER BY (SELECT NULL)) AS N FROM dbo.Orders;","行の順番が1つに決まらない"),
            ("SELECT Id,NTILE(2) OVER(ORDER BY Id) AS N FROM dbo.Orders;","NTILE の OVER"),
            ("SELECT Id,FIRST_VALUE(City) OVER(ORDER BY Id) AS N FROM dbo.Orders;","FIRST_VALUE の OVER"),
            ("SELECT Id,LAG(Id,CustomerId) OVER(ORDER BY Id) AS N FROM dbo.Orders;","0 以上の整数の定数だけ"),
            ("SELECT Id,SUM(Total) OVER w AS N FROM dbo.Orders WINDOW w AS (PARTITION BY City);","WINDOW 句"),
            ("SELECT City,CustomerId,SUM(Total) AS S,COUNT(*) OVER() AS N FROM dbo.Orders GROUP BY ROLLUP(City,CustomerId);","ROLLUP と OVER")];
        await using var server=await CrossProductServer.CreateAsync(CrossProductFiles.Tables(),refused.Select(static (item,index)=>
            $"CREATE PROCEDURE dbo.Refused{index.ToString(System.Globalization.CultureInfo.InvariantCulture)} AS BEGIN SET NOCOUNT ON; {item.Body} END"));
        var issues=(await GenerateAsync(server)).Compatibility;
        for(var index=0;index<refused.Length;index++){
            var name="Refused"+index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains(refused[index].Reason,string.Join("\n",issues.Where(issue=>issue.Name==name).Select(static issue=>issue.Difference)),StringComparison.Ordinal);
        }
    }

    private async Task<string> CompareReturned(CrossTable[] tables,string[] before,CrossSource[] sources,string collation=CrossProductServer.Collation,bool again=false){
        await using var original=await CrossProductServer.CreateAsync(tables,[..before,..sources.Select(static source=>source.Sql)],collation);
        var (code,restored)=await ReturnAsync(original,tables,sources);
        foreach(var item in restored){output.WriteLine($"---- {item.Name}\n{item.Sql}");}
        await using var server=await CrossProductServer.CreateAsync(tables,[..before,..restored.Select(static item=>item.Sql)],collation);
        // 表の形の引数を持つ手続きは、外から直に呼べないので、ほかの手続きから呼ぶ。
        foreach(var source in sources.Where(static source=>source.Calls is not [])){
            foreach(var ((arguments,expected,_),actual) in (await original.AskAsync(source)).Zip(await server.AskAsync(source))){
                var name=arguments is null?source.Name:$"{source.Name} {string.Join(",",arguments.Values.Select(static value=>value??"NULL"))}";
                output.WriteLine($"{name}|{expected.Error?.Kind}|{expected.Value}{string.Join(" ",expected.Results?.SelectMany(static result=>result.Rows).Select(static row=>string.Join(",",row))??[])}");
                Assert.True(CrossProductFiles.Difference(expected,actual.Answer) is null,$"{name}\n  {CrossProductFiles.Difference(expected,actual.Answer)}");
            }
        }
        // 戻した T-SQL をもう一度取り込んで戻しても、同じ答えになること。
        if(again){await this.CompareReturned(tables,before,[..sources.Select(source=>source with{Sql=restored.Single(item=>item.Name==source.Name).Sql})],collation);}
        return code;
    }

    private static async Task<GeneratedDatabase> GenerateAsync(CrossProductServer server)=>
        CSharpDatabaseGenerator.GenerateManagedImport(await new SqlServerCatalogReader(server.ConnectionString).ReadForTransferAsync() with{Name=CrossProductFiles.DatabaseName},
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
    private static async Task<(string Code,(string Name,string Sql)[] Restored)> ReturnAsync(CrossProductServer original,CrossTable[] tables,CrossSource[] procedures){
        var generated=await GenerateAsync(original);
        var problems=new List<string>();
        var restored=Restore(generated.Files.Select(static file=>(Path.GetFileName(file.RelativePath),file.Content)),tables,
            procedures.Where(static source=>source.Kind=="view").Select(static source=>source.Name),procedures.Where(static source=>source.Kind!="view").Select(static source=>source.Name),problems);
        // C# にできなかった定義は、C# にできない理由も出す。
        var untranslated=generated.Compatibility.Where(issue=>problems.Any(problem=>problem.StartsWith("dbo."+issue.Name+" ",StringComparison.Ordinal))).Select(static issue=>$"{issue.Name} — {issue.Code} {issue.Difference}");
        Assert.True(problems.Count==0,string.Join('\n',[..problems,..untranslated]));
        return (string.Join('\n',generated.Files.Select(static file=>file.Content)),restored);
    }

    private static (string Name,string Sql)[] Restore(IEnumerable<(string Path,string Content)> files,CrossTable[] tables,IEnumerable<string> views,IEnumerable<string> routines,List<string> problems){
        using var csharp=new CrossProductCSharp([..files.Select(static file=>new GeneratedSourceFile(file.Path,file.Content))],tables);
        return [..PublishedSqlObjects.ReadObjects(csharp.DatabaseType,PublishedSqlObjects.BindAuthoredTableRules(csharp.DatabaseType,SeamlessCatalogReader.Read(csharp.DatabaseType).Catalog,default),
            [..views.Select(static name=>("dbo",name))],[..routines.Select(static name=>("dbo",name))],CancellationToken.None,previewErrors:problems)
            .Select(static item=>(item.Definition.Name,item.Definition.Definition))];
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
        var refused=generated.Compatibility.Where(static issue=>issue.Schema=="dbo"&&issue.Code is not("PROCEDURE_STOPS_ON_ERROR" or "PROCEDURE_UNORDERED_CURSOR")).GroupBy(static issue=>issue.Name)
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
