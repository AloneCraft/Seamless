using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Seamless.Management.Server;

internal static class NameChangeBindings{
    internal sealed record Choice(Definition Definition,string Preview);
    internal sealed record Result(Definition Candidate,Choice? Short=null,Choice? Full=null){
        internal bool NeedsChoice=>this.Short is not null||this.Full is not null;
    }
    private sealed record Reference(SyntaxNode Node,SyntaxToken Anchor,ISymbol Symbol);
    private sealed record Change(SyntaxTree Tree,SyntaxNode Node,Reference Original,string Location,bool IntendedRename);

    internal static Result Analyze(Definition original,Definition candidate,Func<SourceSnapshot,CSharpCompilation> compile,
        (string Old,string New)? renamed=null){
        if(original.Source.Files.All(file=>candidate.Source.Files.Contains(file))){return new(candidate);}
        var before=compile(original.Source);
        var after=compile(candidate.Source);
        var oldNamespace=NamespaceOf(original.EntryType);
        var newNamespace=NamespaceOf(candidate.EntryType);
        (string Old,string New)? renamedRow=renamed is{} paths&&DatabaseDesigner.OwnedQueryResultType(original,before,paths.Old) is{} oldRow&&
            DatabaseDesigner.OwnedQueryResultType(candidate,after,paths.New) is{} newRow?(Identity(oldRow.OriginalDefinition),Identity(newRow.OriginalDefinition)):null;
        var changes=new List<Change>();
        foreach(var file in original.Source.Files.Where(SourceEditor.IsCSharp)){
            var path=file.Path;
            if(original.Source.Files.Length==1&&candidate.Source.Files.Length==1){path=candidate.Source.Files[0].Path;}
            // DB名を変えると主ファイルの名前だけが変わる。追加ファイルのパスは変わらない。
            else if(ReferenceEquals(file,original.Source.Files[0])&&ManagedDatabaseFiles.HasLayout(original)&&ManagedDatabaseFiles.HasLayout(candidate)){path=candidate.Source.Files[0].Path;}
            else if(renamed is{} rename&&!candidate.Source.Files.Any(item=>item.Path==path)){
                path=path.Replace("/"+rename.Old.Replace('.','/')+".cs","/"+rename.New.Replace('.','/')+".cs",StringComparison.Ordinal);
            }
            var oldTree=before.SyntaxTrees.Single(tree=>tree.FilePath==file.Path);
            var newTree=after.SyntaxTrees.SingleOrDefault(tree=>tree.FilePath==path);
            if(newTree is null){continue;}
            var root=newTree.GetRoot();
            var edits=newTree.GetChanges(oldTree);
            var oldModel=before.GetSemanticModel(oldTree);
            var newModel=after.GetSemanticModel(newTree);
            ILookup<(int,string),SyntaxNode>? byText=null;
            foreach(var reference in References(oldModel,oldTree.GetRoot())){
                var position=Translate(reference.Anchor.SpanStart,edits);
                var matched=position>=0&&position<root.FullSpan.End?root.FindToken(position).Parent?.AncestorsAndSelf()
                    .FirstOrDefault(node=>node.RawKind==reference.Node.RawKind&&Anchor(node).SpanStart==position):null;
                if(matched is null){
                    byText??=root.DescendantNodes().Where(node=>Anchor(node).RawKind!=0).ToLookup(node=>(node.RawKind,Text(node)));
                    var matches=byText[(reference.Node.RawKind,Text(reference.Node))].Take(2).ToArray();
                    if(matches.Length!=1){continue;}
                    matched=matches[0];
                }
                var next=Bound(newModel,matched);
                if(Same(reference.Symbol,next,oldNamespace,newNamespace,before,after,renamedRow:renamedRow)){continue;}
                var intended=renamed is{} names&&ReferenceName(reference.Node)==names.Old.Split('.')[^1]&&
                    IsDatabaseMember(reference.Symbol,oldNamespace,before);
                if(intended&&Same(reference.Symbol,next,oldNamespace,newNamespace,before,after,renamed,renamedRow)){continue;}
                var line=newTree.GetLineSpan(matched.Span).StartLinePosition.Line+1;
                changes.Add(new(newTree,matched,reference,$"{path} ({line}): {matched}",intended));
            }
        }
        if(changes.Count==0){return new(candidate);}
        // 表の改名などで残った参照は、元のDBメンバーを指していた場合だけ追従する。
        var intendedChanges=changes.Where(item=>item.IntendedRename).ToArray();
        if(intendedChanges.Length>0){
            var repaired=Rewrite(candidate,after,intendedChanges,oldNamespace,newNamespace,before,renamed,renamedRow,fullyQualified:true);
            if(repaired is not null){return Analyze(original,repaired.Definition,compile,renamed);}
        }
        var full=Rewrite(candidate,after,changes,oldNamespace,newNamespace,before,renamed,renamedRow,fullyQualified:true);
        var shortChoice=Rewrite(candidate,after,changes,oldNamespace,newNamespace,before,renamed,renamedRow,fullyQualified:false);
        if(full is null&&shortChoice is null){
            throw new ManagementException("Validation","名前の変更で次のC#の参照先が変わります。元の参照先を保つ自動修正ができません。\n"+
                string.Join("\n",changes.Select(item=>item.Location).Distinct(StringComparer.Ordinal).Take(8)));
        }
        return new(candidate,shortChoice,full);
    }

    private static Choice? Rewrite(Definition candidate,CSharpCompilation compilation,IReadOnlyList<Change> changes,
        string oldNamespace,string newNamespace,CSharpCompilation before,(string Old,string New)? renamed,(string Old,string New)? renamedRow,bool fullyQualified){
        var files=candidate.Source.Files.ToDictionary(file=>file.Path,StringComparer.Ordinal);
        var preview=new List<string>();
        foreach(var group in changes.GroupBy(item=>item.Tree)){
            var tree=group.Key;
            var root=(CompilationUnitSyntax)tree.GetRoot();
            var model=compilation.GetSemanticModel(tree);
            var usedNames=root.DescendantTokens().Where(token=>token.IsKind(SyntaxKind.IdentifierToken)).Select(token=>token.ValueText).ToHashSet(StringComparer.Ordinal);
            var aliases=new Dictionary<(BaseNamespaceDeclarationSyntax?,string),string>();
            var nodes=group.GroupBy(item=>item.Node).ToDictionary(items=>items.Key,items=>items.First());
            var annotations=nodes.ToDictionary(pair=>pair.Key,_=>new SyntaxAnnotation());
            var possible=true;
            var updated=root.ReplaceNodes(nodes.Keys,(node,current)=>{
                var change=nodes[node];
                SyntaxNode? result=null;
                if(change.IntendedRename&&renamed is{} names){
                    var token=Anchor(current);
                    var name=names.New.Split('.')[^1];
                    var id=SyntaxFacts.GetKeywordKind(name)==SyntaxKind.None?name:"@"+name;
                    if(token.ValueText==names.Old.Split('.')[^1]){result=current.ReplaceToken(token,SyntaxFactory.Identifier(token.LeadingTrivia,id,token.TrailingTrivia));}
                }else if(current is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} call&&
                    change.Original.Symbol is IMethodSymbol{ReducedFrom:{} method}&&method.Parameters[0].RefKind==RefKind.None&&
                    RemapType(method.ContainingType) is{} owner){
                    var type=TypeSyntaxFor(owner,node);
                    result=call.WithExpression(access.WithExpression(type).WithName(access.Name.WithoutLeadingTrivia()))
                        .WithArgumentList(call.ArgumentList.WithArguments(call.ArgumentList.Arguments.Insert(0,SyntaxFactory.Argument(access.Expression.WithoutLeadingTrivia()))));
                }else if(current is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax staticAccess} staticCall&&
                    change.Original.Symbol is IMethodSymbol{IsStatic:true,ReducedFrom:null} staticMethod&&
                    change.Original.Node is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Expression:SimpleNameSyntax}}&&
                    RemapType(staticMethod.ContainingType) is{} staticOwner){
                    var receiver=staticAccess.Expression.ContainsAnnotations?staticAccess.Expression:TypeSyntaxFor(staticOwner,node);
                    result=staticCall.WithExpression(staticAccess.WithExpression(receiver));
                }else if(current is SimpleNameSyntax&&change.Original.Symbol is INamedTypeSymbol originalType&&
                    CanQualify(node)&&RemapType(originalType) is{} ownerType){
                    result=TypeSyntaxFor(ownerType,node);
                }
                if(result is null){possible=false;return current;}
                result=result.WithTriviaFrom(current).WithAdditionalAnnotations(annotations[node]);
                preview.Add(change.Original.Node+" → "+result);
                return result;
            });
            if(!possible){return null;}
            if(aliases.Count>0){
                var scopes=aliases.GroupBy(item=>item.Key.Item1?.SpanStart).ToDictionary(group=>group.Key??-1,group=>group.ToArray());
                var positions=root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().ToArray();
                var rewrittenScopes=updated.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Zip(positions)
                    .Where(pair=>scopes.ContainsKey(pair.Second.SpanStart)).ToDictionary(pair=>pair.First,pair=>scopes[pair.Second.SpanStart]);
                updated=updated.ReplaceNodes(rewrittenScopes.Keys,(old,current)=>current.WithUsings(current.Usings.AddRange(Imports(rewrittenScopes[old]))));
                if(scopes.TryGetValue(-1,out var global)){updated=updated.WithUsings(updated.Usings.AddRange(Imports(global)));}
                preview.InsertRange(0,aliases.Select(item=>"using "+item.Value+" = "+item.Key.Item2+";"));
            }
            var nextTree=tree.WithRootAndOptions(updated,tree.Options);
            var checkedCompilation=compilation.ReplaceSyntaxTree(tree,nextTree);
            var checkedModel=checkedCompilation.GetSemanticModel(nextTree);
            var baselineErrors=model.GetDiagnostics().Where(item=>item.Severity==DiagnosticSeverity.Error).Select(item=>(item.Id,item.GetMessage())).ToHashSet();
            if(checkedModel.GetDiagnostics().Any(item=>item.Severity==DiagnosticSeverity.Error&&!baselineErrors.Contains((item.Id,item.GetMessage())))){return null;}
            foreach(var item in nodes){
                var result=nextTree.GetRoot().GetAnnotatedNodes(annotations[item.Key]).Single();
                if(!Same(item.Value.Original.Symbol,Bound(checkedModel,result),oldNamespace,newNamespace,before,checkedCompilation,
                    item.Value.IntendedRename?renamed:null,renamedRow)){return null;}
            }
            files[tree.FilePath]=files[tree.FilePath] with{Text=nextTree.GetText().ToString()};

            string? RemapType(INamedTypeSymbol type)=>type.TypeKind==TypeKind.Error||type.IsAnonymousType?null:
                Remap(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),oldNamespace,newNamespace,type.ContainingAssembly,before);
            NameSyntax TypeSyntaxFor(string qualified,SyntaxNode target){
                if(fullyQualified){return SyntaxFactory.ParseName(qualified);}
                var name=qualified[(qualified.LastIndexOf('.')+1)..];
                var shortSymbol=model.GetSpeculativeSymbolInfo(target.SpanStart,SyntaxFactory.ParseName(name),SpeculativeBindingOption.BindAsTypeOrNamespace).Symbol;
                if(shortSymbol?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)==qualified&&
                    !model.LookupSymbols(target.SpanStart,name:name).Any(symbol=>symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol)){return SyntaxFactory.ParseName(name);}
                var scope=target.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
                if(!aliases.TryGetValue((scope,qualified),out var alias)){
                    var stem="Linq"+new string(name.TakeWhile(SyntaxFacts.IsIdentifierPartCharacter).ToArray());
                    alias=stem;var index=2;
                    while(!usedNames.Add(alias)||model.LookupSymbols(target.SpanStart,name:alias).Length>0){alias=stem+index++;}
                    aliases.Add((scope,qualified),alias);
                }
                return SyntaxFactory.IdentifierName(alias);
            }
            IEnumerable<UsingDirectiveSyntax> Imports(IEnumerable<KeyValuePair<(BaseNamespaceDeclarationSyntax?,string),string>> items)=>items.Select(item=>
                ((CompilationUnitSyntax)SyntaxFactory.ParseCompilationUnit("using "+item.Value+" = "+item.Key.Item2+";"+SourceNewLine.Of(files[tree.FilePath].Text))).Usings.Single()
                    .WithLeadingTrivia(SyntaxFactory.EndOfLine(SourceNewLine.Of(files[tree.FilePath].Text))));
        }
        var source=candidate.Source with{Files=candidate.Source.Files.Select(file=>files[file.Path]).ToArray()};
        return new(candidate with{Source=source},string.Join("\n",preview));
    }

    private static IEnumerable<Reference> References(SemanticModel model,SyntaxNode root){
        foreach(var node in root.DescendantNodes()){
            var anchor=Anchor(node);
            if(anchor.RawKind==0||Bound(model,node) is not{} symbol){continue;}
            if(node is SimpleNameSyntax&&symbol is not (INamedTypeSymbol or IPropertySymbol)){continue;}
            yield return new(node,anchor,symbol);
        }
    }
    private static ISymbol? Bound(SemanticModel model,SyntaxNode node)=>node is QueryClauseSyntax query
        ?model.GetQueryClauseInfo(query).OperationInfo.Symbol:model.GetSymbolInfo(node).Symbol;
    private static SyntaxToken Anchor(SyntaxNode node)=>node switch{
        InvocationExpressionSyntax invocation=>invocation.ArgumentList.OpenParenToken,
        SimpleNameSyntax name=>name.Identifier,
        QueryClauseSyntax or SelectOrGroupClauseSyntax=>node.GetFirstToken(),
        _=>default
    };
    private static string? ReferenceName(SyntaxNode node)=>node switch{
        SimpleNameSyntax name=>name.Identifier.ValueText,
        InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access}=>access.Name.Identifier.ValueText,
        _=>null
    };
    private static bool CanQualify(SyntaxNode node)=>node.Parent switch{
        QualifiedNameSyntax qualified=>qualified.Left==node,
        AliasQualifiedNameSyntax=>false,
        MemberAccessExpressionSyntax access=>access.Expression==node,
        _=>true
    };
    private static string Text(SyntaxNode node)=>string.Concat(node.DescendantTokens().Select(item=>item.Text));
    private static int Translate(int position,IList<TextChange> edits){
        var result=position;
        foreach(var edit in edits){
            if(position<edit.Span.Start){break;}
            if(position<edit.Span.End){return -1;}
            result+=(edit.NewText?.Length??0)-edit.Span.Length;
        }
        return result;
    }
    private static bool IsDatabaseMember(ISymbol symbol,string ns,CSharpCompilation compilation)=>
        SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly,compilation.Assembly)&&
        symbol.ContainingNamespace?.ToDisplayString() is{} value&&(value==ns||value.StartsWith(ns+".",StringComparison.Ordinal));
    private static bool Same(ISymbol before,ISymbol? after,string oldNamespace,string newNamespace,CSharpCompilation oldCompilation,CSharpCompilation newCompilation,
        (string Old,string New)? renamed=null,(string Old,string New)? renamedRow=null){
        if(after is null||before.Kind!=after.Kind){return false;}
        if(before is IMethodSymbol oldMethod&&after is IMethodSymbol newMethod){
            if(!SameArguments(oldMethod.TypeArguments,newMethod.TypeArguments)){return false;}
            before=(oldMethod.ReducedFrom??oldMethod).OriginalDefinition;
            after=(newMethod.ReducedFrom??newMethod).OriginalDefinition;
        }
        if(before is INamedTypeSymbol oldType&&after is INamedTypeSymbol newType){
            if(!SameArguments(oldType.TypeArguments,newType.TypeArguments)){return false;}
            before=oldType.OriginalDefinition;after=newType.OriginalDefinition;
        }
        var oldAssembly=before.ContainingAssembly;
        var source=SymbolEqualityComparer.Default.Equals(oldAssembly,oldCompilation.Assembly);
        if(source!=SymbolEqualityComparer.Default.Equals(after.ContainingAssembly,newCompilation.Assembly)||!source&&oldAssembly?.Identity!=after.ContainingAssembly?.Identity){return false;}
        var identity=Identity(before);
        if(source&&before is INamedTypeSymbol&&renamedRow is{} row&&identity==row.Old&&Identity(after)==row.New){return true;}
        var old=Remap(identity,oldNamespace,newNamespace,oldAssembly,oldCompilation);
        if(renamed is{} names&&before.Name==names.Old.Split('.')[^1]){
            var next=names.New.Split('.')[^1];
            old=Remap(Identity(before.OriginalDefinition),oldNamespace,newNamespace,oldAssembly,oldCompilation);
            return after.Name==next&&old.Replace("."+before.Name,"."+next,StringComparison.Ordinal)==Identity(after.OriginalDefinition);
        }
        return old==Identity(after);

        bool SameArguments(System.Collections.Immutable.ImmutableArray<ITypeSymbol> left,System.Collections.Immutable.ImmutableArray<ITypeSymbol> right)=>
            left.Length==right.Length&&left.Zip(right).All(pair=>Same(pair.First,pair.Second,oldNamespace,newNamespace,oldCompilation,newCompilation,renamedRow:renamedRow));
    }
    private static string Identity(ISymbol symbol)=>symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
    private static string NamespaceOf(string entry)=>entry[..Math.Max(0,entry.LastIndexOf('.'))];
    private static string Remap(string text,string oldNamespace,string newNamespace,IAssemblySymbol? assembly,CSharpCompilation compilation)=>
        oldNamespace.Length>0&&oldNamespace!=newNamespace&&SymbolEqualityComparer.Default.Equals(assembly,compilation.Assembly)
            ?text.Replace(oldNamespace+".",newNamespace+".",StringComparison.Ordinal):text;
}
