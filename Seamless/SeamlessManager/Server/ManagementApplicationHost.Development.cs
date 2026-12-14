using System.Security.Cryptography;
using System.Text.Json;
namespace Seamless.Management.Server;
public sealed partial class ManagementApplicationHost{
    /// <summary>開発ソリューションのビルドを検査し、前回のテスト用 DB の行を引き継いで起動する。</summary>
    public static async Task<ManagementApplicationHost> StartDevelopmentAsync(string solutionDirectory,string configuration,string databaseAssemblyPath,string compilerOptimization,CancellationToken cancellationToken=default){
        cancellationToken.ThrowIfCancellationRequested();
        var directory=Path.GetFullPath(solutionDirectory);
        var project=Path.Combine(directory,"Server","Server.csproj");
        if(DevelopmentSolution.RootFor(project) is null){throw new ManagementException("InvalidRequest","Server のある開発ソリューションを指定してください。");}
        var workspace=SourceWorkspace.Open(directory).State;
        var current=workspace.Current;
        if(current.Definition.Kind!=DefinitionKind.Database){throw new ManagementException("InvalidRequest","DB 定義の開発ソリューションを指定してください。");}
        _=SourceProjectService.CompilerOptimized(configuration,compilerOptimization);
        var input=await SourceProjectService.ReadSolutionInputAsync(new(project,"net10.0"){Configuration=configuration,CompilerOptimization=compilerOptimization},cancellationToken).ConfigureAwait(false);
        var root=Path.Combine(directory,".seamless","test");
        var database=new DevelopmentDatabase(directory,input,workspace,Path.GetFullPath(databaseAssemblyPath));
        database.Initialize(root);
        var options=new ManagementHostOptions(root,ManagementExecutionMode.Server){
            Defaults=new(){Address="127.0.0.1",Port=0,ManagerPort=0},
            EnvironmentName=$"テスト {configuration} PID {Environment.ProcessId}",
            Certificate=Path.Combine(root,"server.pfx"),
            DevelopmentDatabase=database,
            DevelopmentCalibrationComparison=true
        };
        return await OpenAsync(options,cancellationToken).ConfigureAwait(false);
    }
}
internal sealed record DevelopmentDatabase(string DirectoryPath,SourceProjectService.SolutionInput Input,WorkspaceState Workspace,string AssemblyPath){
    internal Definition Original=>this.Workspace.Current.Definition;
    private const string MarkerFile="development.json";
    private sealed record Marker(string DatabaseId,Guid InstanceId);
    internal void Initialize(string root){
        var marker=Path.Combine(root,MarkerFile);
        SourceWorkspace.CheckLinks(marker);
        SourceWorkspace.CheckLinks(this.AssemblyPath);
        if(ManagementStore.CanInitialize(root)){
            LocalServerSetup.Initialize(root,"local-owner",Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),Path.Combine(root,ManagementLaunchConfiguration.FileName));
            using var store=new ManagementStore(root);
            SourceWorkspace.Atomic(marker,JsonSerializer.Serialize(new Marker(this.Original.Id,store.InstanceId),ManagementJson.Options));
        }
        if(!File.Exists(marker)||new FileInfo(marker).Length>4096||ReadMarker(root).DatabaseId!=this.Original.Id){
            throw new ManagementException("Conflict","保存先はこの DB のテスト用管理領域ではありません。元の領域を確認してください。");
        }
    }
    private static Marker ReadMarker(string root)=>JsonSerializer.Deserialize<Marker>(File.ReadAllBytes(Path.Combine(root,MarkerFile)),ManagementJson.Options)
        ??throw new ManagementException("Conflict","テスト用管理領域の識別情報を読み取れません。");
    internal void VerifyStore(ManagementStore store){
        if(ReadMarker(store.Root)!=new Marker(this.Original.Id,store.InstanceId)){
            throw new ManagementException("Conflict","テスト用の DB と管理領域が一致しません。");
        }
    }
    internal void VerifyInputs(SourceProjectBuild build,CancellationToken cancellation){
        var current=SourceWorkspace.Open(this.DirectoryPath).Current;
        var latest=SourceProjectService.ReadSolutionInputAsync(this.Input.Request,cancellation).GetAwaiter().GetResult();
        if(current.Definition.Hash()!=this.Original.Hash()||latest.ProjectHash!=this.Input.ProjectHash||
            !latest.Files.SequenceEqual(this.Input.Files)||!latest.Hashes.SequenceEqual(this.Input.Hashes)||latest.Source.Hash()!=this.Input.Source.Hash()||
            SourceProjectService.HashSourceFile(this.AssemblyPath)!=build.AssemblySha256||
            build.PdbSha256.Length!=0&&SourceProjectService.HashSourceFile(Path.ChangeExtension(this.AssemblyPath,".pdb"))!=build.PdbSha256){
            throw new ManagementException("Conflict","テスト起動中にソース、構成、または成果物が更新されました。再ビルドしてください。");
        }
        cancellation.ThrowIfCancellationRequested();
    }
}
public sealed partial class ManagementService{
    internal string? TestDatabaseId{get;set;}
    private void VerifyReleaseBuild(UserAccount user,Draft draft,string bundleHash,CancellationToken cancellation){
        var build=this.GetImportedSourceBuild(user,new(draft.Definition.Id,draft.Revision)).Build;
        if(build.BundleHash!=bundleHash){throw new ManagementException("Conflict","適用準備中に取り込み済み成果物が変わりました。");}
        if(build.DevelopmentProject is not{} project){return;}
        var input=SourceProjectService.ReadSolutionInputAsync(new(project.ProjectPath,"net10.0"){Configuration=project.Configuration,CompilerOptimization=project.CompilerOptimization},cancellation).GetAwaiter().GetResult();
        if(!input.Files.SequenceEqual(project.Files)||SolutionSourceHash(input.Source)!=SolutionSourceHash(draft.Definition.Source)){
            throw new ManagementException("Conflict","Release の検証後にソースまたはビルド条件が変わりました。再検証してください。");
        }
        var context=new SourceBuildInspectionContext(build.ProjectId,new(draft.Definition,draft.BaseVersion,draft.Revision),project);
        var latest=SourceBuildArtifactInspector.Inspect(context,build.AssemblyPath,cancellation);
        if(latest.BundleHash!=bundleHash||latest.ModuleVersionId!=build.ModuleVersionId){
            throw new ManagementException("Conflict","Release の検証後に成果物が変わりました。再ビルドして検証してください。");
        }
        cancellation.ThrowIfCancellationRequested();
    }
    internal void StartDevelopmentDatabase(DevelopmentDatabase database,CancellationToken cancellation){
        database.VerifyStore(this.store);
        var input=database.Input;
        var definition=database.Original with{Source=input.Source};
        var active=this.store.Read<DefinitionVersion>("active",definition.Id);
        var version=active?.Version??0;
        // 起動時の候補は専用の所有者に保存し、Manager の対話的な下書きと分ける。
        var owner=this.AuthenticateLocal("local-owner");
        using var use=this.SourceBuilds.Use();
        var context=new SourceBuildInspectionContext(input.Request.Path,new(definition,version,0),new(input.Request.Path,input.Files){
            Configuration=input.Request.Configuration,CompilerOptimization=input.Request.CompilerOptimization!
        },DevelopmentServer:true);
        var build=SourceBuildArtifactInspector.Inspect(context,database.AssemblyPath,cancellation,(captured,files)=>{
            if(active?.ArtifactHash!=captured.BundleHash){this.SourceBuilds.Store(captured,files,cancellation);}
        });
        if(active?.ArtifactHash!=build.BundleHash){
            var previous=this.FindDraft(owner,definition.Id);
            var draft=this.SaveDraft(owner,new(definition,previous?.Revision??0,version,version){
                DatabaseChange=active is null?new(null):null
            });
            build=build with{DraftRevision=draft.Revision};
            this.BindImportedSourceBuild(owner,build);
            var preview=this.Preview(owner,new(definition.Id,draft.Revision){BundleHash=build.BundleHash});
            if(!preview.CanApply){
                throw new ManagementException("Validation",string.Join(Environment.NewLine,preview.Diagnostics.Select(item=>item.Message)));
            }
            cancellation.ThrowIfCancellationRequested();
            var operation=this.ApplyPublication(owner,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()){
                BundleHash=build.BundleHash
            },null,cancellation,()=>database.VerifyInputs(build,cancellation));
            if(operation.State!=OperationState.Succeeded){
                cancellation.ThrowIfCancellationRequested();
                throw new ManagementException("MigrationFailed",operation.Error??"テスト世代に切り替えられませんでした。");
            }
        }else{
            database.VerifyInputs(build,cancellation);
        }
        var published=this.GetDefinition(owner,definition.Id);
        if(published.ArtifactHash!=build.BundleHash||this.runtime.LoadedDatabaseModule(published)!=build.ModuleVersionId){
            throw new ManagementException("BuildMismatch","テスト用 DB が読み込んだ DLL とビルド成果物が一致しません。");
        }
        this.TestDatabaseId=definition.Id;
        this.developmentDatabase=database;
        this.developmentBuild=build;
    }
}
internal sealed partial class NativeRuntime{
    internal Guid LoadedDatabaseModule(DefinitionVersion version)=>this.Open(version).Assembly.ManifestModule.ModuleVersionId;
}
