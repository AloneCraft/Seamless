using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management;

public sealed record CodeCompletionItem(string DisplayText,string InsertText,string Kind){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DeclaredProperty{get;init;}
}
public sealed record CodeCompletionResult(string SourceHash,string Path,int Start,int Length,CodeCompletionItem[] Items,bool Limited=false,string? UnavailableReason=null);
internal sealed record ConstructorHint(string Type,string[] Parameters,int ActiveParameter,bool FromReturnType);
internal sealed record CodeQuickFix(string Title,int Start,int Length,string Insert,string Before,string After);
internal sealed record IdentifierHint(int Start,int Length,string? Declaration,string? Explanation,string? Kind);

/// <summary>許可済みメタデータと入力ソースだけを用いる意味解析補完。実行や成果物の生成は行わない。</summary>
public sealed class CSharpCodeCompletion{
    public const int MaximumItems=100;
    private readonly MetadataReference[] references;

    public CSharpCodeCompletion(IEnumerable<MetadataReference>? references=null){
        this.references=references?.ToArray()??SourceEditor.PlatformReferences();
    }

    public CodeCompletionResult Complete(SourceSnapshot source,string path,int position,CancellationToken cancellationToken=default)=>
        this.Complete(source,path,position,null,cancellationToken);

    internal CodeCompletionResult Complete(SourceSnapshot source,string path,int position,Func<SourceSnapshot,CSharpCompilation>? compileSchema,CancellationToken cancellationToken){
        cancellationToken.ThrowIfCancellationRequested();
        source=source.Freeze();
        SourceEditor.Validate(source);
        var file=source.Files.SingleOrDefault(file=>file.Path==path)??throw new ManagementException("InvalidRequest","対象ソースがありません。");
        if(position<0||position>file.Text.Length){throw new ManagementException("InvalidRequest","補完位置が不正です。");}
        var start=position;
        while(start>0&&SyntaxFacts.IsIdentifierPartCharacter(file.Text[start-1])){start--;}
        if(start>0&&file.Text[start-1]=='@'){start--;}
        var end=position;
        while(end<file.Text.Length&&SyntaxFacts.IsIdentifierPartCharacter(file.Text[end])){end++;}
        var hash=source.Hash();
        var prefix=file.Text[start..position].TrimStart('@');
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]);
        var original=CSharpSyntaxTree.ParseText(file.Text,options,path,cancellationToken:cancellationToken);
        var root=original.GetRoot(cancellationToken);
        if(IsNonCode(root,position)){
            return new(hash,path,start,end-start,[],UnavailableReason:"コメントまたは文字列の中です。");
        }
        // 未入力の識別子を構文上の名前として束縛し、末尾のドットでも同じ解析経路を使う。
        const string placeholder="__seamless_completion__";
        var text=file.Text.Remove(start,end-start).Insert(start,placeholder);
        SyntaxTree tree;
        CSharpCompilation compilation;
        if(compileSchema is null){
            tree=CSharpSyntaxTree.ParseText(text,options,path,cancellationToken:cancellationToken);
            var trees=source.Files.Where(SourceEditor.IsCSharp).Select(item=>item.Path==path?tree:CSharpSyntaxTree.ParseText(item.Text,options,item.Path,cancellationToken:cancellationToken));
            compilation=CSharpCompilation.Create("ManagementCompletion",trees,this.references,new(OutputKind.DynamicallyLinkedLibrary,nullableContextOptions:NullableContextOptions.Enable));
        }else{
            var edited=source with{Files=source.Files.Select(item=>item.Path==path?item with{Text=text}:item).ToArray()};
            compilation=compileSchema(edited);
            tree=compilation.SyntaxTrees.Single(item=>item.FilePath==path);
        }
        var model=compilation.GetSemanticModel(tree);
        var name=tree.GetRoot(cancellationToken).FindToken(start).Parent;
        INamespaceOrTypeSymbol? container=null;
        bool? staticOnly=null;
        SyntaxNode? receiver=null;
        if(name?.Parent is MemberAccessExpressionSyntax access&&access.Name.SpanStart==start){receiver=access.Expression;}
        else if(name?.Parent is MemberBindingExpressionSyntax binding&&binding.Name.SpanStart==start){receiver=binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression;}
        else if(name?.Parent is QualifiedNameSyntax qualified&&qualified.Right.SpanStart==start){receiver=qualified.Left;}
        else if(name?.Parent is AliasQualifiedNameSyntax alias&&alias.Name.SpanStart==start){
            var symbol=model.GetAliasInfo(alias.Alias,cancellationToken);
            if(alias.Alias.Identifier.ValueText=="global"){container=compilation.GlobalNamespace;}
            else{container=symbol?.Target as INamespaceOrTypeSymbol;}
            staticOnly=true;
        }
        if(receiver is not null){
            var symbol=model.GetSymbolInfo(receiver,cancellationToken).Symbol;
            if(symbol is IAliasSymbol aliasSymbol){symbol=aliasSymbol.Target;}
            if(symbol is INamespaceOrTypeSymbol namespaceOrType){container=namespaceOrType;staticOnly=true;}
            else{
                container=model.GetTypeInfo(receiver,cancellationToken).Type;staticOnly=false;
                if(compileSchema is not null&&symbol is IParameterSymbol parameter&&
                    ProjectionSourceRow(parameter,model,cancellationToken) is{} sourceRow){container=sourceRow;}
                if(symbol is IRangeVariableSymbol range&&RangeSource(range,cancellationToken) is{} sourceClause){
                    if(model.GetSymbolInfo(sourceClause.Expression,cancellationToken).Symbol is ITypeSymbol){
                        var reason=compileSchema is null?"クエリの in には、行の集合を指定してください。"
                            :"クエリの in には、行の集合を指定してください。DB直下のテーブルは q.テーブル名（例：q.t1）で参照できます。";
                        return new(hash,path,start,end-start,[],UnavailableReason:reason);
                    }
                    if(compileSchema is not null&&sourceClause.ExplicitType is null&&
                        model.GetTypeInfo(sourceClause.Expression,cancellationToken).Type is INamedTypeSymbol collection&&
                        compilation.GetTypeByMetadataName("Seamless.Collections.ISet`1") is{} set&&
                        collection.AllInterfaces.Prepend(collection).FirstOrDefault(type=>
                            SymbolEqualityComparer.Default.Equals(type.OriginalDefinition,set)) is{} rows){
                        // 未完成の select 式を束縛し直すと、Roslyn が行型の暗黙変換先を採用することがある。
                        container=rows.TypeArguments[0];
                    }
                }
            }
        }
        if((receiver is not null||staticOnly==true)&&(container is null||container is ITypeSymbol{TypeKind:TypeKind.Error})){
            var union=receiver is InvocationExpressionSyntax call&&UnionAccess(call) is not null;
            return new(hash,path,start,end-start,[],UnavailableReason:union
                ?"Union の戻り型を解決できません。両側の行型を確認してください。Ctrl+. で修正候補を確認できます。"
                :"対象の型または名前空間を解決できません。");
        }
        var symbols=model.LookupSymbols(start,container,includeReducedExtensionMethods:true);
        var files=source.Files.Select((file,index)=>(file.Path,index)).ToDictionary(item=>item.Path,item=>item.index,StringComparer.Ordinal);
        foreach(var generated in compilation.SyntaxTrees.Where(tree=>SourceEditor.IsGeneratedRelationalPath(tree.FilePath))){
            files.TryAdd(generated.FilePath,files.Count);
        }
        var expectedType=name is ExpressionSyntax expression?model.GetTypeInfo(expression,cancellationToken).ConvertedType:null;
        var items=new Dictionary<(string,string),(CodeCompletionItem Item,(int File,int Offset) Declaration,int Rank,bool ObjectMember,bool TypeMatch)>();
        if(receiver is null&&tree.GetRoot(cancellationToken).DescendantNodes().OfType<QueryBodySyntax>().Any(body=>
            body.SelectOrGroup is SelectClauseSyntax{SelectKeyword.IsMissing:true} select&&select.SpanStart==start)){
            foreach(var keyword in new[]{"from","let","where","join","orderby","select","group"}){
                var rank=CompletionRank(keyword,prefix);
                if(rank==int.MaxValue){continue;}
                var item=new CodeCompletionItem(keyword,keyword,"Keyword");
                items.TryAdd((keyword,item.Kind),(item,(int.MaxValue,int.MaxValue),rank,false,false));
            }
        }
        foreach(var symbol in symbols){
            cancellationToken.ThrowIfCancellationRequested();
            if(!CanSuggest(symbol,staticOnly)){continue;}
            if(symbol is ILocalSymbol&&symbol.Locations.Any(location=>location.SourceTree==tree&&location.SourceSpan.Start>=start)){continue;}
            string? sqlName=null;
            if(compileSchema is not null&&symbol is IPropertySymbol or IMethodSymbol){
                sqlName=ImportedSqlName(symbol);
            }
            var rank=Math.Min(CompletionRank(symbol.Name,prefix),CompletionRank(sqlName,prefix));
            if(rank==int.MaxValue){continue;}
            var insertion=symbol.Name;
            if(SyntaxFacts.GetKeywordKind(insertion)!=SyntaxKind.None||SyntaxFacts.GetContextualKeywordKind(insertion)!=SyntaxKind.None){insertion="@"+insertion;}
            var declaration=PropertyDeclarationOrder(symbol,container,files);
            var rangeType=symbol is IRangeVariableSymbol range?RangeType(range,model,cancellationToken):null;
            var detail=rangeType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)??symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            if(sqlName is not null&&sqlName!=symbol.Name){detail+=" · SQL "+sqlName;}
            var item=new CodeCompletionItem(detail,insertion,symbol.Kind.ToString()){
                DeclaredProperty=declaration.File!=int.MaxValue
            };
            var key=(symbol.Name,item.Kind);
            if(!items.TryGetValue(key,out var existing)||declaration.CompareTo(existing.Declaration)<0){
                var actualType=symbol switch{
                    ILocalSymbol local=>local.Type,IParameterSymbol parameter=>parameter.Type,IPropertySymbol property=>property.Type,
                    IFieldSymbol field=>field.Type,IMethodSymbol method=>method.ReturnType,IRangeVariableSymbol=>rangeType,_=>null
                };
                var typeMatch=expectedType is{TypeKind:not TypeKind.Error}&&actualType is not null&&compilation.ClassifyConversion(actualType,expectedType).IsImplicit;
                items[key]=(item,declaration,rank,symbol.ContainingType?.SpecialType==SpecialType.System_Object,typeMatch);
            }
        }
        if(compileSchema is not null&&receiver is null&&name is IdentifierNameSyntax identifier&&
            !SyntaxFacts.IsInTypeOnlyContext(identifier)&&model.LookupSymbols(start,name:"q").FirstOrDefault() is
                IParameterSymbol{Type:INamedTypeSymbol{Name:"IReader"} reader}){
            foreach(var member in model.LookupSymbols(start,reader,includeReducedExtensionMethods:true)){
                if(member is not (IPropertySymbol or IMethodSymbol)||!CanSuggest(member,false)||
                    member.ContainingType?.SpecialType==SpecialType.System_Object){continue;}
                var rank=CompletionRank(member.Name,prefix);
                if(rank==int.MaxValue){continue;}
                var insertion=SyntaxFacts.GetKeywordKind(member.Name)==SyntaxKind.None?member.Name:"@"+member.Name;
                var item=new CodeCompletionItem(member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    "q."+insertion,member.Kind.ToString());
                items.TryAdd((item.InsertText,item.Kind),(item,(int.MaxValue,int.MaxValue),rank,false,true));
            }
        }
        if(receiver is null&&name?.Parent is ArgumentSyntax{Parent:ArgumentListSyntax{Parent:InvocationExpressionSyntax invocation} arguments} argument&&argument.NameColon is null){
            var used=arguments.Arguments.Where(item=>item.NameColon is not null)
                .Select(item=>item.NameColon!.Name.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            foreach(var method in model.GetMemberGroup(invocation.Expression,cancellationToken).OfType<IMethodSymbol>()){
                foreach(var parameter in method.Parameters){
                    if(used.Contains(parameter.Name)){continue;}
                    var rank=CompletionRank(parameter.Name,prefix);
                    if(rank==int.MaxValue){continue;}
                    var insertion=parameter.Name;
                    if(SyntaxFacts.GetKeywordKind(insertion)!=SyntaxKind.None){insertion="@"+insertion;}
                    var item=new CodeCompletionItem(parameter.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),insertion+": ","NamedArgument");
                    items.TryAdd((parameter.Name,item.Kind),(item,(int.MaxValue,int.MaxValue),rank,false,true));
                }
            }
        }
        var ordered=items.Values.OrderBy(candidate=>candidate.Declaration)
            .ThenBy(candidate=>candidate.ObjectMember)
            .ThenBy(candidate=>candidate.Item.Kind is "Local" or "Parameter" or "RangeVariable"?0:1)
            .ThenBy(candidate=>candidate.Rank).ThenByDescending(candidate=>candidate.TypeMatch)
            .ThenBy(candidate=>candidate.Item.InsertText,StringComparer.Ordinal).ThenBy(candidate=>candidate.Item.Kind,StringComparer.Ordinal)
            .Take(MaximumItems+1).Select(candidate=>candidate.Item).ToArray();
        return new(hash,path,start,end-start,ordered.Take(MaximumItems).ToArray(),ordered.Length>MaximumItems);
    }

    internal static int CompletionRank(string? name,string prefix){
        if(name is null){return int.MaxValue;}
        if(name.Equals(prefix,StringComparison.Ordinal)){return 0;}
        if(name.StartsWith(prefix,StringComparison.Ordinal)){return 1;}
        if(name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)){return 2;}
        var head=0;
        for(var index=0;index<name.Length&&head<prefix.Length;index++){
            if((index==0||char.IsUpper(name[index])||name[index-1]=='_')&&
                char.ToUpperInvariant(name[index])==char.ToUpperInvariant(prefix[head])){head++;}
        }
        if(head==prefix.Length){return 3;}
        return int.MaxValue;
    }

    private static string? ImportedSqlName(ISymbol symbol){
        if(symbol.DeclaringSyntaxReferences.Length>0&&!symbol.DeclaringSyntaxReferences.Any(reference=>reference.GetSyntax() switch{
            PropertyDeclarationSyntax{AttributeLists.Count:>0} or MethodDeclarationSyntax{AttributeLists.Count:>0} or ParameterSyntax{AttributeLists.Count:>0}=>true,
            _=>false
        })){return null;}
        // [名前] SQL の名前が識別子と違うときだけ SqlName を付ける。
        return symbol.GetAttributes().FirstOrDefault(static attribute=>attribute.AttributeClass?.ToDisplayString()=="Seamless.Database.SqlNameAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;
    }

    private static ITypeSymbol? ProjectionSourceRow(IParameterSymbol parameter,SemanticModel model,CancellationToken cancellation){
        if(parameter.Ordinal!=0||parameter.DeclaringSyntaxReferences.SingleOrDefault()?.GetSyntax(cancellation) is not ParameterSyntax{Type:null} syntax||
            syntax.Ancestors().OfType<LambdaExpressionSyntax>().FirstOrDefault() is not{} lambda||
            lambda.Parent?.Parent?.Parent is not InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Select"} access} call||
            model.GetSymbolInfo(call,cancellation).Symbol is not null||
            model.GetTypeInfo(access.Expression,cancellation).Type is not INamedTypeSymbol collection||
            model.Compilation.GetTypeByMetadataName("Seamless.Collections.ISet`1") is not{} set){return null;}
        return collection.AllInterfaces.Prepend(collection)
            .FirstOrDefault(type=>SymbolEqualityComparer.Default.Equals(type.OriginalDefinition,set))?.TypeArguments[0];
    }

    private static ITypeSymbol? RangeType(IRangeVariableSymbol range,SemanticModel model,CancellationToken cancellation){
        foreach(var reference in range.DeclaringSyntaxReferences){
            if(reference.GetSyntax(cancellation) is LetClauseSyntax let){return model.GetTypeInfo(let.Expression,cancellation).Type;}
        }
        if(RangeSource(range,cancellation) is not{} source){return null;}
        if(source.ExplicitType is{} explicitType){return model.GetTypeInfo(explicitType,cancellation).Type;}
        var sequence=model.GetTypeInfo(source.Expression,cancellation).Type;
        if(sequence is IArrayTypeSymbol array){return array.ElementType;}
        return sequence is INamedTypeSymbol named
            ?named.AllInterfaces.Prepend(named).FirstOrDefault(type=>type.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T)?.TypeArguments[0]
            :null;
    }
    private static (ExpressionSyntax Expression,TypeSyntax? ExplicitType)? RangeSource(IRangeVariableSymbol range,CancellationToken cancellationToken){
        foreach(var reference in range.DeclaringSyntaxReferences){
            switch(reference.GetSyntax(cancellationToken)){
                case FromClauseSyntax from:return(from.Expression,from.Type);
                case JoinClauseSyntax join:return(join.InExpression,join.Type);
            }
        }
        return null;
    }

    private static (int File,int Offset) PropertyDeclarationOrder(ISymbol symbol,INamespaceOrTypeSymbol? receiver,IReadOnlyDictionary<string,int> files){
        var order=(File:int.MaxValue,Offset:int.MaxValue);
        if(symbol is not IPropertySymbol property||receiver is not ITypeSymbol||
            !SymbolEqualityComparer.Default.Equals(property.ContainingType,receiver)){return order;}
        foreach(var location in (property.PartialDefinitionPart??property).Locations){
            if(location.IsInSource&&location.SourceTree is{} tree&&files.TryGetValue(tree.FilePath,out var file)){
                var candidate=(file,location.SourceSpan.Start);
                if(candidate.CompareTo(order)<0){order=candidate;}
            }
        }
        return order;
    }

    public SourceSnapshot Apply(SourceSnapshot latest,CodeCompletionResult result,int itemIndex){
        if(itemIndex<0||itemIndex>=result.Items.Length){throw new ManagementException("InvalidRequest","補完候補が不正です。");}
        return SourceEditor.ApplyChecked(latest,new(result.SourceHash,result.Path,result.Start,result.Length,result.Items[itemIndex].InsertText));
    }

    internal IdentifierHint? Hover(SourceSnapshot source,string path,int position,Func<SourceSnapshot,CSharpCompilation> compileSchema){
        SourceEditor.Validate(source);
        var file=source.Files.Single(item=>item.Path==path);
        if(position<0||position>=file.Text.Length){return null;}
        var compilation=compileSchema(source);
        var tree=compilation.SyntaxTrees.Single(item=>item.FilePath==path);
        var root=tree.GetRoot();
        if(IsNonCode(root,position)){return null;}
        var token=root.FindToken(position);
        if(!token.Span.Contains(position)||!token.IsKind(SyntaxKind.IdentifierToken)||token.Parent is not{} node){return null;}
        var model=compilation.GetSemanticModel(tree);
        var name=node as SimpleNameSyntax;
        var symbol=name is null?null:model.GetSymbolInfo(name).Symbol;
        if(symbol is null&&node is ParameterSyntax or VariableDeclaratorSyntax or MemberDeclarationSyntax){symbol=model.GetDeclaredSymbol(node);}
        var displayFormat=symbol is IParameterSymbol or ILocalSymbol
            ?SymbolDisplayFormat.FullyQualifiedFormat
                .WithParameterOptions(SymbolDisplayFormat.MinimallyQualifiedFormat.ParameterOptions)
                .WithLocalOptions(SymbolDisplayFormat.MinimallyQualifiedFormat.LocalOptions)
                .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier)
            :SymbolDisplayFormat.MinimallyQualifiedFormat;
        var declaration=symbol?.ToDisplayString(displayFormat);
        var receiver=name?.Parent is MemberAccessExpressionSyntax access&&access.Name==name?model.GetTypeInfo(access.Expression).Type:null;
        string? explanation=null;
        if(symbol is null&&receiver is not null&&receiver.TypeKind!=TypeKind.Error){
            explanation=$"`{receiver.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}` 型の値から `{token.ValueText}` を参照しています。";
        }
        var creation=node.Ancestors().OfType<ImplicitObjectCreationExpressionSyntax>().FirstOrDefault();
        var lambda=creation?.Parent as LambdaExpressionSyntax;
        if(creation is null&&node.AncestorsAndSelf().OfType<LambdaExpressionSyntax>().FirstOrDefault()?.Body is ImplicitObjectCreationExpressionSyntax body){
            creation=body;lambda=(LambdaExpressionSyntax)body.Parent!;
        }
        if(creation is not null&&lambda is not null&&ProjectionResultType(creation,model,CancellationToken.None) is{} projection&&
            ProjectionRepair(creation,projection,model) is{} repair&&
            VerifyRepair(source,path,repair,creation.Ancestors().OfType<ReturnStatementSyntax>().First(),model,null)){
            explanation="型を省略した new から Select の結果型を推論できません。Ctrl+. で修正候補を確認できます。";
        }
        return declaration is null&&explanation is null?null:new(token.SpanStart,token.Span.Length,declaration,explanation,symbol?.Kind.ToString());
    }

    internal ConstructorHint[] Constructors(SourceSnapshot source,string path,int position,Func<SourceSnapshot,CSharpCompilation>? compileSchema,CancellationToken cancellation,bool includeMethods=false){
        SourceEditor.Validate(source);
        var file=source.Files.Single(item=>item.Path==path);
        if(position<=0||position>file.Text.Length){return [];}
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]);
        var tree=CSharpSyntaxTree.ParseText(file.Text,options,path,cancellationToken:cancellation);
        var root=tree.GetRoot(cancellation);
        ArgumentListSyntax? Arguments(SyntaxNode node)=>node.FindToken(position-1).Parent?.AncestorsAndSelf().OfType<ArgumentListSyntax>()
            .FirstOrDefault(list=>(list.Parent is BaseObjectCreationExpressionSyntax||includeMethods&&list.Parent is InvocationExpressionSyntax)&&list.OpenParenToken.Span.End<=position&&
                (list.CloseParenToken.IsMissing||position<=list.CloseParenToken.SpanStart));
        if(IsNonCode(root,position)||Arguments(root) is not{} arguments){return [];}
        CSharpCompilation compilation;
        if(compileSchema is null){
            var trees=source.Files.Where(SourceEditor.IsCSharp).Select(item=>item.Path==path?tree:CSharpSyntaxTree.ParseText(item.Text,options,item.Path,cancellationToken:cancellation));
            compilation=CSharpCompilation.Create("ManagementSignature",trees,this.references,new(OutputKind.DynamicallyLinkedLibrary));
        }else{
            compilation=compileSchema(source);
            tree=compilation.SyntaxTrees.Single(item=>item.FilePath==path);
            arguments=Arguments(tree.GetRoot(cancellation))!;
        }
        var model=compilation.GetSemanticModel(tree);
        if(arguments?.Parent is InvocationExpressionSyntax invocation){
            var info=model.GetSymbolInfo(invocation,cancellation);
            var argumentIndex=arguments.Arguments.GetSeparators().Count(token=>token.SpanStart<position);
            var argumentName=arguments.Arguments.ElementAtOrDefault(argumentIndex)?.NameColon?.Name.Identifier.ValueText;
            return model.GetMemberGroup(invocation.Expression,cancellation).Concat(info.CandidateSymbols)
                .OfType<IMethodSymbol>().Distinct<IMethodSymbol>(SymbolEqualityComparer.Default)
                .OrderByDescending(method=>SymbolEqualityComparer.Default.Equals(method,info.Symbol))
                .ThenByDescending(method=>argumentIndex<method.Parameters.Length||method.Parameters.LastOrDefault()?.IsParams==true)
                .Take(8).Select(method=>new ConstructorHint(method.Name,
                    method.Parameters.Select(parameter=>parameter.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)).ToArray(),
                    argumentName is not null?Array.FindIndex(method.Parameters.ToArray(),parameter=>parameter.Name==argumentName)
                        :method.Parameters.LastOrDefault()?.IsParams==true?Math.Min(argumentIndex,method.Parameters.Length-1):argumentIndex,false)).ToArray();
        }
        if(arguments?.Parent is not BaseObjectCreationExpressionSyntax creation){return [];}
        var resolved=model.GetSymbolInfo(creation,cancellation).Symbol as IMethodSymbol;
        var bound=model.GetTypeInfo(creation,cancellation);
        var type=(bound.Type??bound.ConvertedType) as INamedTypeSymbol;
        if(creation is ObjectCreationExpressionSyntax explicitCreation){
            type=model.GetTypeInfo(explicitCreation.Type,cancellation).Type as INamedTypeSymbol;
        }
        var fromReturnType=false;
        if((type is null||type.TypeKind==TypeKind.Error)&&creation is ImplicitObjectCreationExpressionSyntax){
            type=ProjectionResultType(creation,model,cancellation);
            fromReturnType=type is not null;
        }
        if(type is null||type.TypeKind==TypeKind.Error){return [];}
        var argument=arguments.Arguments.GetSeparators().Count(token=>token.SpanStart<position);
        var named=arguments.Arguments.ElementAtOrDefault(argument)?.NameColon?.Name.Identifier.ValueText;
        ISymbol within=compilation.Assembly;
        if(model.GetEnclosingSymbol(position,cancellation)?.ContainingType is{} enclosing){within=enclosing;}
        var positionalRecord=type.IsRecord&&type.TypeKind==TypeKind.Struct&&type.DeclaringSyntaxReferences.Any(reference=>
            reference.GetSyntax(cancellation) is RecordDeclarationSyntax{ParameterList.Parameters.Count:>0});
        return type.InstanceConstructors.Where(method=>compilation.IsSymbolAccessibleWithin(method,within)&&
                !(positionalRecord&&method.IsImplicitlyDeclared&&method.Parameters.IsEmpty))
            .OrderByDescending(method=>SymbolEqualityComparer.Default.Equals(method,resolved))
            .ThenByDescending(method=>argument<method.Parameters.Length||method.Parameters.LastOrDefault()?.IsParams==true)
            .ThenBy(method=>method.Parameters.Length).Take(8).Select(method=>{
                var active=argument;
                if(named is not null){active=Array.FindIndex(method.Parameters.ToArray(),parameter=>parameter.Name==named);}
                else if(active>=method.Parameters.Length&&method.Parameters.LastOrDefault()?.IsParams==true){active=method.Parameters.Length-1;}
                return new ConstructorHint(type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    method.Parameters.Select(parameter=>parameter.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)).ToArray(),active,fromReturnType);
            }).ToArray();
    }

    internal CodeQuickFix[] QuickFixes(SourceSnapshot source,string path,int position,Func<SourceSnapshot,CSharpCompilation> compileSchema,Func<SourceSnapshot,bool> validates){
        SourceEditor.Validate(source);
        var compilation=compileSchema(source);
        var tree=compilation.SyntaxTrees.Single(item=>item.FilePath==path);
        var root=tree.GetRoot();
        if(position<0||position>=root.FullSpan.End||IsNonCode(root,position)){return [];}
        var model=compilation.GetSemanticModel(tree);
        var token=root.FindToken(position);
        var statement=token.Parent?.AncestorsAndSelf().FirstOrDefault(node=>node is StatementSyntax or ArrowExpressionClauseSyntax);
        if(statement is null){return [];}
        var originalModel=model;
        var trailingDot=statement is ReturnStatementSyntax{
            Expression:MemberAccessExpressionSyntax{Expression:InvocationExpressionSyntax unfinished,Name.IsMissing:true} member
        }&&UnionAccess(unfinished) is not null?member.OperatorToken.SpanStart:-1;
        if(trailingDot>=0){
            // 入力途中の末尾のピリオドだけを除いて束縛する。元ソース上の位置は保つ。
            var probe=tree.WithChangedText(tree.GetText().WithChanges(new Microsoft.CodeAnalysis.Text.TextChange(new(trailingDot,1)," ")));
            model=compilation.ReplaceSyntaxTree(tree,probe).GetSemanticModel(probe);
            statement=probe.GetRoot().FindToken(statement.SpanStart).Parent?.FirstAncestorOrSelf<ReturnStatementSyntax>();
        }
        if(statement is null||statement.ContainsDiagnostics){return [];}
        var candidates=new List<CodeQuickFix>();
        if(statement is ReturnStatementSyntax{Expression:InvocationExpressionSyntax union}&&UnionAccess(union) is{} unionAccess&&
            (union.Span.Contains(position)||trailingDot>=0&&position>=union.Span.End&&position<=trailingDot+1)&&
            UnionRepair(union,unionAccess,model,tree,trailingDot) is{} unionRepair){
            candidates.Add(unionRepair);
        }
        if(trailingDot>=0){return candidates.Where(candidate=>VerifyRepair(source,path,candidate,statement,originalModel,validates)).ToArray();}
        var errors=model.GetDiagnostics(statement.Span).Where(item=>item.Severity==DiagnosticSeverity.Error&&
            position>=item.Location.SourceSpan.Start&&position<=item.Location.SourceSpan.End).ToArray();
        if(errors.Length>0&&statement is ReturnStatementSyntax{Expression:InvocationExpressionSyntax call}&&
            call.ArgumentList.Arguments is [{Expression:LambdaExpressionSyntax{Body:ImplicitObjectCreationExpressionSyntax creation}}]&&
            ProjectionResultType(creation,model,CancellationToken.None) is{} projection&&ProjectionRepair(creation,projection,model) is{} typeRepair){
            candidates.Add(typeRepair);
        }
        foreach(var error in errors.Where(item=>item.Id=="CS1061")){
            var name=root.FindToken(error.Location.SourceSpan.Start).Parent;
            foreach(var access in name?.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>()??[]){
                if(access.Expression is not MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Key",Expression:IdentifierNameSyntax receiver} key||
                    access.Name!=name&&key.Name!=name){continue;}
                var from=receiver.Span.End;
                var to=key.Span.End;
                if(key.DescendantTrivia().Any(trivia=>trivia.SpanStart>=from&&trivia.Span.End<=to&&
                    !trivia.IsKind(SyntaxKind.WhitespaceTrivia)&&!trivia.IsKind(SyntaxKind.EndOfLineTrivia))){continue;}
                var before=access.ToString();
                candidates.Add(new("行のメンバーを直接参照する",from,to-from,"",before,before.Remove(from-access.SpanStart,to-from)));
            }
        }
        return candidates.Distinct().Where(candidate=>VerifyRepair(source,path,candidate,statement,model,validates)).ToArray();
    }

    private static MemberAccessExpressionSyntax? UnionAccess(InvocationExpressionSyntax call)=>
        call.Expression is MemberAccessExpressionSyntax{Name:IdentifierNameSyntax{Identifier.ValueText:"Union"}} access&&
        call.ArgumentList.Arguments is [{NameColon:null,RefKindKeyword.RawKind:0}]?access:null;

    private static CodeQuickFix? UnionRepair(InvocationExpressionSyntax call,MemberAccessExpressionSyntax access,SemanticModel model,SyntaxTree original,int trailingDot){
        if(model.GetSymbolInfo(call).Symbol is not null||
            !model.GetDiagnostics(call.Span).Any(diagnostic=>diagnostic.Id is "CS1929" or "CS0411")||
            model.Compilation.GetTypeByMetadataName("Seamless.Collections.ISet`1") is not{} set||
            call.Ancestors().OfType<PropertyDeclarationSyntax>().FirstOrDefault() is not{} property||
            model.GetDeclaredSymbol(property)?.Type is not INamedTypeSymbol result||
            !SymbolEqualityComparer.Default.Equals(result.OriginalDefinition,set)||
            result.TypeArguments[0] is not INamedTypeSymbol{IsRecord:true} row||
            row.DeclaringSyntaxReferences.Select(reference=>reference.GetSyntax()).OfType<RecordDeclarationSyntax>()
                .FirstOrDefault(record=>record.ParameterList is{Parameters.Count:>0})?.ParameterList is not{} columns){return null;}
        var argument=call.ArgumentList.Arguments[0].Expression;
        ITypeSymbol? Element(ExpressionSyntax expression)=>model.GetTypeInfo(expression).Type is INamedTypeSymbol collection
            ?collection.AllInterfaces.Prepend(collection).FirstOrDefault(type=>SymbolEqualityComparer.Default.Equals(type.OriginalDefinition,set))?.TypeArguments[0]:null;
        var left=Element(access.Expression);
        var right=Element(argument);
        if(left is null||right is null||SymbolEqualityComparer.Default.Equals(left,right)){return null;}
        var columnNames=columns.Parameters.Select(parameter=>parameter.Identifier.ValueText).ToArray();
        var occupied=model.LookupSymbols(call.SpanStart).Select(symbol=>symbol.Name).ToHashSet(StringComparer.Ordinal);
        var parameterName="row";
        for(var i=1;occupied.Contains(parameterName);i++){parameterName="row"+i.ToString(System.Globalization.CultureInfo.InvariantCulture);}
        var typeName=row.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string? Project(ExpressionSyntax operand,ITypeSymbol element){
            var arguments=new List<string>();
            foreach(var column in columnNames){
                if(element.GetMembers(column).OfType<IPropertySymbol>().Where(member=>!member.IsStatic&&member.GetMethod is not null).ToArray() is not [var member]){return null;}
                var identifier=SyntaxFacts.GetKeywordKind(member.Name)!=SyntaxKind.None||SyntaxFacts.GetContextualKeywordKind(member.Name)!=SyntaxKind.None
                    ?"@"+member.Name:member.Name;
                arguments.Add(parameterName+"."+identifier);
            }
            return operand+".Select("+parameterName+" => new "+typeName+"("+string.Join(", ",arguments)+"))";
        }
        if(Project(access.Expression,left) is not{} first||Project(argument,right) is not{} second){return null;}
        var end=trailingDot<0?call.Span.End:trailingDot+1;
        var span=Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(call.SpanStart,end);
        if(original.GetRoot().DescendantTrivia(span).Any(trivia=>span.Contains(trivia.Span)&&
            !trivia.IsKind(SyntaxKind.WhitespaceTrivia)&&!trivia.IsKind(SyntaxKind.EndOfLineTrivia))){return null;}
        var insert=first+".Union("+second+")";
        return new("両側をビューの行型にそろえる",span.Start,span.Length,insert,original.GetText().ToString(span),insert);
    }

    private static CodeQuickFix? ProjectionRepair(ImplicitObjectCreationExpressionSyntax creation,INamedTypeSymbol projection,SemanticModel model){
        if(creation.Parent?.Parent?.Parent?.Parent is not InvocationExpressionSyntax{Parent:ReturnStatementSyntax originalReturn} call||
            originalReturn.ContainsDiagnostics||model.GetSymbolInfo(call).Symbol is not null){return null;}
        var typeName=projection.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var from=creation.NewKeyword.Span.End;
        var insert=" "+typeName;
        var before=call.ToString();
        return new("ビューの行型を補う",from,0,insert,before,before.Insert(from-call.SpanStart,insert));
    }

    private static bool VerifyRepair(SourceSnapshot source,string path,CodeQuickFix fix,SyntaxNode statement,SemanticModel model,Func<SourceSnapshot,bool>? validates){
        var tree=model.SyntaxTree;
        var revised=tree.WithChangedText(tree.GetText().WithChanges(new Microsoft.CodeAnalysis.Text.TextChange(new(fix.Start,fix.Length),fix.Insert)));
        var updated=model.Compilation.ReplaceSyntaxTree(tree,revised).GetSemanticModel(revised);
        var span=new Microsoft.CodeAnalysis.Text.TextSpan(statement.SpanStart,statement.Span.Length+fix.Insert.Length-fix.Length);
        if(updated.GetDiagnostics(span).Any(item=>item.Severity==DiagnosticSeverity.Error)){return false;}
        return validates is null||validates(source with{Files=source.Files.Select(file=>file.Path==path?file with{Text=revised.GetText().ToString()}:file).ToArray()});
    }

    internal static (string Text,string Insert,int Advance)? ConstructorPreview(SourceSnapshot source,string path,int position,
        Func<SourceSnapshot,CSharpCompilation> compileSchema){
        var file=source.Files.Single(item=>item.Path==path);
        if(position<=0||position>file.Text.Length){return null;}
        var end=position;
        while(end>0&&file.Text[end-1] is ' ' or '\t'){end--;}
        if(end==position||!file.Text.AsSpan(0,end).EndsWith("new",StringComparison.Ordinal)){return null;}
        if(position<file.Text.Length&&SyntaxFacts.IsIdentifierPartCharacter(file.Text[position])){return null;}
        var reuseOpening=position<file.Text.Length&&file.Text[position]=='(';
        var probe=reuseOpening?source:source with{Files=source.Files.Select(item=>item.Path==path
            ?item with{Text=item.Text.Insert(position,"()")}:item).ToArray()};
        var compilation=compileSchema(probe);
        var tree=compilation.SyntaxTrees.Single(item=>item.FilePath==path);
        var root=tree.GetRoot();
        if(IsNonCode(root,end-1)||root.FindToken(end-1).Parent is not ImplicitObjectCreationExpressionSyntax creation||
            creation.NewKeyword.Span.End!=end||creation.ArgumentList.OpenParenToken.SpanStart!=position){return null;}
        var model=compilation.GetSemanticModel(tree);
        if(ProjectionResultType(creation,model,CancellationToken.None) is not{} type){return null;}
        var typeName=type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if(type.ContainingNamespace.Name=="Views"&&type.ContainingType is null){
            var shortName="Views."+type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            var binding=model.GetSpeculativeTypeInfo(position,SyntaxFactory.ParseTypeName(shortName),SpeculativeBindingOption.BindAsTypeOrNamespace);
            if(SymbolEqualityComparer.Default.Equals(binding.Type,type)){typeName=shortName;}
        }
        return reuseOpening?(typeName,typeName,typeName.Length+1):(typeName+"(",typeName+"()",typeName.Length+1);
    }

    internal static (string Text,int Existing)? ClosingStatement(string source,int position,string[]? defines,int editableEnd=int.MaxValue){
        if(position<=0||position>source.Length||char.IsWhiteSpace(source[position-1])){return null;}
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:defines??[]);
        var root=CSharpSyntaxTree.ParseText(source,options).GetRoot();
        if(IsNonCode(root,position)){return null;}
        var token=root.FindToken(position-1);
        if(token.Span.End!=position){return null;}
        var statement=token.Parent?.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault();
        if(statement is not (ReturnStatementSyntax or ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ThrowStatementSyntax or YieldStatementSyntax)){return null;}
        var end=position;
        var closing=new System.Text.StringBuilder();
        var externalTerminator=false;
        foreach(var next in statement.DescendantTokens()){
            if(next.SpanStart<position){continue;}
            if(next.Kind() is not (SyntaxKind.CloseParenToken or SyntaxKind.CloseBracketToken or SyntaxKind.SemicolonToken)){return null;}
            if(!next.IsMissing){
                // 式だけを編集する欄では解析用の外枠が文末を持つ。構文検査には含め、本文には挿入しない。
                if(next.SpanStart>=editableEnd){
                    if(!next.IsKind(SyntaxKind.SemicolonToken)||!source.AsSpan(end,next.SpanStart-end).IsWhiteSpace()){return null;}
                    externalTerminator=true;
                }else{
                    if(next.SpanStart!=end){return null;}
                    end=next.Span.End;
                }
            }
            closing.Append(SyntaxFacts.GetText(next.Kind()));
        }
        var suffix=closing.ToString();
        if(suffix.Length==0||!suffix.EndsWith(';')||suffix.Length==end-position&&suffix.Length==1){return null;}
        var completed=SyntaxFactory.ParseStatement(source[statement.SpanStart..position]+suffix,options:options);
        if(completed.ContainsDiagnostics){return null;}
        if(externalTerminator){
            if(suffix.Length==1){return null;}
            suffix=suffix[..^1];
        }
        return (suffix,end-position);
    }

    private static INamedTypeSymbol? ProjectionResultType(BaseObjectCreationExpressionSyntax creation,SemanticModel model,CancellationToken cancellation){
        // Select の TResult が未確定なら、ビューの戻り型が示す行型を候補として案内する。
        if(creation.Parent is not LambdaExpressionSyntax lambda||lambda.Body!=creation||
            lambda.Parent?.Parent?.Parent is not InvocationExpressionSyntax{Parent:ReturnStatementSyntax} invocation||
            invocation.Expression is not MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Select"} select||
            creation.Ancestors().OfType<PropertyDeclarationSyntax>().FirstOrDefault() is not{} property||
            model.GetDeclaredSymbol(property,cancellation)?.Type is not INamedTypeSymbol result||
            model.Compilation.GetTypeByMetadataName("Seamless.Collections.ISet`1") is not{} set||
            !SymbolEqualityComparer.Default.Equals(result.OriginalDefinition,set)||
            model.GetTypeInfo(select.Expression,cancellation).Type is not{} receiver||
            !receiver.AllInterfaces.Any(contract=>contract.OriginalDefinition.SpecialType==SpecialType.System_Collections_Generic_IEnumerable_T)){return null;}
        return result.TypeArguments[0] as INamedTypeSymbol;
    }

    private static bool CanSuggest(ISymbol symbol,bool? staticOnly){
        if(symbol.IsImplicitlyDeclared||symbol.Name.Length==0||!SyntaxFacts.IsValidIdentifier(symbol.Name)&&SyntaxFacts.GetKeywordKind(symbol.Name)==SyntaxKind.None){return false;}
        if(symbol is IMethodSymbol method&&method.MethodKind is not (MethodKind.Ordinary or MethodKind.ReducedExtension)){return false;}
        if(symbol is not (IRangeVariableSymbol or INamespaceSymbol or INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol or ILocalSymbol or IParameterSymbol or ITypeParameterSymbol)){return false;}
        if(staticOnly==true&&symbol is not INamespaceOrTypeSymbol&&!symbol.IsStatic){return false;}
        if(staticOnly==false&&(symbol is INamespaceOrTypeSymbol||symbol.IsStatic)){return false;}
        return true;
    }

    private static bool IsNonCode(SyntaxNode root,int position){
        if(root.FullSpan.Length==0){return false;}
        var at=Math.Min(position,root.FullSpan.End-1);
        if(position>0){
            var previous=root.FindTrivia(position-1,findInsideTrivia:true);
            if(previous.IsKind(SyntaxKind.SingleLineCommentTrivia)&&previous.Span.End==position){return true;}
        }
        var trivia=root.FindTrivia(at,findInsideTrivia:true);
        if(trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)||trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)||trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)||trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)||trivia.IsKind(SyntaxKind.DisabledTextTrivia)){return true;}
        var token=root.FindToken(at,findInsideTrivia:true);
        return token.Parent?.AncestorsAndSelf().Any(node=>node is LiteralExpressionSyntax literal&&literal.IsKind(SyntaxKind.StringLiteralExpression)||node is InterpolatedStringTextSyntax)==true;
    }
}
