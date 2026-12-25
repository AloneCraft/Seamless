using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;
using Xunit.Abstractions;
using Writer=Seamless.Database.MySql.MySqlWriter;

namespace Database.Verification.Tests.MySql;

/// <summary>共通の C# から MySQL の SQL を作り、答えが共通の正解と同じことを確かめる。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlAnswers(ITestOutputHelper output,MySqlAnswers.Definitions definitions):IClassFixture<MySqlAnswers.Definitions>{
    // 同じ答えになる書き方が無いか、まだ作っていないため、理由を出して断る定義。書けるようになったら、ここから外す。
    private static readonly string[] refused=["AddAndReturn","AddJournal","AddWork","AddWorkCounted","AssignFromRows","CatchFailure","ChangeStock","FailBetweenUpdates","FailInMiddle","FindText",
        "LikeNotSet","LikeSet","MoveStock","OrdersOf","RemoveWork","ReplaceText","ShiftKeys","TextToDateFails","ThrowOwn","UndoAll","UndoPart"];
    // 日時の7桁目を持つ行が答えに出る定義。MySQL の日時は6桁までなので、同じ答えにはできない。合格に数えない。
    private static readonly string[] sevenDigits=["AllDates","ExtremeDate"];
    // LIKE で、別の文字として書いたアクセントと濁点を、MySQL は別の1文字と数える定義と、その答え(行を ; で、列を , で区切る)。値の中身で決まるので、書く前には断れない。合格に数えない。
    private static readonly Dictionary<string,string> separateMarks=new(StringComparer.Ordinal){["LikeMark"]="1,0,1,1,1;2,0,1,1,1",["LikeMarkKana"]="10,0,1,1,0;11,0,1,1,0",["LikeMarkNewer"]="1,0,1,1,1;2,0,1,1,1"};
    // 呼ぶ側の設定。先頭は MySQL 8.4 の初期の設定。
    private static readonly string[] modes=["ONLY_FULL_GROUP_BY,STRICT_TRANS_TABLES,NO_ZERO_IN_DATE,NO_ZERO_DATE,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION","","ANSI,NO_BACKSLASH_ESCAPES,HIGH_NOT_PRECEDENCE,TIME_TRUNCATE_FRACTIONAL"];
    /// <summary>保存してある C# から作った、MySQL の定義。作るのに時間がかかるので、1回だけ作る。</summary>
    public sealed class Definitions{
        internal CrossCase[] Cases{get;}=[..CrossProductFiles.Answers().Cases];
        internal IReadOnlyList<(string Name,string[] Statements)> Written{get;}
        internal IReadOnlyList<string> Problems{get;}
        internal NativeTypeSource Types{get;}
        public Definitions(){
            var files=CrossProductFiles.CSharp();
            using var csharp=new CrossProductCSharp([..files.Select(static file=>new GeneratedSourceFile(file.Path,file.Content))],CrossProductFiles.Tables());
            var catalog=PublishedSqlObjects.BindAuthoredTableRules(csharp.DatabaseType,SeamlessCatalogReader.Read(csharp.DatabaseType).Catalog,default);
            var analysis=new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create("cross-product",files.Select(static file=>new NativeSourceFile(file.Path,file.Content)),[typeof(DatabaseCatalog).Assembly.Location]),
                CrossProductFiles.DatabaseName+"."+GeneratedDatabase.ContainerClassName);
            var problems=analysis.Diagnostics.Where(static item=>item.Severity!=NativeDiagnosticSeverity.Warning).Select(static item=>item.ObjectName+" — "+item.Message).ToList();
            // 共通の入口(SqlWriter.Create)は、まだ MySQL の書き手へ型の情報を渡さない。渡すようになったら PublishedSqlObjects から作る。
            var types=new NativeTypeSource(catalog,analysis.Database);
            var written=new List<(string,string[])>();
            foreach(var function in analysis.Database.ScalarFunctions){Write(function.Name,()=>new Writer(types).Scalar(function));}
            foreach(var query in analysis.Database.Queries){Write(query.Name,()=>new Writer(types).Object(query,analysis.Database.Queries));}
            this.Written=written;
            this.Problems=problems;
            this.Types=types;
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

    /// <summary>作った定義を実物の MySQL に入れ、呼ぶ側の設定を変えながら答えを比べる。</summary>
    [MySqlFact,Trait("Category","LiveMySql")]
    public async Task MySqlGivesTheAnswersOfSqlServer(){
        foreach(var (name,statements) in definitions.Written){output.WriteLine($"---- {name}\n{string.Join("\n",statements)}");}
        await using var server=await MySqlServer.CreateAsync(CrossProductFiles.Tables(),definitions.Written,types:definitions.Types);
        output.WriteLine(server.Version);
        var different=server.Failures.Select(static item=>$"{item.Key}\n  作れない {item.Value}").ToList();
        var (same,known,rounded)=(0,0,0);
        var apart=new global::System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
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
                }
                else if(separateMarks.TryGetValue(item.Name,out var separate)&&Rows(actual)==separate){
                    apart.Add(item.Name);
                    output.WriteLine($"前の文字に付く文字の数え方が違う|{item.Name}|{difference}");
                }else{different.Add($"{item.Name} {(call.Arguments is null?"":string.Join(",",call.Arguments))} sql_mode='{mode}'\n  {difference}");}
            }
        }
        output.WriteLine($"設定 {modes.Length} 通り|同じ {same}|違う {different.Count}|違うと分かっている {known}|日時の7桁目だけが違う {rounded}|付く文字の数え方が違う定義 {apart.Count}|作った定義 {definitions.Written.Count}/{definitions.Cases.Length}");
        Assert.True(different.Count==0,$"{different.Count} 件が SQL Server の答えと違います。\n"+string.Join("\n",different));
        // 同じ答えになったら、separateMarks から外す。
        Assert.Equal(separateMarks.Keys.Order(StringComparer.Ordinal),apart.Order(StringComparer.Ordinal));
    }
    private static string Rows(CrossAnswer answer)=>string.Join(";",(answer.Results??[]).SelectMany(static set=>set.Rows).Select(static row=>string.Join(",",row)).Order(StringComparer.Ordinal));
    private static CrossAnswer SixDigits(CrossAnswer answer)=>answer.Results is null?answer:answer with{Results=[..answer.Results.Select(static set=>set with{
        Rows=[..set.Rows.Select(row=>row.Select((value,index)=>value is not null&&set.Columns[index].Type=="datetime"?PostgreSqlServer.SixDigits(value):value).ToArray())]
    })]};
}
