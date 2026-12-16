using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management;

/// <remarks>
/// ビュー・関数は、DB生成器が作る入口のインターフェース(ルートの IReader、スキーマは &lt;スキーマ&gt;.IReader)への拡張メンバーとして書く。
/// ビューは ISet&lt;行&gt; を返すプロパティ、テーブル関数は ISet&lt;行&gt; を返すメソッド、スカラー関数はそれ以外の値を返すメソッド。
/// 設計器のコンパイルは生成器を動かさないので、受け手の型は解決できない。受け手の修飾名からコンテナまたは所属スキーマを決める。
/// </remarks>
public static partial class DatabaseDesigner{
    private sealed record QueryMember(ISymbol Member,string Schema,string Kind,ITypeSymbol Result,MemberDeclarationSyntax Syntax,string Receiver){
        public string Path=>string.Join(".",new[]{this.Schema,this.Member.Name}.Where(value=>value.Length>0));
    }

    private static string ScopedReaderName(string schema)=>string.Join(".",schema.Split('.').Select(part=>
        SyntaxFacts.GetKeywordKind(part)==SyntaxKind.None?part:"@"+part))+".IReader";

    private static QueryMember[] QueryMembers(CSharpCompilation compilation,INamedTypeSymbol container,IReadOnlyCollection<string> schemas){
        var root=container.ContainingNamespace.IsGlobalNamespace?"":container.ContainingNamespace.ToDisplayString()+".";
        var scoped=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var schema in schemas){scoped[root+schema]=schema;scoped[container.ToDisplayString()+".Readers."+schema]=schema;}
        var members=new List<QueryMember>();
        foreach(var tree in compilation.SyntaxTrees){
            var model=compilation.GetSemanticModel(tree);
            foreach(var declaration in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()){
                if(model.GetDeclaredSymbol(declaration) is not{IsStatic:true} type||type.ContainingType is not null){continue;}
                foreach(var extension in type.GetTypeMembers().Where(static item=>item.IsExtension&&item.Arity==0)){
                    if(extension.ExtensionParameter?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ParameterSyntax{Type:QualifiedNameSyntax receiver} parameter
                        ||receiver.SyntaxTree!=tree||!declaration.Span.Contains(parameter.Span)){continue;}
                    var name=receiver.Right.Identifier.ValueText;
                    var owner=string.Join(".",receiver.Left.DescendantTokens().Where(token=>token.IsKind(SyntaxKind.IdentifierToken))
                        .Select(token=>token.ValueText).Where((value,index)=>index!=0||value!="global"));
                    string? schema;
                    if(name!="IReader"){continue;}
                    if(scoped.TryGetValue(owner,out schema)){}
                    else if(IsQueryReceiverOwner(model.GetSymbolInfo(receiver.Left).Symbol,container)){schema="";}
                    else{continue;}
                    foreach(var member in extension.GetMembers().Where(static member=>!member.IsStatic&&member.DeclaredAccessibility==Accessibility.Public)){
                        if(member.DeclaringSyntaxReferences.Where(reference=>reference.SyntaxTree==tree).Select(reference=>reference.GetSyntax()).FirstOrDefault() is not MemberDeclarationSyntax syntax){continue;}
                        if(member is IPropertySymbol{IsIndexer:false,GetMethod:not null,SetMethod:null} property){
                            var element=SetElement(property.Type);
                            members.Add(new(member,schema,element is null?"Property":"View",element??property.Type,syntax,parameter.Identifier.ValueText));
                        }
                        else if(member is IMethodSymbol{MethodKind:MethodKind.Ordinary,IsGenericMethod:false,ReturnsVoid:false} method){
                            if(SetElement(method.ReturnType) is{} element){members.Add(new(member,schema,"TableFunction",element,syntax,parameter.Identifier.ValueText));}
                            else{members.Add(new(member,schema,"ScalarFunction",method.ReturnType,syntax,parameter.Identifier.ValueText));}
                        }
                    }
                }
            }
        }
        return members.ToArray();
    }
    private static bool IsQueryReceiverOwner(ISymbol? owner,INamedTypeSymbol container)=>
        SymbolEqualityComparer.Default.Equals(owner,container)||SymbolEqualityComparer.Default.Equals(owner,container.ContainingNamespace);
    private static ITypeSymbol? SetElement(ITypeSymbol type)=>type is INamedTypeSymbol{Name:"ISet",TypeArguments.Length:1} set&&set.ContainingNamespace.ToDisplayString()=="Seamless.Collections"?set.TypeArguments[0]:null;

    private static QueryMember[] QueryMembers(CSharpCompilation compilation,Definition definition){
        var container=Container(compilation,definition);
        return QueryMembers(compilation,container,Schemas(definition,container));
    }
    private static QueryMember? FindQueryMember(CSharpCompilation compilation,Definition definition,string path)=>
        QueryMembers(compilation,definition).SingleOrDefault(member=>member.Path==path);
    private static ISymbol? RegisteredQueryMember(Compilation compilation,Definition definition){
        var type=compilation.GetTypeByMetadataName(definition.EntryType);
        if(type is null){return null;}
        var methods=type.GetMembers(definition.EntryMember).OfType<IMethodSymbol>()
            .Where(method=>method.IsStatic&&!method.IsImplicitlyDeclared).Cast<ISymbol>();
        var extensions=type.GetTypeMembers().Where(block=>block.IsExtension&&block.Arity==0)
            .SelectMany(block=>block.GetMembers(definition.EntryMember)).Where(member=>!member.IsStatic&&member is IPropertySymbol or IMethodSymbol);
        var matches=methods.Concat(extensions).Take(2).ToArray();
        if(matches.Length>1){throw new ManagementException("Unsupported","登録クエリの入口が複数あります。対象の宣言を区別できる名前にしてください。");}
        return matches.SingleOrDefault();
    }
}
