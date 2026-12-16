extern alias DatabaseModel;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database;
using Model=DatabaseModel::Shared.Database.Generation;
namespace Seamless.Management.Server;
internal sealed partial class NativeRuntime{
    internal static CodeCompletionResult CompleteRelational(Definition definition,SourceSnapshot source,string path,int position,
        bool query,CancellationToken cancellationToken){
        cancellationToken.ThrowIfCancellationRequested();
        var file=source.Files.Single(item=>item.Path==path);
        var text=file.Text;
        var start=position;
        var end=position;
        while(start>0&&SyntaxFacts.IsIdentifierPartCharacter(text[start-1])){start--;}
        while(end<text.Length&&SyntaxFacts.IsIdentifierPartCharacter(text[end])){end++;}
        if(start>0&&text[start-1]=='@'){start--;}
        var parameter=text[start..position].StartsWith('@');
        var marker=parameter?"@補完位置":"補完位置";
        var prefix=text[start..position].TrimStart('@');
        Model.RelationalCatalog? catalog=null;
        var allFiles=source.Files.Where(item=>SourceEditor.IsRelationalPath(item.Path))
            .ToDictionary(item=>item.Path,item=>Model.RelationalParser.Parse(item.Text).File,StringComparer.Ordinal);
        foreach(var probe in new[]{text[..start]+marker+text[end..],text[..start]+marker}){
            var diagnostics=new List<Model.RelationalDiagnostic>();
            var tokens=Model.RelationalLexer.Lex(probe,diagnostics);
            if(!tokens.Any(token=>token.Span.Start==start&&token.Text=="補完位置")){break;}
            var (parsed,steps)=Model.RelationalParser.ParseCompletion(probe,start,query);
            if(steps.Length>0){return Result(steps.Select(step=>(step,"","Keyword")));}
            if(!parsed.Declarations.Any(item=>item.Span.Start<=start&&start<item.Span.End)){
                var before=tokens.TakeWhile(token=>token.Span.Start<start);
                var balance=before.Count(token=>token.Kind==Model.RelationalTokenKind.OpenParen)
                    -before.Count(token=>token.Kind==Model.RelationalTokenKind.CloseParen);
                if(balance>0){
                    (parsed,steps)=Model.RelationalParser.ParseCompletion(text[..start]+marker+new string(')',balance),start,query);
                    if(steps.Length>0){return Result(steps.Select(step=>(step,"","Function")));}
                }
            }
            if(!parsed.Declarations.Any(item=>item.Span.Start<=start&&start<item.Span.End)){continue;}
            if(!query){
                var names=parsed.Declarations.Select(item=>(item.Schema?.Text,item.Name.Text)).ToHashSet();
                parsed=parsed with{Declarations=[..parsed.Declarations,..allFiles[path].Declarations.Where(item=>
                    item.Span.Start>position&&!names.Contains((item.Schema?.Text,item.Name.Text)))]};
            }
            var files=allFiles.Where(item=>item.Key!=path).Append(new(path,parsed))
                .Where(item=>item.Value.Database is not{} owner||owner.Text==definition.EntryType||owner.Text==definition.EntryType.Split('.').Last())
                .Select(item=>new Model.RelationalSourceFile(item.Key,null,item.Value));
            catalog??=BuildCatalog();
            var candidates=Model.RelationalBinder.Complete(catalog,files,path,start);
            if(candidates.Length>0){return Result(candidates);}
        }
        return Result([]);
        Model.RelationalCatalog BuildCatalog(){
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot=source with{Files=source.Files.Where(SourceEditor.IsCSharp).ToArray()};
            var analysis=definition with{Source=snapshot};
            var compilation=DatabaseDesigner.Compilation(analysis);
            var objects=DatabaseDesigner.ReadDatabaseStructure(analysis,compilation).Objects
                .Where(item=>item is{UsesRelation:true,Kind:"Table"})
                .Select(item=>(Item:item,Row:compilation.GetTypeByMetadataName(item.RecordType.Replace("global::","",StringComparison.Ordinal))))
                .Where(pair=>pair.Row is not null)
                .Select(pair=>new Model.RelationalCatalogObject(pair.Item.Schema.Length==0?null:pair.Item.Schema,pair.Item.Name,
                    Model.RelationalCatalogKind.Relation,Model.DatabaseContainerGeneration.RelationalHeadingOf(pair.Row!))).ToImmutableArray();
            return new(objects,written=>Model.DatabaseContainerGeneration.ResolveRelationalType(compilation,written));
        }
        CodeCompletionResult Result(IEnumerable<(string Name,string Detail,string Kind)> candidates){
            cancellationToken.ThrowIfCancellationRequested();
            var items=candidates.Where(item=>item.Name.TrimStart('@').StartsWith(prefix,StringComparison.Ordinal)||
                item.Kind=="Column"&&item.Name[(item.Name.LastIndexOf('.')+1)..].StartsWith(prefix,StringComparison.Ordinal))
                .DistinctBy(item=>item.Name).Take(CSharpCodeCompletion.MaximumItems+1)
                .Select(item=>new CodeCompletionItem(item.Detail.Length==0?item.Name:item.Name+" · "+item.Detail,item.Name,item.Kind)).ToArray();
            return new(source.Hash(),path,start,end-start,items.Take(CSharpCodeCompletion.MaximumItems).ToArray(),items.Length>CSharpCodeCompletion.MaximumItems);
        }
    }
    private const string RelationalQueryPath="Query.rel";
    private static (string Code,SourceFile? Generated,ExecutionPlanDocument? Plan,DiagnosticInfo[] Diagnostics) BuildRelationalAdHoc(
        string code,Definition definition,Type entry,IReadOnlyList<byte[]> dependencies,bool includePlan){
        var (body,syntaxDiagnostics)=Model.RelationalParser.ParseQuery(code);
        if(body is null||syntaxDiagnostics.Length!=0){
            return ("",null,null,syntaxDiagnostics.Select(item=>RelationalAdHocDiagnostic(item,RelationalQueryPath)).ToArray());
        }
        var files=definition.Source.Files.Where(file=>SourceEditor.IsRelationalPath(file.Path)).ToArray();
        if(files.Length==0){
            throw new ManagementException("Unsupported","このDBにREL定義がありません。");
        }
        var sources=new List<Model.RelationalSourceFile>();
        var paths=new Dictionary<string,string>(StringComparer.Ordinal){{RelationalQueryPath,RelationalQueryPath}};
        foreach(var file in files){
            var result=Model.RelationalParser.Parse(file.Text);
            if(result.Diagnostics.Length!=0){
                return ("",null,null,result.Diagnostics.Select(item=>RelationalAdHocDiagnostic(item,file.Path)).ToArray());
            }
            var path="Definition"+sources.Count+".rel";
            paths.Add(path,file.Path);
            sources.Add(new(path,null,result.File));
        }
        var references=SourceEditor.PlatformReferences().Concat(dependencies.Select(bytes=>MetadataReference.CreateFromImage(bytes)));
        var compilation=CSharpCompilation.Create("RelationalAdHocCatalog",references:references);
        var database=compilation.GetTypeByMetadataName(entry.FullName!)
            ??throw new ManagementException("Unsupported","RELクエリのDB型を取得できません。");
        var objects=ImmutableArray.CreateBuilder<Model.RelationalCatalogObject>();
        var rowTypes=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var table in DatabaseTableDeclaration.ReadStoredCollections(entry)){
            var (schema,name)=RelationalAdHocName(table.Path);
            var stored=table.Property.PropertyType.GetGenericTypeDefinition();
            if(stored==typeof(Relation<>)||stored==typeof(Relation<,>)){
                INamedTypeSymbol owner=database;
                foreach(var property in table.Access){
                    if(owner.GetMembers(property.Name).OfType<IPropertySymbol>().SingleOrDefault()?.Type is not INamedTypeSymbol type){
                        throw new ManagementException("Unsupported","リレーションの型を取得できません: "+table.Path);
                    }
                    owner=type;
                }
                var row=(INamedTypeSymbol)owner.TypeArguments[^1];
                var rowType=table.Property.PropertyType.GetGenericArguments()[^1];
                var heading=Model.DatabaseContainerGeneration.RelationalHeadingOf(row,GeneratedRecordShape.IsDeclaredRecord(rowType));
                var relation=new Model.RelationalCatalogObject(schema,name,Model.RelationalCatalogKind.Relation,heading);
                objects.Add(relation);
                rowTypes.Add(relation.QualifiedName,row.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }else{
                objects.Add(new(schema,name,Model.RelationalCatalogKind.Table,new([])));
            }
        }
        foreach(var item in NativeCatalog.Read(entry,null).Where(item=>item.QueryMethod is not null&&!item.Details.Object.UsesRelation)){
            var (schema,name)=RelationalAdHocName(item.Details.Object.Id);
            var kind=item.Details.Object.Kind is "View" or "Property"?Model.RelationalCatalogKind.View:Model.RelationalCatalogKind.Function;
            objects.Add(new(schema,name,kind,new([])));
        }
        var occupied=sources.SelectMany(source=>source.File.Declarations).Select(item=>item.Name.Text)
            .Concat(objects.Select(item=>item.QualifiedName)).ToHashSet(StringComparer.Ordinal);
        var nameOfQuery="一時問い合わせ";
        while(occupied.Contains(nameOfQuery)){nameOfQuery+="_";}
        var declaration=new Model.RelationalDeclaration(new([new(nameOfQuery,body.Span)],body.Span),false,null,false,[],body,body.Span);
        sources.Add(new(RelationalQueryPath,null,new([declaration])));
        var catalog=new Model.RelationalCatalog(objects.ToImmutable(),written=>Model.DatabaseContainerGeneration.ResolveRelationalType(compilation,written));
        var bound=Model.RelationalBinder.Bind(catalog,sources);
        if(bound.Diagnostics.Length!=0){
            return ("",null,null,bound.Diagnostics.Select(item=>RelationalAdHocDiagnostic(item,paths.GetValueOrDefault(item.Path??"",RelationalQueryPath))).ToArray());
        }
        var target=new Model.RelationalCSharpTarget("SeamlessAdHoc",database.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            "RelationalQueries",relation=>rowTypes[relation.QualifiedName],HideIntermediateRows:false);
        var optimized=Model.RelationalOptimizer.Optimize(bound.Declarations);
        var output=Model.RelationalCSharpWriter.WriteQuery(target,optimized,nameOfQuery);
        var plan=includePlan&&output.Diagnostics.Length==0
            ?BuildRelationalDisplayPlan(nameOfQuery,paths,bound.Declarations,optimized,target,output.Source)
            :null;
        return ("q."+nameOfQuery,new("RelationalQuery.g.cs",output.Source),plan,
            output.Diagnostics.Select(item=>RelationalAdHocDiagnostic(item,paths.GetValueOrDefault(item.Path??"",RelationalQueryPath))).ToArray());
    }
    private static ExecutionPlanDocument BuildRelationalDisplayPlan(string name,IReadOnlyDictionary<string,string> paths,
        ImmutableArray<Model.RelationalBoundDeclaration> original,ImmutableArray<Model.RelationalBoundDeclaration> optimized,
        Model.RelationalCSharpTarget target,string emitted){
        var nodes=new List<ExecutionPlanNode>();
        var edges=new List<ExecutionPlanEdge>();
        var originalByName=original.ToDictionary(item=>item.QualifiedName,StringComparer.Ordinal);
        var optimizedByName=optimized.ToDictionary(item=>item.QualifiedName,StringComparer.Ordinal);
        var originalRoot=Visit(originalByName[name].Plan,RelationalQueryPath,originalByName,"Original",[]);
        var optimizedRoot=Visit(optimizedByName[name].Plan,RelationalQueryPath,optimizedByName,"Selected",[]);
        var before=Model.RelationalCSharpWriter.Write(target with{ExpandCallsForDisplay=true},original,name);
        nodes[0].Properties[DatabaseDesigner.RelationalCSharpProperty]=MemberCode(before.Source,name);
        nodes[0].Properties[DatabaseDesigner.RelationalOptimizedCSharpProperty]=MemberCode(emitted,name);
        var optimizedExpanded=Model.RelationalCSharpWriter.Write(target with{ExpandCallsForDisplay=true},optimized,name);
        nodes[0].Properties[DatabaseDesigner.RelationalOptimizedExpansionProperty]=MemberCode(optimizedExpanded.Source,name);
        if(originalRoot!=optimizedRoot){edges.Add(new(originalRoot,optimizedRoot,"SourceMapping"));}
        return new(2,name,"","","",nodes.ToArray(),ManagementJson.Element<object?>(null)){Edges=edges.ToArray()};
        string Visit(Model.RelationalPlan plan,string path,IReadOnlyDictionary<string,Model.RelationalBoundDeclaration> declarations,
            string layer,HashSet<string> callers){
            var id=layer+nodes.Count;
            var shape=plan.GetType().Name["Relational".Length..^"Plan".Length];
            var label=plan switch{
                Model.RelationalScanPlan scan=>scan.Relation.QualifiedName,
                Model.RelationalCallPlan call=>Model.RelationalCatalog.Qualify(call.Schema,call.Name),
                Model.RelationalRecursiveReferencePlan=>"再帰参照",
                _=>shape
            };
            var node=new ExecutionPlanNode(id,"Source"+shape,label,[],null,paths[path],plan.Span.Start,plan.Span.Length,new()){Layer=layer};
            var index=nodes.Count;
            nodes.Add(node);
            var inputs=new List<string>();
            if(plan is Model.RelationalCallPlan callPlan){
                var callee=Model.RelationalCatalog.Qualify(callPlan.Schema,callPlan.Name);
                if(declarations.TryGetValue(callee,out var targetBody)&&callers.Add(callee)){
                    inputs.Add(Visit(targetBody.Plan,targetBody.Path,declarations,layer,callers));
                    callers.Remove(callee);
                }
            }
            IEnumerable<Model.RelationalPlan> children=plan switch{
                Model.RelationalFilterPlan filter=>[filter.Input],
                Model.RelationalProjectPlan project=>[project.Input],
                Model.RelationalRenamePlan rename=>[rename.Input],
                Model.RelationalGroupPlan group=>[group.Input],
                Model.RelationalJoinPlan join=>[join.Left,join.Right],
                Model.RelationalSetPlan set=>[set.Left,set.Right],
                Model.RelationalDividePlan divide=>[divide.Left,divide.Right],
                Model.RelationalRecursivePlan recursion=>[recursion.Base,recursion.Step],
                _=>[]
            };
            inputs.AddRange(children.Select(child=>Visit(child,path,declarations,layer,callers)));
            nodes[index]=node with{Inputs=inputs.ToArray()};
            edges.AddRange(inputs.Select(input=>new ExecutionPlanEdge(input,id,layer=="Original"?"OriginalDataFlow":"DataFlow")));
            return id;
        }
        static string MemberCode(string source,string name){
            var syntax=SyntaxFactory.ParseCompilationUnit(source,options:new CSharpParseOptions(LanguageVersion.CSharp14));
            var member=syntax.DescendantNodes().OfType<PropertyDeclarationSyntax>().FirstOrDefault(property=>
                property.Identifier.ValueText==name&&property.Parent is ExtensionBlockDeclarationSyntax);
            if(member?.Parent is not ExtensionBlockDeclarationSyntax extension){return "";}
            var block=extension.WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(member));
            return block.ReplaceTrivia(block.DescendantTrivia(descendIntoTrivia:true).Where(trivia=>trivia.IsDirective),(_,_)=>default).ToFullString();
        }
    }
    private static (string? Schema,string Name) RelationalAdHocName(string path){
        var index=path.LastIndexOf('.');
        if(index<0){return (null,path);}
        return (path[..index],path[(index+1)..]);
    }
    private static DiagnosticInfo RelationalAdHocDiagnostic(Model.RelationalDiagnostic diagnostic,string path)=>
        new(diagnostic.Id,diagnostic.Message,path,diagnostic.Span.Start,diagnostic.Span.Length);
}
