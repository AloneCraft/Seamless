using System.Text;
using Microsoft.CodeAnalysis;
namespace Seamless.Management.Server;
internal sealed record SchemaRelation(string Name,string ReferencedTable,string[] Columns,string[] ReferencedColumns,string? Problem);
internal sealed record SchemaTable(string Path,int? X,int? Y,ColumnDesign[] Columns,SchemaRelation[] Relations);
internal sealed record SchemaDiagram(string Revision,SchemaTable[] Tables);
/// <summary>関係図での変更。Add・Remove・Move のうち1つを指定する。Revision は図を読んだときの値。</summary>
internal sealed record SchemaDiagramEdit(string Revision,string Table,ForeignKeyDesign? Add=null,string? Remove=null,int[]? Move=null);
/// <summary>Schema プロジェクトの C# を、関係図として読み書きする。DB には触れない。</summary>
internal static class SchemaRelations{
    internal static async Task<SchemaDiagram> ReadAsync(DevelopmentProjects projects,CancellationToken cancellation){
        var input=await ReadInputAsync(projects,cancellation).ConfigureAwait(false);
        return Create(input,Define(input.Source));
    }
    internal static async Task<SchemaDiagram> EditAsync(DevelopmentProjects projects,SchemaDiagramEdit edit,CancellationToken cancellation){
        var input=await ReadInputAsync(projects,cancellation).ConfigureAwait(false);
        if(RevisionOf(input)!=edit.Revision){throw new ManagementException("Conflict","図を開いた後にソースが変わりました。読み直してください。");}
        var before=Define(input.Source);
        var after=edit switch{
            {Add:{} relation,Remove:null,Move:null}=>DatabaseDesigner.AddRelationship(before,edit.Table,relation),
            {Add:null,Remove:{} name,Move:null}=>Remove(before,edit.Table,name),
            {Add:null,Remove:null,Move:[var x,var y]}=>DatabaseDesigner.ApplyRelationshipPosition(before,edit.Table,x,y),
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
    private static Task<SourceProjectService.SolutionInput> ReadInputAsync(DevelopmentProjects projects,CancellationToken cancellation)=>
        SourceProjectService.ReadSolutionInputAsync(new(projects.SchemaProject,"net10.0"){Configuration="Debug"},cancellation);
    private static string RevisionOf(SourceProjectService.SolutionInput input)=>ManagementJson.Hash(input.Hashes);
    private static Definition Define(SourceSnapshot source)=>new("schema","schema",DefinitionKind.Database,FindEntryType(source),"",source);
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
    private static SchemaDiagram Create(SourceProjectService.SolutionInput input,Definition definition){
        var model=DatabaseDesigner.ReadRelationshipModel(definition);
        var tables=model.Tables.ToDictionary(table=>table.Path,StringComparer.Ordinal);
        return new(RevisionOf(input),[..model.Tables.Select(table=>{
            int? x=null,y=null;
            if(model.Positions.TryGetValue(table.Path,out var position)){(x,y)=position;}
            return new SchemaTable(table.Path,x,y,table.Columns,[..table.ForeignKeys.Where(relation=>!IsNavigation(model,table,relation)).Select(relation=>new SchemaRelation(relation.Name,relation.ReferencedTable,relation.Columns,relation.ReferencedColumns,
                DatabaseDesigner.RelationshipProblem(table,tables.GetValueOrDefault(relation.ReferencedTable),relation,model.ImportedRelations.Contains((table.Path,relation.Name)))))]);
        })]);
    }
}
