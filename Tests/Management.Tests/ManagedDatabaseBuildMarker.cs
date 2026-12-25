using System.Data.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Seamless.Database.Gateway.Hosting;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;

namespace Management.Tests;

// プロジェクトの設定の印(SeamlessManagedDatabase=true)で、SDK のビルドでも Manager と同じになること(段階7)。
//  - 使用制限は DB 生成器の解析器が出す(印のあるプロジェクトだけ)。
//  - DB 生成器が回収できる型の印(DatabaseGenerator.Collectible)を足し、MemoryPack の共通の登録先へ登録しない型を作る。
// 設計：Document/refactoring-designs/20261115-Managerの設計と実装の照合.md の段階7・決定 A。
public sealed class ManagedDatabaseBuildMarker{
    private sealed class Global(bool managed):AnalyzerConfigOptions{
        public override bool TryGetValue(string key,out string value){
            if(managed&&key=="build_property.SeamlessManagedDatabase"){value="true";return true;}
            value=null!;return false;
        }
    }
    private sealed class Options(bool managed):AnalyzerConfigOptionsProvider{
        public override AnalyzerConfigOptions GlobalOptions{get;}=new Global(managed);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)=>new Global(false);
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)=>new Global(false);
    }
    private static readonly CSharpParseOptions Parse=new(LanguageVersion.CSharp14);
    private static CSharpCompilation Compile(string source)=>CSharpCompilation.Create("Managed"+Guid.NewGuid().ToString("N"),
        [CSharpSyntaxTree.ParseText(source,Parse,"user.cs")],Seamless.Management.SourceEditor.PlatformReferences(),new(OutputKind.DynamicallyLinkedLibrary));

    [Theory,InlineData(true),InlineData(false)]
    public async Task CodePolicyAppliesOnlyToManagedDatabaseProjects(bool managed){
        var compilation=Compile("namespace UserCode{public static class Q{public static string Read()=>System.IO.File.ReadAllText(\"x\");}}");
        var analyzers=compilation.WithAnalyzers([new Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer()],new AnalyzerOptions([],new Options(managed)));
        var diagnostics=await analyzers.GetAnalyzerDiagnosticsAsync();
        Assert.Equal(managed,diagnostics.Any(item=>item.Id==Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer.DiagnosticId&&item.Severity==DiagnosticSeverity.Error));
    }

    // 管理サーバーが使う接続の部品は、利用者のコードからは使えない。
    [Theory]
    [InlineData("new Npgsql.NpgsqlConnection(\"Host=x\").Open();")]
    [InlineData("new MySqlConnector.MySqlConnection(\"Server=x\").Open();")]
    [InlineData("new Microsoft.Data.SqlClient.SqlConnection(\"Server=x\").Open();")]
    [InlineData("var source=Npgsql.NpgsqlDataSource.Create(\"Host=x\");source.OpenConnection();")]
    [InlineData("new Seamless.Database.SqlServer.SqlServerCatalogReader(\"Server=x\").ToString();")]
    public void OutsideConnectionsAreRefused(string statement){
        var compilation=Compile("namespace UserCode{public static class Q{public static void Read(){"+statement+"}}}")
            .AddReferences(new[]{typeof(Npgsql.NpgsqlConnection),typeof(MySqlConnector.MySqlConnection),typeof(Microsoft.Data.SqlClient.SqlConnection),typeof(DbConnection)}
                .Select(static type=>MetadataReference.CreateFromFile(type.Assembly.Location)));
        Assert.DoesNotContain(compilation.GetDiagnostics(),static item=>item.Severity==DiagnosticSeverity.Error);
        Assert.NotEmpty(Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer.Check(compilation.GetSemanticModel(compilation.SyntaxTrees[0]),CancellationToken.None));
    }

    // 取り込んだ C# が呼ぶ部品は、断らない。
    [Theory,InlineData("PostgreSql.PostgreSqlFunctions"),InlineData("PostgreSql.PlpgsqlFunctions"),InlineData("SqlServer.Functions.StringFunctions")]
    public void FunctionsOfImportedDatabasesAreAllowed(string type){
        var compilation=Compile("using static Seamless.Database."+type+";namespace UserCode{public static class Q{public static string Read()=>nameof(Seamless.Database."+type+");}}")
            .AddReferences(MetadataReference.CreateFromFile(typeof(Seamless.Database.DatabaseContainer).Assembly.Location));
        Assert.DoesNotContain(compilation.GetDiagnostics(),static item=>item.Severity==DiagnosticSeverity.Error);
        Assert.Empty(Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer.Check(compilation.GetSemanticModel(compilation.SyntaxTrees[0]),CancellationToken.None));
    }

    [Fact]
    public async Task InlineArrayDeclarationPassesManagedCodePolicy(){
        var compilation=Compile("[System.Runtime.CompilerServices.InlineArray(7)] public struct TextBuffer{private char first;}");
        Assert.DoesNotContain(compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        var analyzer=new Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer();
        var diagnostics=await compilation.WithAnalyzers([analyzer],new AnalyzerOptions([],new Options(true))).GetAnalyzerDiagnosticsAsync();
        Assert.DoesNotContain(diagnostics,item=>item.Severity==DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task ImportedGetDateDefaultPassesManagedCodePolicy(){
        var id=new ColumnCatalog(0,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var date=new ColumnCatalog(1,"ModifiedDate",SqlServerTypeMapper.Map("datetime",false,8,23,3),false,"(getdate())");
        var catalog=new DatabaseCatalog("ImportedClock",[new("dbo",[new("Items",[id,date],new("PK_Items",[new("Id",false)]))])],"SQL_Latin1_General_CP1_CI_AS");
        var generated=CSharpDatabaseGenerator.Generate(catalog,new ViewImportOptions(new SqlServerViewTranslator()));
        var rule=Assert.Single(generated.Files,file=>file.RelativePath=="TableRules/dbo/Items.cs");
        Assert.Contains("global::System.DateTime ModifiedDate",rule.Content,StringComparison.Ordinal);
        Assert.Contains("ModifiedDate=>global::System.DateTime.Now;",rule.Content,StringComparison.Ordinal);
        var compilation=Compile(rule.Content);
        Assert.DoesNotContain(compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        var analyzer=new Seamless.Database.Generator.ManagedDatabaseCodePolicyAnalyzer();
        var diagnostics=await compilation.WithAnalyzers([analyzer],new AnalyzerOptions([],new Options(true))).GetAnalyzerDiagnosticsAsync();
        Assert.DoesNotContain(diagnostics,item=>item.Severity==DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task ImportedClockSharesTimestampAcrossStatementEvaluations(){
        using var session=new SessionContext(1,"clock");
        using var context=DatabaseRegistry.EnterSqlSession(session);
        using var statement=session.BeginStatement();
        var clock=SqlSession.ForCurrentStatement();
        Assert.Equal(session.StatementTimestamp,clock.StatementTime);
        var expected=new global::System.Data.SqlTypes.SqlDateTime(clock.StatementTime).Value;
        await Task.Yield();
        using var nested=session.BeginStatement();
        Assert.Equal(clock.StatementTime,SqlSession.ForCurrentStatement().StatementTime);
        Assert.Equal(expected,DateAndTimeFunctions.GetDate(SqlSession.ForCurrentStatement()));
        Assert.Equal(clock.StatementUtcTime,DateAndTimeFunctions.SysUtcDateTime(SqlSession.ForCurrentStatement()));
        // ビューと関数は、既定の設定から時刻を読む。
        Assert.Equal(expected,DateAndTimeFunctions.GetDate(SqlSession.Default));
        Assert.Equal(clock.StatementUtcTime,DateAndTimeFunctions.SysUtcDateTime(SqlSession.Default));
    }

    [Theory,InlineData(true),InlineData(false)]
    public void ManagedMarkerMakesTheGeneratorBuildCollectibleRoots(bool managed){
        var compilation=Compile("using Seamless.Database;namespace UserCode{internal static partial class DatabaseGenerator;public sealed partial class Db(DatabaseContainerOptions options):DatabaseContainer(options);namespace Tables{public partial struct Item{[Key] public partial int Id{get;}public partial string Name{get;}}}}");
        GeneratorDriver driver=CSharpGeneratorDriver.Create([new Seamless.Database.Generator.DatabaseSchemaGenerator().AsSourceGenerator()],parseOptions:Parse,optionsProvider:new Options(managed));
        driver=driver.RunGeneratorsAndUpdateCompilation(compilation,out var output,out _);
        var collectible=output.GetTypeByMetadataName("UserCode.DatabaseGenerator")?.GetMembers("Collectible").OfType<IFieldSymbol>().SingleOrDefault();
        Assert.Equal(managed,collectible?.ConstantValue is true);
        // 回収できる型は MemoryPack の共通の登録先(解除できない)へ型を登録しない。
        var generated=string.Concat(driver.GetRunResult().GeneratedTrees.Select(tree=>tree.ToString()));
        Assert.Equal(!managed,generated.Contains("MemoryPackable",StringComparison.Ordinal));
    }
}
