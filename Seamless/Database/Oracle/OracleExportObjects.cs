using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.Oracle;

/// <summary>
/// 公開した DB のビュー、関数、手続きを、Oracle の文にする。
/// 共通の <see cref="PublishedSqlObjects.ReadObjects"/> は、書き手に、利用者の名前と、空の文字列を持たない列を渡せない。
/// 共通の検査はそこで行い、文は、ここで書き直す。
/// </summary>
internal sealed class OracleExportObjects{
    private readonly IReadOnlyDictionary<string,string> owners;
    private readonly (string Schema,string Name)[] wanted;
    private readonly List<string> errors=[];
    private readonly List<(string Schema,string Name,CompatibilityObjectKind Kind)> found=[];
    private readonly NativeAnalysisResult? analysis;
    private readonly NativeTypeSource? types;
    private readonly HashSet<string> excluded;
    internal OracleExportObjects(Type database,DatabaseCatalog catalog,IReadOnlyDictionary<string,string> owners,HashSet<string> excluded,(string Schema,string Name)[] wanted,CancellationToken token){
        (this.owners,this.excluded,this.wanted)=(owners,excluded,wanted);
        this.found.AddRange(PublishedSqlObjects.ReadObjects(database,catalog,[],[],token,excluded,this.errors,SqlVendor.Oracle).Select(static item=>(item.Definition.Schema,item.Definition.Name,item.Kind)));
        this.analysis=PublishedSqlObjects.ReadAnalysis(database,token);
        if(this.analysis is not null){this.types=new(catalog,this.analysis.Database);}
    }
    private IEnumerable<(string Schema,string Name,CompatibilityObjectKind Kind,Func<OracleWriter,IReadOnlyList<string>> Write)> Sources(){
        if(this.analysis is null){yield break;}
        foreach(var function in this.analysis.Database.ScalarFunctions){yield return (function.Schema,function.Name,CompatibilityObjectKind.ScalarFunction,writer=>writer.Scalar(function));}
        foreach(var query in this.analysis.Database.Queries){
            yield return (query.Schema,query.Name,query.IsView?CompatibilityObjectKind.View:query.IsInlineTableFunction?CompatibilityObjectKind.TableFunction:CompatibilityObjectKind.StoredProcedure,
                writer=>writer.Object(query,this.analysis.Database.Queries));
        }
    }
    /// <summary>全部の定義を書く。</summary>
    /// <param name="filled">空の文字列を持たない列。</param>
    internal IReadOnlyList<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)> Write(IReadOnlySet<(string Schema,string Table,string Column)> filled,out List<ExportFailure> failures){
        var result=new List<(ExportSourceDefinition,CompatibilityObjectKind)>();
        failures=[];
        var remaining=this.errors.ToHashSet(StringComparer.Ordinal);
        foreach(var source in this.Sources()){
            var name=source.Schema+"."+source.Name;
            if(this.excluded.Contains(name)){continue;}
            if(!this.found.Contains((source.Schema,source.Name,source.Kind))){
                // 共通の検査で、書き手だけが断った物は、もう1度書いてみる。
                if(Refusal(source.Write,new(this.types!)) is not{} refusal||!remaining.Remove(name+" — "+refusal)){continue;}
            }
            try{
                var statements=source.Write(new(this.types!,filled,this.owners));
                result.Add((new(source.Schema,source.Name,statements[0]){Following=[..statements.Skip(1)]},source.Kind));
            }catch(NotSupportedException error){failures.Add(new(name,error.Message));}
        }
        foreach(var message in remaining){
            var separator=message.IndexOf(" — ",StringComparison.Ordinal);
            failures.Add(separator>0?new(message[..separator],message[(separator+3)..]):new(null,message));
        }
        var known=result.Select(static item=>item.Item1.Schema+"."+item.Item1.Name).Concat(failures.Select(static failure=>failure.Object)).ToHashSet(StringComparer.Ordinal);
        failures.AddRange(this.wanted.Select(static item=>item.Schema+"."+item.Name).Where(name=>!known.Contains(name)).Select(static name=>new ExportFailure(name,"変換できる公開 C# の定義がありません。")));
        return result;
    }
    /// <summary>空の文字列を持たないと決めると、書けるようになる定義が読む表の列。</summary>
    internal HashSet<(string Schema,string Table,string Column)> Needed(IReadOnlySet<(string Schema,string Table,string Column)> candidates){
        var tables=new HashSet<(string,string)>();
        foreach(var source in this.Sources().Where(source=>!this.excluded.Contains(source.Schema+"."+source.Name))){
            if(Refusal(source.Write,new(this.types!)) is null||Refusal(source.Write,new(this.types!,candidates)) is not null){continue;}
            foreach(var statement in source.Write(new(this.types!,candidates))){tables.UnionWith(PostgreSql.PostgreSqlObjectOrder.References(statement));}
        }
        return [..candidates.Where(item=>tables.Contains((item.Schema,item.Table)))];
    }
    private static string? Refusal(Func<OracleWriter,IReadOnlyList<string>> write,OracleWriter writer){
        try{
            write(writer);
            return null;
        }catch(NotSupportedException error){return error.Message;}
    }
}
