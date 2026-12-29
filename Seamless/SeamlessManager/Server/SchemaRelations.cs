using System.Text;
using Microsoft.CodeAnalysis;
namespace Seamless.Management.Server;
internal sealed record SchemaRelation(string Name,string ReferencedTable,string[] Columns,string[] ReferencedColumns,string? Problem);
/// <summary>宣言の位置。File は Schema プロジェクトのフォルダーから見たパス。行と列は1から数える。</summary>
internal sealed record SchemaPosition(string File,int Line,int Column);
internal sealed record SchemaTable(string Path,int? X,int? Y,ColumnDesign[] Columns,SchemaRelation[] Relations,SchemaPosition? Source);
/// <summary>関係図。Errors があるときは構文の誤りで一部の宣言を読めていないので、Tables は足りないことがある。Source は DB クラスの位置。</summary>
internal sealed record SchemaDiagram(string Revision,SchemaTable[] Tables,SourceProblem[] Errors,SchemaPosition? Source);
internal sealed record SchemaRelationRename(string Name,string NewName);
/// <summary>関係図での変更。Add・Remove・Move・Rename のうち1つを指定する。Revision は図を読んだときの値。</summary>
internal sealed record SchemaDiagramEdit(string Revision,string Table,ForeignKeyDesign? Add=null,string? Remove=null,int[]? Move=null,SchemaRelationRename? Rename=null);
/// <summary>Schema プロジェクトの C# を、関係図として読み書きする。DB には触れない。</summary>
internal static class SchemaRelations{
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
        if(RevisionOf(input)!=edit.Revision){throw new ManagementException("Conflict","図を開いた後にソースが変わりました。読み直してください。");}
        // 誤りがある間は、読めなかった表や列を無い物として書き換えてしまう。
        if(SyntaxErrors(input) is [var error,..]){
            throw new ManagementException("Validation",$"ソースに構文の誤りがあります。直してから変更してください。{error.File}({error.Line},{error.Column}): {error.Message}");
        }
        var before=Define(input.Source);
        var after=edit switch{
            {Add:{} relation,Remove:null,Move:null,Rename:null}=>Add(before,edit.Table,relation),
            {Add:null,Remove:{} name,Move:null,Rename:null}=>Remove(before,edit.Table,name),
            {Add:null,Remove:null,Move:[var x,var y],Rename:null}=>DatabaseDesigner.ApplyRelationshipPosition(before,edit.Table,x,y),
            {Add:null,Remove:null,Move:null,Rename:{} rename}=>Rename(before,edit.Table,rename),
            _=>throw new ManagementException("InvalidRequest","関係図の変更を1つ指定してください。")
        };
        for(var index=0;index<input.Files.Length;index++){
            if(after.Source.Files[index].Text==before.Source.Files[index].Text){continue;}
            var path=input.Files[index].FullPath;
            if(SourceProjectService.HashSourceFile(path)!=input.Hashes[index]){throw new ManagementException("Conflict","編集中にソースが変わりました。読み直してください。");}
            var original=await File.ReadAllBytesAsync(path,cancellation).ConfigureAwait(false);
            var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                await File.WriteAllTextAsync(temporary,after.Source.Files[index].Text,new UTF8Encoding(original.AsSpan().StartsWith(Encoding.UTF8.Preamble)),cancellation).ConfigureAwait(false);
                File.Move(temporary,path,true);
            }finally{File.Delete(temporary);}
        }
        return await ReadAsync(projects,cancellation).ConfigureAwait(false);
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
        // 規則の一覧の外部キーは、設定を残すため名前だけを書き換える。列の属性は名前だけを持つので、その1本だけを書き直す。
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
                DatabaseDesigner.RelationshipProblem(table,tables.GetValueOrDefault(relation.ReferencedTable),relation,model.ImportedRelations.Contains((table.Path,relation.Name)))))],source);
        })],errors,Position(input,database));
    }
}
