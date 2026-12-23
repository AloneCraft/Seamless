using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Seamless.Linq.Analyzers;

/// <summary>
/// <c>BaseMigration&lt;今の行,新しい行&gt;</c> のクラスで、今ある行に入れる値を決めていない列を知らせる。
/// 列の比べ方は、公開のときの判定(TypedMigration.Derive)と同じく、名前と NULL 可を除いた型で行う。
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MigrationAnalyzer:DiagnosticAnalyzer{
    public const string Id="SDB018";
    private static readonly DiagnosticDescriptor MissingValue=new(Id,"今ある行に入れる値が決まっていません",
        "列 {0} は、今の行から自動では移せません。Migration の out 引数に加えて、値を代入してください",
        "Seamless.Database.Migration",DiagnosticSeverity.Warning,true);
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics=>ImmutableArray.Create(MissingValue);
    public override void Initialize(AnalysisContext context){
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(static symbol=>{
            var type=(INamedTypeSymbol)symbol.Symbol;
            var missing=Missing(type);
            if(missing.Length==0){return;}
            symbol.ReportDiagnostic(Diagnostic.Create(MissingValue,type.Locations[0],string.Join("、",missing.Select(static column=>column.Name))));
        },SymbolKind.NamedType);
    }
    /// <summary>まだ out 引数がない列。Migration の書き方が決まりと違うときは、公開時の検査に任せて何も返さない。</summary>
    internal static ImmutableArray<IPropertySymbol> Missing(INamedTypeSymbol type){
        if(type.BaseType is not{Name:"BaseMigration",TypeArguments.Length:2} parent||parent.ContainingNamespace.ToDisplayString()!="Seamless.Database"){return ImmutableArray<IPropertySymbol>.Empty;}
        var methods=type.GetMembers("Migration").OfType<IMethodSymbol>().ToArray();
        if(methods.Length>1||parent.TypeArguments.Any(static row=>row.TypeKind==TypeKind.Error)){return ImmutableArray<IPropertySymbol>.Empty;}
        var outputs=new HashSet<string>(methods.SelectMany(static method=>method.Parameters).Where(static parameter=>parameter.RefKind==RefKind.Out).Select(static parameter=>parameter.Name),StringComparer.Ordinal);
        var previous=Columns(parent.TypeArguments[0]).ToDictionary(static column=>column.Name,StringComparer.Ordinal);
        return Columns(parent.TypeArguments[1]).Where(column=>!outputs.Contains(column.Name)&&
            !(previous.TryGetValue(column.Name,out var old)&&TypeName(old.Type)==TypeName(column.Type))).ToImmutableArray();
    }
    // 生成した行の Key は、キーの列をまとめたもので、列ではない。
    private static IEnumerable<IPropertySymbol> Columns(ITypeSymbol row){
        var keyed=row.AllInterfaces.Any(static item=>item.Name=="IRecord"&&item.ContainingNamespace.ToDisplayString()=="Seamless.Collections");
        return row.GetMembers().OfType<IPropertySymbol>().Where(property=>property.DeclaredAccessibility==Accessibility.Public&&
            !property.IsStatic&&!property.IsIndexer&&!(keyed&&property.Name=="Key"));
    }
    private static string TypeName(ITypeSymbol type){
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){type=nullable.TypeArguments[0];}
        return type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }
}

/// <summary>足りない out 引数を Migration に加える。値の代入は利用者が書く。</summary>
[ExportCodeFixProvider(LanguageNames.CSharp,Name=nameof(MigrationCodeFixProvider)),Shared]
public sealed class MigrationCodeFixProvider:CodeFixProvider{
    public const string Title="足りない列を Migration の引数に加える";
    public override ImmutableArray<string> FixableDiagnosticIds=>ImmutableArray.Create(MigrationAnalyzer.Id);
    public override FixAllProvider GetFixAllProvider()=>WellKnownFixAllProviders.BatchFixer;
    public override async Task RegisterCodeFixesAsync(CodeFixContext context){
        var root=await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if(root?.FindNode(context.Span).FirstAncestorOrSelf<ClassDeclarationSyntax>() is not{} declaration){return;}
        context.RegisterCodeFix(CodeAction.Create(Title,cancellation=>AddOutputsAsync(context.Document,root,declaration,cancellation),Title),context.Diagnostics);
    }
    private static async Task<Document> AddOutputsAsync(Document document,SyntaxNode root,ClassDeclarationSyntax declaration,CancellationToken cancellation){
        var model=await document.GetSemanticModelAsync(cancellation).ConfigureAwait(false);
        if(model?.GetDeclaredSymbol(declaration,cancellation) is not{} type){return document;}
        var added=MigrationAnalyzer.Missing(type).Select(column=>SyntaxFactory.Parameter(SyntaxFactory.Identifier(Name(column.Name)))
            .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.OutKeyword).WithTrailingTrivia(SyntaxFactory.Space)))
            .WithType(SyntaxFactory.ParseTypeName(column.Type.ToMinimalDisplayString(model,declaration.OpenBraceToken.SpanStart)).WithTrailingTrivia(SyntaxFactory.Space))).ToArray();
        var line=root.ToFullString().Contains("\r\n")?"\r\n":"\n";
        SyntaxNode updated;
        if(declaration.Members.OfType<MethodDeclarationSyntax>().SingleOrDefault(static method=>method.Identifier.ValueText=="Migration") is{} existing){
            updated=root.ReplaceNode(existing.ParameterList,existing.ParameterList.AddParameters(added));
        }else{
            // 基底クラスに書かれた今の行の型(previous 別名つき)を、そのまま引数に使う。
            var source=declaration.BaseList!.Types.Select(static item=>item.Type).SelectMany(static item=>item.DescendantNodesAndSelf().OfType<GenericNameSyntax>())
                .First(static name=>name.Identifier.ValueText=="BaseMigration").TypeArgumentList.Arguments[0].WithoutTrivia();
            var indent=new string(declaration.GetLeadingTrivia().ToString().Reverse().TakeWhile(static character=>character==' ').ToArray())+"    ";
            var method=(MethodDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(indent+"public static void Migration(in "+source+" from){"+line+
                indent+"    // 今ある行に入れる値を代入してください。from は今の行です。"+line+indent+"}"+line)!;
            method=method.WithParameterList(method.ParameterList.AddParameters(added));
            var target=declaration;
            if(target.OpenBraceToken.TrailingTrivia.All(static trivia=>!trivia.IsKind(SyntaxKind.EndOfLineTrivia))){
                target=target.WithOpenBraceToken(target.OpenBraceToken.WithTrailingTrivia(SyntaxFactory.EndOfLine(line)));
            }
            updated=root.ReplaceNode(declaration,target.WithMembers(target.Members.Insert(0,method)));
        }
        return document.WithSyntaxRoot(updated);
    }
    private static string Name(string column)=>SyntaxFacts.GetKeywordKind(column)==SyntaxKind.None?column:"@"+column;
}
