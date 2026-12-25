using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Seamless.Linq.Analyzers;

namespace Seamless.Database.Query.Tests;

/// <summary>移行コードで値の指定が足りない列の知らせと、引数を加える自動修正を確かめる。</summary>
// 別の DLL の拡張メソッド(WithAnalyzers)を呼ぶメソッドは、高速化の生成器が取り込めず実行時の例外にする(FLINQ002)ので、この試験は対象から外す。
[global::Seamless.FLinq.LinqIntercept(false)]
public sealed class MigrationAnalyzerTests{
    private const string Rows="""
        namespace Shop.Old{public readonly struct Orders{public int Id{get;}public int Amount{get;}public string Note{get;}}}
        namespace Shop.New{public readonly struct Orders{public int Id{get;}public int? Amount{get;}public long Points{get;}public System.DateTime Added{get;}public string Note{get;}}}
        """;

    [Fact]
    public async Task EmptyClassReceivesTheWholeMethod(){
        var (messages,code)=await Run("public abstract class OrdersMigration:Seamless.Database.BaseMigration<Shop.Old.Orders,Shop.New.Orders>{}");
        Assert.Contains("Points、Added",Assert.Single(messages),StringComparison.Ordinal);
        Assert.Contains("publicstaticvoidMigration(inShop.Old.Ordersfrom,outlongPoints,outDateTimeAdded){",code,StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingMethodKeepsItsBody(){
        var (_,code)=await Run("""
            public abstract class OrdersMigration:Seamless.Database.BaseMigration<Shop.Old.Orders,Shop.New.Orders>{
                public static void Migration(in Shop.Old.Orders from,out long Points){Points=from.Amount*2;}
            }
            """);
        Assert.Contains("Migration(inShop.Old.Ordersfrom,outlongPoints,outDateTimeAdded){Points=from.Amount*2;}",code,StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public abstract class M:Seamless.Database.BaseMigration<Shop.Old.Orders,Shop.New.Orders>{public static void Migration(in Shop.Old.Orders from,out long Points,out System.DateTime Added){Points=1;Added=default;}}")]
    [InlineData("public abstract class M:Seamless.Database.BaseMigration<Shop.Old.Orders,Shop.Old.Orders>{}")]
    [InlineData("public class BaseMigration<A,B>{} public class M:BaseMigration<Shop.Old.Orders,Shop.New.Orders>{}")]
    public async Task CompleteOrUnrelatedClassIsQuiet(string source)=>Assert.Empty((await Run(source)).Messages);

    // 空白の入れ方は IDE の整形設定で変わるので、空白を除いた本文を返す。
    private static async Task<(string[] Messages,string Code)> Run(string source){
        using var workspace=new AdhocWorkspace();
        var project=workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(),VersionStamp.Create(),"M","M",LanguageNames.CSharp,
            compilationOptions:new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            metadataReferences:((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(static path=>MetadataReference.CreateFromFile(path))));
        project=project.AddDocument("Rows.cs",Rows).Project;
        var document=project.AddDocument("M.cs","using System;\n"+source.ReplaceLineEndings("\n"));
        var compilation=(await document.Project.GetCompilationAsync())!;
        Assert.DoesNotContain(compilation.GetDiagnostics(),static item=>item.Severity==DiagnosticSeverity.Error);
        var found=await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new MigrationAnalyzer())).GetAnalyzerDiagnosticsAsync();
        if(found.IsEmpty){return ([],"");}
        CodeAction? action=null;
        await new MigrationCodeFixProvider().RegisterCodeFixesAsync(new CodeFixContext(document,Assert.Single(found),(item,_)=>action=item,default));
        var changed=Assert.IsType<ApplyChangesOperation>(Assert.Single(await action!.GetOperationsAsync(default))).ChangedSolution.GetDocument(document.Id)!;
        var after=(await changed.Project.GetCompilationAsync())!;
        // 足した out 引数に値がない(CS0177)ことだけが残る。ほかの誤りは作らない。
        Assert.All(after.GetDiagnostics().Where(static item=>item.Severity==DiagnosticSeverity.Error),static item=>Assert.Equal("CS0177",item.Id));
        Assert.Empty(await after.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new MigrationAnalyzer())).GetAnalyzerDiagnosticsAsync());
        return (found.Select(static item=>item.GetMessage()).ToArray(),string.Concat((await changed.GetTextAsync()).ToString().Where(static character=>!char.IsWhiteSpace(character))));
    }
}
