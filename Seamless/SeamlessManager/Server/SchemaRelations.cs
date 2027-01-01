using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.Management.Server;
internal sealed record SchemaRelation(string Name,string ReferencedTable,string[] Columns,string[] ReferencedColumns,string? Problem);
/// <summary>宣言の位置。File は Schema プロジェクトのフォルダーから見たパス。行と列は1から数える。</summary>
internal sealed record SchemaPosition(string File,int Line,int Column);
internal sealed record SchemaTable(string Path,int? X,int? Y,ColumnDesign[] Columns,SchemaRelation[] Relations,SchemaPosition? Source,bool UsesRelation=false);
/// <summary>関係図。Errors があるときは構文の誤りで一部の宣言を読めていないので、Tables は足りないことがある。Source は DB クラスの位置。</summary>
internal sealed record SchemaDiagram(string Revision,SchemaTable[] Tables,SourceProblem[] Errors,SchemaPosition? Source);
internal sealed record SchemaRelationRename(string Name,string NewName);
internal sealed record SchemaMapping(string Child,string Name,string Parent,string[] Columns,string[] ReferencedColumns);
internal sealed record SchemaMemberEdit(string Value,string? Column=null,bool ChangeType=false);
/// <summary>ソースへの変更。Add・Remove・Move・Rename・Member・Positions のうち1つを指定する。Revision は図を読んだときの値。</summary>
internal sealed record SchemaDiagramEdit(string Revision,string Table,ForeignKeyDesign? Add=null,string? Remove=null,int[]? Move=null,SchemaRelationRename? Rename=null,SchemaMemberEdit? Member=null,Dictionary<string,int[]?>? Positions=null,SchemaMapping[]? Mappings=null);
/// <summary>Schema プロジェクトの C# を、関係図として読み書きする。DB には触れない。</summary>
internal sealed record SchemaBufferRequest(Dictionary<string,string> Documents,SchemaDiagramEdit? Edit);
internal sealed record SchemaBufferChange(string Path,string? Before,string After);
internal sealed record SchemaBufferResult(SchemaDiagram Diagram,SchemaBufferChange[] Changes,CatalogObject[] Objects){
    /// <summary>名前の変更で、同じ名前を使っているが参照先を確かめられず、直していない場所。</summary>
    public RenameDoubt[] Unresolved{get;init;}=[];
}
internal static class SchemaRelations{
    private static Definition Change(SourceProjectService.SolutionInput input,Definition before,SchemaDiagramEdit edit,RenameTargets found){
        if(RevisionOf(input)!=edit.Revision){throw new ManagementException("Conflict","図を開いた後にソースが変わりました。読み直してください。");}
        // 誤りがある間は、読めなかった表や列を無い物として書き換えてしまう。
        if(SyntaxErrors(input) is [var error,..]){
            throw new ManagementException("Validation",$"ソースに構文の誤りがあります。直してから変更してください。{error.File}({error.Line},{error.Column}): {error.Message}");
        }
        if(edit.Mappings is{} mappings){
            if(mappings.Length==0||edit with{Mappings=null}!=new SchemaDiagramEdit(edit.Revision,"")){throw new ManagementException("InvalidRequest","外部キーの列対応だけを指定してください。");}
            foreach(var mapping in mappings){
                var model=DatabaseDesigner.ReadRelationshipModel(before);
                var relation=model.Tables.SingleOrDefault(t=>t.Path==mapping.Child)?.ForeignKeys.SingleOrDefault(r=>r.Name==mapping.Name&&r.ReferencedTable==mapping.Parent);
                if(relation is null||model.ImportedRelations.Contains((mapping.Child,mapping.Name))||relation.Columns.Length!=mapping.Columns.Length
                    ||!relation.Columns.ToHashSet(StringComparer.Ordinal).SetEquals(mapping.Columns)||mapping.Columns.Length!=mapping.ReferencedColumns.Length){
                    throw new ManagementException("Conflict","列の対応を変更できません。外部キーを確認してください。");
                }
                var updated=relation with{Columns=mapping.Columns,ReferencedColumns=mapping.ReferencedColumns};
                before=DatabaseDesigner.AddRelationship(DatabaseDesigner.RemoveRelationship(before,mapping.Child,mapping.Name),mapping.Child,updated);
            }
            return before;
        }
        return edit switch{
            {Positions:{Count:>0} positions,Member:null,Add:null,Remove:null,Move:null,Rename:null}=>EditPositions(before,positions),
            {Positions:not null}=>throw new ManagementException("InvalidRequest","位置変更だけを指定してください。"),
            {Member:{} member,Add:null,Remove:null,Move:null,Rename:null}=>EditMember(before,edit.Table,member,found),
            {Member:not null}=>throw new ManagementException("InvalidRequest","編集対象を1つ指定してください。"),
            {Add:{} relation,Remove:null,Move:null,Rename:null}=>Add(before,edit.Table,relation),
            {Add:null,Remove:{} name,Move:null,Rename:null}=>Remove(before,edit.Table,name),
            {Add:null,Remove:null,Move:[var x,var y],Rename:null}=>DatabaseDesigner.ApplyRelationshipPosition(before,edit.Table,x,y),
            {Add:null,Remove:null,Move:null,Rename:{} rename}=>Rename(before,edit.Table,rename),
            _=>throw new ManagementException("InvalidRequest","関係図の変更を1つ指定してください。")
        };
    }
    internal static SourceProjectService.SolutionInput WithDocuments(SourceProjectService.SolutionInput input,Dictionary<string,string> documents){
        var files=input.Source.Files.Select(file=>documents.TryGetValue(file.Path,out var text)
            ?file with{Text=text??throw new ManagementException("InvalidRequest","ソースがありません。")}:file).ToArray();
        var source=input.Source with{Files=files};
        return input with{Source=source,Hashes=files.Select(file=>ManagementJson.Hash(new{file.Path,file.Text})).ToArray()};
    }
    internal static async Task<SchemaBufferResult> PreviewAsync(DevelopmentProjects projects,SchemaBufferRequest request,CancellationToken cancellation){
        var input=await ReadInputAsync(projects,cancellation).ConfigureAwait(false);
        if(request.Documents is null){throw new ManagementException("InvalidRequest","エディターの内容を指定してください。");}
        input=WithDocuments(input,request.Documents);
        var source=input.Source;
        var before=Define(source);
        if(request.Edit is not{} edit){return new(Create(input,before,SyntaxErrors(input)),[],DatabaseDesigner.Objects(before));}
        var found=new RenameTargets();
        var after=Change(input,before,edit,found);
        // 名前の変更の記録は、最初の変更で新しいファイルになる。
        var texts=source.Files.ToDictionary(file=>file.Path,file=>file.Text,StringComparer.Ordinal);
        var updates=after.Source.Files.Select(file=>new SchemaBufferChange(file.Path,texts.GetValueOrDefault(file.Path),file.Text))
            .Where(change=>change.Before!=change.After).ToArray();
        var next=input with{Source=after.Source,Hashes=after.Source.Files.Select(file=>ManagementJson.Hash(new{file.Path,file.Text})).ToArray()};
        var errors=SyntaxErrors(next);
        if(errors.Length!=0){throw new ManagementException("Validation",errors[0].Message);}
        var others=SchemaRenames.OtherProjects(projects,found,after,request.Documents);
        return new(Create(next,after,errors),[..updates,..others.Changes],DatabaseDesigner.Objects(after)){Unresolved=others.Unresolved};
    }
    internal static async Task<SchemaDiagram> ReadAsync(DevelopmentProjects projects,CancellationToken cancellation){
        var input=await ReadInputAsync(projects,cancellation).ConfigureAwait(false);
        var errors=SyntaxErrors(input);
        try{
            return Create(input,Define(input.Source),errors);
        }catch(Exception)when(errors.Length>0){
            // 誤りのために DB クラスや規則を読めないときも、図を開けない理由として誤りの一覧を返す。
            return new(RevisionOf(input),[],errors,null);
        }
    }
    internal static async Task<SchemaDiagram> EditAsync(DevelopmentProjects projects,SchemaDiagramEdit edit,CancellationToken cancellation){
        var input=await ReadInputAsync(projects,cancellation).ConfigureAwait(false);
        var before=Define(input.Source);
        var found=new RenameTargets();
        var after=Change(input,before,edit,found);
        var others=SchemaRenames.OtherProjects(projects,found,after,new Dictionary<string,string>());
        var changes=new List<(string Path,string? Hash,byte[] Original,byte[] Updated)>();
        for(var index=0;index<input.Files.Length;index++){
            if(after.Source.Files[index].Text==before.Source.Files[index].Text){continue;}
            var path=input.Files[index].FullPath;
            var original=await File.ReadAllBytesAsync(path,cancellation).ConfigureAwait(false);
            var encoding=new UTF8Encoding(original.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            changes.Add((path,input.Hashes[index],original,[..encoding.GetPreamble(),..encoding.GetBytes(after.Source.Files[index].Text)]));
        }
        foreach(var file in after.Source.Files.Skip(input.Files.Length)){
            var path=Path.Combine(Path.GetDirectoryName(projects.SchemaProject)!,file.Path);
            changes.Add((path,null,[],new UTF8Encoding(false).GetBytes(file.Text)));
        }
        foreach(var change in others.Changes){
            var path=Path.GetFullPath(change.Path,projects.SchemaDirectory);
            var original=await File.ReadAllBytesAsync(path,cancellation).ConfigureAwait(false);
            var encoding=new UTF8Encoding(original.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            changes.Add((path,SourceProjectService.HashSourceFile(path),original,[..encoding.GetPreamble(),..encoding.GetBytes(change.After)]));
        }
        var written=0;
        try{
            foreach(var change in changes){
                cancellation.ThrowIfCancellationRequested();
                if(change.Hash is null?File.Exists(change.Path):SourceProjectService.HashSourceFile(change.Path)!=change.Hash){throw new ManagementException("Conflict","編集中にソースが変わりました。読み直してください。");}
                Replace(change.Path,change.Updated);
                written++;
            }
        }catch(Exception failure){
            var errors=new List<Exception>{failure};
            for(var i=written-1;i>=0;i--){
                var change=changes[i];
                try{
                    if(!File.ReadAllBytes(change.Path).AsSpan().SequenceEqual(change.Updated)){throw new IOException("外部の変更を保護したため復元できません: "+change.Path);}
                    if(change.Hash is null){File.Delete(change.Path);}
                    else{Replace(change.Path,change.Original);}
                }catch(Exception rollback){errors.Add(rollback);}
            }
            if(errors.Count>1){throw new AggregateException(errors);}
            throw;
        }
        static void Replace(string path,byte[] bytes){
            var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                File.WriteAllBytes(temporary,bytes);
                File.Move(temporary,path,true);
            }finally{File.Delete(temporary);}
        }
        return await ReadAsync(projects,cancellation).ConfigureAwait(false);
    }
    private static Definition EditPositions(Definition definition,Dictionary<string,int[]?> positions){
        foreach(var (path,point) in positions){
            definition=point switch{
                null=>DatabaseDesigner.ClearRelationshipPosition(definition,path),
                [var x,var y]=>DatabaseDesigner.ApplyRelationshipPosition(definition,path,x,y),
                _=>throw new ManagementException("InvalidRequest","表の座標を指定してください。")
            };
        }
        return definition;
    }
    internal static Definition EditMember(Definition before,string path,SchemaMemberEdit edit,RenameTargets? found=null){
        var name=edit.Value.Trim();
        if(!edit.ChangeType&&(!SyntaxFacts.IsValidIdentifier(name)||SyntaxFacts.GetKeywordKind(name)!=SyntaxKind.None)){
            throw new ManagementException("Validation","有効な C# の名前を入力してください。");
        }
        // クエリの受け手は生成される型なので、生成も通して解析しないと参照を見落とす。
        var compilation=SchemaRenames.Analyze(before);
        var database=compilation.GetTypeByMetadataName(before.EntryType)!;
        var tables=DatabaseDesigner.ReadRelationshipModel(before).Tables;
        var table=tables.SingleOrDefault(item=>item.Path==path);
        if(table is null){
            if(edit.ChangeType){throw new ManagementException("NotFound","指定した表がありません。");}
            if(edit.Column is{} member){
                var rows=tables.Select(item=>RowType(database,item.Path)).ToArray();
                return SchemaRenames.ResultColumn(before,compilation,rows,path,member,name,found);
            }
            var language=RelationalLanguageModel.ForTree(before);
            if(language?.RenameFromTree(before,path,name,true) is{} renamed){return renamed;}
            if(SchemaRenames.Procedure(before,compilation,path,name,found) is{} procedure){return procedure;}
            found?.Set(compilation,DatabaseDesigner.QuerySymbols(before,compilation,path),name);
            var query=DatabaseDesigner.RenameQuery(before,path,name,compilation);
            query=query with{Source=query.Source with{Files=query.Source.Files.Select((file,i)=>file with{Path=before.Source.Files[i].Path}).ToArray()}};
            SchemaRenames.CheckErrors(compilation,query);
            return query;
        }
        var row=RowType(database,path)??throw new ManagementException("NotFound","行型がありません。");
        var targets=new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var types=new Dictionary<ISymbol,TypeSyntax>(SymbolEqualityComparer.Default);
        if(edit.Column is{} column){
            var property=row.GetMembers(column).OfType<IPropertySymbol>().SingleOrDefault(item=>!item.IsStatic&&item.PartialDefinitionPart is null);
            if(property is null||!table.Columns.Any(item=>item.Name==column)){throw new ManagementException("NotFound","列がありません。");}
            if(edit.ChangeType){
                var parsed=SyntaxFactory.ParseTypeName(name);
                if(parsed.ContainsDiagnostics||parsed.DescendantTrivia().Any(item=>!item.IsKind(SyntaxKind.WhitespaceTrivia))||parsed is not (PredefinedTypeSyntax or IdentifierNameSyntax or NullableTypeSyntax)){
                    throw new ManagementException("Validation","列の型を確認してください。");
                }
                var pending=new Queue<(string Path,string Column)>();
                var visited=new HashSet<(string Path,string Column)>();
                pending.Enqueue((path,column));
                while(pending.TryDequeue(out var current)){
                    if(!visited.Add(current)){continue;}
                    var owner=tables.Single(item=>item.Path==current.Path);
                    var symbol=RowType(database,current.Path)!.GetMembers(current.Column).OfType<IPropertySymbol>().Single(item=>item.PartialDefinitionPart is null);
                    var nullable=current==(path,column)?parsed is NullableTypeSyntax:symbol.Type.NullableAnnotation==NullableAnnotation.Annotated||symbol.Type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T;
                    var baseType=parsed is NullableTypeSyntax optional?optional.ElementType:parsed;
                    if(nullable&&owner.UsesRelation){throw new ManagementException("Validation","Relation の列は NULL を許しません。");}
                    var type=nullable?SyntaxFactory.NullableType(baseType):baseType;
                    var syntax=(PropertyDeclarationSyntax)symbol.DeclaringSyntaxReferences.First().GetSyntax();
                    var info=compilation.GetSemanticModel(syntax.SyntaxTree).GetSpeculativeTypeInfo(syntax.Type.SpanStart,type,SpeculativeBindingOption.BindAsTypeOrNamespace);
                    if(info.Type is null or {TypeKind:TypeKind.Error} or {SpecialType:SpecialType.System_Void}){throw new ManagementException("Validation","使えない列型です: "+type);}
                    types[symbol]=type;
                    foreach(var child in tables){
                        foreach(var key in child.ForeignKeys){
                            foreach(var pair in key.Columns.Zip(key.ReferencedColumns)){
                                var from=(child.Path,pair.First);
                                var to=(key.ReferencedTable,pair.Second);
                                if(current==from){pending.Enqueue(to);}
                                if(current==to){pending.Enqueue(from);}
                            }
                        }
                    }
                }
            }else{
                if(row.GetMembers(name).Length>0){throw new ManagementException("Conflict","同じ名前の列があります。");}
                targets.Add(property);
            }
        }else{
            if(edit.ChangeType){throw new ManagementException("Validation","型を変更する列を指定してください。");}
            var owner=database;
            foreach(var part in path.Split('.')[..^1]){owner=(INamedTypeSymbol)owner.GetMembers(part).OfType<IPropertySymbol>().Single().Type;}
            if(name=="Database"||owner.GetMembers(name).Length>0||row.ContainingNamespace.GetTypeMembers(name).Length>0){
                throw new ManagementException("Conflict","同じ名前の表か型があります。");
            }
            var declared=owner.GetMembers(table.Name).OfType<IPropertySymbol>().Single();
            targets.Add(declared);
            targets.Add(row);
            // キーの型を行の型の名前に合わせて生成しているときは、キーの型の名前も変わる。
            if(declared.Type is INamedTypeSymbol{TypeArguments:[INamedTypeSymbol key,_]}&&key.Name==row.Name&&SchemaRenames.IsGenerated(before,key)){targets.Add(key);}
            SchemaRenames.AddGeneratedReaders(targets,before,compilation,table.Name,row);
        }
        if(edit.Column is{} renamedColumn&&!edit.ChangeType){SchemaRenames.AddGeneratedKeys(targets,before,row,renamedColumn);}
        if(!edit.ChangeType){found?.Set(compilation,targets,name);}
        var files=SchemaRenames.Rewrite(before,compilation,targets,types,name);
        var updated=before with{Source=before.Source with{Files=files,Revision=Guid.NewGuid().ToString("N")}};
        if(table.UsesRelation&&RelationalLanguageModel.ForTree(before) is{} relational){
            if(edit.ChangeType){_=RelationalLanguageModel.ForTree(updated);}
            else{updated=relational.RenameFromTree(updated,edit.Column is null?path:path+"."+edit.Column,name,false)!;}
        }
        var expected=edit.Column is null?table with{Name=name}:table;
        var result=DatabaseDesigner.ReadRelationshipModel(updated).Tables.SingleOrDefault(item=>item.Path==expected.Path);
        if(result is null||edit.Column is not null&&!result.Columns.Any(item=>item.Name==(edit.ChangeType?edit.Column:name))){
            throw new ManagementException("Validation","変更した宣言を読み取れません。");
        }
        if(edit.ChangeType){return updated;}
        SchemaRenames.CheckErrors(compilation,updated);
        return RenameRecords.Append(updated,path,edit.Column,name);
    }
    internal static Task<SourceProjectService.SolutionInput> ReadInputAsync(DevelopmentProjects projects,CancellationToken cancellation)=>
        SourceProjectService.ReadSolutionInputAsync(new(projects.SchemaProject,"net10.0"){Configuration="Debug"},cancellation);
    private static string RevisionOf(SourceProjectService.SolutionInput input)=>ManagementJson.Hash(input.Hashes);
    internal static Definition Define(SourceSnapshot source)=>new("schema","schema",DefinitionKind.Database,FindEntryType(source),"",source);
    private static string FindEntryType(SourceSnapshot source){
        var compilation=DatabaseDesigner.Compilation(new("schema","schema",DefinitionKind.Database,"","",source));
        var found=new List<string>();
        Visit(compilation.Assembly.GlobalNamespace);
        if(found.Count!=1){throw new ManagementException("Unsupported","Schema プロジェクトの DB クラスを1つに決められません。");}
        return found[0];
        void Visit(INamespaceSymbol space){
            foreach(var type in space.GetTypeMembers()){
                if(type.BaseType?.ToDisplayString()=="Seamless.Database.DatabaseContainer"){
                    var parent=space.IsGlobalNamespace?"":space.ToDisplayString()+".";
                    found.Add(parent+type.MetadataName);
                }
            }
            foreach(var child in space.GetNamespaceMembers()){Visit(child);}
        }
    }
    // 図は C# の宣言だけを読む。関係代数(.rel)の誤りでは、表も列も欠けない。
    private static SourceProblem[] SyntaxErrors(SourceProjectService.SolutionInput input)=>
        SourceChanges.ReadProblems(input.Source with{Files=[..input.Source.Files.Where(SourceEditor.IsCSharp)]});
    private static SchemaPosition Position(SourceProjectService.SolutionInput input,Location location){
        var start=location.GetLineSpan().StartLinePosition;
        var file=input.Files.First(file=>file.Path==location.SourceTree!.FilePath).FullPath;
        return new(Path.GetRelativePath(Path.GetDirectoryName(input.Request.Path)!,file).Replace('\\','/'),start.Line+1,start.Character+1);
    }
    internal static SchemaPosition? Position(SourceProjectService.SolutionInput input,ISymbol symbol)=>
        symbol.Locations.Where(static location=>location.IsInSource&&location.SourceTree!.FilePath!=DatabaseDesigner.GeneratedTablesPath)
            .Select(location=>Position(input,location)).FirstOrDefault();
    // 表の経路から行の型をたどる。列の宣言は行の型にあるので、表を開くときはそこを見せる。
    internal static INamedTypeSymbol? RowType(INamedTypeSymbol database,string path){
        var type=database;
        foreach(var name in path.Split('.')){
            type=type?.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault()?.Type as INamedTypeSymbol;
        }
        return type?.TypeArguments.LastOrDefault() as INamedTypeSymbol;
    }
    private static void RequireName(string name){
        if(string.IsNullOrWhiteSpace(name)){throw new ManagementException("Validation","外部キーの名前を入力してください。");}
    }
    private static Definition Add(Definition definition,string path,ForeignKeyDesign relation){
        RequireName(relation.Name);
        return DatabaseDesigner.AddRelationship(definition,path,relation);
    }
    private static Definition Rename(Definition definition,string path,SchemaRelationRename rename){
        RequireName(rename.NewName);
        var model=DatabaseDesigner.ReadRelationshipModel(definition);
        var relation=model.Tables.SingleOrDefault(table=>table.Path==path)?.ForeignKeys.SingleOrDefault(relation=>relation.Name==rename.Name)
            ??throw new ManagementException("NotFound","外部キーがありません: "+rename.Name);
        if(rename.Name==rename.NewName){return definition;}
        // 規則の一覧の外部キーは、設定を残すため名前だけを書き換える。列の属性は参照名と連鎖設定を保持する。
        if(model.ImportedRelations.Contains((path,rename.Name))){return DatabaseDesigner.RenameRelationship(definition,path,rename.Name,rename.NewName);}
        return DatabaseDesigner.AddRelationship(DatabaseDesigner.RemoveRelationship(definition,path,rename.Name),path,relation with{Name=rename.NewName});
    }
    // 同じ外部キーが列の属性と規則の一覧の両方にあるときは、1つとして扱い、規則の一覧の名前と設定を使う。
    private static bool IsNavigation(DatabaseDesigner.RelationshipModel model,TableDesign table,ForeignKeyDesign relation)=>
        !model.ImportedRelations.Contains((table.Path,relation.Name))&&
        table.ForeignKeys.Any(other=>model.ImportedRelations.Contains((table.Path,other.Name))&&SameColumns(other,relation));
    private static bool SameColumns(ForeignKeyDesign left,ForeignKeyDesign right)=>left.ReferencedTable==right.ReferencedTable&&
        left.Columns.Zip(left.ReferencedColumns).ToHashSet().SetEquals(right.Columns.Zip(right.ReferencedColumns));
    private static Definition Remove(Definition definition,string path,string name){
        var model=DatabaseDesigner.ReadRelationshipModel(definition);
        var table=model.Tables.SingleOrDefault(table=>table.Path==path);
        var relation=table?.ForeignKeys.SingleOrDefault(relation=>relation.Name==name);
        var result=DatabaseDesigner.RemoveRelationship(definition,path,name);
        if(relation is not null){
            foreach(var navigation in table!.ForeignKeys.Where(other=>other.Name!=name&&IsNavigation(model,table,other)&&SameColumns(other,relation))){
                result=DatabaseDesigner.RemoveRelationship(result,path,navigation.Name);
            }
        }
        return result;
    }
    private static SchemaDiagram Create(SourceProjectService.SolutionInput input,Definition definition,SourceProblem[] errors){
        var database=DatabaseDesigner.Compilation(definition).GetTypeByMetadataName(definition.EntryType)!;
        var model=DatabaseDesigner.ReadRelationshipModel(definition);
        var tables=model.Tables.ToDictionary(table=>table.Path,StringComparer.Ordinal);
        return new(RevisionOf(input),[..model.Tables.Select(table=>{
            int? x=null,y=null;
            if(model.Positions.TryGetValue(table.Path,out var position)){(x,y)=position;}
            SchemaPosition? source=null;
            if(RowType(database,table.Path) is{} row){source=Position(input,row);}
            return new SchemaTable(table.Path,x,y,table.Columns,[..table.ForeignKeys.Where(relation=>!IsNavigation(model,table,relation)).Select(relation=>new SchemaRelation(relation.Name,relation.ReferencedTable,relation.Columns,relation.ReferencedColumns,
                DatabaseDesigner.RelationshipProblem(table,tables.GetValueOrDefault(relation.ReferencedTable),relation,model.ImportedRelations.Contains((table.Path,relation.Name)))))],source,table.UsesRelation);
        })],errors,Position(input,database));
    }
}
