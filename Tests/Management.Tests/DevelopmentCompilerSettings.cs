using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;

public sealed partial class SourceProjectConfigurations{
    [Fact]
    public async Task DevelopmentCompilerSettingsSurviveReopenAndRejectOtherOutputs(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"compiler-"+Guid.NewGuid().ToString("N"));
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("compiler","Compiler");
        var project=await SourceProjectBuildInspection.CreateDevelopmentProjectAsync(root,definition);
        Assert.Equal("Default",project.CompilerOptimization);
        using(var first=new SourceProjectService()){
            var opened=await first.OpenSourceProjectAsync(new(project.ProjectPath));
            await using var component=Component(first,opened,out var document);
            await Invoke(component,"最適化変更時Async",document,"Off");
            Assert.Equal("Off",Info(document).CompilerOptimization);
            await Switch(component,document,"Release-O2");
            Assert.Equal("Off",Info(document).CompilerOptimization);
            Assert.Equal("Release-O2",Info(document).Configuration);
        }
        var workspace=SourceWorkspace.Open(root);
        var saved=new Draft(workspace.Current.Definition,"owner",1,workspace.Current.BaseVersion,DateTimeOffset.UtcNow);
        workspace.MarkDraftSaved(saved);
        using var next=new SourceProjectService();
        var reopened=await next.OpenSourceProjectAsync(new(project.ProjectPath));
        Assert.Equal("Release-O2",reopened.Configuration);
        Assert.Equal("Off",reopened.CompilerOptimization);
        var comparison=await next.OpenSourceProjectAsync(new(project.ProjectPath){Configuration="Debug-O2",PreviewOnly=true});
        Assert.Equal("Off",comparison.CompilerOptimization);
        Assert.Equal("Release-O2",SourceWorkspace.Open(root).State.ProjectBinding!.Configuration);
        Task<SourceProjectBuild> Inspect(string path)=>next.InspectBuildAsync(new(reopened.Id,path,reopened.Source!.Hash()),
            (_,_)=>Task.FromResult(saved),SourceBuildArtifactInspector.Inspect,CancellationToken.None);
        var build=await Inspect("");
        Assert.False(build.CompilerOptimized);
        Assert.Equal(Path.Combine(root,"Server","bin","Release-O2","Off","net10.0","Database","Seamless.UserDatabase.dll"),build.AssemblyPath);
        await using(var host=await ManagementApplicationHost.StartDevelopmentAsync(root,"Release-O2",build.AssemblyPath,"Off")){
            var test=Assert.IsType<TestDatabaseInfo>((await host.Operations.InfoAsync()).TestDatabase);
            Assert.False(test.CompilerOptimized);
            Assert.Equal(build.ModuleVersionId,test.ModuleVersionId);
        }
        var automatic=await next.OpenSourceProjectAsync(new(project.ProjectPath){CompilerOptimization="Default"});
        Assert.Equal("Default",automatic.CompilerOptimization);
        Assert.Equal("Release-O2",automatic.Configuration);
        var mismatch=await Assert.ThrowsAsync<ManagementException>(()=>Inspect(build.AssemblyPath));
        Assert.Equal("BuildMismatch",mismatch.Code);
        Assert.Contains("C# 最適化",mismatch.Message);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>next.OpenSourceProjectAsync(new(project.ProjectPath){CompilerOptimization="Off;Optimize=true"}));
        Assert.Equal("InvalidRequest",error.Code);
        Assert.Equal("Default",SourceWorkspace.Open(root).State.ProjectBinding!.CompilerOptimization);
    }
}
