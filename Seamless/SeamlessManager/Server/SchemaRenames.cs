using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.Management.Server;
/// <summary>一覧からの名前の変更で、宣言と参照を書き換える。</summary>
internal static partial class SchemaRenames{
    internal static CSharpCompilation Analyze(Definition definition){
        var compilation=new RuntimeCompiler().CompileSchemaForCodeAssistance(definition.Source);
        // ソースの一覧には、SDK が自動で足す using が入らない。無いと Sum などの型が決まらず、中の参照を見落とす。
        return compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(ImplicitUsings,(CSharpParseOptions)compilation.SyntaxTrees.First().Options,"ImplicitUsings.g.cs"));
    }
    /// <summary>書き換えでコンパイルエラーが増えるときは、直しきれない参照があるので変更しない。</summary>
    internal static void CheckErrors(CSharpCompilation before,Definition updated)=>CheckAddedErrors(before,Analyze(updated));
    private static void CheckAddedErrors(CSharpCompilation before,CSharpCompilation after){
        static Diagnostic[] Errors(CSharpCompilation compilation)=>compilation.GetDiagnostics().Where(item=>item.Severity==DiagnosticSeverity.Error).ToArray();
        var previous=Errors(before).GroupBy(item=>item.Id).ToDictionary(group=>group.Key,group=>group.Count());
        var added=Errors(after).GroupBy(item=>item.Id).FirstOrDefault(group=>group.Count()>previous.GetValueOrDefault(group.Key));
        if(added is null){return;}
        throw new ManagementException("Validation","直しきれない参照があるため変更しません。"+added.Last().GetMessage());
    }
    internal static SourceFile[] Rewrite(Definition definition,CSharpCompilation compilation,HashSet<ISymbol> targets,Dictionary<ISymbol,TypeSyntax> types,string name)=>
        definition.Source.Files.Select(file=>{
            if(!SourceEditor.IsCSharp(file)){return file;}
            var tree=compilation.SyntaxTrees.Single(item=>item.FilePath==file.Path);
            var model=compilation.GetSemanticModel(tree);
            var changes=new List<Microsoft.CodeAnalysis.Text.TextChange>();
            foreach(var node in tree.GetRoot().DescendantNodes()){
                if(node is PropertyDeclarationSyntax property&&model.GetDeclaredSymbol(property) is{} field&&types.TryGetValue(field,out var type)){
                    changes.Add(new(property.Type.Span,type.ToString()));
                    continue;
                }
                if(targets.Count==0){continue;}
                var token=node switch{
                    TypeDeclarationSyntax declaration when IsTarget(model.GetDeclaredSymbol(declaration))=>declaration.Identifier,
                    PropertyDeclarationSyntax declaration when IsTarget(model.GetDeclaredSymbol(declaration))=>declaration.Identifier,
                    MethodDeclarationSyntax declaration when IsTarget(model.GetDeclaredSymbol(declaration))=>declaration.Identifier,
                    ParameterSyntax declaration when IsTarget(model.GetDeclaredSymbol(declaration))=>declaration.Identifier,
                    SimpleNameSyntax simple when IsTarget(model.GetSymbolInfo(simple).Symbol)=>simple.Identifier,
                    _=>default
                };
                if(token.RawKind!=0){changes.Add(new(token.Span,name));}
            }
            return changes.Count==0?file:file with{Text=tree.GetText().WithChanges(changes).ToString()};
            bool IsTarget(ISymbol? symbol){
                if(symbol is null){return false;}
                if(symbol is IMethodSymbol method){symbol=(method.ReducedFrom??method).OriginalDefinition;}
                // 拡張ブロックの手続きは、呼び出し側では同じ宣言を指す別の記号になる。
                return targets.Contains(symbol)||symbol is IMethodSymbol&&symbol.DeclaringSyntaxReferences.Any(reference=>targets.Any(target=>
                    target.DeclaringSyntaxReferences.Any(item=>item.SyntaxTree==reference.SyntaxTree&&item.Span==reference.Span)));
            }
        }).ToArray();
    internal static bool IsGenerated(Definition definition,ISymbol symbol)=>symbol.DeclaringSyntaxReferences.Length>0&&
        symbol.DeclaringSyntaxReferences.All(reference=>definition.Source.Files.All(file=>file.Path!=reference.SyntaxTree.FilePath));
    /// <summary>生成される受け手の、同じ表を指すプロパティ。</summary>
    internal static void AddGeneratedReaders(HashSet<ISymbol> targets,Definition definition,CSharpCompilation compilation,string table,INamedTypeSymbol row){
        var pending=new Stack<INamespaceOrTypeSymbol>([compilation.Assembly.GlobalNamespace]);
        while(pending.TryPop(out var current)){
            foreach(var member in current.GetMembers()){
                if(member is INamespaceOrTypeSymbol inner){pending.Push(inner);}
                else if(member is IPropertySymbol{Type:INamedTypeSymbol{TypeArguments:[..,var last]}} property&&property.Name==table&&
                    SymbolEqualityComparer.Default.Equals(last,row)&&IsGenerated(definition,property)){targets.Add(property);}
            }
        }
    }
    /// <summary>生成されるキーの型の、同じ列を指すプロパティ。</summary>
    internal static void AddGeneratedKeys(HashSet<ISymbol> targets,Definition definition,INamedTypeSymbol row,string column){
        foreach(var type in row.GetTypeMembers()){
            foreach(var property in type.GetMembers(column).OfType<IPropertySymbol>().Where(item=>IsGenerated(definition,item))){targets.Add(property);}
        }
    }
    internal static Definition ResultColumn(Definition definition,CSharpCompilation compilation,IReadOnlyCollection<INamedTypeSymbol?> tableRows,string path,string column,string name,RenameTargets? found){
        if(DatabaseDesigner.QueryResultType(definition,compilation,path) is not INamedTypeSymbol row){
            throw new ManagementException("Unsupported","この列の名前は一覧から変えられません。ソースで直してください。");
        }
        if(tableRows.Contains(row,SymbolEqualityComparer.Default)){throw new ManagementException("Validation","この列は表の列です。表の側で名前を変えてください。");}
        if(row.GetMembers(column).OfType<IPropertySymbol>().SingleOrDefault(item=>!item.IsStatic&&item.PartialDefinitionPart is null) is not{} property||
            property.DeclaringSyntaxReferences.Length==0||IsGenerated(definition,property)){
            throw new ManagementException("Unsupported","この列の名前は一覧から変えられません。ソースで直してください。");
        }
        if(row.GetMembers(name).Length>0){throw new ManagementException("Conflict","同じ名前の列があります。");}
        var targets=new HashSet<ISymbol>(SymbolEqualityComparer.Default){property};
        // 位置指定の record では、引数の名前が列の名前になる。
        foreach(var parameter in row.InstanceConstructors.SelectMany(item=>item.Parameters).Where(item=>item.Name==column&&
            item.DeclaringSyntaxReferences.Any(reference=>reference.GetSyntax().Parent?.Parent is RecordDeclarationSyntax))){targets.Add(parameter);}
        found?.Set(compilation,targets,name);
        return Apply(definition,compilation,targets,name);
    }
    /// <summary>path が手続きでなければ null。</summary>
    internal static Definition? Procedure(Definition definition,CSharpCompilation compilation,string path,string name,RenameTargets? renaming){
        var separator=path.LastIndexOf('.');
        var schema=path[..Math.Max(0,separator)];
        var old=path[(separator+1)..];
        var found=definition.Source.Files.Where(SourceEditor.IsCSharp).SelectMany(file=>{
            var tree=compilation.SyntaxTrees.Single(item=>item.FilePath==file.Path);
            var model=compilation.GetSemanticModel(tree);
            // 手続きは、[Procedure] を付けたメソッドか、StoredProcedure<T> を返すメソッド・プロパティ。
            return tree.GetRoot().DescendantNodes().Where(node=>node is MethodDeclarationSyntax method&&method.Identifier.ValueText==old||
                    node is PropertyDeclarationSyntax property&&property.Identifier.ValueText==old)
                .Select(node=>model.GetDeclaredSymbol(node)!).Where(symbol=>
                    symbol is IMethodSymbol method&&method.GetAttributes().Any(attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.ProcedureAttribute")||
                    (symbol is IPropertySymbol property?property.Type:((IMethodSymbol)symbol).ReturnType) is INamedTypeSymbol{Name:"StoredProcedure",Arity:1} result&&
                    result.ContainingNamespace.ToDisplayString()=="Seamless.Database");
        }).ToArray();
        if(found.Length>1){
            found=found.Where(symbol=>(symbol as IMethodSymbol)?.Parameters.FirstOrDefault()?.Type.ToDisplayString() is{} receiver&&
                (receiver.EndsWith("."+schema+".IReader",StringComparison.Ordinal)||receiver.EndsWith("I"+schema.Replace(".","",StringComparison.Ordinal)+"Transaction",StringComparison.Ordinal))).ToArray();
        }
        if(found.Length==0){return null;}
        if(found.Length>1){throw new ManagementException("Validation","同じ名前の手続きが複数あり、対象を決められません。");}
        if(old==name){return definition;}
        if(found[0].ContainingType.GetMembers(name).Length>0){throw new ManagementException("Conflict","同じ名前の手続きかメンバーがあります。");}
        renaming?.Set(compilation,[found[0]],name);
        return Apply(definition,compilation,new(SymbolEqualityComparer.Default){found[0]},name);
    }
    private static Definition Apply(Definition definition,CSharpCompilation compilation,HashSet<ISymbol> targets,string name){
        var files=Rewrite(definition,compilation,targets,new(SymbolEqualityComparer.Default),name);
        var updated=definition with{Source=definition.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
        CheckErrors(compilation,updated);
        return updated;
    }
}
