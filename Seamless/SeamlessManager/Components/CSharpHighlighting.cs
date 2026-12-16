using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management.Components;

internal static class CSharpHighlighting{
    internal sealed record Segment(string Text,string? Style);
    internal static Segment[] Parse(string text){
        var root=CSharpSyntaxTree.ParseText(text,new CSharpParseOptions(LanguageVersion.CSharp14)).GetRoot();
        var events=root.DescendantNodes().Select(node=>node switch{
            VariableDeclaratorSyntax {Parent.Parent:EventFieldDeclarationSyntax} field=>field.Identifier.ValueText,
            EventDeclarationSyntax declaration=>declaration.Identifier.ValueText,
            _=>null
        }).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var spans=new List<(int Start,int Length,string Style)>();
        foreach(var token in root.DescendantTokens()){
            string? style=null;
            var kind=token.Kind();
            if(token.Parent is PredefinedTypeSyntax){style="type";}
            else if(kind==SyntaxKind.IdentifierToken){
                style=token.Parent switch{
                    BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or TypeParameterSyntax=>"type",
                    MethodDeclarationSyntax or LocalFunctionStatementSyntax or ConstructorDeclarationSyntax=>"function",
                    PropertyDeclarationSyntax=>"member",
                    ParameterSyntax=>"variable",
                    _ when events.Contains(token.ValueText)=>"event",
                    IdentifierNameSyntax {IsVar:true,Parent:VariableDeclarationSyntax}=>"keyword",
                    SimpleNameSyntax name when name.Parent is InvocationExpressionSyntax call&&call.Expression==name=>"function",
                    SimpleNameSyntax name when name.Parent is MemberAccessExpressionSyntax access&&access.Name==name=>
                        access.Parent is InvocationExpressionSyntax invocation&&invocation.Expression==access?"function":"member",
                    SimpleNameSyntax {Parent:MemberBindingExpressionSyntax binding}=>binding.Parent is InvocationExpressionSyntax?"function":"member",
                    SimpleNameSyntax {Parent:VariableDeclarationSyntax or ObjectCreationExpressionSyntax or ParameterSyntax or MethodDeclarationSyntax or EventDeclarationSyntax}=>"type",
                    _=>"variable"
                };
            }else if(SyntaxFacts.IsKeywordKind(kind)){style="keyword";}
            else if(kind==SyntaxKind.NumericLiteralToken){style="number";}
            else if(kind==SyntaxKind.CharacterLiteralToken||kind.ToString().Contains("String",StringComparison.Ordinal)){style="string";}
            if(style is not null&&token.Span.Length>0){spans.Add((token.Span.Start,token.Span.Length,style));}
        }
        foreach(var trivia in root.DescendantTrivia()){
            var kind=trivia.Kind();
            if(kind is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia or SyntaxKind.DisabledTextTrivia){
                spans.Add((trivia.Span.Start,trivia.Span.Length,"comment"));
            }else if(trivia.IsDirective){spans.Add((trivia.Span.Start,trivia.Span.Length,"directive"));}
        }
        var result=new List<Segment>();var position=0;
        foreach(var span in spans.OrderBy(span=>span.Start)){
            if(span.Start<position){continue;}
            if(span.Start>position){result.Add(new(text[position..span.Start],null));}
            result.Add(new(text.Substring(span.Start,span.Length),span.Style));
            position=span.Start+span.Length;
        }
        if(position<text.Length){result.Add(new(text[position..],null));}
        return result.ToArray();
    }
}
