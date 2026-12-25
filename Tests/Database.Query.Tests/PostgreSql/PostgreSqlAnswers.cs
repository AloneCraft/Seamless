using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>共通の C# から PostgreSQL の SQL を作り、答えが共通の正解と同じことを確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class PostgreSqlAnswers(ITestOutputHelper output,PostgreSqlAnswers.Definitions definitions):IClassFixture<PostgreSqlAnswers.Definitions>{
    // 同じ答えになる書き方が無いか、まだ作っていないため、理由を出して断る定義。書けるようになったら、ここから外す。
    private static readonly string[] refused=[
        "CatchFailure","ChangeStock","CursorCalls","CursorConverted","CursorStaticRows","CursorSubquery","CursorTryInside",
        "CursorWritesOther","ExplicitNumber","FailBetweenUpdates","FailInMiddle","InsertDefaults","InsertSets","InsertTop","MergeBreaks",
        "MergeGrouped","MergeLeftOver","MergeMovesKeys","MergeNarrowed","MergeNothing","MergeNulls","MergeRows","MergeSameTable",
        "MergeSwap","MergeTable","MergeTemp","MergeTwice","NumberLost","NumberOrder","NumberWrong","ShiftKeys","TempInBranch","TempInto",
        "TempNumbered","TempRules","TempTwo","TempUndoneByError","TempUndoneParts","TextToDateFails","UndoAll","UpdateFromAlone",
        "VariableRowsCursor","VariableRowsFailed","VariableRowsJoined","VariableRowsKept","VariableRowsRules","VariableRowsSame",
        "WithRecursionNames","WithRows"];
    // 日時の7桁目を持つ行が答えに出る定義。PostgreSQL の日時は6桁までなので、同じ答えにはできない。合格に数えない。
    private static readonly string[] sevenDigits=["AllDates","ExtremeDate"];
    /// <summary>保存してある C# から作った、PostgreSQL の定義。作るのに時間がかかるので、1回だけ作る。</summary>
    public sealed class Definitions{
        internal CrossCase[] Cases{get;}=[..CrossProductFiles.Answers().Cases];
        internal IReadOnlyList<(string Name,string[] Statements)> Written{get;}
        internal IReadOnlyList<string> Problems{get;}
        public Definitions(){
            using var csharp=new CrossProductCSharp([..CrossProductFiles.CSharp().Select(static file=>new GeneratedSourceFile(file.Path,file.Content))],CrossProductFiles.Tables());
            var problems=new List<string>();
            var cases=this.Cases.Where(static item=>item.Refused is null).ToArray();
            this.Written=[..PublishedSqlObjects.ReadObjects(csharp.DatabaseType,PublishedSqlObjects.BindAuthoredTableRules(csharp.DatabaseType,SeamlessCatalogReader.Read(csharp.DatabaseType).Catalog,default),
                [..cases.Where(static item=>item.Kind=="view").Select(static item=>("dbo",item.Name))],[..cases.Where(static item=>item.Kind!="view").Select(static item=>("dbo",item.Name))],
                CancellationToken.None,previewErrors:problems,vendor:SqlVendor.PostgreSql).Select(static item=>(item.Definition.Name,(string[])[item.Definition.Definition,..item.Definition.Following]))];
            this.Problems=problems;
        }
    }

    /// <summary>断る定義が、決めた物だけであること。PostgreSQL は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void OnlyKnownDefinitionsAreRefused(){
        foreach(var problem in definitions.Problems){output.WriteLine("断る|"+problem);}
        Assert.Equal(refused,definitions.Cases.Where(static item=>item.Refused is null).Select(static item=>item.Name).Except(definitions.Written.Select(static item=>item.Name)).Order(StringComparer.Ordinal));
    }

    /// <summary>作った定義を実物の PostgreSQL に入れ、答えを比べる。PostgreSQL 18 より前では、大文字と小文字を区別しない LIKE などが作れない。</summary>
    [PostgreSqlFact,Trait("Category","LivePostgreSql")]
    public async Task PostgreSqlGivesTheAnswersOfSqlServer(){
        foreach(var (name,statements) in definitions.Written){output.WriteLine($"---- {name}\n{string.Join("\n",statements)}");}
        // 文字の列の長さは C# に残らないので、長さの決まった列は、書き出すと text になる。値の後ろの空白は残る。
        CrossTable[] tables=[..CrossProductFiles.Tables().Select(static table=>table with{Columns=[..table.Columns.Select(static column=>
            column.SqlServer.StartsWith("char(",StringComparison.Ordinal)||column.SqlServer.StartsWith("nchar(",StringComparison.Ordinal)?column with{SqlServer="nvarchar(max)"}:column)]})];
        await using var server=await PostgreSqlServer.CreateAsync(tables,definitions.Written);
        output.WriteLine(server.Version);
        var different=server.Failures.Select(static item=>$"{item.Key}\n  作れない {item.Value}").ToList();
        var (same,known,rounded)=(0,0,0);
        foreach(var item in definitions.Cases.Where(item=>definitions.Written.Any(definition=>definition.Name==item.Name)&&!server.Failures.ContainsKey(item.Name))){
            foreach(var call in item.Calls){
                // エラーの後も次の文へ進む動きは、SQL Server だけの物。ほかの製品は、最初のエラーで止まる。
                var expected=call.Stopped??call.Answer;
                var actual=await server.AskAsync(item,call.Arguments,expected.Results?.FirstOrDefault()?.Ordered==true);
                var difference=CrossProductFiles.Difference(expected,actual);
                if(item.Differs is not null){
                    known++;
                    output.WriteLine($"違うと分かっている|{item.Name}|{item.Differs}|{difference??"今回は同じ"}");
                }else if(difference is null){same++;}
                else if(sevenDigits.Contains(item.Name)&&CrossProductFiles.Difference(SixDigits(call.Answer),SixDigits(actual)) is null){
                    rounded++;
                    output.WriteLine($"日時の7桁目だけが違う|{item.Name}");
                }else{different.Add($"{item.Name} {(call.Arguments is null?"":string.Join(",",call.Arguments))}\n  {difference}");}
            }
        }
        output.WriteLine($"同じ {same}|違う {different.Count}|違うと分かっている {known}|日時の7桁目だけが違う {rounded}|作った定義 {definitions.Written.Count}/{definitions.Cases.Length}");
        Assert.True(different.Count==0,$"{different.Count} 件が SQL Server の答えと違います。\n"+string.Join("\n",different));
    }
    private static CrossAnswer SixDigits(CrossAnswer answer)=>answer with{Results=[..answer.Results!.Select(static set=>set with{
        Rows=[..set.Rows.Select(row=>row.Select((value,index)=>value is not null&&set.Columns[index].Type=="datetime"?PostgreSqlServer.SixDigits(value):value).ToArray())]
    })]};
}
