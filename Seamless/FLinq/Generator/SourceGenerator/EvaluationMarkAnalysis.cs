using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

internal static class EvaluationMarkAnalysis{
    private const string ExtensionsType="Seamless.Linq.ExpressionEvaluationExtensions";

    internal static bool ContainsNoHoist(ExpressionSyntax expression,SemanticModel? semanticModel)=>
        expression.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
            .Any(access=>semanticModel is null
                ? access.Name.Identifier.ValueText is "NoHoist" or "NoReuse"
                : IsNoHoistAccess(access,semanticModel));

    internal static bool IsNoHoistAccess(MemberAccessExpressionSyntax access,SemanticModel? semanticModel)=>
        MarkName(access,semanticModel) is "NoHoist" or "NoReuse";

    internal static bool IsNoReuseAccess(MemberAccessExpressionSyntax access,SemanticModel? semanticModel)=>
        MarkName(access,semanticModel)=="NoReuse";

    internal static bool LooksLikeNoHoistText(string expression)=>
        expression.Contains(".NoHoist",StringComparison.Ordinal)||expression.Contains(".NoReuse",StringComparison.Ordinal);

    private static string? MarkName(MemberAccessExpressionSyntax access,SemanticModel? semanticModel){
        var name=access.Name.Identifier.ValueText;
        if(name is not ("NoHoist" or "NoReuse")||semanticModel is null){return null;}
        var owner=semanticModel.Compilation.GetTypeByMetadataName(ExtensionsType);
        if(owner is null||semanticModel.GetSymbolInfo(access).Symbol is not IPropertySymbol property){return null;}
        var actual=property.ContainingType;
        if(actual.IsExtension){actual=actual.ContainingType;}
        return SymbolEqualityComparer.Default.Equals(actual?.OriginalDefinition,owner)?name:null;
    }
}
