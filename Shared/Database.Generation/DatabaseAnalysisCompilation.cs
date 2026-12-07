using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using System.Threading;
namespace Shared.Database.Generation;

internal static class DatabaseAnalysisCompilation{
    internal static Compilation Create(Compilation compilation,CancellationToken cancellationToken)=>Create(compilation,ImmutableArray<AdditionalText>.Empty,true,cancellationToken);

    /// <summary>
    /// <paramref name="additionalTexts"/> は `.rel` など DB の生成器が読む追加ファイル。訳した Relation ビュー・関数も解析用のコンパイルに入り、FLinq が本体を取り込める。
    /// <paramref name="relationalOptimization"/> は `.rel` の論理最適化を行うか。本当のコンパイルと同じにして、取り込む本体と呼ばれる本体の形をそろえる。
    /// </summary>
    internal static Compilation Create(Compilation compilation,ImmutableArray<AdditionalText> additionalTexts,bool relationalOptimization,CancellationToken cancellationToken){
        var hasSchema=false;
        foreach(var tree in compilation.SyntaxTrees){
            if(tree.GetRoot(cancellationToken).DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Any(static declaration=>declaration.Identifier.ValueText=="DatabaseGenerator")){
                hasSchema=true;
                break;
            }
        }
        if(!hasSchema){return compilation;}
        var parse=compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions;
        // 渡す設定は、論理最適化を止める印だけ(ほかの設定は今までどおり渡さない)。
        AnalyzerConfigOptionsProvider? options=null;
        if(!relationalOptimization){options=new RelationalOptionsProvider();}
        GeneratorDriver driver=CSharpGeneratorDriver.Create(
            [new DatabaseSchemaGeneration().AsSourceGenerator(),new DatabaseContainerGeneration().AsSourceGenerator()],
            additionalTexts:additionalTexts,parseOptions:parse,optionsProvider:options);
        driver.RunGeneratorsAndUpdateCompilation(compilation,out var analysis,out _,cancellationToken);
        return analysis;
    }

    private sealed class RelationalOptionsProvider:AnalyzerConfigOptionsProvider{
        private static readonly AnalyzerConfigOptions Global=new Options(true);
        private static readonly AnalyzerConfigOptions Empty=new Options(false);

        public override AnalyzerConfigOptions GlobalOptions=>Global;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)=>Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)=>Empty;
    }

    private sealed class Options(bool off):AnalyzerConfigOptions{
#pragma warning disable CS8765 // netstandard2.0 には NotNullWhen が無い。値を返すときは必ず null でない。
        public override bool TryGetValue(string key,out string? value){
#pragma warning restore CS8765
            if(off&&key==DatabaseContainerGeneration.RelationalOptimizationProperty){
                value="false";
                return true;
            }
            value=null;
            return false;
        }
    }
}
