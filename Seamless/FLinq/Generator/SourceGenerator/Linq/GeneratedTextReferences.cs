using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Seamless.FLinq.Generator;

/// <summary>
/// 組み立て途中のコードの文字列で名前を置き換えるときに、名前の参照ではない所(文字列・文字の中身やメンバー名)を置き換えない。
/// 正規表現だけで置き換えると、<c>a=&gt;a!="a"</c> の <c>"a"</c> まで変わり、エラーが出ないまま結果が変わる。
/// </summary>
internal static class GeneratedTextReferences {
    private static readonly CSharpParseOptions ParseOptions=new(LanguageVersion.Preview);

    /// <summary>
    /// <paramref name="pattern"/> に合う所を置き換える。文字列・文字の中身は変えない。
    /// </summary>
    internal static string Replace(string text,string pattern,string replacement) => Replace(text,new Regex(pattern,RegexOptions.CultureInvariant),match => replacement);

    /// <inheritdoc cref="Replace(string,string,string)"/>
    internal static string Replace(string text,Regex pattern,MatchEvaluator replacement) {
        if(!HasLiteral(text)||!pattern.IsMatch(text)) {
            return pattern.Replace(text,replacement);
        }
        var literals=LiteralSpans(Parse(text));
        return pattern.Replace(text,match => {
            if(IsInside(literals,match.Index)) {
                return match.Value;
            }
            return replacement(match);
        });
    }

    /// <summary>
    /// 引数や変数 <paramref name="name"/> の参照だけを置き換える。同じ名前のメンバー(<c>x.a</c>)・初期化子の左辺・名前付き引数・ラベルは変えない。
    /// </summary>
    internal static string ReplaceName(string text,string name,string replacement) {
        var pattern=new Regex($@"\b{Regex.Escape(name)}\b",RegexOptions.CultureInvariant);
        if(!pattern.IsMatch(text)) {
            return text;
        }
        SyntaxNode? root=null;
        TextSpan[]? literals=null;
        HashSet<int>? colonReferences=null;
        HashSet<int>? assignedMembers=null;
        return pattern.Replace(text,match => {
            if(IsMemberName(text,match.Index)) {
                return match.Value;
            }
            if(HasLiteral(text)) {
                literals??=LiteralSpans(root??=Parse(text));
                if(IsInside(literals,match.Index)) {
                    return match.Value;
                }
            }
            var next=match.Index+match.Length;
            while(next<text.Length&&char.IsWhiteSpace(text[next])) {
                next++;
            }
            if(next<text.Length&&text[next]==':') {
                // value: という名前付き引数・タプルの名前と、condition?(int?)value:null の値は、正規表現だけでは区別できない。
                colonReferences??=new((root??=Parse(text)).DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Where(node => node.Identifier.ValueText==name&&node.Parent is not NameColonSyntax).Select(static node => node.SpanStart));
                if(!colonReferences.Contains(match.Index)) {
                    return match.Value;
                }
            } else if(next<text.Length&&text[next]=='=') {
                // new Row{Name=Name} と new{Name=Name} の左辺はメンバー名。
                assignedMembers??=new((root??=Parse(text)).DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Where(node => node.Identifier.ValueText==name&&IsAssignedMember(node)).Select(static node => node.SpanStart));
                if(assignedMembers.Contains(match.Index)) {
                    return match.Value;
                }
            }
            return replacement;
        });
    }

    private static bool HasLiteral(string text) => text.IndexOf('"')>=0||text.IndexOf('\'')>=0;

    // 1.. のような範囲の後の名前は値なので、. が1つのときだけメンバー名とみなす。
    private static bool IsMemberName(string text,int start) {
        var previous=start-1;
        while(previous>=0&&char.IsWhiteSpace(text[previous])) {
            previous--;
        }
        return previous>=0&&text[previous]=='.'&&(previous==0||text[previous-1]!='.');
    }

    private static bool IsAssignedMember(IdentifierNameSyntax node) =>
        node.Parent is NameEqualsSyntax
        ||node.Parent is AssignmentExpressionSyntax assignment&&assignment.Left==node
            &&assignment.Parent is InitializerExpressionSyntax initializer
            &&initializer.Kind() is SyntaxKind.ObjectInitializerExpression or SyntaxKind.WithInitializerExpression;

    private static bool IsInside(TextSpan[] spans,int position) {
        foreach(var span in spans) {
            if(span.Contains(position)) {
                return true;
            }
        }
        return false;
    }

    // 式として読めないもの(複数の文やメンバーの宣言)は、ファイルの中身として読む。
    private static SyntaxNode Parse(string text) {
        SyntaxNode root=SyntaxFactory.ParseExpression(text,options:ParseOptions);
        if(root.ContainsDiagnostics) {
            root=SyntaxFactory.ParseSyntaxTree(text,ParseOptions).GetRoot();
        }
        return root;
    }

    private static TextSpan[] LiteralSpans(SyntaxNode root) => root.DescendantTokens(descendIntoTrivia:true)
        .Where(static token => token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or SyntaxKind.InterpolatedStringTextToken
            or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
            or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken)
        .Select(static token => token.Span).ToArray();
}
