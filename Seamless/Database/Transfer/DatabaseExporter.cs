using Seamless.Database.Rdbms;

namespace Seamless.Database.Transfer;

/// <summary>書き出しの指定。SQL ファイルへ書くときは ConnectionString を空にする。</summary>
internal sealed record DatabaseExportOptions(string ConnectionString,string DatabaseName){
    internal bool SchemaOnly{get;init;}
    /// <summary>書き出さない表(「スキーマ.表」)。</summary>
    internal IReadOnlyCollection<string> ExcludedTables{get;init;}=[];
    /// <summary>書き出さないビュー・関数・手続き(「スキーマ.名前」)。</summary>
    internal IReadOnlyCollection<string> ExcludedViews{get;init;}=[];
    /// <summary>新しい DB のファイルを置く、書き出し先の機械のフォルダー。SQL Server だけが使う。</summary>
    internal string? DataDirectory{get;init;}
}

/// <summary>書き出しの下見の結果。</summary>
/// <param name="Issues">外した物に関わって、作れなくなった物。</param>
/// <param name="Differences">書き出せるが、書き出し先では動きが変わる所。</param>
/// <param name="ScriptProblem">SQL ファイル1つには書き出せない理由。</param>
internal record DatabaseExportPlan(IReadOnlyList<ExportTable> Tables,IReadOnlyList<CompatibilityIssue> Issues,IReadOnlyList<CompatibilityIssue> Differences,string? ScriptProblem){
    /// <summary>表のほかに書き出すビュー・関数・手続き。</summary>
    internal IReadOnlyList<ExportedObject> Objects{get;init;}=[];
}
internal sealed record ExportedObject(string Kind,string Name){
    internal static IReadOnlyList<ExportedObject> From(IEnumerable<(ExportSourceDefinition Definition,CompatibilityObjectKind Kind)> objects)=>
        [..objects.Select(static item=>new ExportedObject(item.Kind.ToString(),item.Definition.Schema+"."+item.Definition.Name)).OrderBy(static item=>item.Name,StringComparer.Ordinal)];
}

/// <summary>書き出せない物と理由。Object は「スキーマ.名前」で、分からなければ null。</summary>
internal sealed record ExportFailure(string? Object,string Reason);

/// <summary>公開した DB を、ほかの製品の DB か SQL ファイルへ書き出す。</summary>
internal abstract class DatabaseExporter{
    internal abstract void ValidateName(string database);
    /// <summary>
    /// 書き出しの下見。書けない物は1件ずつ failures に入れて続ける。
    /// 値を見ないと書けるか決まらない製品は、<see cref="DatabaseExportOptions.SchemaOnly"/> でないときに、ここで行も調べる。
    /// </summary>
    internal abstract DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token);
    /// <summary>新しい DB を作って書き出し、表ごとの行数を返す。</summary>
    internal abstract Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token);
    internal abstract Task WriteScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token);
}
