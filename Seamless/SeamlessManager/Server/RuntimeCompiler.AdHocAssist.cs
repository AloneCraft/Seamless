using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.Management.Server;
public sealed partial class RuntimeCompiler{
    /// <summary>実行時と同じ形でクエリを包み、入力位置の候補と呼び出し中の引数を調べる。</summary>
    internal AdHocQueryAssistResult AssistAdHoc(string prefix,string parameters,AdHocQueryAssistRequest request,
        IReadOnlyList<byte[]> dependencies,CancellationToken cancellation){
        const string path="Query.cs";
        // 文を含む入力は、そのまま本体にする。式は、返す値にする。
        var statements=request.Code.Contains(';');
        var head=prefix+"public static class Entry{public static object? Run("+parameters+"){\n"+(statements?"":"return ");
        var source=new SourceSnapshot("",[new(path,head+request.Code+(statements?"\n}}}":"\n;\n}}}"))],[]);
        var position=head.Length+request.Position;
        var found=new CSharpCodeCompletion().Complete(source,path,position,edited=>this.AnalyzeAdHoc(edited,dependencies),cancellation);
        var result=new AdHocQueryAssistResult(Math.Max(0,found.Start-head.Length),found.Length,found.Items){UnavailableReason=found.UnavailableReason};
        var compilation=this.AnalyzeAdHoc(source,dependencies);
        var tree=compilation.SyntaxTrees.Single(item=>item.FilePath==path);
        var call=tree.GetRoot(cancellation).DescendantNodes().OfType<ArgumentListSyntax>()
            .Where(list=>list.OpenParenToken.Span.End<=position&&(list.CloseParenToken.IsMissing||position<=list.CloseParenToken.SpanStart)&&
                list.Parent is InvocationExpressionSyntax)
            .LastOrDefault();
        if(call?.Parent is not InvocationExpressionSyntax invocation){return result;}
        var model=compilation.GetSemanticModel(tree);
        var methods=model.GetMemberGroup(invocation.Expression,cancellation).OfType<IMethodSymbol>().ToArray();
        if(methods.Length==0){return result;}
        var active=call.Arguments.GetSeparators().Count(separator=>separator.Span.End<=position);
        var chosen=model.GetSymbolInfo(invocation,cancellation).Symbol as IMethodSymbol;
        var index=chosen is null?-1:Array.FindIndex(methods,item=>SymbolEqualityComparer.Default.Equals(item,chosen));
        if(index<0){index=Math.Max(0,Array.FindIndex(methods,item=>item.Parameters.Length>active));}
        return result with{
            Signatures=methods.Select(Signature).ToArray(),ActiveSignature=index,ActiveParameter=active
        };
        static QuerySignature Signature(IMethodSymbol method){
            var format=SymbolDisplayFormat.MinimallyQualifiedFormat;
            var parameters=method.Parameters.Select(item=>item.ToDisplayString(format)).ToArray();
            return new(method.ReturnType.ToDisplayString(format)+" "+method.Name+"("+string.Join(", ",parameters)+")",parameters);
        }
    }
}
