using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.Oracle;

/// <summary>公開した DB のビュー、関数、手続きを、Oracle の文にする。</summary>
/// <param name="owners">スキーマの名前から、作る利用者の名前を引く表。</param>
/// <param name="excluded">書き出さない物の名前。</param>
/// <param name="views">書き出すビュー。</param>
/// <param name="routines">書き出す関数と手続き。</param>
internal sealed class OracleExportObjects(Type database,DatabaseCatalog catalog,IReadOnlyDictionary<string,string> owners,IReadOnlySet<string> excluded,
    (string Schema,string Name)[] views,(string Schema,string Name)[] routines,CancellationToken token){
    // トリガーは別に書く。書き出さない手続きを呼ぶトリガーで、ほかの定義まで止めない。
    private readonly DatabaseCatalog objects=catalog with{Schemas=[..catalog.Schemas.Select(static schema=>schema with{Tables=[..schema.Tables.Select(static table=>table with{Triggers=[]})]})]};
    private readonly HashSet<(string Schema,string Table)> triggered=[..from schema in catalog.Schemas from table in schema.Tables where table.Triggers.Any(static trigger=>!trigger.IsDisabled) select (schema.Name,table.Name)];
    private readonly IReadOnlyList<(string Schema,string Table,string Name)> uniqueIndexes=OracleNames.UniqueIndexes(catalog);
    /// <summary>最後に書いたときに読んだ、列と関数の型。</summary>
    internal NativeTypeSource? Source{get;private set;}
    /// <summary>全部の定義を書く。</summary>
    /// <param name="filled">空の文字列を持たない列。</param>
    internal IReadOnlyList<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)> Write(IReadOnlySet<(string Schema,string Table,string Column)> filled,out List<ExportFailure> failures){
        var errors=new List<string>();
        var result=PublishedSqlObjects.ReadObjects(database,this.objects,views,routines,token,excluded,errors,SqlVendor.Oracle,types=>new OracleWriter(this.Source=types,filled,owners){Triggered=this.triggered,UniqueIndexes=this.uniqueIndexes,Excluded=excluded});
        failures=[..errors.Select(static message=>message.IndexOf(" — ",StringComparison.Ordinal) is>0 and var separator?new ExportFailure(message[..separator],message[(separator+3)..]):new(null,message))];
        return result;
    }
    /// <summary>空の文字列を持たないと決めると、書けるようになる定義が読む表の列。</summary>
    internal HashSet<(string Schema,string Table,string Column)> Needed(IReadOnlySet<(string Schema,string Table,string Column)> candidates){
        var written=this.Write(new HashSet<(string,string,string)>(),out _).Select(static item=>(item.Definition.Schema,item.Definition.Name)).ToHashSet();
        // 書いた文の中の名前は、利用者の名前になっている。
        var tables=this.Write(candidates,out _).Where(item=>!written.Contains((item.Definition.Schema,item.Definition.Name)))
            .SelectMany(static item=>item.Definition.Following.Prepend(item.Definition.Definition)).SelectMany(SqlObjectOrder.References).ToHashSet();
        return [..candidates.Where(item=>tables.Contains((owners[item.Schema],item.Table)))];
    }
}
