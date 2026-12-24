using Microsoft.Data.SqlClient;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>
/// 実物の SQL Server の手続きを取り込み、変換できた件数と対象外の理由を一覧にする。
/// 変換できた件数が基準を下回ったら失敗する。元の DB は読むだけ。
/// 文を1つずつ訳した手続きは、C# だけから T-SQL へ戻し、それをもう一度取り込めることも確かめる。
/// </summary>
public sealed class ProcedureTranslationInventory(ITestOutputHelper output){
    [SqlServerTheory,Trait("Category","LiveSqlServer")]
    [InlineData("AdventureWorks2016",9)]
    [InlineData("AdventureWorks2016_EXT",17)]
    [InlineData("Northwind",7)]
    [InlineData("pubs",4)]
    [InlineData("TPC_C",5)]
    [InlineData("WideWorldImporters",11)]
    [InlineData("WideWorldImportersDW",4)]
    public async Task ProceduresKeepTheirTranslationCoverage(string name,int minimum){
        var settings=new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SEAMLESS_SQLSERVER_TEST_CONNECTION")){
            InitialCatalog=name,ApplicationIntent=ApplicationIntent.ReadOnly,Pooling=false
        };
        var original=await new SqlServerCatalogReader(settings.ConnectionString).ReadForTransferAsync();
        var generated=CSharpDatabaseGenerator.GenerateManagedImport(original,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var omitted=generated.Compatibility.Where(static issue=>issue.Code=="ROUTINE_SQL_SERVER_RESTORE")
            .ToDictionary(static issue=>(issue.Schema,issue.Name),static issue=>issue.Difference);
        var bindings=generated.Routines.Where(static routine=>routine.Kind==RoutineKind.StoredProcedure)
            .ToDictionary(static routine=>(routine.SourceSchemaName,routine.SourceName));
        var procedures=original.Schemas.SelectMany(static schema=>schema.Routines)
            .Where(static routine=>routine.Kind==RoutineKind.StoredProcedure).OrderBy(static routine=>routine.SchemaName+"."+routine.Name,StringComparer.Ordinal).ToArray();
        var translated=0;
        foreach(var procedure in procedures){
            var key=(procedure.SchemaName,procedure.Name);
            string state;
            if(omitted.TryGetValue(key,out var reason)){state="対象外|"+reason;}
            else if(!bindings.TryGetValue(key,out var binding)){state="行方不明|";}
            else if(binding.IsStub){state="中身なし|"+binding.CompilationDiagnostic;}
            else{state="変換済み|"+(binding.OwnerRestore?"所有者の権限のため実行は不可":"");translated++;}
            output.WriteLine($"{name}|{procedure.SchemaName}.{procedure.Name}|{state.ReplaceLineEndings(" ")}");
        }
        foreach(var group in generated.Compatibility.Where(static issue=>issue.Code.StartsWith("PROCEDURE_",StringComparison.Ordinal)).GroupBy(static issue=>issue.Difference)){
            output.WriteLine($"{name}|知らせ {group.Count()} 件|{group.Key}|{string.Join("、",group.Select(static issue=>issue.Schema+"."+issue.Name))}");
        }
        output.WriteLine($"{name}|合計 {procedures.Length}|変換済み {translated}|対象外 {omitted.Count}");
        // C# だけから戻すので、元の SQL の指紋や型の記録(RoutineRules)は付けない。
        foreach(var routine in bindings.Values.Where(static routine=>!routine.IsStub&&routine.CSharpSource.Contains("global::Seamless.Database.IProcedureExecution ",StringComparison.Ordinal))){
            Assert.DoesNotContain("CREATE PROC",routine.CSharpSource,StringComparison.OrdinalIgnoreCase);
            Assert.All(generated.Files,file=>Assert.DoesNotContain($"new(\"{routine.SourceSchemaName}\",\"{routine.SourceName}\",[",file.Content,StringComparison.Ordinal));
        }
        Assert.Empty(ProcedureReturnTrip.Problems(original,generated,output.WriteLine));
        Assert.True(translated>=minimum,$"{name}: 変換済み {translated} 件（基準 {minimum} 件）");
    }
}
