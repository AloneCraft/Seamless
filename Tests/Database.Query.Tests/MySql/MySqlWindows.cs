using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;
using Xunit.Abstractions;
using Writer=Seamless.Database.MySql.MySqlWriter;

namespace Database.Verification.Tests.MySql;

/// <summary>OVER を使う T-SQL を C# にし、C# の答えと、MySQL へ書いた SQL の答えを比べる。見本は、ほかの製品の試験と同じ物を使う。</summary>
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MySqlWindows(ITestOutputHelper output){
    // 呼ぶ側の設定が違っても、答えは同じになる。
    private static readonly string[] modes=["","ANSI,TRADITIONAL"];
    // MySQL の日時は6桁まで。元の値に7桁目がある。
    private const string sevenDigits="LagDates";
    [MySqlTheory,Trait("Category","LiveMySql"),MemberData(nameof(CrossProductAnswers.Sets),MemberType=typeof(CrossProductAnswers))]
    public async Task NumbersAndNeighborsAreTheSame(string? set){
        var tables=CrossProductFiles.Tables(set);
        var problems=new List<string>();
        using var csharp=WindowShapes.Translate(tables,problems);
        var type=csharp.DatabaseType;
        var catalog=PublishedSqlObjects.BindAuthoredTableRules(type,SeamlessCatalogReader.Read(type).Catalog,default);
        var analysis=PublishedSqlObjects.ReadAnalysis(type,CancellationToken.None)!;
        var types=new NativeTypeSource(catalog,analysis.Database);
        var written=new List<(string Name,string[] Statements)>();
        foreach(var shape in WindowShapes.All){
            if(analysis.Database.Queries.SingleOrDefault(item=>item.Name==shape.Name) is not{} query){
                problems.Add(shape.Name+" — SQL へ戻せません。");
                continue;
            }
            try{
                string[] statements=[..new Writer(types).Object(query,[..analysis.Database.Queries])];
                written.Add((shape.Name,statements));
                output.WriteLine(string.Join("\n",statements));
            }catch(NotSupportedException error){problems.Add(shape.Name+" — 断った。 "+error.Message);}
        }
        await using var server=await MySqlServer.CreateAsync(tables,written,types:types);
        problems.AddRange(server.Failures.Select(static item=>item.Key+" — 作れない。 "+item.Value));
        var same=0;
        foreach(var (name,_) in written.Where(item=>!server.Failures.ContainsKey(item.Name))){
            var item=new CrossCase(name,"","procedure","",[]);
            var expected=csharp.Ask(item,null)??csharp.AskWritten(name);
            // 行の順番が決まっていなければ、並べ直して比べる。
            var ordered=WindowShapes.All.Single(shape=>shape.Name==name).Ordered;
            expected=expected with{Results=expected.Results?.Select(result=>result with{Ordered=ordered}).ToArray(),OpenTransactions=null,Tables=null,Returned=null};
            output.WriteLine(name+"|"+expected.Error?.Kind+string.Join(" ",expected.Results?.SelectMany(static result=>result.Rows).Select(static row=>string.Join(",",row.Select(static value=>value??"NULL")))??[]));
            var before=problems.Count;
            // C# だけが続けて計算できる形は、SQL Server と同じあふれのエラーになる。
            var overflows=WindowShapes.All.Single(shape=>shape.Name==name).Overflows;
            foreach(var mode in modes){
                var actual=await server.AskAsync(item,null,mode,ordered) with{OpenTransactions=null,Tables=null,Returned=null};
                if(overflows.Length!=0){
                    if(expected.Error is not null||actual.Error?.Kind!="overflow"){problems.Add($"{name} sql_mode='{mode}' — 答えの違い方が変わった。 {overflows}");}
                    continue;
                }
                var difference=CrossProductFiles.Difference(expected,actual);
                if(name==sevenDigits){
                    if(difference is null){problems.Add(name+" — 7桁目の違いが無くなった。");}
                    difference=CrossProductFiles.Difference(MySqlAnswers.SixDigits(expected),MySqlAnswers.SixDigits(actual));
                }
                if(difference is not null){problems.Add($"{name} sql_mode='{mode}'\n  {difference}");}
            }
            if(problems.Count==before){same++;}
        }
        output.WriteLine($"{server.Version} {set} 合った {same}(うち、7桁目だけが違う 1、SQL Server と同じあふれ 1)|書いた {written.Count}|見本 {WindowShapes.All.Length}");
        Assert.True(problems.Count==0,string.Join("\n",problems));
    }
}
