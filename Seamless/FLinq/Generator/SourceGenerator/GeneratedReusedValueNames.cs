using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

// 同じラムダの本体を2か所へ書き出すと、値を使い回す変数の宣言も2回出る。
//   int key=((item.P)is var reused ? reused : default!)+(reused+item.Q);
// 片方がもう片方の範囲の中にあると同じ名前を宣言できない(CS0136)ので、後ろの宣言とその読み出しを別の名前にする。
internal static class GeneratedReusedValueNames{
    internal static string Separate(string text,ISet<string> usedNames,bool methodBody=false){
        if(!text.Contains("is var ")){
            return text;
        }else{
        }
        const string prefix="{";
        SyntaxNode root;
        var offset=0;
        if(methodBody){
            root=SyntaxFactory.ParseStatement(prefix+text+"}");
            offset=prefix.Length;
        }else{
            root=CSharpSyntaxTree.ParseText(text,new CSharpParseOptions(LanguageVersion.Latest)).GetRoot();
        }
        var identifiers=new HashSet<string>(root.DescendantTokens().Where(static token=>token.IsKind(SyntaxKind.IdentifierToken)).Select(static token=>token.ValueText),StringComparer.Ordinal);
        var scopes=new Dictionary<string,List<SyntaxNode>>(StringComparer.Ordinal);
        var current=new Dictionary<string,string>(StringComparer.Ordinal);
        var result=new StringBuilder(text);
        var edits=new List<(int Start,int Length,string Name)>();
        foreach(var token in root.DescendantTokens()){
            if(!token.IsKind(SyntaxKind.IdentifierToken)){
                continue;
            }else{
            }
            var name=token.ValueText;
            if(IsReusedValue(token)){
                var scope=token.Parent!.Ancestors().FirstOrDefault(static node=>node is BlockSyntax or SwitchSectionSyntax or AnonymousFunctionExpressionSyntax or ArrowExpressionClauseSyntax)??root;
                if(!scopes.TryGetValue(name,out var earlier)){
                    earlier=[];
                    scopes.Add(name,earlier);
                }else{
                }
                if(earlier.Any(other=>other.Span.Contains(scope.Span)||scope.Span.Contains(other.Span))){
                    var number=2;
                    while(identifiers.Contains(name+number)||usedNames.Contains(name+number)){
                        number++;
                    }
                    identifiers.Add(name+number);
                    current[name]=name+number;
                }else{
                    current.Remove(name);
                }
                earlier.Add(scope);
            }else if(token.Parent is not IdentifierNameSyntax||token.Parent.Parent is MemberAccessExpressionSyntax access&&access.Name==token.Parent){
                continue;
            }else{
            }
            // 書き出した式は途切れないので、読み出しはすぐ前にある宣言のもの。
            if(current.TryGetValue(name,out var replacement)){
                edits.Add((token.SpanStart-offset,token.Span.Length,replacement));
            }else{
            }
        }
        for(var index=edits.Count-1;index>=0;index--){
            var (start,length,name)=edits[index];
            result.Remove(start,length).Insert(start,name);
        }
        return result.ToString();
    }

    // LambdaExpressionReuse が書く (値 is var 名前 ? 名前 : default!) の形の宣言か。
    private static bool IsReusedValue(SyntaxToken token)=>
        token.Parent is SingleVariableDesignationSyntax{Parent:VarPatternSyntax{Parent:IsPatternExpressionSyntax{Parent:ConditionalExpressionSyntax conditional} pattern}}
        &&conditional.Condition==pattern&&conditional.WhenTrue is IdentifierNameSyntax read&&read.Identifier.ValueText==token.ValueText
        &&conditional.WhenFalse is PostfixUnaryExpressionSyntax{Operand:LiteralExpressionSyntax{RawKind:(int)SyntaxKind.DefaultLiteralExpression}};
}
