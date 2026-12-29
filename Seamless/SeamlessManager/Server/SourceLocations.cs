using Microsoft.CodeAnalysis;
namespace Seamless.Management.Server;
/// <summary>表・ビュー・関数・手続きの宣言が、Schema プロジェクトのどこにあるかを探す。動いている DB の定義はファイルの場所を持たない。</summary>
internal static class SourceLocations{
    internal static async Task<SchemaPosition> FindAsync(DevelopmentProjects projects,string objectId,CancellationToken cancellation)=>
        Find(await SchemaRelations.ReadInputAsync(projects,cancellation).ConfigureAwait(false),objectId);
    /// <summary>objectId は C# の経路。手続きはスキーマへ結び付いていないので、最後の名前で探す。</summary>
    internal static SchemaPosition Find(SourceProjectService.SolutionInput input,string objectId){
        var definition=SchemaRelations.Define(input.Source);
        var compilation=DatabaseDesigner.Compilation(definition);
        if(SchemaRelations.RowType(compilation.GetTypeByMetadataName(definition.EntryType)!,objectId) is{} row&&SchemaRelations.Position(input,row) is{} table){return table;}
        if(DatabaseDesigner.DeclarationOf(definition,objectId) is not{} found){
            throw new ManagementException("NotFound","今の C# に、この物の宣言がありません。SQL で作った物や、ソースから消した物は開けません: "+objectId);
        }
        var file=input.Files.First(file=>file.Path==found.File).FullPath;
        return new(Path.GetRelativePath(Path.GetDirectoryName(input.Request.Path)!,file).Replace('\\','/'),found.Line,found.Column);
    }
}
