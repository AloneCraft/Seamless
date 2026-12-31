using Microsoft.CodeAnalysis;
namespace Seamless.Management.Server;
/// <summary>表・ビュー・関数・手続きの宣言が、Schema プロジェクトのどこにあるかを探す。動いている DB の定義はファイルの場所を持たない。</summary>
internal static class SourceLocations{
    internal static async Task<SchemaPosition> FindAsync(DevelopmentProjects projects,string objectId,CancellationToken cancellation,string? column=null,Dictionary<string,string>? documents=null){
        var input=await SchemaRelations.ReadInputAsync(projects,cancellation).ConfigureAwait(false);
        return Find(documents is null?input:SchemaRelations.WithDocuments(input,documents),objectId,column);
    }
    /// <summary>objectId は C# の経路。手続きはスキーマへ結び付いていないので、最後の名前で探す。</summary>
    internal static SchemaPosition Find(SourceProjectService.SolutionInput input,string objectId,string? column=null){
        var definition=SchemaRelations.Define(input.Source);
        var compilation=DatabaseDesigner.Compilation(definition);
        var row=SchemaRelations.RowType(compilation.GetTypeByMetadataName(definition.EntryType)!,objectId);
        if(column is not null){
            var member=row?.GetMembers(column).OfType<IPropertySymbol>().FirstOrDefault(property=>!property.IsStatic&&property.PartialDefinitionPart is null);
            if(member is not null&&SchemaRelations.Position(input,member) is{} position){return position;}
            throw new ManagementException("NotFound","今の C# に列の宣言がありません: "+objectId+"."+column);
        }
        if(row is not null&&SchemaRelations.Position(input,row) is{} table){return table;}
        if(DatabaseDesigner.DeclarationOf(definition,objectId) is not{} found){
            throw new ManagementException("NotFound","今の C# に、この物の宣言がありません。SQL で作った物や、ソースから消した物は開けません: "+objectId);
        }
        var file=input.Files.First(file=>file.Path==found.File).FullPath;
        return new(Path.GetRelativePath(Path.GetDirectoryName(input.Request.Path)!,file).Replace('\\','/'),found.Line,found.Column);
    }
}
