using Seamless.Database.Compilation;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>OVER を使う T-SQL を C# にし、C# の答えと、Oracle へ書いた SQL の答えを比べる。行は、製品をまたぐ試験と同じ物を使う。</summary>
[Collection(OracleCollection.Name),global::Seamless.FLinq.LinqIntercept(false)]
public sealed class OracleWindows(ITestOutputHelper output){
    private const string ambiguous="空の文字列にも NULL にもなる値";
    // 空の文字列にも NULL にもなる値があり、書かずに断る形。
    private static readonly string[] refusedWithNulls=["LagNameOrEmpty"];
    private static readonly string[] refusedWithEmpties=["LagName","LagIsNull","LagJoined","ExtremeName","ExtremeRunning"];
    /// <summary>NULL を許す文字の列。空の文字列の行は無い。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public Task NumbersAndNeighborsAreTheSameWithNulls()=>this.Compare("TextsWithoutEmpty",refusedWithNulls);
    /// <summary>NULL を許さない文字の列。空の文字列の行がある。</summary>
    [OracleFact,Trait("Category","LiveOracle")]
    public Task NumbersAndNeighborsAreTheSameWithEmptyTexts()=>this.Compare("TextsRequired",refusedWithEmpties);
    private async Task Compare(string set,string[] refused){
        var tables=CrossProductFiles.Tables(set);
        var problems=new List<string>();
        using var csharp=WindowShapes.Translate(tables,problems);
        var type=csharp.DatabaseType;
        var catalog=PublishedSqlObjects.BindAuthoredTableRules(type,SeamlessCatalogReader.Read(type).Catalog,default);
        var analysis=PublishedSqlObjects.ReadAnalysis(type,CancellationToken.None)!;
        var types=new NativeTypeSource(catalog,analysis.Database);
        var written=new List<OracleDefinition>();
        foreach(var shape in WindowShapes.All){
            var query=analysis.Database.Queries.SingleOrDefault(item=>item.Name==shape.Name);
            if(query is null){
                problems.Add(shape.Name+" — SQL へ戻せません。 "+string.Join(" / ",analysis.Diagnostics.Where(item=>item.ObjectName?.EndsWith("."+shape.Name,StringComparison.Ordinal)==true||item.ObjectName==shape.Name).Select(static item=>item.Message)));
                continue;
            }
            var reason=refused.Contains(shape.Name)?ambiguous:"";
            try{
                // 空の文字列を持たない列。左外部結合で相手が無いときの NULL と見分けられる。
                var writer=new OracleWriter(types,new global::System.Collections.Generic.HashSet<(string,string,string)>{("dbo","Customers","Name")});
                string[] statements=[..writer.Object(query,[])];
                written.Add(new(shape.Name,statements,writer.Results,[]));
                output.WriteLine(string.Join("\n",statements));
                if(reason.Length!=0){problems.Add(shape.Name+" — 断らずに書いた。 "+reason);}
            }catch(NotSupportedException error){
                output.WriteLine(shape.Name+" — "+error.Message);
                if(reason.Length==0||!error.Message.Contains(reason,StringComparison.Ordinal)){problems.Add(shape.Name+" — 断った。 "+error.Message);}
            }
        }
        var known=catalog.Schemas.Single(static schema=>schema.Name=="dbo").Tables.OrderBy(table=>Array.FindIndex(tables,item=>item.Name==table.Name)).ToArray();
        await using var server=await OracleServer.CreateAsync([..known.SelectMany(table=>new OracleWriter(types,new global::System.Collections.Generic.HashSet<(string,string,string)>{("dbo","Customers","Name")}).Table("dbo",table))],
            [..tables.Where(static table=>table.Name!="Others").SelectMany(static table=>table.Rows.Select(row=>OracleServer.InsertSql(table,row))),"COMMIT"],written);
        problems.AddRange(server.Failures.Select(static item=>item.Key+" — 作れない。 "+item.Value));
        var same=0;
        foreach(var definition in written.Where(item=>!server.Failures.ContainsKey(item.Name))){
            var item=new CrossCase(definition.Name,"","procedure","",[]);
            var expected=csharp.Ask(item,null)??csharp.AskWritten(definition.Name);
            // 行の順番が決まっていなければ、並べ直して比べる。
            var ordered=WindowShapes.All.Single(shape=>shape.Name==definition.Name).Ordered;
            expected=expected with{Results=expected.Results?.Select(result=>result with{Ordered=ordered}).ToArray(),Returned=null};
            var difference=CrossProductFiles.Difference(expected,await server.CallAsync(item,definition,null,expected,tables) with{OpenTransactions=null,Tables=null,Returned=null});
            output.WriteLine(definition.Name+"|"+expected.Error?.Kind+string.Join(" ",expected.Results?.SelectMany(static result=>result.Rows).Select(static row=>string.Join(",",row.Select(static value=>value??"NULL")))??[]));
            if(difference is null){same++;}else{problems.Add(definition.Name+"\n  "+difference);}
        }
        output.WriteLine($"{set} 同じ {same}|書いた {written.Count}|見本 {WindowShapes.All.Length}");
        Assert.True(problems.Count==0,string.Join("\n",problems));
    }
}
