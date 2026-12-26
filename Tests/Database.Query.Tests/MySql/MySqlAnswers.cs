using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;
using Xunit.Abstractions;
using Writer=Seamless.Database.MySql.MySqlWriter;

namespace Database.Verification.Tests.MySql;

/// <summary>共通の C# から MySQL の SQL を作り、答えが共通の正解と同じことを確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlAnswers(ITestOutputHelper output){
    private static Definitions definitions=>Definitions.Shared;
    // 同じ答えになる書き方が無いか、まだ書けないため、理由を出して断る定義。書けるようになったら、ここから外す。
    private static readonly string[] refused=["CatchFailure","CursorTryInside","FindText","ItemCaller","ItemTotal","LikePrefixSplits",
        "OrdersOf","ReplaceText","TempRules","TempUndoneByError","TempUndoneParts","TextToDateFails",
        "VariableRowsFailed","VariableRowsKept","VariableRowsRules","WithRecursionNames"];
    // 日時の7桁目を持つ行が答えに出る定義。MySQL の日時は6桁までなので、同じ答えにはできない。合格に数えない。
    private static readonly string[] sevenDigits=["AllDates","ExtremeDate"];
    // 呼ぶ側の設定。先頭は MySQL 8.4 の初期の設定。
    private static readonly string[] modes=["ONLY_FULL_GROUP_BY,STRICT_TRANS_TABLES,NO_ZERO_IN_DATE,NO_ZERO_DATE,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION","","ANSI,NO_BACKSLASH_ESCAPES,HIGH_NOT_PRECEDENCE,TIME_TRUNCATE_FRACTIONAL"];
    /// <summary>保存してある C# から作った、MySQL の定義。作るのに時間がかかるので、1回だけ作る。</summary>
    internal sealed class Definitions{
        private static readonly Lazy<Definitions> shared=new(static ()=>new([..CrossProductFiles.CSharp().Select(static file=>new GeneratedSourceFile(file.Path,file.Content))],CrossProductFiles.Tables()));
        internal static Definitions Shared=>shared.Value;
        internal CrossCase[] Cases{get;}=[..CrossProductFiles.Answers().Cases];
        internal IReadOnlyList<(string Name,string[] Statements)> Written{get;}
        internal IReadOnlyList<string> Problems{get;}
        internal NativeTypeSource Types{get;}
        internal IReadOnlyList<NativeQueryDefinition> Queries{get;}
        internal Definitions(IReadOnlyList<GeneratedSourceFile> files,CrossTable[] tables){
            using var csharp=new CrossProductCSharp(files,tables);
            var catalog=PublishedSqlObjects.BindAuthoredTableRules(csharp.DatabaseType,SeamlessCatalogReader.Read(csharp.DatabaseType).Catalog,default);
            var analysis=new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("cross-product",files.Select(static file=>new NativeSourceFile(file.RelativePath,file.Content)),[typeof(DatabaseCatalog).Assembly.Location]),
                CrossProductFiles.DatabaseName+"."+GeneratedDatabase.ContainerClassName);
            var problems=analysis.Diagnostics.Where(static item=>item.Severity!=NativeDiagnosticSeverity.Warning).Select(static item=>item.ObjectName+" — "+item.Message).ToList();
            var types=new NativeTypeSource(catalog,analysis.Database);
            var written=new List<(string,string[])>();
            foreach(var function in analysis.Database.ScalarFunctions){Write(function.Name,()=>new Writer(types).Scalar(function));}
            foreach(var query in analysis.Database.Queries){Write(query.Name,()=>new Writer(types).Object(query,analysis.Database.Queries));}
            this.Written=written;
            this.Problems=problems;
            this.Types=types;
            this.Queries=[..analysis.Database.Queries];
            void Write(string name,Func<IReadOnlyList<string>> write){
                try{written.Add((name,[..write()]));}catch(NotSupportedException error){problems.Add(name+" — "+error.Message);}
            }
        }
    }

    /// <summary>断る定義が、決めた物だけで、どれにも理由があること。MySQL は要らない。</summary>
    [Fact,Trait("Category","Unit")]
    public void OnlyKnownDefinitionsAreRefused(){
        foreach(var problem in definitions.Problems){output.WriteLine("断る|"+problem);}
        var missing=definitions.Cases.Where(static item=>item.Refused is null).Select(static item=>item.Name).Except(definitions.Written.Select(static item=>item.Name)).Order(StringComparer.Ordinal).ToArray();
        Assert.All(missing,name=>Assert.Contains(definitions.Problems,problem=>problem.Contains(name,StringComparison.Ordinal)));
        Assert.Equal(refused,missing);
    }

    /// <summary>書き込む表 Work にトリガーがあるときだけ、断る手続きが増えること。トリガーは Orders へ書き込むとする。</summary>
    [Fact,Trait("Category","Unit")]
    public void ProceduresWritingToTablesWithTriggersAreRefused(){
        var fired=new Dictionary<(string Schema,string Table),IReadOnlySet<(string Schema,string Table)>>{[("dbo","Work")]=new global::System.Collections.Generic.HashSet<(string,string)>{("dbo","Orders")},[("dbo","Journal")]=new global::System.Collections.Generic.HashSet<(string,string)>()};
        var reasons=new Dictionary<string,string>();
        foreach(var query in definitions.Queries.Where(static query=>query.Name=="CatchFailure"||definitions.Written.Any(item=>item.Name==query.Name))){
            try{_=new Writer(definitions.Types){Fired=fired}.Object(query,definitions.Queries);}catch(NotSupportedException error){reasons.Add(query.Name,error.Message);}
        }
        foreach(var (name,reason) in reasons.OrderBy(static item=>item.Key,StringComparer.Ordinal)){output.WriteLine(name+"|"+reason);}
        // 書けないままの物は、理由だけが変わる。
        Assert.Equal(["CatchFailure"],Names("TRY の中でトリガーのある表"));
        Assert.Equal(["InsertSetsHere","InsertSorted","UpdateFromBroken","UpdateFromComma","UpdateFromGrouped","UpdateFromJoin","UpdateFromSame","UpdateFromThree","WithNames","WithRows"],Names("エラー 1442"));
        Assert.Equal(["CursorCalls","FunctionSeesWrites","MergeBreaks","MergeGrouped","MergeLeftOver","MergeMovesKeys","MergeNarrowed","MergeNothing","MergeNulls","MergeRows","MergeSameTable","MergeSwap","MergeTable","MergeTemp","MergeTwice","ShiftKeys","UpdateFromAlone"],Names("MERGE か、"));
        Assert.Equal(["NumberLost"],Names("@@IDENTITY"));
        Assert.Equal(29,reasons.Count);

        string[] Names(string reason)=>[..reasons.Where(item=>item.Value.Contains(reason,StringComparison.Ordinal)).Select(static item=>item.Key).Order(StringComparer.Ordinal)];
    }

    /// <summary>作った定義を実物の MySQL に入れ、呼ぶ側の設定を変えながら答えを比べる。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task MySqlGivesTheAnswersOfSqlServer(){
        foreach(var (name,statements) in definitions.Written){output.WriteLine($"---- {name}\n{string.Join("\n",statements)}");}
        await using var server=await MySqlServer.CreateAsync(CrossProductFiles.Tables(),definitions.Written,types:definitions.Types);
        output.WriteLine(server.Version);
        var different=server.Failures.Select(static item=>$"{item.Key}\n  作れない {item.Value}").ToList();
        var (same,known,rounded)=(0,0,0);
        var asked=from mode in modes
            from item in definitions.Cases.Where(item=>definitions.Written.Any(definition=>definition.Name==item.Name)&&!server.Failures.ContainsKey(item.Name))
            from call in item.Calls
            select (mode,item,call);
        // 手続きは表を初めの行へ戻してから呼ぶので、1つずつ。ほかは8つずつ同時に呼ぶ。
        foreach(var part in asked.Where(static one=>one.item.Kind!="procedure").Chunk(8).Concat(asked.Where(static one=>one.item.Kind=="procedure").Chunk(1))){
            var answers=await Task.WhenAll(part.Select(one=>server.AskAsync(one.item,one.call.Arguments,one.mode,(one.call.Stopped??one.call.Answer).Results?.FirstOrDefault()?.Ordered==true)));
            foreach(var ((mode,item,call),actual) in part.Zip(answers)){
                // エラーの後も次の文へ進む動きは、SQL Server だけの物。ほかの製品は、最初のエラーで止まる。
                var expected=call.Stopped??call.Answer;
                var difference=CrossProductFiles.Difference(expected,actual);
                if(item.Differs is not null){
                    known++;
                    output.WriteLine($"違うと分かっている|{item.Name}|{item.Differs}|{difference??"今回は同じ"}");
                }else if(difference is null){same++;}
                else if(sevenDigits.Contains(item.Name)&&CrossProductFiles.Difference(SixDigits(expected),SixDigits(actual)) is null){
                    rounded++;
                    output.WriteLine($"日時の7桁目だけが違う|{item.Name}");
                }else{different.Add($"{item.Name} {(call.Arguments is null?"":string.Join(",",call.Arguments))} sql_mode='{mode}'\n  {difference}");}
            }
        }
        output.WriteLine($"設定 {modes.Length} 通り|同じ {same}|違う {different.Count}|違うと分かっている {known}|日時の7桁目だけが違う {rounded}|作った定義 {definitions.Written.Count}/{definitions.Cases.Length}");
        Assert.True(different.Count==0,$"{different.Count} 件が SQL Server の答えと違います。\n"+string.Join("\n",different));
    }
    internal static CrossAnswer SixDigits(CrossAnswer answer)=>answer.Results is null?answer:answer with{Results=[..answer.Results.Select(static set=>set with{
        Rows=[..set.Rows.Select(row=>row.Select((value,index)=>value is not null&&set.Columns[index].Type=="datetime"?PostgreSqlServer.SixDigits(value):value).ToArray())]
    })]};
}
