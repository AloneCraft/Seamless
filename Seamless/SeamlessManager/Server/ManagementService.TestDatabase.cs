namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    private DevelopmentDatabase? developmentDatabase;
    private SourceProjectBuild? developmentBuild;

    // テスト環境の情報はローカル所有者にだけ返す。公開側の Manager には接続しない。
    internal TestDatabaseInfo? ReadTestDatabase(){
        if(this.developmentDatabase is not{} database||this.developmentBuild is not{} build){return null;}
        var active=this.store.Read<DefinitionVersion>("active",build.DefinitionId);
        if(active is null){throw new ManagementException("NotFound","テスト中の DB がありません。");}
        var imported=this.store.Read<DevelopmentDataResult>("developmentImportLatest",build.DefinitionId);
        var workspace=database.Workspace;
        var input=database.Input;
        var module=this.runtime.LoadedDatabaseModule(active);
        var current=active.ArtifactHash==build.BundleHash&&module==build.ModuleVersionId;
        var source=active.Definition.Source.Files.OrderBy(file=>file.Path,StringComparer.Ordinal).ToArray();
        bool Same(SourceSnapshot other)=>source.SequenceEqual(other.Files.OrderBy(file=>file.Path,StringComparer.Ordinal));
        var output=Check(()=>current&&SourceProjectService.HashSourceFile(build.AssemblyPath)==build.AssemblySha256&&
            SourceProjectService.HashSourceFile(Path.ChangeExtension(build.AssemblyPath,".pdb"))==build.PdbSha256);
        var files=Check(()=>current&&MatchesDatabaseFiles(database));
        return new(build.DefinitionId,active.Database,workspace.Current.BaseVersion,active.Version,workspace.Current.DraftRevision,
            Environment.ProcessId,input.Request.Configuration,build.CompilerOptimized,module,active.ArtifactHash,current,
            output,files,Same(workspace.Synchronized),workspace.SavedDraftDefinition is{} draft?Same(draft.Source):null,Same(workspace.Published),
            imported?.PublishedVersion,imported?.SavedAt,DateTimeOffset.UtcNow);
    }
    private static bool? Check(Func<bool> match){
        try{return match();}
        catch(Exception error)when(error is ManagementException or IOException or UnauthorizedAccessException){return null;}
    }
    private static bool MatchesDatabaseFiles(DevelopmentDatabase database){
        var input=database.Input;
        if(SourceProjectService.HashSourceFile(input.Request.Path)!=input.ProjectHash){return false;}
        var pending=new Stack<string>();
        pending.Push(Path.Combine(database.DirectoryPath,"Server","Database"));
        var comparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        var files=input.Files.Select((file,index)=>(file.FullPath,Hash:input.Hashes[index])).ToDictionary(file=>file.FullPath,file=>file.Hash,comparer);
        while(pending.TryPop(out var directory)){
            SourceWorkspace.CheckLinks(directory);
            foreach(var path in Directory.EnumerateFileSystemEntries(directory)){
                if(Directory.Exists(path)){
                    if(Path.GetFileName(path) is not ("bin" or "obj" or ".seamless")){pending.Push(path);}
                }else if(SourceEditor.IsCSharpPath(path)||SourceEditor.IsRelationalPath(path)){
                    if(!files.Remove(path,out var hash)||SourceProjectService.HashSourceFile(path)!=hash){return false;}
                }
            }
        }
        return files.Count==0;
    }
}
