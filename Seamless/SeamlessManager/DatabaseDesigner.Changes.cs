using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.Management;
public static partial class DatabaseDesigner{
    /// <summary>表・ビュー・関数・手続きごとの、中身を表す文。空白と注釈の違いは含めない。鍵は C# の経路。</summary>
    internal static Dictionary<string,(string Name,string Kind,string Text,bool UsesRelation)> DescribeObjects(Definition definition){
        var result=new Dictionary<string,(string,string,string,bool)>(StringComparer.Ordinal);
        foreach(var table in ReadRelationshipModel(definition).Tables){
            result[table.Path]=(table.Name,"Table",JsonSerializer.Serialize(table,ManagementJson.Options),table.UsesRelation);
        }
        var compilation=Compilation(definition);
        foreach(var query in QueryMembers(compilation,definition)){
            result.TryAdd(query.Path,(query.Member.Name,query.Kind,Words(query.Syntax),false));
        }
        foreach(var (item,file,declaration) in ReadRelationalDeclarations(definition)){
            var text=file.Text.Substring(declaration.Span.Start,declaration.Span.Length);
            result.TryAdd(item.Id,(item.Name,item.Kind,string.Join(' ',text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)),true));
        }
        // 手続きの受け手はスキーマへ結び付けず、宣言したクラスと名前で区別する。
        foreach(var method in ProcedureDeclarations(compilation)){
            var owner=string.Join('.',method.Ancestors().OfType<ClassDeclarationSyntax>().Reverse().Select(static type=>type.Identifier.ValueText));
            result.TryAdd("procedure:"+owner+"."+method.Identifier.ValueText+"/"+method.ParameterList.Parameters.Count,(method.Identifier.ValueText,"StoredProcedure",Words(method),false));
        }
        return result;
    }
    /// <summary>ビュー・関数・手続きの宣言の位置。行と列は1から数える。</summary>
    internal static (string File,int Line,int Column)? DeclarationOf(Definition definition,string objectId){
        var compilation=Compilation(definition);
        if(QueryMembers(compilation,definition).FirstOrDefault(query=>query.Path==objectId) is{Syntax:not null} query){return Place(query.Syntax);}
        foreach(var (item,file,declaration) in ReadRelationalDeclarations(definition)){
            if(item.Id==objectId){return (file.Path,declaration.Span.Line,declaration.Span.Column);}
        }
        var name=objectId[(objectId.LastIndexOf('.')+1)..].Split('/')[0];
        return ProcedureDeclarations(compilation).FirstOrDefault(method=>method.Identifier.ValueText==name) is{} procedure?Place(procedure):null;
        static (string,int,int) Place(SyntaxNode node){
            var token=node switch{
                MethodDeclarationSyntax method=>method.Identifier,
                PropertyDeclarationSyntax property=>property.Identifier,
                _=>node.GetFirstToken()
            };
            var start=token.GetLocation().GetLineSpan().StartLinePosition;
            return (node.SyntaxTree.FilePath,start.Line+1,start.Character+1);
        }
    }
    private static IEnumerable<MethodDeclarationSyntax> ProcedureDeclarations(Compilation compilation)=>
        compilation.SyntaxTrees.SelectMany(static tree=>tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(static method=>method.AttributeLists.SelectMany(static list=>list.Attributes).Any(static attribute=>attribute.Name.GetLastToken().ValueText is "Procedure" or "ProcedureAttribute"));
    internal static (int Line,int Column,string Message)[] RelationalProblems(string text)=>
        [..global::Shared.Database.Generation.RelationalParser.Parse(text).Diagnostics.Select(static item=>(item.Span.Line,item.Span.Column,item.Message))];
    private static string Words(SyntaxNode node)=>string.Join(' ',node.DescendantTokens().Select(static token=>token.Text));
}
