using System.Reflection;
using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// 共通の C# から Oracle の SQL を作り、答えが C# と同じことを確かめる。
/// Oracle は空の文字列を NULL として扱うので、文字の列が NULL を許す DB(空の文字列の行を除く)と、許さない DB(NULL の行を除く)の2つで確かめる。
/// 元の行をすべて持つ DB の C# の答えが SQL Server と同じことは、共通の試験が確かめている。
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
        ["BytesOfText"]="varchar か nvarchar かが分からない",["LikeSet"]="LIKE の [ ]",["LikeNotSet"]="LIKE の [ ]",
        // 製品に依らない読み取りの側で断る形。
        ["dbo.AddAndReturn"]="参照引数や既定引数",["dbo.AddJournal"]="読み取り口または書き込み口",["dbo.AddWork"]="読み取り口または書き込み口",["dbo.FailInMiddle"]="読み取り口または書き込み口",
        ["dbo.SafeQuotient"]="末尾の戻り値",["dbo.SumTo"]="末尾の戻り値",["dbo.TextToDateFails"]="Unsupported call"
    };
    [Theory,InlineData(false,"PartOfText"),InlineData(true,"ExtremeText"),Trait("Category","Unit")]
    public void OnlyKnownDefinitionsAreRefused(bool empties,string ambiguous){
        const string procedure="手続きは、まだ Oracle の形で書けません。";
        var problems=databases.Of(empties).Problems.Select(static item=>item.Split(" — ",2)).ToDictionary(static item=>item[0],static item=>item[1]);
        foreach(var (name,reason) in problems){output.WriteLine(name+" — "+reason);}
        var expected=new Dictionary<string,string>(refused,StringComparer.Ordinal){[ambiguous]="空の文字列にも NULL にもなる値"};
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal),problems.Where(static item=>item.Value!=procedure).Select(static item=>item.Key).Order(StringComparer.Ordinal));
        Assert.All(expected,item=>Assert.Contains(item.Value,problems[item.Key],StringComparison.Ordinal));
        output.WriteLine($"まだ書けない手続き {problems.Values.Count(static reason=>reason==procedure)}");
    }
    [OracleFact,Trait("Category","LiveOracle")]
    public Task OracleGivesTheAnswersOfCSharpWithNulls()=>this.Compare(empties:false);
    [OracleFact,Trait("Category","LiveOracle")]
    public Task OracleGivesTheAnswersOfCSharpWithEmptyTexts()=>this.Compare(empties:true);
    /// <summary>書いた文を、取り込みで使う予定の文法で読めること。読み違いは分からないので、答えの確認の代わりにはならない。</summary>
    [OracleGrammarFact,Trait("Category","Integration")]
    public async Task WrittenStatementsAreReadByTheGrammar(){
        string[] statements=[..new[]{false,true}.SelectMany(empties=>databases.Of(empties).TableStatements.Concat(databases.Of(empties).Written.SelectMany(static definition=>definition.Statements)))];
        statements=[..OracleSupport.Statements(statements),..statements];
        var file=Path.GetTempFileName();
        try{
            await File.WriteAllTextAsync(file,string.Join("\n====\n",statements));
            var start=new System.Diagnostics.ProcessStartInfo("dotnet"){RedirectStandardOutput=true,UseShellExecute=false,StandardOutputEncoding=System.Text.Encoding.UTF8};
            foreach(var argument in new[]{Environment.GetEnvironmentVariable(OracleGrammarFactAttribute.Variable)!,"f",file}){start.ArgumentList.Add(argument);}
            using var process=System.Diagnostics.Process.Start(start)!;
            var lines=(await process.StandardOutput.ReadToEndAsync()).Split('\n',StringSplitOptions.RemoveEmptyEntries);
            await process.WaitForExitAsync();
            output.WriteLine($"文 {statements.Length}|読めた {lines.Count(static line=>line.StartsWith("ok ",StringComparison.Ordinal))}");
            Assert.True(lines.Length==statements.Length&&lines.All(static line=>line.StartsWith("ok ",StringComparison.Ordinal)),string.Join("\n",lines.Where(static line=>!line.StartsWith("ok ",StringComparison.Ordinal))));
        }finally{File.Delete(file);}
    }
    private async Task Compare(bool empties){
        var database=databases.Of(empties);
        foreach(var statement in database.TableStatements){output.WriteLine(statement);}
        foreach(var definition in database.Written){output.WriteLine($"---- {definition.Name}\n{string.Join("\n",definition.Statements)}");}
        await using var server=await OracleServer.CreateAsync(database.TableStatements,database.RowStatements,database.Written);
        output.WriteLine(server.Version);
        var different=server.Failures.Select(static item=>$"{item.Key}\n  作れない {item.Value}").ToList();
        var (same,known)=(0,0);
        foreach(var definition in database.Written.Where(definition=>!server.Failures.ContainsKey(definition.Name))){
            var item=database.Cases.Single(item=>item.Name==definition.Name);
            foreach(var call in item.Calls){
                // NULL を許す引数の空の文字列は、Oracle には渡せない。
                if(definition.Parameters.Any(parameter=>parameter.IsNullable&&parameter.ClrType=="System.String")&&call.Arguments!.Values.Contains("")){continue;}
                var expected=database.CSharp.Ask(item,call.Arguments)!;
                var difference=CrossProductFiles.Difference(expected with{Results=expected.Results?.Select(static set=>set with{Ordered=false}).ToArray()},await server.AskAsync(item,definition,call.Arguments,expected));
                if(item.Differs is not null){
                    known++;
                    output.WriteLine($"違うと分かっている|{item.Name}|{item.Differs}|{difference??"今回は同じ"}");
                }else if(difference is null){same++;}
                else{different.Add($"{item.Name} {(call.Arguments is null?"":string.Join(",",call.Arguments))}\n  {difference}");}
            }
        }
        output.WriteLine($"同じ {same}|違う {different.Count}|違うと分かっている {known}|作った定義 {database.Written.Count}/{database.Cases.Length}");
        Assert.True(different.Count==0,$"{different.Count} 件が C# の答えと違います。\n"+string.Join("\n",different));
    }

    /// <summary>試験用の C# と、それから作った Oracle の文。</summary>
    internal sealed class Database:IDisposable{
        internal CrossCase[] Cases{get;}=[..CrossProductFiles.Answers().Cases.Where(static item=>item.Refused is null)];
        internal CrossProductCSharp CSharp{get;}
        internal string[] TableStatements{get;}
        internal string[] RowStatements{get;}
        internal IReadOnlyList<OracleDefinition> Written{get;}
        internal List<string> Problems{get;}=[];
        internal Database(bool empties){
            // 空の文字列と NULL を、1つの列に両方は持てない。
            var tables=CrossProductFiles.Tables().Select(table=>table.Name is "Texts" or "Others"?table with{
                Columns=[..table.Columns.Select(column=>column.Type is "string" or "bytes"?column with{Nullable=!empties}:column)],
                Rows=[..table.Rows.Where(row=>!row.Where((value,index)=>table.Columns[index].Type is "string" or "bytes"&&(empties?value is null:value=="")).Any())]
            }:table).ToArray();
            this.CSharp=new([..CrossProductFiles.CSharp().Select(file=>new GeneratedSourceFile(file.Path,empties?Required(file.Content):file.Content))],tables);
            var type=this.CSharp.DatabaseType;
            var catalog=PublishedSqlObjects.BindAuthoredTableRules(type,SeamlessCatalogReader.Read(type).Catalog,default);
            var analysis=(NativeAnalysisResult)typeof(PublishedSqlObjects).GetMethod("ReadAnalysis",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[type,CancellationToken.None])!;
            var types=new NativeTypeSource(catalog,analysis.Database);
            // 空の文字列を持たない列。左外部結合で相手が無いときの NULL と見分けられる。
            global::System.Collections.Generic.HashSet<(string,string,string)> filled=[("dbo","Customers","Name")];
            var known=catalog.Schemas.Single(static schema=>schema.Name=="dbo").Tables.OrderBy(table=>Array.FindIndex(tables,item=>item.Name==table.Name)).ToArray();
            this.TableStatements=[..known.SelectMany(table=>new OracleWriter(types,filled).Table("dbo",table)),..known.SelectMany(table=>new OracleWriter(types,filled).ForeignKeys("dbo",table))];
            this.RowStatements=[..tables.SelectMany(static table=>table.Rows.Select(row=>"INSERT INTO \"dbo\".\""+table.Name+"\"("+string.Join(",",table.Columns.Select(static column=>"\""+column.Name+"\""))+") VALUES ("
                +string.Join(",",row.Select((value,index)=>OracleServer.Literal(value,table.Columns[index].Type)))+")")),"COMMIT"];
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
                    written.Add(new(query.Name,[..writer.Routine(query,select)],results,[..query.Parameters]));
                });
            }
            this.Written=[..written.Where(item=>this.Cases.Any(known=>known.Name==item.Name))];
            this.Problems.AddRange(analysis.Diagnostics.Where(static item=>item.Severity!=NativeDiagnosticSeverity.Warning).Select(static item=>item.ObjectName+" — "+item.Message));
        }
        private void Try(string name,Action write){
            try{write();}catch(NotSupportedException error){this.Problems.Add(name+" — "+error.Message);}
        }
        // 表 Texts と Others の文字とバイト列の列を、NULL を許さない形にする。
        private static string Required(string content)=>Regex.Replace(content,@"public partial struct (?:Texts|Others)\{.*?\n            \}",
            static match=>match.Value.Replace("partial string? ","partial string ",StringComparison.Ordinal).Replace("partial byte[]? ","partial byte[] ",StringComparison.Ordinal),RegexOptions.Singleline);
        public void Dispose()=>this.CSharp.Dispose();
    }
}
