using System.Text.RegularExpressions;
using Antlr4.Runtime;
using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Oracle.Syntax;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// 共通の C# から Oracle の SQL を作り、答えが、保存してある SQL Server の答えと同じことを確かめる。
/// Oracle は空の文字列を NULL として扱うので、表を変えた2つの組(文字の列が NULL を許して空の文字列が無い組と、NULL を許さない組)で確かめる。
/// 表 Others は、1つの列に空のバイト列と NULL の両方がある。片方の行を除き、この表を読む定義だけは C# の答えと比べる。
/// </summary>
[Collection(OracleCollection.Name),global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleAnswers(ITestOutputHelper output,OracleAnswers.Databases databases):IClassFixture<OracleAnswers.Databases>{
    /// <summary>2つの DB。どちらも作るのに1分ほどかかるので、同時に1回だけ作る。</summary>
    public sealed class Databases:IDisposable{
        private readonly Task<Database> nullable=Task.Run(static ()=>new Database(empties:false)),required=Task.Run(static ()=>new Database(empties:true));
        internal Database Of(bool empties)=>(empties?this.required:this.nullable).GetAwaiter().GetResult();
        public void Dispose(){
            foreach(var item in new[]{this.nullable,this.required}){item.GetAwaiter().GetResult().Dispose();}
        }
    }
    // 書けない定義と、その理由。増えても減っても、ここを直す。
    private static readonly Dictionary<string,string> refused=new(StringComparer.Ordinal){
        ["BytesOfText"]="varchar か nvarchar かが分からない",["LikeSet"]="LIKE の [ ]",["LikeNotSet"]="LIKE の [ ]",["LikeSignSet"]="LIKE の [ ]",["LikeSignSetSc"]="LIKE の [ ]",
        ["TextToDateFails"]="日付へ変換する書き方が、Oracle にありません",
        ["CatchFailure"]="ErrorNumber",["UndoAll"]="返す行の計算が失敗しうる",["CallFunctions"]="返す行の計算が失敗しうる",["FunctionSeesWrites"]="返す行の計算が失敗しうる",
        // 外へエラーが出ると、前の書き込みが SQL Server では残り、Oracle では消える手続き。
        ["FailBetweenUpdates"]="前の書き込みが SQL Server では残り",["FailInMiddle"]="前の書き込みが SQL Server では残り",["ShiftKeys"]="前の書き込みが SQL Server では残り",
        // まだ作っていない手続きの形。1行ずつの繰り返し、手続きの中だけの表、再帰。
        ["CursorCalls"]="ProcedureCursorOpen",["CursorConverted"]="ProcedureCursorOpen",["CursorHiddenOrder"]="ProcedureCursorOpen",["CursorNested"]="ProcedureCursorOpen",["CursorShortText"]="ProcedureCursorOpen",["CursorStaticRows"]="ProcedureCursorOpen",["CursorSubquery"]="ProcedureCursorOpen",["CursorTryInside"]="ProcedureCursorOpen",["CursorWritesOther"]="ProcedureCursorOpen",
        ["InsertSets"]="ProcedureWorkTable",["TempInBranch"]="ProcedureWorkTable",["TempInto"]="ProcedureWorkTable",["TempRows"]="ProcedureWorkTable",["TempRules"]="ProcedureWorkTable",["TempTwo"]="ProcedureWorkTable",["VariableRowsCursor"]="ProcedureWorkTable",["VariableRowsFailed"]="ProcedureWorkTable",["VariableRowsInLoop"]="ProcedureWorkTable",["VariableRowsJoined"]="ProcedureWorkTable",["VariableRowsKept"]="ProcedureWorkTable",["VariableRowsRules"]="ProcedureWorkTable",["VariableRowsSame"]="ProcedureWorkTable",
        ["TempCounted"]="ProcedureWorkTable",["TempUndone"]="ProcedureWorkTable",["TempUndoneByError"]="ProcedureWorkTable",["TempUndoneParts"]="ProcedureWorkTable",["MergeTemp"]="ProcedureWorkTable",
        // 番号の付く一時表と、MERGE。
        ["ExplicitNumber"]="ProcedureNumberedWorkTable",["InsertDefaults"]="ProcedureNumberedWorkTable",["InsertTop"]="ProcedureNumberedWorkTable",["NumberLost"]="ProcedureNumberedWorkTable",["NumberOrder"]="ProcedureNumberedWorkTable",["NumberWrong"]="ProcedureNumberedWorkTable",["TempNumbered"]="ProcedureNumberedWorkTable",
        ["MergeBreaks"]="ProcedureMerge",["MergeGrouped"]="ProcedureMerge",["MergeLeftOver"]="ProcedureMerge",["MergeMovesKeys"]="ProcedureMerge",["MergeNarrowed"]="ProcedureMerge",["MergeNothing"]="ProcedureMerge",["MergeNulls"]="ProcedureMerge",["MergeRows"]="ProcedureMerge",["MergeSameTable"]="ProcedureMerge",["MergeSwap"]="ProcedureMerge",["MergeTable"]="ProcedureMerge",["MergeTwice"]="ProcedureMerge",
        // 表の形の引数。
        ["ItemTotal"]="表の形の引数は",["ItemCaller"]="ProcedureTypedWorkTable",
        ["WithFamily"]="ProcedureWith",["WithRecursion"]="ProcedureWith",["WithRecursionNames"]="ProcedureWith",
        // まだ作っていない関数の形。
        ["OrderCount"]="変数や分岐を使う関数",["StockOf"]="変数や分岐を使う関数",
        // 製品に依らない読み取りの側で断る形。
        ["dbo.SafeQuotient"]="末尾の戻り値",["dbo.SumTo"]="末尾の戻り値"
    };
    [Theory,InlineData(false,"PartOfText","UnionAllLongest","UnionLengths"),InlineData(true,"ExtremeText"),Trait("Category","Unit")]
    public void OnlyKnownDefinitionsAreRefused(bool empties,params string[] ambiguous){
        var problems=databases.Of(empties).Problems.Select(static item=>item.Split(" — ",2)).ToDictionary(static item=>item[0],static item=>item[1]);
        foreach(var (name,reason) in problems){output.WriteLine(name+" — "+reason);}
        var expected=refused.Concat(ambiguous.Select(static name=>KeyValuePair.Create(name,"空の文字列にも NULL にもなる値"))).ToDictionary(StringComparer.Ordinal);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal),problems.Keys.Order(StringComparer.Ordinal));
        Assert.All(expected,item=>Assert.Contains(item.Value,problems[item.Key],StringComparison.Ordinal));
    }
    [OracleFact,Trait("Category","LiveOracle")]
    public Task OracleGivesTheAnswersOfCSharpWithNulls()=>this.Compare(empties:false);
    [OracleFact,Trait("Category","LiveOracle")]
    public Task OracleGivesTheAnswersOfCSharpWithEmptyTexts()=>this.Compare(empties:true);
    /// <summary>書いた文を、取り込みで使う文法で読めること。読み違いは分からないので、答えの確認の代わりにはならない。</summary>
    [Fact,Trait("Category","Unit")]
    public void WrittenStatementsAreReadByTheGrammar(){
        string[] statements=[..new[]{false,true}.SelectMany(empties=>databases.Of(empties).TableStatements.Concat(databases.Of(empties).Written.SelectMany(static definition=>definition.Statements)))];
        statements=[..OracleSupport.Statements(statements),..statements];
        var unread=new List<string>();
        foreach(var statement in statements){
            var errors=new Unread();
            var lexer=new PlSqlLexer(CharStreams.fromString(statement));
            lexer.RemoveErrorListeners();
            lexer.AddErrorListener(errors);
            var parser=new PlSqlParser(new CommonTokenStream(lexer));
            parser.RemoveErrorListeners();
            parser.AddErrorListener(errors);
            parser.sql_script();
            if(errors.First is{} error){unread.Add(error+" "+statement);}
        }
        output.WriteLine($"文 {statements.Length}|読めない {unread.Count}");
        Assert.True(unread.Count==0,string.Join("\n",unread));
    }
    private sealed class Unread:IAntlrErrorListener<int>,IAntlrErrorListener<IToken>{
        internal string? First{get;private set;}
        public void SyntaxError(TextWriter output,IRecognizer recognizer,int symbol,int line,int column,string message,RecognitionException error)=>this.First??=$"{line}:{column} {message}";
        public void SyntaxError(TextWriter output,IRecognizer recognizer,IToken symbol,int line,int column,string message,RecognitionException error)=>this.First??=$"{line}:{column} {message}";
    }
    private async Task Compare(bool empties){
        var database=databases.Of(empties);
        foreach(var statement in database.TableStatements){output.WriteLine(statement);}
        foreach(var definition in database.Written){output.WriteLine($"---- {definition.Name}\n{string.Join("\n",definition.Statements)}");}
        await using var server=await OracleServer.CreateAsync(database.TableStatements,database.RowStatements,database.Written);
        output.WriteLine(server.Version);
        var different=server.Failures.Select(static item=>$"{item.Key}\n  作れない {item.Value}").ToList();
        var (same,known)=(0,0);
        var (stored,skipped)=(0,0);
        foreach(var definition in database.Written.Where(definition=>!server.Failures.ContainsKey(definition.Name))){
            var item=database.Cases.Single(item=>item.Name==definition.Name);
            foreach(var call in item.Calls){
                // NULL を許す引数の空の文字列は、Oracle には渡せない。
                if(definition.Parameters.Any(parameter=>parameter.IsNullable&&parameter.ClrType=="System.String")&&call.Arguments!.Values.Contains("")){skipped++;continue;}
                var procedure=item.Kind=="procedure";
                // エラーの後も次の文へ進む動きは、SQL Server だけの物。ほかの製品は、最初のエラーで止まる。
                var expected=procedure?call.Stopped??call.Answer:call.Answer with{OpenTransactions=null,Tables=null};
                if(database.Changed.Contains(item.Name)){expected=database.CSharp.Ask(item,call.Arguments)!;}else{stored++;}
                var difference=procedure?CrossProductFiles.Difference(expected,await server.CallAsync(item,definition,call.Arguments,expected,database.Tables))
                    :CrossProductFiles.Difference(expected with{Results=expected.Results?.Select(static set=>set with{Ordered=false}).ToArray()},await server.AskAsync(item,definition,call.Arguments,expected));
                if(item.Differs is not null){
                    known++;
                    output.WriteLine($"違うと分かっている|{item.Name}|{item.Differs}|{difference??"今回は同じ"}");
                }else if(difference is null){same++;}
                else{different.Add($"{item.Name} {(call.Arguments is null?"":string.Join(",",call.Arguments))}\n  {difference}");}
            }
        }
        output.WriteLine($"同じ {same}|違う {different.Count}|違うと分かっている {known}|作った定義 {database.Written.Count}/{database.Cases.Length}|SQL Server の答えと比べた {stored}|空の文字列を渡せず比べない {skipped}");
        Assert.True(different.Count==0,$"{different.Count} 件の答えが違います。\n"+string.Join("\n",different));
    }

    /// <summary>試験用の C# と、それから作った Oracle の文。</summary>
    internal sealed class Database:IDisposable{
        internal CrossCase[] Cases{get;}
        /// <summary>行を除いた表 Others を読む定義。保存してある答えは使えない。</summary>
        internal global::System.Collections.Generic.HashSet<string> Changed{get;}=[..CrossProductFiles.Sources().Where(static source=>Regex.IsMatch(source.Sql,@"\bdbo\.Others\b")).Select(static source=>source.Name)];
        internal CrossProductCSharp CSharp{get;}
        internal CrossTable[] Tables{get;}
        internal string[] TableStatements{get;}
        internal string[] RowStatements{get;}
        internal IReadOnlyList<OracleDefinition> Written{get;}
        internal List<string> Problems{get;}=[];
        internal Database(bool empties){
            var set=empties?"TextsRequired":"TextsWithoutEmpty";
            var answers=CrossProductFiles.Answers(set).Cases.ToDictionary(static item=>item.Name);
            this.Cases=[..CrossProductFiles.Answers().Cases.Where(static item=>item.Refused is null).Select(item=>answers.GetValueOrDefault(item.Name,item))];
            // 空のバイト列と NULL を、1つの列に両方は持てない。
            var tables=CrossProductFiles.Tables(set).Select(table=>table.Name=="Others"?table with{
                Columns=[..table.Columns.Select(column=>column.Type=="bytes"?column with{Nullable=!empties}:column)],
                Rows=[..table.Rows.Where(row=>!row.Where((value,index)=>table.Columns[index].Type=="bytes"&&(empties?value is null:value=="")).Any())]
            }:table).ToArray();
            this.CSharp=new([..CrossProductFiles.CSharp(set).Select(file=>new GeneratedSourceFile(file.Path,empties?Required(file.Content):file.Content))],tables);
            var type=this.CSharp.DatabaseType;
            var catalog=PublishedSqlObjects.BindAuthoredTableRules(type,SeamlessCatalogReader.Read(type).Catalog,default);
            var analysis=PublishedSqlObjects.ReadAnalysis(type,CancellationToken.None)!;
            var types=new NativeTypeSource(catalog,analysis.Database);
            // 空の文字列を持たない列。左外部結合で相手が無いときの NULL と見分けられる。
            global::System.Collections.Generic.HashSet<(string,string,string)> filled=[("dbo","Customers","Name")];
            var known=catalog.Schemas.Single(static schema=>schema.Name=="dbo").Tables.OrderBy(table=>Array.FindIndex(tables,item=>item.Name==table.Name)).ToArray();
            this.TableStatements=[..known.SelectMany(table=>new OracleWriter(types,filled).Table("dbo",table)),..known.SelectMany(table=>new OracleWriter(types,filled).ForeignKeys("dbo",table))];
            this.Tables=tables;
            this.RowStatements=[..tables.SelectMany(static table=>table.Rows.Select(row=>OracleServer.InsertSql(table,row))),"COMMIT"];
            var written=new List<OracleDefinition>();
            foreach(var function in analysis.Database.ScalarFunctions){
                this.Try(function.Name,()=>{
                    var writer=new OracleWriter(types,filled);
                    var statements=writer.Scalar(function);
                    written.Add(new(function.Name,[..statements],writer.Results,[..function.Parameters]));
                });
            }
            foreach(var query in analysis.Database.Queries){
                this.Try(query.Name,()=>{
                    var writer=new OracleWriter(types,filled);
                    var select=writer.SelectOf(query);
                    var results=writer.Results;
                    string[] statements=[..writer.Routine(query,select)];
                    // 手続きの結果の列は、文を書いた後で決まる。
                    written.Add(new(query.Name,statements,query.IsProcedure?writer.Results:results,[..query.Parameters]));
                });
            }
            this.Written=[..written.Where(item=>this.Cases.Any(known=>known.Name==item.Name))];
            this.Problems.AddRange(analysis.Diagnostics.Where(static item=>item.Severity!=NativeDiagnosticSeverity.Warning).Select(static item=>item.ObjectName+" — "+item.Message));
        }
        private void Try(string name,Action write){
            try{write();}catch(NotSupportedException error){this.Problems.Add(name+" — "+error.Message);}
        }
        // 表 Others のバイト列の列を、NULL を許さない形にする。
        private static string Required(string content)=>Regex.Replace(content,@"public partial struct Others\{.*?\n            \}",
            static match=>match.Value.Replace("partial byte[]? ","partial byte[] ",StringComparison.Ordinal),RegexOptions.Singleline);
        public void Dispose()=>this.CSharp.Dispose();
    }
}
