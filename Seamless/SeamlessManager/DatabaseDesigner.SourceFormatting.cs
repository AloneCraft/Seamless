using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Seamless.Management;

public static partial class DatabaseDesigner{
    internal static string ReadTableGroupSource(Definition definition,string schema,bool relation=false){
        var container=Container(Compilation(definition),definition);
        var properties=TableProperties(container,includeKeyless:true);
        var storage=relation?"Relation":"Table";
        var tables=properties.Where(entry=>{
            var separator=entry.Key.LastIndexOf('.');
            var tableSchema=separator<0?"":entry.Key[..separator];
            return tableSchema==schema&&entry.Value.Type is INamedTypeSymbol named&&named.Name==storage;
        }).ToArray();
        if(tables.Length==0){return "";}
        var blocks=new List<(string Scope,string Code)>();
        var owner=tables[0].Value.ContainingType;
        if(!SymbolEqualityComparer.Default.Equals(container,owner)){
            var schemaProperty=container.GetMembers(schema).OfType<IPropertySymbol>().SingleOrDefault();
            if(schemaProperty is not null){AddProperties(container,[schemaProperty]);}
        }
        AddProperties(owner,tables.Select(entry=>entry.Value));
        var rowTypes=tables.SelectMany(entry=>((INamedTypeSymbol)entry.Value.Type).TypeArguments)
            .Distinct(SymbolEqualityComparer.Default).OfType<INamedTypeSymbol>();
        foreach(var rows in rowTypes.GroupBy(row=>row.ContainingNamespace.ToDisplayString(),StringComparer.Ordinal)){
            AddBlock(rows.Key,rows.SelectMany(row=>row.DeclaringSyntaxReferences).Where(reference=>reference.SyntaxTree.FilePath!=GeneratedTablesPath)
                .Select(reference=>reference.GetSyntax().ToString()));
        }
        return FormatCompactSource(WriteBlocks(blocks));

        void AddProperties(INamedTypeSymbol type,IEnumerable<IPropertySymbol> properties){
            var members=properties.Select(PropertyForDisplay);
            var wrapped=Wrap(type,string.Join("\n",members));
            if(SyntaxFactory.ParseCompilationUnit(wrapped).Members is [NamespaceDeclarationSyntax scope]){
                AddBlock(scope.Name.ToString(),scope.Members.Select(member=>member.ToFullString()));
            }else{
                AddBlock("",[wrapped]);
            }
        }
        void AddBlock(string scope,IEnumerable<string> declarations){
            var text=string.Join("\n",declarations);
            if(text.Length==0){return;}
            blocks.Add((scope,text));
        }
    }

    private static string WriteBlocks(IEnumerable<(string Scope,string Code)> blocks){
        var scopes=blocks.GroupBy(block=>block.Scope.Split('.',2)[0],StringComparer.Ordinal);
        return string.Join("\n",scopes.Select(scope=>{
            if(scope.Key.Length==0){return string.Join("\n",scope.Select(block=>block.Code));}
            var members=WriteBlocks(scope.Select(block=>(block.Scope.Length==scope.Key.Length?"":block.Scope[(scope.Key.Length+1)..],block.Code)));
            return $"namespace {scope.Key}{{\n{members}\n}}";
        }));
    }

    private static string PropertyForDisplay(IPropertySymbol property){
        var syntax=(property.PartialImplementationPart??property).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        if(syntax is not PropertyDeclarationSyntax declaration){return "";}
        if(syntax.SyntaxTree.FilePath!=GeneratedTablesPath){return declaration.ToString();}
        var table=(INamedTypeSymbol)property.Type;
        var arguments=string.Join(",",table.TypeArguments.Select(TypeName));
        return $"public {TypeName(table)} {declaration.Identifier.Text}=>this.Table<{arguments}>(row=>row.Key);";
    }

    internal static ObjectDefinitionPart[] ReadStructureClassParts(Definition definition,string? schema,Func<SourceSnapshot,CSharpCompilation>? compile=null){
        if(string.IsNullOrEmpty(schema)){
            var file=ReadDatabaseSourceFile(definition);
            if(file is null){return [];}
            return [new(file.Path,"File",file.Path,0,file.Text.Length,FormatCompactSource(file.Text))];
        }
        return ReadSchemaSourceParts(definition,Compilation(definition),[schema],compile).Parts;
    }

    internal static (ObjectDefinitionPart[] Parts,string[] Missing) ReadSchemaGroupSourceParts(Definition definition,string[] schemas,
        Func<SourceSnapshot,CSharpCompilation>? compile=null){
        if(schemas.Length==0){return ([],[]);}
        return ReadSchemaSourceParts(definition,Compilation(definition),schemas,compile);
    }

    internal static ObjectDefinitionPart[] ReadSchemaEditingParts(Definition definition,string schema)=>
        ReadSchemaSourceParts(definition,Compilation(definition),[schema],null,originalParts:true).Parts;

    internal static string? ReadSchemaAtSourcePosition(Definition definition,SourceFile file,int position){
        var normalized=SourceText.From(file.Text.ReplaceLineEndings("\n"));
        if(position<0||position>=normalized.Length){return null;}
        var line=normalized.Lines.GetLineFromPosition(position);
        var original=SourceText.From(file.Text).Lines[line.LineNumber].Start+position-line.Start;
        var inspection=Compilation(definition);
        foreach(var schema in Schemas(definition,Container(inspection,definition)).OrderByDescending(name=>name.Length)){
            var (parts,_)=ReadSchemaSourceParts(definition,inspection,[schema],null,originalParts:true);
            if(parts.Any(part=>part.Path==file.Path&&part.Start<=original&&original-part.Start<part.Length)){return schema;}
        }
        return null;
    }

    private static (ObjectDefinitionPart[] Parts,string[] Missing) ReadSchemaSourceParts(Definition definition,CSharpCompilation inspection,string[] schemas,
        Func<SourceSnapshot,CSharpCompilation>? compile,bool originalParts=false){
        var source=definition.Source;
        var container=Container(inspection,definition);
        var references=new List<SyntaxReference>();
        var missing=new List<string>();
        var addedTables=new Dictionary<(string Path,TextSpan Span),PropertyDeclarationSyntax[]>();
        var paths=source.Files.Select(file=>file.Path).ToHashSet(StringComparer.Ordinal);
        foreach(var schema in schemas){
            var owner=container;
            IPropertySymbol? property=null;
            foreach(var segment in schema.Split('.')){
                property=owner.GetMembers(segment).OfType<IPropertySymbol>().SingleOrDefault();
                if(property?.Type is not INamedTypeSymbol type||!IsSchemaType(type)){property=null;break;}
                owner=type;
            }
            var properties=property?.DeclaringSyntaxReferences.Where(reference=>paths.Contains(reference.SyntaxTree.FilePath)).ToArray()??[];
            var classes=owner.DeclaringSyntaxReferences.Where(reference=>paths.Contains(reference.SyntaxTree.FilePath)).ToArray();
            if(properties.Length==0||classes.Length==0){missing.Add(schema);continue;}
            references.AddRange(properties);
            references.AddRange(classes);
            addedTables.TryAdd((classes[0].SyntaxTree.FilePath,classes[0].Span),owner.GetMembers().OfType<IPropertySymbol>().Where(IsGeneratedTable)
                .Select(PropertyForDisplay).Select(text=>SyntaxFactory.ParseMemberDeclaration(text)).OfType<PropertyDeclarationSyntax>().ToArray());
        }
        if((compile is not null||originalParts)&&references.Count>0){
            references.AddRange(QueryMembers(inspection,container,schemas)
                .Where(member=>schemas.Contains(member.Schema,StringComparer.Ordinal)&&paths.Contains(member.Syntax.SyntaxTree.FilePath))
                .Select(member=>member.Syntax.SyntaxTree.GetReference(member.Syntax)));
        }
        if(originalParts){return (ToDisplayParts(references),missing.ToArray());}
        if(compile is not null&&references.Count>0){
            var tablePaths=TableProperties(container,includeKeyless:true).Keys.Where(path=>
                schemas.Any(schema=>path.StartsWith(schema+".",StringComparison.Ordinal))).ToArray();
            var parts=ReadBuildableSourceParts(definition,compile(source),references,tablePaths,includeDatabase:true,completeType:CompleteType);
            if(definition.IsSqlImport&&parts.Length==1){
                var part=parts[0];
                var root=SyntaxFactory.ParseCompilationUnit(part.Text,options:new CSharpParseOptions(LanguageVersion.CSharp14));
                if(root.Members is [NamespaceDeclarationSyntax database]){
                    var members=SyntaxFactory.List(database.Members.OrderBy(member=>member is NamespaceDeclarationSyntax scope
                        ?scope.Name.ToString() switch{"Schemas"=>1,"Tables"=>2,_=>3}:0));
                    parts[0]=part with{Text=FormatCompactSource(root.ReplaceNode(database,database.WithMembers(members)).ToFullString())};
                }
            }
            return (parts,missing.ToArray());
        }
        return (ReadSelectedSourceParts(source,ToDisplayParts(references),CompleteType),missing.ToArray());

        TypeDeclarationSyntax CompleteType(string path,TypeDeclarationSyntax type)=>
            addedTables.TryGetValue((path,type.Span),out var tables)?type.AddMembers(tables):type;
    }

    internal static SourceFile? ReadDatabaseSourceFile(Definition definition){
        var files=definition.Source.Files;
        if(files.Length<=1){return files.FirstOrDefault();}
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:definition.Source.Defines??[]);
        var entry=definition.EntryType.Replace('+','.');
        var typeName=entry[(entry.LastIndexOf('.')+1)..];
        var matches=files.Where(candidate=>SyntaxFactory.ParseCompilationUnit(candidate.Text,options:options).DescendantNodes()
            .OfType<TypeDeclarationSyntax>().Any(type=>type.Identifier.ValueText==typeName&&
                string.Join('.',type.Ancestors().Reverse().Select(parent=>parent switch{
                    BaseNamespaceDeclarationSyntax scope=>scope.Name.ToString(),
                    TypeDeclarationSyntax outer=>outer.Identifier.ValueText,
                    _=>null
                }).OfType<string>().Append(type.Identifier.ValueText))==entry)).ToArray();
        return matches.FirstOrDefault(candidate=>Path.GetFileNameWithoutExtension(candidate.Path)==typeName)??matches.FirstOrDefault();
    }

    internal static ObjectDefinitionPart[] ReadTableSourceParts(SourceSnapshot source,ObjectDefinitionDesign design)=>ReadSelectedSourceParts(source,design.Parts);

    internal static ObjectDefinitionPart[] ReadTableSourceParts(Definition definition,ObjectDefinitionDesign design,
        Func<SourceSnapshot,CSharpCompilation> compile){
        var compilation=compile(definition.Source);
        var trees=compilation.SyntaxTrees.ToDictionary(tree=>tree.FilePath,StringComparer.Ordinal);
        var roots=design.Parts.Where(part=>trees.ContainsKey(part.Path)).Select(part=>{
            var tree=trees[part.Path];
            return tree.GetReference(tree.GetRoot().FindNode(new TextSpan(part.Start,part.Length),getInnermostNodeForTie:true));
        });
        return ReadBuildableSourceParts(definition,compilation,roots,[design.Object.Id]);
    }

    internal static ObjectDefinitionPart[] ReadBuildableObjectSourceParts(Definition definition,CatalogObject target,
        Func<SourceSnapshot,CSharpCompilation> compile){
        var current=Objects(definition).SingleOrDefault(item=>item.Id==target.Id&&item.Kind==target.Kind)??target;
        if(current.SourceDeclaration is{} source&&SourceEditor.IsRelationalPath(source.Path)){
            return ReadRelationalBuildableSourceParts(definition,[current],compile(definition.Source));
        }
        var (parts,missing)=ReadObjectGroupSourceParts(definition,[current],compile);
        if(missing.Length!=0||parts.Length==0||parts.Any(part=>!part.Path.EndsWith(".cs",StringComparison.OrdinalIgnoreCase))){
            throw new ManagementException("Unsupported","対象の C# とその依存宣言を取得できません。");
        }
        return parts;
    }

    internal static ObjectDefinitionPart[] ReadRelationalBuildableSourceParts(Definition definition,IReadOnlyList<CatalogObject> targets,
        CSharpCompilation compilation){
        var generated=compilation.SyntaxTrees.Where(tree=>SourceEditor.IsGeneratedRelationalPath(tree.FilePath)).ToArray();
        var members=generated.SelectMany(tree=>tree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>())
            .Select(member=>(Member:member,Name:member switch{
                MethodDeclarationSyntax method=>method.Identifier,
                PropertyDeclarationSyntax property=>property.Identifier,
                _=>default
            })).Where(item=>item.Name.RawKind!=0).ToArray();
        var roots=new List<SyntaxReference>();
        foreach(var target in targets){
            if(target.SourceDeclaration is not{} range
                ||definition.Source.Files.SingleOrDefault(file=>file.Path==range.Path) is not{} file
                ||range.Start<0||range.Start>=file.Text.Length){
                throw new ManagementException("Unsupported","関係代数のソース位置を確認できません。"+target.Name);
            }
            var text=SourceText.From(file.Text);
            var line=text.Lines.GetLineFromPosition(range.Start).LineNumber;
            var matches=members.Where(item=>{
                if(item.Name.ValueText!=target.Name){return false;}
                var location=item.Name.GetLocation().GetMappedLineSpan();
                return location.HasMappedPath&&location.Path==range.Path&&location.StartLinePosition.Line==line;
            }).ToArray();
            if(matches is not [var selected]){
                throw new ManagementException("Unsupported","関係代数から生成した C# 宣言を取得できません。"+target.Name);
            }
            roots.Add(selected.Member.SyntaxTree.GetReference(selected.Member));
        }
        // 手書きの依存宣言と同じように、選んだ生成メンバー・行型・式の参照先だけを残す。
        return ReadBuildableSourceParts(definition,compilation,roots,[],includeDatabase:true);
    }

    internal static CompilationUnitSyntax PrepareCopyUnit(CompilationUnitSyntax root,string path){
        var relational=SourceEditor.IsGeneratedRelationalPath(path);
        if(relational){
            // コピー先に元の .rel はないため、関係代数の宣言位置を示す属性を外す。
            var attributes=root.DescendantNodes().OfType<AttributeListSyntax>().Where(list=>
                list.Attributes is [var attribute]&&attribute.Name.ToString()=="global::Seamless.Database.RelationalDefinition");
            root=root.RemoveNodes(attributes,SyntaxRemoveOptions.KeepExteriorTrivia)!;
        }
        if(!root.ContainsDirectives){return root;}
        // 元のビルドで有効な分岐を残す。条件を外す前に、元の構文木で範囲を選択する。
        var directives=root.DescendantTrivia(descendIntoTrivia:true).Where(trivia=>
            trivia.GetStructure() is DirectiveTriviaSyntax{IsActive:false}||trivia.Kind() is
            SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElifDirectiveTrivia or SyntaxKind.ElseDirectiveTrivia
            or SyntaxKind.EndIfDirectiveTrivia or SyntaxKind.DefineDirectiveTrivia or SyntaxKind.UndefDirectiveTrivia
            or SyntaxKind.DisabledTextTrivia or SyntaxKind.LineDirectiveTrivia or SyntaxKind.PragmaChecksumDirectiveTrivia
            ||relational&&trivia.IsKind(SyntaxKind.NullableDirectiveTrivia));
        return root.ReplaceTrivia(directives,static (_,_)=>default);
    }

    internal static (ObjectDefinitionPart[] Parts,string[] Missing) ReadObjectGroupSourceParts(Definition definition,CatalogObject[] targets,
        Func<SourceSnapshot,CSharpCompilation> compile){
        if(targets.Length==0){return ([],[]);}
        var compilation=Compilation(definition);
        var files=compilation.SyntaxTrees.ToDictionary(tree=>tree.FilePath,StringComparer.Ordinal);
        var references=new List<SyntaxReference>();
        var relationalParts=new List<ObjectDefinitionPart>();
        ILookup<string,QueryMember>? queries=null;
        var missing=new List<string>();
        foreach(var target in targets){
            if(target.SourceDeclaration is{} relational&&SourceEditor.IsRelationalPath(relational.Path)){
                var file=definition.Source.Files.Single(item=>item.Path==relational.Path);
                if(relational.Start>=0&&relational.Length>=0&&relational.Start<=file.Text.Length-relational.Length){
                    relationalParts.Add(new(target.Id,"Declaration",file.Path,relational.Start,relational.Length,file.Text.Substring(relational.Start,relational.Length)));
                }else{missing.Add(target.Id);}
                continue;
            }
            if(target.SourceDeclaration is{} range&&files.TryGetValue(range.Path,out var tree)
                &&range.Start>=0&&range.Length>=0&&range.Start<=tree.Length-range.Length){
                var node=tree.GetRoot().FindNode(new TextSpan(range.Start,range.Length),getInnermostNodeForTie:true);
                if(node is MemberDeclarationSyntax){
                    references.Add(tree.GetReference(node));
                    continue;
                }
            }
            try{
                if(targets.Length>1&&definition.Kind!=DefinitionKind.Query&&CanBeQueryMember(target)){
                    queries??=QueryMembers(compilation,definition).ToLookup(member=>member.Path,StringComparer.Ordinal);
                }
                var selected=ResolveEditableObject(definition,target,compilation,queries);
                var declarations=new[]{selected.Member,selected.Row,selected.Key}.OfType<ISymbol>()
                    .SelectMany(symbol=>symbol.DeclaringSyntaxReferences)
                    .Where(reference=>reference.SyntaxTree.FilePath!=GeneratedTablesPath).ToArray();
                if(declarations.Length==0){missing.Add(target.Id);}
                else{references.AddRange(declarations);}
            }catch(ManagementException){missing.Add(target.Id);}
        }
        var relationalFiles=relationalParts.GroupBy(part=>part.Path,StringComparer.Ordinal).Select(group=>{
            var file=definition.Source.Files.Single(item=>item.Path==group.Key);
            var syntax=global::Shared.Database.Generation.RelationalParser.Parse(file.Text).File;
            var starts=group.Select(part=>part.Start).ToHashSet();
            var lines=new List<string>();
            if(syntax.Database is{} database){lines.Add(file.Text[LineStart(file.Text,database.Span.Start)..database.Span.End]);}
            foreach(var scope in syntax.Declarations.Where(declaration=>starts.Contains(declaration.Span.Start)).GroupBy(declaration=>declaration.Schema?.Span)){
                if(scope.Key is{} schema){lines.Add(file.Text[LineStart(file.Text,schema.Start)..schema.End]);}
                lines.AddRange(scope.Select(declaration=>file.Text[LineStart(file.Text,declaration.Span.Start)..declaration.Span.End]));
            }
            var text=string.Join("\n",lines)+"\n";
            return new ObjectDefinitionPart(file.Path,"File",file.Path,0,file.Text.Length,text);
        });
        var parts=references.Count>0&&relationalParts.Count==0
            ?ReadBuildableSourceParts(definition,compile(definition.Source),references,
                targets.Select(target=>target.Kind is "Table" or "Relation"?target.Id:target.Schema)
                    .Where(path=>path.Length>0).Distinct(StringComparer.Ordinal).ToArray(),includeDatabase:true)
            :ReadSelectedSourceParts(definition.Source,ToDisplayParts(references));
        return ([..parts,..relationalFiles],missing.ToArray());

        static int LineStart(string text,int position)=>position==0?0:text.LastIndexOf('\n',position-1)+1;
    }

    private static ObjectDefinitionPart[] ReadBuildableSourceParts(Definition definition,CSharpCompilation compilation,
        IEnumerable<SyntaxReference> roots,IReadOnlyList<string> propertyPaths,bool includeDatabase=false,
        Func<string,TypeDeclarationSyntax,TypeDeclarationSyntax>? completeType=null){
        var selected=roots.ToArray();
        var selectedPaths=selected.Select(item=>item.SyntaxTree.FilePath).ToHashSet(StringComparer.Ordinal);
        var dependencies=ReadSourceDependencies(definition,compilation,selected,propertyPaths,includeDatabase||propertyPaths.Count>0);
        return dependencies.GroupBy(reference=>reference.SyntaxTree)
            .OrderBy(group=>!selectedPaths.Contains(group.Key.FilePath)).ThenBy(group=>group.Key.FilePath,StringComparer.Ordinal)
            .Select(group=>{
                var tree=group.Key;
                var spans=group.Select(reference=>reference.GetSyntax().FullSpan).ToHashSet();
                var root=SelectDeclarations((CompilationUnitSyntax)tree.GetRoot(),tree.FilePath,spans,completeType);
                return FormatPart(tree.FilePath,tree.Length,PrepareCopyUnit(root,tree.FilePath));
            }).ToArray();
    }

    private static IEnumerable<SyntaxReference> ReadSourceDependencies(Definition definition,CSharpCompilation compilation,
        IEnumerable<SyntaxReference> roots,IReadOnlyList<string> propertyPaths,bool includeDatabase){
        var paths=definition.Source.Files.Select(file=>file.Path).ToHashSet(StringComparer.Ordinal);
        // C# のビューから参照する REL の宣言も、直接選択した場合と同じ構文木から得る。
        var trees=compilation.SyntaxTrees.Where(tree=>paths.Contains(tree.FilePath)||SourceEditor.IsGeneratedRelationalPath(tree.FilePath))
            .ToDictionary(tree=>tree.FilePath,StringComparer.Ordinal);
        var models=new Dictionary<SyntaxTree,SemanticModel>();
        var seen=new HashSet<(string Path,TextSpan Span)>();
        var symbols=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var pending=new Queue<SyntaxReference>();
        var container=compilation.GetTypeByMetadataName(definition.EntryType);
        foreach(var root in roots){
            if(trees.TryGetValue(root.SyntaxTree.FilePath,out var tree)){
                Add(tree.GetReference(tree.GetRoot().FindNode(root.Span,getInnermostNodeForTie:true)));
            }
        }
        if(container is not null&&includeDatabase){
            AddDatabase();
            // 生成される読取口の再構築には、元のスキーマやテーブルのプロパティが必要。
            foreach(var path in propertyPaths){
                var owner=container;
                foreach(var segment in path.Split('.')){
                    owner=CollectProperty(owner,segment);
                    if(owner is null){break;}
                }
            }
        }
        INamedTypeSymbol? CollectProperty(INamedTypeSymbol? owner,string name){
            if(owner?.GetMembers(name).OfType<IPropertySymbol>().SingleOrDefault() is not{} property){return null;}
            Collect(property);
            return property.Type as INamedTypeSymbol;
        }
        INamedTypeSymbol? CollectReaderOwner(ISymbol? scope){
            if(container is null||scope is null){return null;}
            if(IsQueryReceiverOwner(scope,container)){return container;}
            // 名前空間側の IReader と、コンテナ内の Readers 以下にある IReader を同じ宣言に戻す。
            if(scope is INamedTypeSymbol{Name:"Readers"}&&SymbolEqualityComparer.Default.Equals(scope.ContainingType,container)){return container;}
            if(scope is not (INamespaceSymbol or INamedTypeSymbol)){return null;}
            return CollectProperty(CollectReaderOwner(scope.ContainingSymbol),scope.Name);
        }
        while(pending.TryDequeue(out var reference)){
            yield return reference;
            var node=reference.GetSyntax();
            if(!models.TryGetValue(node.SyntaxTree,out var model)){
                models.Add(node.SyntaxTree,model=compilation.GetSemanticModel(node.SyntaxTree));
            }
            foreach(var type in node.Ancestors().OfType<TypeDeclarationSyntax>()){
                foreach(var header in type.ChildNodes().Where(child=>child is not MemberDeclarationSyntax)){ReadNames(header,model);}
            }
            ReadNames(node,model);
        }

        void Add(SyntaxReference reference){
            if(trees.ContainsKey(reference.SyntaxTree.FilePath)&&seen.Add((reference.SyntaxTree.FilePath,reference.Span))){pending.Enqueue(reference);}
        }
        void ReadNames(SyntaxNode node,SemanticModel model){
            foreach(var name in node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()){
                if(model.GetSymbolInfo(name).Symbol is{} symbol){Collect(symbol);}
            }
        }
        void AddDatabase(){
            if(container is null){return;}
            Collect(container);
            foreach(var marker in container.ContainingNamespace.GetTypeMembers("DatabaseGenerator")){Collect(marker);}
        }
        void Collect(ISymbol symbol){
            if(symbol is INamespaceSymbol||!symbols.Add(symbol)){return;}
            if(symbol is INamedTypeSymbol type){foreach(var argument in type.TypeArguments){Collect(argument);}}
            if(symbol is IArrayTypeSymbol array){Collect(array.ElementType);}
            if(symbol is IFieldSymbol fieldSymbol){Collect(fieldSymbol.Type);}
            if(symbol is IEventSymbol eventSymbol){Collect(eventSymbol.Type);}
            if(symbol is IPropertySymbol property){
                Collect(property.Type);
                if(property.PartialDefinitionPart is{} definitionPart){Collect(definitionPart);}
                if(property.PartialImplementationPart is{} implementation){Collect(implementation);}
            }
            if(symbol is IMethodSymbol method){
                if(method.ReducedFrom is{} original){Collect(original);}
                if(method.PartialDefinitionPart is{} definitionPart){Collect(definitionPart);}
                if(method.PartialImplementationPart is{} implementation){Collect(implementation);}
                Collect(method.ReturnType);
            }
            if(!SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly,compilation.Assembly)){return;}
            var declarations=symbol.OriginalDefinition.DeclaringSyntaxReferences;
            foreach(var declaration in declarations){
                var syntax=declaration.GetSyntax();
                var owner=symbol as INamedTypeSymbol??(symbol as IMethodSymbol)?.ContainingType;
                if(includeDatabase&&owner is not null&&syntax is ClassDeclarationSyntax wrapper&&
                    (SymbolEqualityComparer.Default.Equals(owner,container)||IsSchemaType(owner))){
                    // 選択範囲に必要な本体・スキーマの外側宣言と初期化を保つ。
                    if((wrapper.BaseList??(CSharpSyntaxNode?)wrapper.ParameterList) is{} header){Add(header.SyntaxTree.GetReference(header));}
                    foreach(var constructor in wrapper.Members.OfType<ConstructorDeclarationSyntax>()){Add(constructor.SyntaxTree.GetReference(constructor));}
                }
                else if(syntax is VariableDeclaratorSyntax{Parent.Parent:BaseFieldDeclarationSyntax field}){Add(field.SyntaxTree.GetReference(field));}
                else if(syntax is ParameterSyntax{Parent.Parent:RecordDeclarationSyntax record}){Add(record.SyntaxTree.GetReference(record));}
                else if(syntax is MemberDeclarationSyntax){Add(declaration);}
            }
            // 生成済みの宣言はコピーせず、同じ型を生成し直すための入力を含める。
            if(container is not null&&declarations.Any(declaration=>!trees.ContainsKey(declaration.SyntaxTree.FilePath))){
                AddDatabase();
                if(symbol is IPropertySymbol{ContainingType:{Name:"IReader",TypeKind:TypeKind.Interface} reader}){
                    CollectProperty(CollectReaderOwner(reader.ContainingSymbol),symbol.Name);
                }
            }
        }
    }

    internal static (string Path,string Text,int Start,int Length) ReadColumnSource(Definition definition,CatalogObject target,string name,bool parameter){
        var selected=ResolveEditableObject(definition,target,Compilation(definition));
        ISymbol? symbol=parameter?(selected.Member as IMethodSymbol)?.Parameters.FirstOrDefault(item=>item.Name==name):
            selected.Row?.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault();
        var node=symbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        if(!parameter&&node is null){
            node=selected.Row?.DeclaringSyntaxReferences.Select(reference=>reference.GetSyntax()).OfType<RecordDeclarationSyntax>()
                .SelectMany(record=>record.ParameterList?.Parameters??default).FirstOrDefault(item=>item.Identifier.ValueText==name);
        }
        if(node is null){throw new ManagementException("Unsupported","対象の C# 宣言がありません: "+name);}
        var file=definition.Source.Files.Single(item=>item.Path==node.SyntaxTree.FilePath);
        return (file.Path,file.Text,node.SpanStart,node.Span.Length);
    }

    internal static ObjectDefinitionPart[] ReadRelationshipSourceParts(Definition definition,string? tablePath,
        Func<SourceSnapshot,CSharpCompilation>? compile=null){
        var tables=ReadRelationshipModel(definition).Tables.Where(table=>table.ForeignKeys.Length>0&&(tablePath is null||table.Path==tablePath)).ToArray();
        if(tables.Length==0){return [];}
        var container=Container(Compilation(definition),definition);
        var paths=definition.Source.Files.Select(file=>file.Path).ToHashSet(StringComparer.Ordinal);
        var references=tables.SelectMany(table=>{
            var property=Property(container,table.Path);
            return property.DeclaringSyntaxReferences.Concat(RowTypes(property).SelectMany(type=>type.DeclaringSyntaxReferences));
        });
        var roots=references.Where(reference=>paths.Contains(reference.SyntaxTree.FilePath));
        return compile is null?ReadSelectedSourceParts(definition.Source,ToDisplayParts(roots)):
            ReadBuildableSourceParts(definition,compile(definition.Source),roots,
                tables.SelectMany(table=>table.ForeignKeys.Select(key=>key.ReferencedTable).Prepend(table.Path)).Distinct(StringComparer.Ordinal).ToArray());
    }

    internal static (int Start,int Length)? ReadRelationshipPosition(string source,ForeignKeyDesign relationship){
        var root=SyntaxFactory.ParseCompilationUnit(source);
        var name=root.DescendantTokens().FirstOrDefault(token=>token.IsKind(SyntaxKind.StringLiteralToken)&&token.ValueText==relationship.Name);
        if(name.RawKind!=0){return (name.SpanStart,name.Span.Length);}
        var column=root.DescendantNodes().OfType<PropertyDeclarationSyntax>().FirstOrDefault(declaration=>
            relationship.Columns.Contains(declaration.Identifier.ValueText,StringComparer.Ordinal)&&declaration.AttributeLists.Count>0);
        return column is null?null:(column.SpanStart,column.Span.Length);
    }

    private static ObjectDefinitionPart[] ToDisplayParts(IEnumerable<SyntaxReference> references)=>
        references.DistinctBy(reference=>(reference.SyntaxTree.FilePath,reference.Span)).Select(reference=>{
            var node=reference.GetSyntax();
            return new ObjectDefinitionPart(reference.SyntaxTree.FilePath+"#"+node.FullSpan.Start,"Class",
                reference.SyntaxTree.FilePath,node.FullSpan.Start,node.FullSpan.Length,node.ToFullString());
        }).ToArray();

    private static ObjectDefinitionPart[] ReadSelectedSourceParts(SourceSnapshot source,ObjectDefinitionPart[] parts,Func<string,TypeDeclarationSyntax,TypeDeclarationSyntax>? completeType=null){
        var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]);
        return parts.GroupBy(part=>part.Path,StringComparer.Ordinal).OrderBy(group=>group.Key,StringComparer.Ordinal)
            .Select(group=>{
                var file=source.Files.Single(item=>item.Path==group.Key);
                var selected=group.Select(part=>new TextSpan(part.Start,part.Length)).ToHashSet();
                var root=SyntaxFactory.ParseCompilationUnit(file.Text,options:options);
                return FormatPart(file.Path,file.Text.Length,SelectDeclarations(root,file.Path,selected,completeType));
            }).ToArray();
    }

    private static ObjectDefinitionPart FormatPart(string path,int length,CompilationUnitSyntax root)=>
        new(path,"File",path,0,length,FormatCompactSource(root.ToFullString()));

    private static CompilationUnitSyntax SelectDeclarations(CompilationUnitSyntax root,string path,HashSet<TextSpan> selected,
        Func<string,TypeDeclarationSyntax,TypeDeclarationSyntax>? completeType){
        return root.WithMembers(KeepMembers(root.Members));

        SyntaxList<MemberDeclarationSyntax> KeepMembers(SyntaxList<MemberDeclarationSyntax> members)=>
            SyntaxFactory.List(members.Select(Keep).OfType<MemberDeclarationSyntax>());
        MemberDeclarationSyntax? Keep(MemberDeclarationSyntax member){
            if(selected.Contains(member.FullSpan)){return completeType is not null&&member is TypeDeclarationSyntax selectedType?completeType(path,selectedType):member;}
            if(!selected.Any(span=>member.FullSpan.Contains(span))){return null;}
            return member switch{
                BaseNamespaceDeclarationSyntax scope=>scope.WithMembers(KeepMembers(scope.Members)),
                TypeDeclarationSyntax type=>type.WithMembers(KeepMembers(type.Members)),
                _=>null
            };
        }
    }

    internal sealed record QueryEditingFrame(string Prefix,string Body,string Suffix,string Opening,string Closing,int OpenEnd,int ClosingOffset){
        internal bool PreservesFrame(string input,bool allowIncomplete=false){
            var declaration=SyntaxFactory.ParseMemberDeclaration(this.Prefix+input+this.Suffix);
            return declaration is not null&&(allowIncomplete||!declaration.ContainsDiagnostics)&&
                QueryBodyTokens(declaration) is{} tokens&&!tokens.Open.IsMissing&&!tokens.Close.IsMissing
                &&tokens.Open.Span.End==this.OpenEnd&&tokens.Close.SpanStart==this.Prefix.Length+input.Length+this.ClosingOffset;
        }
    }

    internal static QueryEditingFrame? ReadQueryEditingFrame(SourceSnapshot source,ObjectDefinitionPart part,string display){
        if(SourceEditor.IsRelationalPath(part.Path)){
            var file=source.Files.Single(候補=>候補.Path==part.Path);
            var parsed=global::Shared.Database.Generation.RelationalParser.Parse(file.Text);
            var declaration=parsed.File.Declarations.FirstOrDefault(候補=>候補.Span.Start==part.Start&&候補.Span.Length==part.Length);
            if(declaration is null){return null;}
            var bodyStart=declaration.Body.Span.Start-part.Start;
            var bodyEnd=bodyStart+declaration.Body.Span.Length;
            if(bodyStart<0||bodyEnd>part.Text.Length){return null;}
            return new(part.Text[..bodyStart],part.Text[bodyStart..bodyEnd],part.Text[bodyEnd..],part.Text[..bodyStart],part.Text[bodyEnd..],bodyStart,0);
        }
        if(QueryBodyTokens(SyntaxFactory.ParseMemberDeclaration(part.Text)) is not{} original
            ||QueryBodyTokens(SyntaxFactory.ParseMemberDeclaration(display)) is not{} formatted){return null;}
        var (start,end)=BodyTextBounds(part.Text,original.Open.Span.End,original.Close.SpanStart);
        var (displayStart,displayEnd)=BodyTextBounds(display,formatted.Open.Span.End,formatted.Close.SpanStart);
        var outer=ReadExtensionFrame(source,part);
        var opening=display[..displayStart].TrimEnd();
        var closing=display[displayEnd..].TrimStart('\r','\n').TrimEnd();
        if(outer is{} extension){opening=extension.Opening+"\n"+opening;closing+="\n"+extension.Closing;}
        return new(part.Text[..start],display[displayStart..displayEnd],part.Text[end..],opening,closing,
            original.Open.Span.End,original.Close.SpanStart-end);
    }

    private static (int Start,int End) BodyTextBounds(string text,int start,int end){
        var inner=text.AsSpan(start,end-start);
        var firstBreak=inner.IndexOf('\n');
        if(firstBreak>=0&&inner[..firstBreak].Trim().IsEmpty){start+=firstBreak+1;}
        var remaining=text.AsSpan(start,end-start);
        var lastBreak=remaining.LastIndexOf('\n');
        if(lastBreak>=0&&remaining[(lastBreak+1)..].Trim().IsEmpty){
            end=start+lastBreak;
            if(end>start&&text[end-1]=='\r'){end--;}
        }else if(remaining.Trim().IsEmpty){end=start;}
        return(start,end);
    }

    private static (SyntaxToken Open,SyntaxToken Close)? QueryBodyTokens(MemberDeclarationSyntax? member){
        var getter=(member as PropertyDeclarationSyntax)?.AccessorList?.Accessors.FirstOrDefault(accessor=>accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
        var block=(member as MethodDeclarationSyntax)?.Body??getter?.Body;
        if(block is not null&&!block.OpenBraceToken.IsMissing&&!block.CloseBraceToken.IsMissing){return(block.OpenBraceToken,block.CloseBraceToken);}
        var (expression,semicolon)=member switch{
            MethodDeclarationSyntax method=>(method.ExpressionBody,method.SemicolonToken),
            PropertyDeclarationSyntax{ExpressionBody:{} body,SemicolonToken:var end}=>(body,end),
            _=>(getter?.ExpressionBody,getter?.SemicolonToken??default)
        };
        if(expression is null||semicolon.RawKind==0||semicolon.IsMissing){return null;}
        return(expression.ArrowToken,semicolon);
    }

    internal static (string Opening,string Closing)? ReadExtensionFrame(SourceSnapshot source,ObjectDefinitionPart part){
        var text=source.Files.Single(file=>file.Path==part.Path).Text;
        var span=new TextSpan(part.Start,part.Length);
        var root=SyntaxFactory.ParseCompilationUnit(text);
        var declaration=root.FindNode(span,getInnermostNodeForTie:true);
        if(declaration.FullSpan!=span||declaration.Parent is not ExtensionBlockDeclarationSyntax extension
            ||extension.OpenBraceToken.IsMissing||extension.CloseBraceToken.IsMissing){return null;}
        var indent=new string(' ',4*extension.Ancestors().Count(node=>node is NamespaceDeclarationSyntax or TypeDeclarationSyntax));
        return(indent+text[extension.SpanStart..extension.OpenBraceToken.SpanStart].TrimEnd()+"{",indent+extension.CloseBraceToken.Text);
    }

    internal static int ObjectPartFirstLine(SourceSnapshot source,ObjectDefinitionPart part,bool includeExtension){
        var text=source.Files.Single(file=>file.Path==part.Path).Text;
        var span=new TextSpan(part.Start,part.Length);
        var node=SyntaxFactory.ParseCompilationUnit(text).FindNode(span,getInnermostNodeForTie:true);
        var start=part.Start;
        if(node.FullSpan==span){
            start=node.SpanStart;
            if(includeExtension&&node.Parent is ExtensionBlockDeclarationSyntax extension){start=extension.SpanStart;}
        }
        return SourceText.From(text).Lines.GetLineFromPosition(start).LineNumber+1;
    }

    // ファイルの構造を使い、部分宣言だけを切り出しても名前空間やextensionの字下げを保つ。
    internal static string FormatObjectPart(SourceSnapshot source,ObjectDefinitionPart part){
        var text=source.Files.Single(file=>file.Path==part.Path).Text;
        var formatted=FormatCompactSource(text);
        return LocateFormattedPart(text,formatted,part).Text;
    }

    internal static ObjectDefinitionPart LocateFormattedPart(string text,string formatted,ObjectDefinitionPart part){
        if(formatted==text){return part;}
        var span=new TextSpan(part.Start,part.Length);
        var root=SyntaxFactory.ParseCompilationUnit(text);
        var declaration=root.FindNode(span,getInnermostNodeForTie:true);
        if(declaration is not MemberDeclarationSyntax||declaration.FullSpan!=span){return part;}
        var positions=new Stack<int>();
        for(var node=declaration;node.Parent is{} parent;node=parent){
            positions.Push(parent.ChildNodes().TakeWhile(child=>child.FullSpan!=node.FullSpan||child.RawKind!=node.RawKind).Count());
        }
        SyntaxNode result=SyntaxFactory.ParseCompilationUnit(formatted);
        foreach(var position in positions){result=result.ChildNodes().ElementAt(position);}
        return part with{Start=result.FullSpan.Start,Length=result.FullSpan.Length,Text=result.ToFullString()};
    }

    internal static int[] FormattedPositions(string original,string formatted,int[] positions){
        if(positions.Length==0||original==formatted){return positions;}
        var before=SyntaxFactory.ParseCompilationUnit(original).DescendantTokens().ToArray();
        var after=SyntaxFactory.ParseCompilationUnit(formatted).DescendantTokens().ToArray();
        if(!before.Select(token=>token.Text).SequenceEqual(after.Select(token=>token.Text))){return [];}
        return positions.Select((position,index)=>{
            if(position<0||position>original.Length){return -1;}
            // 終端は直前のトークンに固定し、整形で追加された空白を選択範囲に含めない。
            var end=index%2!=0;
            var lower=0;var upper=before.Length-1;
            while(lower<upper){
                var middle=(lower+upper)/2;
                if(before[middle].Span.End<position||!end&&before[middle].Span.End==position){lower=middle+1;}else{upper=middle;}
            }
            return after[lower].SpanStart+Math.Clamp(position-before[lower].SpanStart,0,after[lower].Span.Length);
        }).ToArray();
    }

    internal static string FormatCompactSource(string text){
        var root=SyntaxFactory.ParseCompilationUnit(text);
        if(root.GetDiagnostics().Any(diagnostic=>diagnostic.Id!="CS1029")||root.DescendantTrivia(descendIntoTrivia:true)
            .Select(trivia=>trivia.GetStructure()).OfType<DirectiveTriviaSyntax>().Any(directive=>
                directive is not (NullableDirectiveTriviaSyntax or PragmaWarningDirectiveTriviaSyntax or ErrorDirectiveTriviaSyntax))){return text;}
        var normalized=root.NormalizeWhitespace(eol:"\n");
        var source=SourceText.From(normalized.ToFullString());
        var edits=new List<TextChange>();
        SyntaxToken previous=default;
        foreach(var token in normalized.DescendantTokens()){
            if(previous.RawKind!=0&&token.SpanStart>previous.Span.End){
                var span=TextSpan.FromBounds(previous.Span.End,token.SpanStart);
                var gap=source.ToString(span);
                if(gap.All(char.IsWhiteSpace)){
                    if(token.IsKind(SyntaxKind.OpenBraceToken)&&token.Parent is BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax or ExtensionBlockDeclarationSyntax or BlockSyntax or AccessorListSyntax){
                        edits.Add(new(span,""));
                    }else if(gap.Contains('\n')){
                        var singleLine=gap[gap.LastIndexOf('\n')..];
                        if(singleLine!=gap){edits.Add(new(span,singleLine));}
                    }else if(CanJoin(previous,token)){
                        edits.Add(new(span,""));
                    }
                }
            }
            previous=token;
        }
        var formatted=source.WithChanges(edits).ToString().TrimEnd()+'\n';
        return SyntaxFactory.AreEquivalent(root,SyntaxFactory.ParseCompilationUnit(formatted))?formatted:text;

        static bool CanJoin(SyntaxToken left,SyntaxToken right){
            if(!SyntaxFacts.IsPunctuation(left.Kind())&&!SyntaxFacts.IsPunctuation(right.Kind())){return false;}
            if(right.IsKind(SyntaxKind.IdentifierToken)&&right.Parent is MemberDeclarationSyntax or ParameterSyntax or VariableDeclaratorSyntax){return false;}
            var tokens=SyntaxFactory.ParseTokens(left.Text+right.Text).Where(item=>!item.IsKind(SyntaxKind.EndOfFileToken)).ToArray();
            return tokens is [var first,var second]&&first.Text==left.Text&&second.Text==right.Text;
        }
    }
}
