using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class DevelopmentPublication{
    private static string NewRoot()=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,
        "development-publication-"+Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task PublishAdvancesOpenProjectAndKeepsSubsequentIdeEdits(){
        var root=NewRoot();
        using var host=InProcessManagementHost.Create(Path.Combine(root,"store"));
        var database=NativeWorkflow.Database();
        host.Invoke((service,user)=>NativeWorkflow.Publish(service,user,database));
        var active=await host.GetDefinitionAsync(database.Id);
        var directory=Path.Combine(root,"solution");
        var project=await host.CreateSourceProjectAsync(new(directory,database.Database,new(active.Definition,active.Version,0)){
            CreateDevelopmentSolution=true
        });
        await ((IManagedDatabaseSourceOperations)host).DevelopmentProjectAsync(database.Id,project.ProjectPath,default);
        var source=project.Source!;
        var file=Assert.Single(source.Files);
        var edited=source with{Files=[file with{Text=file.Text+"\n// 公開対象"}]};
        var document=await host.SynchronizeSourceProjectAsync(new(project.Id,source,edited));
        var draft=await host.SaveSourceProjectDraftAsync(project.Id);
        var preview=await host.PreviewAsync(new(database.Id,draft.Revision));
        Assert.True(preview.CanApply);

        var path=Path.Combine(directory,"Server","Database",file.Path);
        File.AppendAllText(path,"\n// 次の編集");
        var text=File.ReadAllText(path);
        var request=new ApplyRequest(database.Id,draft.Revision,preview.Token,Guid.NewGuid());
        var result=await host.ApplyAsync(request);
        Assert.True(result.State==OperationState.Succeeded,result.Error);
        Assert.Null(await host.FindDraftAsync(database.Id));
        var workspace=SourceWorkspace.Open(directory);
        Assert.Equal(2,workspace.Current.BaseVersion);
        Assert.Equal(0,workspace.Current.DraftRevision);
        Assert.Equal(draft.Definition.Hash(),workspace.State.SavedDraftHash);
        Assert.Equal(edited.Files,workspace.State.Published.Files);
        Assert.Equal(text,File.ReadAllText(path));

        var next=await host.SynchronizeSourceProjectAsync(new(project.Id,document.Source!,document.Source!));
        Assert.Equal(2,next.Database!.BaseVersion);
        Assert.Equal(0,next.Database.DraftRevision);
        Assert.Equal(text,Assert.Single(next.Source!.Files).Text);
        var saved=await host.SaveSourceProjectDraftAsync(project.Id);
        Assert.Equal(2,saved.BaseVersion);
        Assert.Equal(text,Assert.Single(saved.Definition.Source.Files).Text);
        Assert.Equal(result,await host.ApplyAsync(request));
        Assert.Equal(saved.Revision,SourceWorkspace.Open(directory).Current.DraftRevision);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("revision")]
    [InlineData("conflict")]
    public async Task PublicationDoesNotOverwriteUnsynchronizedWorkOrChangeItsReceipt(string reason){
        var root=NewRoot();
        using var host=InProcessManagementHost.Create(Path.Combine(root,"store"));
        var definition=NativeWorkflow.Database();
        var saved=await host.SaveDraftAsync(new(definition,0,0));
        var directory=Path.Combine(root,"solution");
        var (workspace,path)=SourceWorkspace.CreatePackageProjectCore(directory,new(saved.Definition,0,saved.Revision),
            saved.Definition.Source,definition.Database,null,true);
        await ((IManagedDatabaseSourceOperations)host).DevelopmentProjectAsync(definition.Id,path,default);
        var preview=await host.PreviewAsync(new(definition.Id,saved.Revision));
        Assert.True(preview.CanApply);
        var file=Assert.Single(saved.Definition.Source.Files);
        var source=Path.Combine(directory,"Server","Database",file.Path);
        if(reason=="revision"){workspace.MarkDraftSaved(saved with{Revision=saved.Revision+1});}
        if(reason=="conflict"){
            File.AppendAllText(source,"\n// IDE");
            var edit=saved.Definition.Source with{Files=[file with{Text=file.Text+"\n// Manager"}]};
            var conflict=Assert.Throws<ManagementException>(()=>workspace.Synchronize(saved.Definition with{Source=edit}));
            Assert.Equal("SourceConflict",conflict.Code);
        }
        var state=Path.Combine(directory,".seamless","workspace.json");
        var original=File.ReadAllBytes(state);
        var request=new ApplyRequest(definition.Id,saved.Revision,preview.Token,Guid.NewGuid());
        using(var lease=reason=="lock"?File.Open(Path.Combine(directory,".seamless","workspace.lock"),FileMode.Open,FileAccess.Read,FileShare.None):null){
            var result=await host.ApplyAsync(request);
            Assert.True(result.State==OperationState.Succeeded,result.Error);
            Assert.Equal(result,await host.GetOperationAsync(request.OperationId));
            Assert.Equal(result,await host.ApplyAsync(request));
        }
        Assert.Equal(1,(await host.GetDefinitionAsync(definition.Id)).Version);
        Assert.Equal(original,File.ReadAllBytes(state));
        if(reason=="conflict"){
            var changes=Assert.Single(SourceWorkspace.Open(directory).InspectConflict()!.Files);
            Assert.Equal(file.Text+"\n// IDE",changes.Disk);
            Assert.Equal(file.Text+"\n// Manager",changes.Manager);
        }
    }
}
