using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management;
using Seamless.Management.Server;
namespace Management.Tests;
public sealed partial class SourceProjectBuildInspection{
    [Fact]
    public void DevelopmentCandidateCanBeCorrectedAfterAnUnsuccessfulValidation(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"candidate-"+Guid.NewGuid().ToString("N"));
        var database=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("candidate","Candidate");
        var definition=database with{Source=database.Source with{
            Defines=["DEBUG"],Files=[..database.Source.Files,new("Extra.cs","internal class Extra{")]
        }};
        using var store=ManagementStore.Initialize(root,"owner","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        var owner=service.AuthenticateLocal("owner");
        var first=service.SaveDraft(owner,new(definition,0,0){DatabaseChange=new(null)});
        Assert.False(service.Preview(owner,new(definition.Id,first.Revision)).CanApply);
        var fixedSource=definition.Source with{Files=[..database.Source.Files,new("Extra.cs","internal class Extra{}")]};
        var next=service.SaveDraft(owner,new(definition with{Source=fixedSource},first.Revision,0){DatabaseChange=new(null)});
        Assert.True(next.Revision>first.Revision);
        Assert.Equal(fixedSource.Files,service.FindDraft(owner,definition.Id)!.Definition.Source.Files);
    }
    internal static async Task<Func<Task<ManagementApplicationHost>>> PrepareDevelopmentServerAsync(string root,Definition definition){
        var project=await CreateDevelopmentProjectAsync(root,definition);
        await Build(project.ProjectPath,Path.Combine(root,"build"),"Debug-O0",databaseOnly:true);
        return ()=>ManagementApplicationHost.StartDevelopmentAsync(root,"Debug-O0",DevelopmentAssembly(root,"Debug-O0"),"Default");
    }
    private static string DevelopmentAssembly(string root,string configuration)=>
        Path.Combine(root,"Server","bin",configuration,"Default","net10.0","Database","Seamless.UserDatabase.dll");
    internal static async Task<SourceProjectDocument> CreateDevelopmentProjectAsync(string root,Definition definition,long baseVersion=42,long draftRevision=0){
        using var sources=new SourceProjectService();
        var project=await sources.CreateSourceProjectAsync(new(root,definition.Database,new(definition,baseVersion,draftRevision)){CreateDevelopmentSolution=true});
        var path=Path.Combine(root,"Directory.Build.targets");
        var targets=XElement.Load(path);
        // 近接試験では SDK パッケージの参照だけを試験中の DLL に差し替える。
        // テストランナーの DLL、各言語の資源、隣接するドキュメントをアプリに複製しない。
        var references=DirectReferenceProject(project).Element("ItemGroup")!.Elements().Where(item=>{
            var name=(string)item.Attribute("Include")!;
            return item.Name!="Reference"||!name.Contains("Test",StringComparison.Ordinal)&&!name.StartsWith("xunit",StringComparison.Ordinal);
        });
        targets.Descendants("PackageReference").Single().ReplaceWith(references);
        targets.AddFirst(new XElement("PropertyGroup",
            new XElement("ResolveAssemblyReferencesFindRelatedSatellites","false"),
            new XElement("ResolveAssemblyReferencesFindRelatedFiles","false")));
        targets.Save(path);
        return project;
    }
    [Fact]
    public async Task DevelopmentReleaseKeepsSymbolsInTheSolutionAndReopensWithoutThem(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"release-"+Guid.NewGuid().ToString("N"));
        var directory=Path.Combine(root,"solution");
        var definition=Seamless.Management.DatabaseDesigner.Apply(Seamless.Management.DatabaseDesigner.Empty("release","ReleaseTest"),
            new("Rows","",[new("Id","int",true),new("Value","int",false)],[]));
        var project=await CreateDevelopmentProjectAsync(directory,definition);
        const string configuration="Release-O3";
        await Build(project.ProjectPath,Path.Combine(root,"build"),configuration,databaseOnly:true);
        var assembly=DevelopmentAssembly(directory,configuration);
        var input=await SourceProjectService.ReadSolutionInputAsync(new(project.ProjectPath,"net10.0"){Configuration=configuration},CancellationToken.None);
        var storeRoot=Path.Combine(root,"published");
        string generation;
        using(var store=ManagementStore.Initialize(storeRoot,"owner","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
            var user=service.AuthenticateLocal("owner");
            NativeWorkflow.Publish(service,user,definition);
            definition=definition with{Source=input.Source};
            var draft=service.SaveDraft(user,new(definition,0,1));
            var context=new SourceBuildInspectionContext(project.Id,new(definition,1,draft.Revision),new(project.ProjectPath,input.Files){Configuration=configuration});
            var inspected=SourceBuildArtifactInspector.Inspect(context,assembly,CancellationToken.None);
            Assert.True(inspected.CompilerOptimized);
            using var use=service.SourceBuilds.Use();
            var build=service.SourceBuilds.Capture(context,assembly,inspected.BundleHash,CancellationToken.None);
            service.BindImportedSourceBuild(user,build);
            var preview=service.Preview(user,new(definition.Id,draft.Revision){BundleHash=build.BundleHash});
            Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
            var source=input.Files[0].FullPath;
            var original=File.ReadAllBytes(source);
            service.PublicationCheckpoint=(step,_)=>{if(step=="Prepared"){File.AppendAllText(source,"\n// 適用直前の追加編集\n");}};
            var rejected=service.Apply(user,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()){BundleHash=build.BundleHash});
            Assert.Equal(OperationState.Failed,rejected.State);
            Assert.Contains("Release",rejected.Error);
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(storeRoot,"generations",definition.Database),".pending-*"));
            Assert.Equal(1,service.GetDefinition(user,definition.Id).Version);
            Assert.Equal(draft.Revision,service.FindDraft(user,definition.Id)!.Revision);
            Assert.Contains("適用直前の追加編集",File.ReadAllText(source));
            service.PublicationCheckpoint=null;
            File.WriteAllBytes(source,original);
            preview=service.Preview(user,new(definition.Id,draft.Revision){BundleHash=build.BundleHash});
            await service.CommitRowsAsync(user,new(definition.Database,1,Guid.NewGuid(),[
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=9,Value=91}))]));
            var applied=service.Apply(user,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()){BundleHash=build.BundleHash});
            Assert.True(applied.State==OperationState.Succeeded,applied.Error);
            var active=service.GetDefinition(user,definition.Id);
            Assert.Equal(2,active.Version);
            Assert.Equal(inspected.BundleHash,active.ArtifactHash);
            generation=Path.Combine(storeRoot,active.StoragePath);
            Assert.True(File.Exists(Path.Combine(generation,"module.dll")));
            Assert.Empty(Directory.EnumerateFiles(generation,"*.pdb",SearchOption.AllDirectories));
            var archive=Path.Combine(directory,".seamless","symbols",build.BundleHash);
            Assert.Equal(File.ReadAllBytes(Path.ChangeExtension(assembly,".pdb")),File.ReadAllBytes(Path.Combine(archive,"module.pdb")));
            Assert.Contains(inspected.ModuleVersionId.ToString(),File.ReadAllText(Path.Combine(archive,"symbols.json")));

            // 行や定義は変えず、公開する DB の最適化だけを変更する。
            const string other="Release-O0";
            await Build(project.ProjectPath,Path.Combine(root,"build"),other,databaseOnly:true);
            var nextInput=await SourceProjectService.ReadSolutionInputAsync(new(project.ProjectPath,"net10.0"){Configuration=other},default);
            Assert.Equal(active.Definition.Source.Hash(),nextInput.Source.Hash());
            service.UseSdkBuilds=true;
            var same=service.SaveDraft(user,new(active.Definition,service.FindDraft(user,definition.Id)?.Revision??0,active.Version));
            var nextContext=new SourceBuildInspectionContext(project.Id,new(active.Definition,active.Version,same.Revision),
                new(project.ProjectPath,nextInput.Files){Configuration=other});
            var path=DevelopmentAssembly(directory,other);
            var next=SourceBuildArtifactInspector.Inspect(nextContext,path,default);
            Assert.NotEqual(inspected.BundleHash,next.BundleHash);
            service.BindImportedSourceBuild(user,service.SourceBuilds.Capture(nextContext,path,next.BundleHash,default));
            var change=service.Preview(user,new(definition.Id,same.Revision){BundleHash=next.BundleHash});
            Assert.True(change.CanApply,string.Join("\n",change.Diagnostics.Select(item=>item.Message)));
            Assert.Equal(inspected.BundleHash,service.GetDefinition(user,definition.Id).ArtifactHash);
            var switched=service.Apply(user,new(definition.Id,same.Revision,change.Token,Guid.NewGuid()){BundleHash=next.BundleHash});
            Assert.True(switched.State==OperationState.Succeeded,switched.Error);
            var published=service.GetDefinition(user,definition.Id);
            Assert.Equal(3,published.Version);
            Assert.Equal(active.Definition.Hash(),published.Definition.Hash());
            Assert.Equal(next.BundleHash,published.ArtifactHash);
            Assert.Equal(File.ReadAllBytes(path),File.ReadAllBytes(Path.Combine(storeRoot,published.StoragePath,"module.dll")));
        }
        Directory.Move(directory,Path.Combine(root,"detached"));
        using var reopened=InProcessManagementHost.Open(storeRoot);
        var row=Assert.Single((await ((IManagementOperations)reopened).ReadRowsAsync(new(definition.Database,"Rows"))).Rows);
        Assert.Equal(91,row.Values.GetProperty("value").GetInt32());
    }
    [Fact]
    public async Task DevelopmentServerReopensAndMigratesItsOwnGeneration(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"host-"+Guid.NewGuid().ToString("N"));
        var definition=Seamless.Management.DatabaseDesigner.Apply(Seamless.Management.DatabaseDesigner.Empty("development","Development"),
            new("Rows","",[new("Id","int",true),new("Value","int",false)],[]));
        var project=await CreateDevelopmentProjectAsync(root,definition);
        const string configuration="Debug-O0";
        var solution=XElement.Load(Path.Combine(root,definition.Database+".slnx"));
        Assert.Equal(new[]{"C# Default (標準)","C# On (オン)","C# Off (オフ)"},solution.Element("Configurations")!
            .Elements("Platform").Select(platform=>(string)platform.Attribute("Name")!));
        using var launches=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,definition.Database+".slnLaunch")));
        var target=launches.RootElement[3].GetProperty("Projects")[0].GetProperty("DebugTarget").GetString()!;
        using var settings=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Server","Properties","launchSettings.json")));
        Assert.Equal("SeamlessAttach",settings.RootElement.GetProperty("profiles").GetProperty(target).GetProperty("commandName").GetString());
        using var code=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,".vscode","launch.json")));
        var attach=code.RootElement.GetProperty("configurations").EnumerateArray().Single(item=>item.GetProperty("request").GetString()=="attach");
        Assert.Equal(target,attach.GetProperty("name").GetString());
        Assert.Equal("${command:seamless.attachServer}",attach.GetProperty("processId").GetString());
        Assert.Equal("NotFound",(await Assert.ThrowsAsync<ManagementException>(()=>
            Seamless.Management.Server.Program.ResolveAttachTargetAsync(root,null,CancellationToken.None))).Code);
        var assembly=DevelopmentAssembly(root,configuration);
        Task<ManagementApplicationHost> Start()=>ManagementApplicationHost.StartDevelopmentAsync(root,configuration,assembly,"Default");
        var extra=Path.Combine(root,"Server","Database","Extra.cs");
        File.WriteAllText(extra,"internal sealed class Extra{}");
        await Build(project.ProjectPath,Path.Combine(root,"build"),configuration,databaseOnly:true);
        Assert.True(File.Exists(assembly),assembly);
        File.Move(extra,extra+".bak");
        var missing=await Assert.ThrowsAsync<ManagementException>(Start);
        Assert.Equal("BuildMismatch",missing.Code);
        Assert.Contains("Extra.cs",missing.Message);
        File.Move(extra+".bak",extra);
        Assert.Equal("BuildMismatch",(await Assert.ThrowsAsync<ManagementException>(()=>ManagementApplicationHost.StartDevelopmentAsync(root,"Debug-O1",assembly,"Default"))).Code);
        Assert.Equal("BuildMismatch",(await Assert.ThrowsAsync<ManagementException>(()=>ManagementApplicationHost.StartDevelopmentAsync(root,configuration,assembly,"Off"))).Code);
        await using(var first=await Start()){
            Assert.True(first.TcpPort>0);
            Assert.NotNull(first.PipeName);
            var info=Assert.IsType<TestDatabaseInfo>((await first.Operations.InfoAsync()).TestDatabase);
            Assert.Equal(definition.Id,info.DefinitionId);
            Assert.Equal(42,info.BaseVersion);
            Assert.Equal(Environment.ProcessId,info.ProcessId);
            Assert.Equal(configuration,info.Configuration);
            Assert.False(info.CompilerOptimized);
            Assert.True(info.MatchesStartupBuild);
            Assert.True(info.MatchesFiles);
            Assert.True(info.MatchesOutput);
            Assert.NotEqual(Guid.Empty,info.ModuleVersionId);
            using var provider=new ServiceCollection().AddLogging().AddSingleton(first.Operations).BuildServiceProvider();
            await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
            var markup=await renderer.Dispatcher.InvokeAsync(async ()=>{
                var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{{"初期情報",info}});
                var component=await renderer.RenderComponentAsync<Seamless.Management.Components.テスト実行情報>(parameters);
                return System.Net.WebUtility.HtmlDecode(component.ToHtmlString());
            });
            Assert.Contains("PID "+Environment.ProcessId,markup);
            Assert.Contains("v42",markup);
            Assert.Contains(info.Configuration,markup);
            Assert.Contains(info.ModuleVersionId.ToString(),markup);
            Assert.Contains(info.BundleHash,markup);
            using var client=ManagementClient.ForLocalPipe(first.PipeName);
            Assert.Equal(info.ModuleVersionId,(await client.InfoAsync()).TestDatabase!.ModuleVersionId);
            var actual=await Seamless.Management.Server.Program.ResolveAttachTargetAsync(root,null,CancellationToken.None);
            Assert.Equal(Environment.ProcessId,actual.ProcessId);
            Assert.Equal(info.ModuleVersionId,actual.ModuleVersionId);
            Assert.Equal(info.BundleHash,actual.BundleHash);
            Assert.True(actual.IsTest);
            var saved=File.ReadAllBytes(extra);
            File.AppendAllText(extra,"\n// テスト実行中の変更\n");
            var changedInfo=(await first.Operations.InfoAsync()).TestDatabase!;
            Assert.False(changedInfo.MatchesFiles);
            Assert.Equal(info.BundleHash,changedInfo.BundleHash);
            Assert.True(changedInfo.MatchesOutput);
            File.WriteAllBytes(extra,saved);
            Assert.Equal(1,(await first.Operations.GetDefinitionAsync(definition.Id)).Version);
            Assert.Empty((await first.Operations.ReadRowsAsync(new(definition.Database,"Rows"))).Rows);
            await first.Operations.CommitRowsAsync(new(definition.Database,1,Guid.NewGuid(),[
                new("Rows",TableRowChangeKind.Insert,Values:ManagementJson.Element(new{Id=1,Value=7}))]));
        }
        await using(var second=await Start()){
            Assert.Equal(1,(await second.Operations.GetDefinitionAsync(definition.Id)).Version);
            Assert.Equal(7,Assert.Single((await second.Operations.ReadRowsAsync(new(definition.Database,"Rows"))).Rows).Values.GetProperty("value").GetInt32());
        }
        var changed=Seamless.Management.DatabaseDesigner.Apply(definition,new("Added","",[new("Id","int",true)],[]));
        foreach(var file in changed.Source.Files){
            var path=Path.Combine(root,"Server","Database",file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,file.Text);
        }
        Assert.Equal("BuildMismatch",(await Assert.ThrowsAsync<ManagementException>(Start)).Code);
        File.WriteAllText(extra,"""
            namespace Development;
            public sealed partial class DatabaseContainer:global::Seamless.Database.IDatabasePublishEvent{
                public void Published(global::Seamless.Database.DatabasePublishContext context){
                    throw new System.InvalidOperationException("テスト用世代の移行を中断");
                }
            }
            """);
        await Build(project.ProjectPath,Path.Combine(root,"build"),configuration,databaseOnly:true);
        var failed=await Assert.ThrowsAsync<ManagementException>(Start);
        Assert.Contains("テスト用世代の移行を中断",failed.Message);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,".seamless","test","generations",definition.Database),".pending-*"));
        using(var previous=InProcessManagementHost.Open(Path.Combine(root,".seamless","test"))){
            var operations=(IManagementOperations)previous;
            Assert.Equal(1,(await operations.GetDefinitionAsync(definition.Id)).Version);
            Assert.Equal(7,Assert.Single((await operations.ReadRowsAsync(new(definition.Database,"Rows"))).Rows).Values.GetProperty("value").GetInt32());
        }
        File.WriteAllText(extra,"internal sealed class Extra{}");
        await Build(project.ProjectPath,Path.Combine(root,"build"),configuration,databaseOnly:true);
        await using(var migrated=await Start()){
            Assert.Equal(2,(await migrated.Operations.GetDefinitionAsync(definition.Id)).Version);
            Assert.Empty((await migrated.Operations.ReadRowsAsync(new(definition.Database,"Added"))).Rows);
            Assert.Equal(7,Assert.Single((await migrated.Operations.ReadRowsAsync(new(definition.Database,"Rows"))).Rows).Values.GetProperty("value").GetInt32());
        }
        const string alternate="Release-O3";
        await Build(project.ProjectPath,Path.Combine(root,"build"),alternate,databaseOnly:true);
        await using var optimized=await ManagementApplicationHost.StartDevelopmentAsync(root,alternate,DevelopmentAssembly(root,alternate),"Default");
        var switched=(await optimized.Operations.InfoAsync()).TestDatabase!;
        Assert.Equal(alternate,switched.Configuration);
        Assert.True(switched.CompilerOptimized);
        Assert.True(switched.MatchesStartupBuild);
        Assert.Equal(7,Assert.Single((await optimized.Operations.ReadRowsAsync(new(definition.Database,"Rows"))).Rows).Values.GetProperty("value").GetInt32());
        var version=await optimized.Operations.GetDefinitionAsync(definition.Id);
        Assert.True(File.Exists(Path.Combine(root,".seamless","test",version.StoragePath,"module.pdb")));
        Assert.Equal(42,SourceWorkspace.Open(root).Current.BaseVersion);
    }
}
