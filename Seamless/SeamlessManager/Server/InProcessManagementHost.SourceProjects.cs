namespace Seamless.Management.Server;

public sealed partial class InProcessManagementHost:IManagementSourceOperations{
    private readonly SourceProjectService sourceProjects=new();
    public Task<SourceDirectory> BrowseSourceDirectoryAsync(string path,CancellationToken cancellationToken=default)=>this.sourceProjects.BrowseSourceDirectoryAsync(path,cancellationToken);
    public Task<SourceProjectConflict> InspectSourceConflictAsync(SourceProjectConflictRequest request,CancellationToken cancellationToken=default)=>this.sourceProjects.InspectSourceConflictAsync(request,cancellationToken);
    public Task<SourceProjectConflictResult> ResolveSourceConflictAsync(SourceProjectConflictResolution request,CancellationToken cancellationToken=default)=>this.sourceProjects.ResolveSourceConflictAsync(request,cancellationToken);
    public Task<SourceProjectLocation> OpenSourceLocationAsync(string path,CancellationToken cancellationToken=default)=>this.sourceProjects.OpenSourceLocationAsync(path,cancellationToken);
    public async Task<SourceProjectDocument> OpenSourceProjectAsync(SourceProjectOpenRequest request,CancellationToken cancellationToken=default){
        var document=await this.sourceProjects.OpenSourceProjectAsync(request,cancellationToken).ConfigureAwait(false);
        if(!request.PreviewOnly){return document;}
        var pending=await this.InvokeAsync((service,_)=>service.PendingSolutionPublication(document.ProjectPath),cancellationToken).ConfigureAwait(false);
        return document with{PendingPublication=pending};
    }
    public async Task<Draft> ImportSolutionDraftAsync(SourceProjectOpenRequest request,string sourceHash,CancellationToken cancellationToken=default){
        var input=await SourceProjectService.ReadSolutionInputAsync(request,cancellationToken).ConfigureAwait(false);
        if(input.Source.Hash()!=sourceHash){throw new ManagementException("Conflict","IDEでソースが更新されました。再読み込みして確認してください。");}
        return await this.InvokeAsync((service,user)=>service.ImportSolutionDraft(user,input),cancellationToken).ConfigureAwait(false);
    }
    public Task<SourceProjectDocument> SynchronizeSourceProjectAsync(SourceProjectSynchronization request,CancellationToken cancellationToken=default)=>this.sourceProjects.SynchronizeSourceProjectAsync(request,cancellationToken);
    public Task<SourceProjectDocument> CreateSourceProjectAsync(SourceProjectCreateRequest request,CancellationToken cancellationToken=default)=>this.sourceProjects.CreateSourceProjectAsync(request,this.GetDraftAsync,this.GetDefinitionAsync,cancellationToken);
    public Task<Draft> SaveSourceProjectDraftAsync(string id,CancellationToken cancellationToken=default)=>
        this.sourceProjects.SaveDatabaseDraftAsync(id,this,cancellationToken);
    public Task<SourceProjectBuild> InspectSourceProjectBuildAsync(SourceProjectBuildRequest request,CancellationToken cancellationToken=default)=>
        this.sourceProjects.InspectBuildAsync(request,this.GetDraftAsync,SourceBuildArtifactInspector.Inspect,cancellationToken);
    public async Task<ImportedSourceBuild> ImportSourceProjectBuildAsync(SourceProjectBuildImportRequest request,CancellationToken cancellationToken=default){
        var artifacts=this.service!.SourceBuilds;
        using var use=artifacts.Use();
        var build=await this.sourceProjects.InspectBuildAsync(request.Build,this.GetDraftAsync,
            (context,path,token)=>artifacts.Capture(context,path,request.ExpectedBundleHash,token),cancellationToken).ConfigureAwait(false);
        return await this.InvokeAsync((service,user)=>service.BindImportedSourceBuild(user,build),cancellationToken).ConfigureAwait(false);
    }
    public Task<ImportedSourceBuild> GetImportedSourceBuildAsync(DraftKey key,CancellationToken cancellationToken=default)=>
        this.InvokeAsync((service,user)=>service.GetImportedSourceBuild(user,key),cancellationToken).AsTask();
    public Task<ImportedSourceBuild?> FindImportedSourceBuildAsync(DraftKey key,CancellationToken cancellationToken=default)=>
        this.InvokeAsync((service,user)=>service.FindImportedSourceBuild(user,key),cancellationToken).AsTask();
}
