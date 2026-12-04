using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Database.Verification.Tests.校正試験;

public sealed class StandaloneCalibrationSource{
    [Fact]
    public void GeneratedOperatorsCallTheirOwnSelectorWithTheirPlanOperatorId(){
        var 識別子=new ColumnCatalog(1,"Id",new(DatabaseTypeKind.Int32,false,SqlTypeName:"int"),false);
        var 長整数型=new DatabaseType(DatabaseTypeKind.Int64,false,SqlTypeName:"bigint");
        var 照合キーA=識別子 with{Ordinal=2,Name="MatchA",Type=識別子.Type with{IsNullable=true}};
        var 照合キーB=new ColumnCatalog(3,"MatchB",長整数型 with{IsNullable=true},false);
        var キーA=識別子 with{Name="A"};
        var キーB=new ColumnCatalog(2,"B",長整数型,false);
        var ペイロード=識別子 with{Ordinal=3,Name="Payload"};
        const string 結合枝="SELECT r.Payload FROM dbo.LeftRows l INNER JOIN dbo.RightRows r ON l.MatchB=r.B AND r.A=l.MatchA";
        var カタログ=new DatabaseCatalog("SelectorFixture",[new SchemaCatalog("dbo",[
            new TableCatalog("LeftRows",[識別子,照合キーA,照合キーB],new("PK_LeftRows",[new("Id",false)])),
            new TableCatalog("RightRows",[キーA,キーB,ペイロード],new("PK_RightRows",[new("A",false),new("B",false)]))
        ],[
            new ViewCatalog("Matches",[ペイロード with{Ordinal=1}],null,
                $"CREATE VIEW dbo.Matches AS SELECT a.Payload FROM ({結合枝}) a INNER JOIN ({結合枝}) b ON a.Payload=b.Payload"),
            new ViewCatalog("PartialMatch",[ペイロード with{Ordinal=1}],null,
                "CREATE VIEW dbo.PartialMatch AS SELECT r.Payload FROM dbo.LeftRows l JOIN dbo.RightRows r ON r.A=l.MatchA")
        ])],DefaultCollation:"Latin1_General_100_BIN2");
        var 生成結果=CSharpDatabaseGenerator.Generate(カタログ,new ViewImportOptions(new SqlServerViewTranslator()){PreserveDuplicateRows=true});
        var 入力元一覧=生成結果.Files.Select(ファイル=>{
            var 構成=new CSharpParseOptions(LanguageVersion.CSharp14);
            var ルート=CSharpSyntaxTree.ParseText(ファイル.Content,構成).GetRoot();
            var ビュー=ルート.DescendantNodes().OfType<PropertyDeclarationSyntax>().SingleOrDefault(プロパティ=>
                プロパティ.Identifier.ValueText=="Matches"&&プロパティ.Parent is ExtensionBlockDeclarationSyntax);
            if(ビュー?.Parent is not ExtensionBlockDeclarationSyntax 拡張メンバーのブロック){
                return new NativeSourceFile(ファイル.RelativePath,ファイル.Content);
            }
            var 関数=SyntaxFactory.ParseMemberDeclaration(
                $"public {ビュー.Type} MatchFunction(int unused)=>{ビュー.ExpressionBody!.Expression};",options:構成)!;
            return new NativeSourceFile(ファイル.RelativePath,ルート.ReplaceNode(拡張メンバーのブロック,拡張メンバーのブロック.AddMembers(関数)).ToFullString());
        }).ToArray();
        var スナップショット=NativeCompilationSnapshot.Create("selector-fixture",入力元一覧);
        var コンパイル処理=NativeDatabaseCompiler.BuildCompilation(スナップショット,CancellationToken.None,out var 診断一覧);
        Assert.DoesNotContain(診断一覧,診断=>診断.Severity==DiagnosticSeverity.Error);
        using var コンパイル済みの値=new MemoryStream();
        var 結果=コンパイル処理.Emit(コンパイル済みの値);
        Assert.True(結果.Success,string.Join(Environment.NewLine,結果.Diagnostics.Where(診断=>診断.Severity==DiagnosticSeverity.Error)));

        var 呼び出し一覧=コンパイル処理.SyntaxTrees.SelectMany(構文木=>{
            var モデル=コンパイル処理.GetSemanticModel(構文木);
            return 構文木.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(呼び出し=>呼び出し.Expression is MemberAccessExpressionSyntax アクセス&&アクセス.Name.Identifier.ValueText=="SelectStrategy")
                .Select(呼び出し=>Assert.IsAssignableFrom<IInvocationOperation>(モデル.GetOperation(呼び出し)));
        }).ToArray();
        Check("Views.dbo.Matches");
        Check("Functions.dbo.MatchFunction");
        Assert.Null(コンパイル処理.GetTypeByMetadataName(生成結果.TypeNamespace+".Statistics.Views.dbo.PartialMatch"));

        void Check(string 名前){
            var 型=コンパイル処理.GetTypeByMetadataName(生成結果.TypeNamespace+".Statistics."+名前);
            Assert.NotNull(型);
            var 判定型=Assert.IsAssignableFrom<IMethodSymbol>(Assert.Single(型.GetMembers("SelectStrategy")));
            var 本体=Assert.IsType<MethodDeclarationSyntax>(Assert.Single(判定型.DeclaringSyntaxReferences).GetSyntax());
            var 分岐一覧=Assert.IsType<SwitchExpressionSyntax>(本体.ExpressionBody!.Expression).Arms;
            var 期待結果=分岐一覧.Where(分岐=>分岐.Pattern is ConstantPatternSyntax).ToDictionary(
                分岐=>(int)((LiteralExpressionSyntax)((ConstantPatternSyntax)分岐.Pattern).Expression).Token.Value!,
                分岐=>Site(Assert.IsType<InvocationExpressionSyntax>(分岐.Expression)));
            Assert.Equal(2,期待結果.Count);
            var 実際の結果=呼び出し一覧.Where(呼び出し=>SymbolEqualityComparer.Default.Equals(呼び出し.TargetMethod,判定型)).ToArray();
            Assert.Equal(期待結果.Keys.Order(),実際の結果.Select(呼び出し=>(int)呼び出し.Arguments[1].Value.ConstantValue.Value!).Order());
            Assert.All(実際の結果,呼び出し=>{
                var スナップショットの入力=Assert.IsAssignableFrom<IInvocationOperation>(呼び出し.Arguments[0].Value);
                var 経路選択の入力=Assert.IsAssignableFrom<IInvocationOperation>(呼び出し.Arguments[2].Value);
                Assert.Equal("GetPlanCalibrationSnapshot",スナップショットの入力.TargetMethod.Name);
                Assert.Equal("CreateStrategySelectionInput",経路選択の入力.TargetMethod.Name);
                Assert.True(SymbolEqualityComparer.Default.Equals(
                    Assert.IsAssignableFrom<ILocalReferenceOperation>(スナップショットの入力.Instance).Local,
                    Assert.IsAssignableFrom<ILocalReferenceOperation>(経路選択の入力.Instance).Local));
                Assert.Single(経路選択の入力.Arguments);
                Assert.Equal(RefKind.In,呼び出し.Arguments[2].Parameter!.RefKind);
                var 分岐式=Assert.IsType<ConditionalExpressionSyntax>(呼び出し.Syntax.Parent);
                var 切替先=Assert.IsType<InvocationExpressionSyntax>(分岐式.WhenTrue);
                Assert.Equal(期待結果[(int)呼び出し.Arguments[1].Value.ConstantValue.Value!],Site(切替先));
            });

            static string Site(InvocationExpressionSyntax 呼び出し式)=>
                Assert.IsType<LiteralExpressionSyntax>(呼び出し式.ArgumentList.Arguments[0].Expression).Token.ValueText;
        }
    }
}
