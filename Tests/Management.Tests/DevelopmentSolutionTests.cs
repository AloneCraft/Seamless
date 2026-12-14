using System.Xml.Linq;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
public sealed partial class SourceProjectBuildInspection{
    [Fact]
    public async Task DevelopmentSolutionStartsWithTheDraftAndKeepsTheRealPublishedSource(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"published-"+Guid.NewGuid().ToString("N"));
        using var host=InProcessManagementHost.Create(Path.Combine(root,"store"));
        var definition=RelationalProjectDefinition();
        host.Invoke((service,user)=>NativeWorkflow.Publish(service,user,definition));
        var published=await host.GetDefinitionAsync(definition.Id);
        var changed=published.Definition with{Source=published.Definition.Source with{
            Files=published.Definition.Source.Files.Select(file=>file.Path=="見本.rel"?file with{Text=file.Text+"\n"}:file).ToArray()
        }};
        var draft=host.Invoke((service,user)=>service.SaveDraft(user,new(changed,service.FindDraft(user,definition.Id)?.Revision??0,published.Version)));
        var directory=Path.Combine(root,"solution");
        var stale=new SourceProjectCreateRequest(directory,definition.Database,new(definition,published.Version+1,0)){CreateDevelopmentSolution=true};
        Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>host.CreateSourceProjectAsync(stale))).Code);
        Assert.False(Directory.Exists(directory));
        var project=await host.CreateSourceProjectAsync(new(directory,definition.Database,new(draft.Definition,published.Version,draft.Revision)){CreateDevelopmentSolution=true});
        var workspace=SourceWorkspace.Open(directory);
        Assert.Equal(draft.Definition.Source.Files.OrderBy(file=>file.Path),project.Source!.Files.OrderBy(file=>file.Path));
        Assert.Equal(published.Definition.Source.Files.OrderBy(file=>file.Path),workspace.State.Published.Files.OrderBy(file=>file.Path));
        Assert.True(workspace.HasUnappliedChanges);
    }
    [Fact]
    public void DevelopmentSolutionShowsActualConditionalLinesAndDetectsAResave(){
        var common=new SourceFile("Common.cs","#if DEBUG\nclass Inspect {}\n#else\nclass Run {}\n#endif");
        var debug=new SourceSnapshot("project",[common,new("Test.cs","class Check {}")],[],Defines:["DEBUG"]);
        var release=new SourceSnapshot("project",[common,new("App.cs","class Application {}")],[]);
        var comparison=DevelopmentSolution.CompareInputs(debug,release);
        Assert.Contains("Debug のみの条件定義　DEBUG",comparison);
        Assert.Contains("Debug のみのファイル　Test.cs",comparison);
        Assert.Contains("Release のみのファイル　App.cs",comparison);
        Assert.Contains("Common.cs · Debug のみの行　2",comparison);
        Assert.Contains("Common.cs · Release のみの行　4",comparison);
        Assert.Empty(DevelopmentSolution.CompareInputs(release,release));
        var changed=release with{Files=[common with{Text=common.Text+"\n"}]};
        Assert.Equal("Conflict",Assert.Throws<ManagementException>(()=>DevelopmentSolution.CompareInputs(debug,changed)).Code);
    }
    [Fact]
    public void DevelopmentSolutionKeepsPublishedFilesWhenInputsAreAddedRenamedOrRemoved(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"files-"+Guid.NewGuid().ToString("N"));
        var definition=RelationalProjectDefinition();
        var original=definition.Source;
        var (workspace,_)=SourceWorkspace.CreatePackageProjectCore(root,new(definition,1,0),original,definition.Database,null,true);
        var binding=workspace.State.ProjectBinding!;
        var first=Path.Combine(root,"Server","Database","追加.cs");
        var other=Path.Combine(root,"Server","Database","改名.cs");
        const string text="namespace RELサンプル; internal class 追加 {}";
        SourceWorkspace Evaluate(string path){
            var name=Path.GetFileName(path);
            return SourceWorkspace.ImportProject(binding with{Files=[..binding.Files,new(name,path)]},original with{Files=[..original.Files,new(name,text)]});
        }
        File.WriteAllText(first,text);
        var added=Evaluate(first);
        Assert.True(added.HasUnappliedChanges);
        Assert.Equal(original.Files,added.State.Published.Files);
        File.Move(first,other);
        var renamed=Evaluate(other);
        Assert.True(renamed.HasUnappliedChanges);
        Assert.Equal(original.Files,renamed.State.Published.Files);
        File.Delete(other);
        Assert.False(SourceWorkspace.ImportProject(binding,original).HasUnappliedChanges);
        var deleted=SourceWorkspace.ImportProject(binding with{Files=binding.Files[..1]},original with{Files=original.Files[..1]});
        Assert.True(deleted.HasUnappliedChanges);
        Assert.Equal(original.Files,deleted.State.Published.Files);
        Assert.True(File.Exists(binding.Files[1].FullPath));
    }
    [Fact]
    public void DevelopmentSolutionMergesFromLastSharedDraftAndPreservesConflicts(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"merge-"+Guid.NewGuid().ToString("N"));
        var definition=RelationalProjectDefinition();
        var file=definition.Source.Files.Single(item=>item.Path.EndsWith(".rel",StringComparison.Ordinal));
        var (workspace,_)=SourceWorkspace.CreatePackageProjectCore(root,new(definition,1,0),definition.Source,definition.Database,null,true);
        var path=Path.Combine(root,"Server","Database",file.Path);
        Draft Edit(long revision,string text)=>new(definition with{Source=definition.Source with{
            Files=definition.Source.Files.Select(item=>item.Path==file.Path?item with{Text=text}:item).ToArray()
        }},"owner",revision,1,DateTimeOffset.UtcNow);
        var first=Edit(1,file.Text+"\n");
        workspace.RefreshDevelopmentDraft(first);
        Assert.Equal(file.Text+"\n",File.ReadAllText(path));
        File.WriteAllText(path,file.Text+"\nIDE");
        workspace.Synchronize(workspace.Current.Definition);
        var second=Edit(2,file.Text+"\nManager");
        workspace.RefreshDevelopmentDraft(second);
        workspace=SourceWorkspace.Open(root);
        var conflict=Assert.IsType<SourceConflict>(workspace.InspectConflict());
        var diff=Assert.Single(conflict.Files);
        Assert.Equal(file.Text+"\n",diff.Baseline);
        Assert.Equal(file.Text+"\nIDE",diff.Disk);
        Assert.Equal(file.Text+"\nManager",diff.Manager);
        Assert.Equal(diff.Disk,File.ReadAllText(path));
        File.AppendAllText(path,"2");
        Assert.Throws<ManagementException>(()=>workspace.ResolveConflict(conflict.Id,conflict.DiskHash,new Dictionary<string,string?>{{diff.Path,diff.Manager}}));
        conflict=workspace.InspectConflict()!;
        workspace.ResolveConflict(conflict.Id,conflict.DiskHash,new Dictionary<string,string?>{{diff.Path,diff.Manager}});
        Assert.Equal(diff.Manager,File.ReadAllText(path));
        Assert.Equal(second.Revision,workspace.Current.DraftRevision);
        workspace.RefreshDevelopmentDraft(second);
        Assert.Null(workspace.InspectConflict());
    }
    [Fact]
    public async Task DevelopmentSolutionOwnerReopensTheSameDatabase(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"owner-"+Guid.NewGuid().ToString("N"));
        var management=Path.Combine(root,"owner");
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("sample","Sample");
        var directory=Path.Combine(root,"solution");
        string path;
        using(var host=InProcessManagementHost.Create(management)){
            var draft=await ((IManagementOperations)host).SaveDraftAsync(new(definition,0,0){DatabaseChange=new(null)});
            var operations=(IManagedDatabaseSourceOperations)host;
            Assert.Null(await operations.DevelopmentProjectAsync(definition.Id,null,default));
            (_,path)=SourceWorkspace.CreatePackageProjectCore(directory,new(draft.Definition,0,draft.Revision),draft.Definition.Source,definition.Database,null,true);
            Assert.Equal(path,await operations.DevelopmentProjectAsync(definition.Id,path,default));
            var other=definition with{Id="other"};
            await ((IManagementOperations)host).SaveDraftAsync(new(other with{Database="Other"},0,0){DatabaseChange=new(null)});
            var error=await Assert.ThrowsAsync<ManagementException>(()=>operations.DevelopmentProjectAsync(other.Id,path,default));
            Assert.Equal("Conflict",error.Code);
        }
        using var reopened=InProcessManagementHost.Open(management);
        Assert.Equal(path,await ((IManagedDatabaseSourceOperations)reopened).DevelopmentProjectAsync(definition.Id,null,default));
    }
    [Fact]
    public async Task DevelopmentSolutionOnlySynchronizesTheDatabaseAcrossProfiles(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"開発 "+Guid.NewGuid().ToString("N"));
        var definition=RelationalProjectDefinition();
        using var service=new SourceProjectService();
        var project=await service.CreateSourceProjectAsync(new(root,definition.Database,new(definition,1,0)){CreateDevelopmentSolution=true});
        Assert.Equal(Path.Combine(root,"Server","Server.csproj"),project.ProjectPath);
        var solution=Path.Combine(root,definition.Database+".slnx");
        var xml=XElement.Load(solution);
        Assert.Equal(new[]{"Server/Server.csproj","Client/Client.csproj"},xml.Elements("Project").Select(element=>(string)element.Attribute("Path")!));
        Assert.Equal("Debug-O0",project.Configuration);
        Assert.Equal(8,project.Configurations.Length);
        Assert.Equal(project.Configurations,xml.Descendants("BuildType").Select(element=>(string)element.Attribute("Name")!));
        Assert.Equal(definition.Source.Files.OrderBy(file=>file.Path),project.Source!.Files.OrderBy(file=>file.Path));
        var custom=Path.Combine(root,"Server","独自処理.cs");
        File.WriteAllText(custom,"public sealed class Service;");
        var added=Path.Combine(root,"Server","Database","追加.cs");
        File.WriteAllText(added,"namespace RELサンプル { public partial class Database{} }");
        using var reopened=new SourceProjectService();
        var release=await reopened.OpenSourceProjectAsync(new(project.ProjectPath){Configuration="Release-O3"});
        Assert.Equal(definition.Id,release.Database!.DefinitionId);
        Assert.Equal("Release-O3",release.Configuration);
        Assert.Equal(3,release.Source!.Files.Length);
        Assert.Contains(release.Source.Files,file=>file.Path=="追加.cs");
        Assert.DoesNotContain(release.Source.Files,file=>file.Path is "Program.cs" or "独自処理.cs");
        var changed=release.Source with{Files=release.Source.Files.Select(file=>file.Path=="追加.cs"?file with{Text=file.Text+"\n"}:file).ToArray()};
        await reopened.SynchronizeSourceProjectAsync(new(release.Id,release.Source,changed));
        Assert.Equal(changed.Files.Single(file=>file.Path=="追加.cs").Text,File.ReadAllText(added));
        Assert.Equal("public sealed class Service;",File.ReadAllText(custom));
        Assert.False(File.Exists(Path.Combine(root,"追加.cs")));
        Assert.False(Directory.Exists(Path.Combine(root,".seamless","test")));
    }
}
