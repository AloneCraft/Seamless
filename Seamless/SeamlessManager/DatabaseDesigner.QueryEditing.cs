using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management;

public static partial class DatabaseDesigner{
    internal static ObjectDefinitionEdit ChangeFunctionResultShape(Definition definition,ObjectDefinitionDesign baseline,ColumnDesign[] columns){
        var current=CheckObjectBaseline(definition,baseline);
        var compilation=Compilation(definition);
        var query=FindQueryMember(compilation,definition,current.Object.Id);
        if(query?.Syntax is not MethodDeclarationSyntax method||!current.StructureAvailable||query.Kind is not ("ScalarFunction" or "TableFunction")){
            throw new ManagementException("Validation","結果列を切り替えられるDB内の関数を指定してください。");
        }
        if(columns.Select(column=>column.Name).Distinct(StringComparer.Ordinal).Count()!=columns.Length){
            throw new ManagementException("Validation","結果列の名前が重複しています。");
        }
        foreach(var column in columns){Identifier(column.Name);ValidateObjectType(column.Type);}
        var returnType="int";
        ExpressionSyntax? replacement=null;
        var previousResult=query.Kind=="TableFunction"?query.Result as INamedTypeSymbol:null;
        var expression=method.ExpressionBody?.Expression??(method.Body is{Statements:[ReturnStatementSyntax statement]}?statement.Expression:null);
        if(columns.Length>0){
            var container=Container(compilation,definition);
            var ns=container.ContainingNamespace.ToDisplayString()+".Functions";
            var rowClass=FunctionResultClass(compilation,container.ContainingNamespace.ToDisplayString(),query.Schema,query.Member.Name);
            var folder="Functions/";
            if(query.Schema.Length>0){folder+=query.Schema.Replace('.','/')+"/";}
            var rowName=AvailableQueryResultName(definition,compilation,ns+"."+rowClass+"+",folder,query.Member.Name,metadataSeparator:"");
            var row="public readonly record struct @"+rowName+"("+string.Join(", ",columns.Select(column=>column.Type+" @"+column.Name))+");";
            definition=WriteNewFile(definition,folder+rowName+".cs",[],ns,"public static partial class @"+rowClass+"{\n"+row+"\n}");
            var fullName="global::"+ns+".@"+rowClass+".@"+rowName;
            returnType=RowCollectionPrefix(query.AllowsDuplicates)+fullName+">";
            if(expression?.IsKind(SyntaxKind.DefaultLiteralExpression)==true){replacement=SyntaxFactory.ParseExpression(EmptyResult(fullName));}
        }else if(previousResult is not null&&expression is not null){
            var fullName=previousResult.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var expected=fullName[..(fullName.LastIndexOf('.')+1)]+"@"+previousResult.Name;
            if(SyntaxFactory.AreEquivalent(expression,SyntaxFactory.ParseExpression(EmptyResult(expected)))){
                replacement=SyntaxFactory.ParseExpression("default");
            }
        }
        var changed=method;
        if(expression is not null&&replacement is not null){changed=changed.ReplaceNode(expression,replacement.WithTriviaFrom(expression));}
        changed=changed.WithReturnType(SyntaxFactory.ParseTypeName(returnType).WithTriviaFrom(method.ReturnType));
        var source=SourceEditor.Replace(definition.Source,method.SyntaxTree.FilePath,method.FullSpan.Start,method.FullSpan.Length,changed.ToFullString());
        if(previousResult?.DeclaringSyntaxReferences is [var result]&&result.SyntaxTree.FilePath.StartsWith("Functions/",StringComparison.Ordinal)
            &&result.GetSyntax() is RecordDeclarationSyntax record&&IsDedicatedResultFile(record)
            &&!source.Files.Where(file=>file.Path!=result.SyntaxTree.FilePath).Any(file=>SyntaxFactory.ParseCompilationUnit(file.Text).DescendantNodes().OfType<SimpleNameSyntax>().Any(name=>name.Identifier.ValueText==previousResult.Name))){
            source=source with{Files=source.Files.Where(file=>file.Path!=result.SyntaxTree.FilePath).ToArray()};
        }
        return new(definition with{Source=source with{Revision=Guid.NewGuid().ToString("N")}},[]);

        static string EmptyResult(string row)=>"global::Seamless.Linq.Set.Empty<"+row+">()";
    }

    internal static Definition RenameQuery(Definition definition,string path,string name,CSharpCompilation compilation){
        ObjectName(name);
        var schemas=Schemas(definition);
        var container=Container(compilation,definition);
        var selected=QueryMembers(compilation,container,schemas).Where(item=>item.Path==path).ToArray();
        if(selected.Length!=1){throw new ManagementException("Validation","名前を変更するビュー・関数を一意に特定できません。");}
        var query=selected[0];
        if(query.Member.Name==name){return definition;}
        var nextPath=query.Schema.Length==0?name:query.Schema+"."+name;
        if(Objects(definition).Any(item=>item.Id==nextPath)||schemas.Contains(nextPath,StringComparer.Ordinal)){
            throw new ManagementException("Conflict","同じ所属先に同名のスキーマまたはオブジェクトがあります。");
        }
        var queryFile="Queries/"+path.Replace('.','/')+".cs";
        var resultFolder=query.Kind=="View"?"Views/":"Functions/";
        var rowSymbol=OwnedQueryResultType(definition,query,container.ContainingNamespace.ToDisplayString());
        var rowFile=rowSymbol?.DeclaringSyntaxReferences.Single().SyntaxTree.FilePath;
        if(rowSymbol is not null&&(rowSymbol.ContainingType?.GetTypeMembers(name)??rowSymbol.ContainingNamespace.GetTypeMembers(name)).Length>0){
            throw new ManagementException("Conflict","結果の行型と同名のC#型があります。");
        }
        var trees=compilation.SyntaxTrees.ToDictionary(tree=>tree.FilePath,StringComparer.Ordinal);
        var files=definition.Source.Files.Select(file=>{
            if(!SourceEditor.IsCSharp(file)){return file;}
            var tree=trees[file.Path];
            var root=tree.GetRoot();
            var model=compilation.GetSemanticModel(tree);
            var identifiers=new HashSet<SyntaxToken>();
            if(tree==query.Syntax.SyntaxTree){
                identifiers.Add(query.Syntax is PropertyDeclarationSyntax property?property.Identifier:((MethodDeclarationSyntax)query.Syntax).Identifier);
            }
            foreach(var node in root.DescendantNodes()){
                if(rowSymbol is not null&&node is RecordDeclarationSyntax record&&IsSame(model.GetDeclaredSymbol(record),rowSymbol)){
                    identifiers.Add(record.Identifier);
                }
                if(node is not SimpleNameSyntax simple||
                    simple.Identifier.ValueText!=query.Member.Name&&simple.Identifier.ValueText!=rowSymbol?.Name){continue;}
                var binding=model.GetSymbolInfo(simple);
                if(IsSame(binding.Symbol,query.Member)||IsSame(binding.Symbol,rowSymbol)){identifiers.Add(simple.Identifier);}
                else if(binding.Symbol is null&&binding.CandidateSymbols.Any(symbol=>IsSame(symbol,query.Member)||IsSame(symbol,rowSymbol))){
                    throw new ManagementException("Validation","参照先が確定していない名前があります。C#のエラーを確認してください。");
                }
            }
            // 元の書き方に合わせる。@ は、もともと付いていた所と、予約語になる名前にだけ付ける。
            var reserved=SyntaxFacts.GetKeywordKind(name)!=SyntaxKind.None||SyntaxFacts.GetContextualKeywordKind(name)!=SyntaxKind.None;
            var updated=root.ReplaceTokens(identifiers,(old,_)=>SyntaxFactory.Identifier(old.LeadingTrivia,
                reserved||old.Text.StartsWith('@')?"@"+name:name,old.TrailingTrivia));
            var fileName=file.Path;
            if(file.Path==queryFile&&root.DescendantNodes().OfType<ExtensionBlockDeclarationSyntax>().Count()==1
                &&root.DescendantNodes().OfType<ExtensionBlockDeclarationSyntax>().Single().Members.Count==1){
                fileName="Queries/"+nextPath.Replace('.','/')+".cs";
            }else if(file.Path==rowFile&&rowFile.StartsWith(resultFolder,StringComparison.Ordinal)){
                fileName=resultFolder+nextPath.Replace('.','/')+".cs";
            }
            var text=updated.ToFullString();
            if(rowSymbol is not null&&query.Kind=="View"&&tree==query.Syntax.SyntaxTree){
                text=text.Replace("// return q.スキーマ名.テーブル名.Select(row => new @"+query.Member.Name+"(row.Id));",
                    "// return q.スキーマ名.テーブル名.Select(row => new @"+name+"(row.Id));",StringComparison.Ordinal)
                    .Replace("//        select new @"+query.Member.Name+"(a.Id);","//        select new @"+name+"(a.Id);",StringComparison.Ordinal);
                var prefix="global::"+rowSymbol.ContainingNamespace.ToDisplayString()+".@";
                const string methodExample="// return q.スキーマ名.テーブル名.Select(row => new ";
                const string queryExample="//        select new ";
                text=text.Replace(methodExample+prefix+query.Member.Name+"(row.Id));",methodExample+prefix+name+"(row.Id));",StringComparison.Ordinal)
                    .Replace(queryExample+prefix+query.Member.Name+"(a.Id);",queryExample+prefix+name+"(a.Id);",StringComparison.Ordinal);
            }
            return file with{Path=fileName,Text=text};
        }).ToArray();
        if(files.Select(file=>file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=files.Length){
            throw new ManagementException("Conflict","変更先と同名のソースファイルがあります。");
        }
        var updated=definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
        if(!SolutionObjects(updated).Any(item=>item.Id==nextPath&&item.Kind==query.Kind)){
            throw new ManagementException("Validation","名前を変更した定義を読み取れません。");
        }
        return updated;

        static bool IsSame(ISymbol? actual,ISymbol? expected){
            if(actual is null||expected is null){return false;}
            if(actual is IMethodSymbol{ReducedFrom:{} original}){actual=original;}
            if(SymbolEqualityComparer.Default.Equals(actual.OriginalDefinition,expected.OriginalDefinition)){return true;}
            var spans=expected.DeclaringSyntaxReferences;
            return actual.DeclaringSyntaxReferences.Any(reference=>spans.Any(item=>item.SyntaxTree==reference.SyntaxTree&&item.Span==reference.Span));
        }
    }
    /// <summary>ビュー・関数が返す1行の型。C# で宣言した問い合わせでなければ null。</summary>
    internal static ITypeSymbol? QueryResultType(Definition definition,CSharpCompilation compilation,string path)=>FindQueryMember(compilation,definition,path)?.Result;
    /// <summary>ビュー・関数の宣言と、一緒に名前が変わる行の型。</summary>
    internal static ISymbol[] QuerySymbols(Definition definition,CSharpCompilation compilation,string path){
        if(FindQueryMember(compilation,definition,path) is not{} query){return [];}
        return OwnedQueryResultType(definition,compilation,path) is{} row?[query.Member,row]:[query.Member];
    }
    // 改名で追従する行型は、選択した問い合わせが所有する宣言に限る。
    internal static INamedTypeSymbol? OwnedQueryResultType(Definition definition,CSharpCompilation compilation,string path){
        if(FindQueryMember(compilation,definition,path) is not{} query){return null;}
        return OwnedQueryResultType(definition,query,Container(compilation,definition).ContainingNamespace.ToDisplayString());
    }

    private static INamedTypeSymbol? OwnedQueryResultType(Definition definition,QueryMember query,string rootNamespace){
        if(query.Kind is not ("TableFunction" or "View")||query.Result is not INamedTypeSymbol row||
            row.Name!=query.Member.Name&&(query.Kind!="TableFunction"||row.Name!=query.Member.Name+"Result")||
            row.DeclaringSyntaxReferences is not [var declaration]){return null;}
        var folder=query.Kind=="View"?"Views/":"Functions/";
        var rowFile=folder+(query.Schema.Length==0?"":query.Schema.Replace('.','/')+"/")+row.Name+".cs";
        if(declaration.SyntaxTree.FilePath==rowFile&&declaration.SyntaxTree.GetRoot().DescendantNodes().OfType<RecordDeclarationSyntax>().Count()==1){
            return row;
        }
        var viewNamespace=rootNamespace+".Views"+(query.Schema.Length==0?"":"."+query.Schema);
        var expectedNamespace=query.Kind=="View"?viewNamespace:rootNamespace+".Functions";
        if(declaration.SyntaxTree.FilePath!=ManagedFilePath(definition)||
            row is not {IsRecord:true,IsReadOnly:true,TypeKind:TypeKind.Struct}){return null;}
        var actualNamespace=row.ContainingNamespace.ToDisplayString();
        return (actualNamespace==expectedNamespace&&query.Kind=="TableFunction"||query.Kind=="View"&&actualNamespace==viewNamespace&&row.ContainingType is null||
            query.Kind=="TableFunction"&&row.ContainingType is null&&actualNamespace.StartsWith(expectedNamespace+".",StringComparison.Ordinal))&&
            declaration.GetSyntax() is RecordDeclarationSyntax{ParameterList:not null}?row:null;
    }
}
