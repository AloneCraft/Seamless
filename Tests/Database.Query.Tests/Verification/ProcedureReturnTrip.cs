using System.Text.RegularExpressions;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Database.Verification.Tests;

/// <summary>取り込んだ手続きを C# だけから T-SQL へ戻し、もう一度取り込めるか確かめる。</summary>
internal static class ProcedureReturnTrip{
    /// <summary>
    /// C# から戻した T-SQL を、もう一度取り込む。戻せない手続きと、取り込めない手続きを返す。
    /// 2度目の C# は、結果が同じなら書き方が違ってもよい。違いは differences に入れる。結果が同じかは、実行して比べる試験で確かめる。
    /// </summary>
    internal static List<string> Problems(DatabaseCatalog original,GeneratedDatabase generated,Action<string> write,List<string>? differences=null){
        var problems=new List<string>();
        var analysis=new NativeDatabaseCompiler().Analyze(NativeCompilationSnapshot.Create(generated.SchemaFingerprint,
            generated.Files.Select(static file=>new NativeSourceFile(file.RelativePath,file.Content))),generated.TypeFullName);
        var restored=new Dictionary<(string,string),string>();
        var expected=generated.Files.SelectMany(static file=>Regex.Matches(file.Content,@"public static int (\S+)\(this global::\S+ q,global::Seamless\.Database\.IProcedureExecution "))
            .Select(static match=>match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        foreach(var query in analysis.Database.Queries.Where(query=>query.IsProcedure&&expected.Contains(query.Name))){
            try{restored.Add((query.Schema,query.Name),VendorSqlGenerator.ObjectSql(query));}
            catch(NotSupportedException error){problems.Add($"{query.Schema}.{query.Name}: {error.Message}");}
        }
        foreach(var (key,sql) in restored){write($"---- {key.Item1}.{key.Item2}\n{sql}");}
        problems.AddRange(analysis.Diagnostics.Select(static item=>$"{item.Code} {item.Location?.Path}:{item.Location?.Line}: {item.Message}"));
        write($"文を1つずつ訳した手続き {expected.Count}|戻せた手続き {restored.Count}");
        if(expected.Count!=restored.Count){problems.Add($"文を1つずつ訳した手続き {expected.Count} 件のうち、戻せたのは {restored.Count} 件です。");}
        var schemas=new List<SchemaCatalog>();
        foreach(var schema in original.Schemas){
            var routines=new List<RoutineCatalog>();
            foreach(var routine in schema.Routines){routines.Add(restored.TryGetValue((routine.SchemaName,routine.Name),out var sql)?routine with{Definition=sql}:routine);}
            schemas.Add(new(schema.Name,schema.Tables,schema.Views,routines));
        }
        var again=CSharpDatabaseGenerator.GenerateManagedImport(original with{Schemas=schemas},
            new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        foreach(var issue in again.Compatibility.Where(issue=>issue.Code=="ROUTINE_SQL_SERVER_RESTORE"&&restored.ContainsKey((issue.Schema,issue.Name)))){
            problems.Add($"{issue.Schema}.{issue.Name}: 戻した T-SQL を取り込めません。 {issue.Difference}");
        }
        foreach(var (before,after) in generated.Files.Zip(again.Files)){
            var (left,right)=(Lines(before.Content),Lines(after.Content));
            if(left.SequenceEqual(right)){continue;}
            var method="";
            for(var index=0;index<Math.Min(left.Length,right.Length);index++){
                if(left[index].StartsWith("    public static",StringComparison.Ordinal)){method=left[index].Trim();}
                if(left[index]!=right[index]){
                    var difference=$"{before.RelativePath}:{index+1} {method}\n  前 {left[index].Trim()}\n  後 {right[index].Trim()}";
                    write("書き方の違い|"+difference);
                    differences?.Add(difference);
                    if(left.Length!=right.Length){break;}
                }
            }
        }
        foreach(var problem in problems){write("往復の失敗|"+problem);}
        return problems;

        // 長さの決まった型では、列をそのまま返すか計算して返すかで、長さの付記の有無だけが変わる。
        static string[] Lines(string text)=>Regex.Replace(text,@"(""(?:tinyint|smallint|int|bigint|bit|money|date|datetime|datetime2)""),\d+,","$1,null,").ReplaceLineEndings("\n").Split('\n');
    }
}
