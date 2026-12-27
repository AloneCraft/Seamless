using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;

namespace Seamless.Database.SqlServer;

/// <summary>SQL Server への書き出しの計画。</summary>
internal sealed record SqlServerExportPlan(IReadOnlyList<ExportTable> Tables,IReadOnlyList<CompatibilityIssue> Issues,IReadOnlyList<CompatibilityIssue> Differences,
    string? ScriptProblem,bool NeedsFullText):DatabaseExportPlan(Tables,Issues,Differences,ScriptProblem);

/// <summary>SQL Server への書き出し。</summary>
internal sealed class SqlServerExporter:DatabaseExporter{
    private static SqlServerExportOptions Options(DatabaseExportOptions options)=>new(options.ConnectionString,options.DatabaseName){
        SchemaOnly=options.SchemaOnly,ExcludedTables=options.ExcludedTables,ExcludedViews=options.ExcludedViews,DataDirectory=options.DataDirectory,RequireFullText=true
    };
    internal override void ValidateName(string database)=>SqlServerDatabaseExporter.ValidateDestinationName(database);
    internal override DatabaseExportPlan Prepare(SeamlessCatalog catalog,DatabaseExportOptions options,DatabaseContainer database,ICollection<ExportFailure> failures,CancellationToken token){
        var errors=new List<string>();
        var plan=SqlServerDatabaseExporter.Prepare(catalog,Options(options),database.GetType(),token,errors);
        if(errors.Count==0){_=SqlServerDatabaseExporter.OrderExportObjects(plan,token);}
        foreach(var message in errors){
            var separator=message.IndexOf(" — ",StringComparison.Ordinal);
            failures.Add(separator>0?new(message[..separator],message[(separator+3)..]):new(null,message));
        }
        // 行を全部読むのは、形の問題が無くなってからにする。
        if(!options.SchemaOnly&&failures.Count==0){
            using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
            using(var read=ExportRowReader.BeginRead(database,token)){
                foreach(var table in plan.Tables){
                    var definition=plan.Target.Schemas.Single(schema=>schema.Name==table.Schema).Tables.Single(item=>item.Name==table.Name);
                    foreach(var reason in SqlServerKeys.Problems(read,table,definition,token)){failures.Add(new(table.Schema+"."+table.Name,reason));}
                }
            }
        }
        // SQL Server で動く文そのものを読んで調べる。動きを合わせるための SET XACT_ABORT ON は足さず、知らせるだけにする。
        var differences=plan.Differences.Concat(plan.Objects.Where(item=>item.Kind==CompatibilityObjectKind.StoredProcedure&&ProcedureTranslator.Differences(item.Definition.Definition).StopsOnError)
            .OrderBy(item=>item.Definition.Schema+"."+item.Definition.Name,StringComparer.Ordinal)
            .Select(item=>new CompatibilityIssue(item.Kind,item.Definition.Schema,item.Definition.Name,null,"PROCEDURE_CONTINUES_AFTER_ERROR",
                "C# ではエラーの所で止まりますが、SQL Server では次の文へ進みます。",[])))
            .Concat(options.SchemaOnly?[]:plan.Target.Schemas.SelectMany(static schema=>schema.Tables.Where(static table=>table.MemoryOptimized is not null)
                .SelectMany(table=>table.Columns.Where(static column=>column.IsIdentity&&column.InitialIdentityValue is not null)
                    .Select(column=>new CompatibilityIssue(CompatibilityObjectKind.Column,schema.Name,table.Name,column.Name,"IDENTITY_POSITION_FROM_ROWS",
                        "メモリー最適化の表では、番号を進められません。次の番号は、書き出した行のいちばん先の番号の次になります。",[]))))).ToArray();
        var problem=plan.Target.ImportedSqlColumnEncryption is not null||plan.Target.ImportedSqlMemoryOptions is not null
            ?"暗号化列またはメモリ最適化ファイルグループを含むDBは単一ファイルに出力できません。":null;
        return new SqlServerExportPlan(plan.Tables,plan.Issues,differences,problem,plan.Script.FullTextStatements.Count>0){Objects=ExportedObject.From(plan.Objects)};
    }
    internal override async Task<IReadOnlyDictionary<string,long>> ExportAsync(DatabaseContainer database,SeamlessCatalog catalog,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token)=>
        (await SqlServerDatabaseExporter.ExportAsync(database,catalog,Options(options),progress,token,finalizing).ConfigureAwait(false)).Rows;
    internal override Task WriteScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,DatabaseExportOptions options,
        IProgress<GeneratedTableLoadProgress>? progress,Action? finalizing,CancellationToken token)=>
        SqlServerDatabaseExporter.WriteRestoreScriptAsync(database,catalog,destination,Options(options),token,progress,finalizing);
}
