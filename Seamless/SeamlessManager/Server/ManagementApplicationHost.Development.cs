using System.Security.Cryptography;
using System.Text.Json;
namespace Seamless.Management.Server;
internal sealed record DevelopmentDatabase(SourceProjectService.SolutionInput Input,Definition Original,string AssemblyPath){
    internal void VerifyInputs(SourceProjectBuild build,CancellationToken cancellation){
        var latest=SourceProjectService.ReadSolutionInputAsync(this.Input.Request,cancellation).GetAwaiter().GetResult();
        if(latest.ProjectHash!=this.Input.ProjectHash||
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
        var input=SourceProjectService.ReadSolutionInputAsync(new(project.ProjectPath,"net10.0"){Configuration=project.Configuration},cancellation).GetAwaiter().GetResult();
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
    private static SourceBuildInspectionContext DevelopmentContext(SourceProjectService.SolutionInput input,Definition definition,long version)=>
        new(input.Request.Path,new(definition,version,0),new(input.Request.Path,input.Files){
            Configuration=input.Request.Configuration
        },DevelopmentServer:true);
    internal void StartDevelopmentDatabase(DevelopmentDatabase database,CancellationToken cancellation,Type running,bool development){
        var input=database.Input;
        var definition=database.Original with{Source=input.Source};
        var active=this.store.Read<DefinitionVersion>("active",definition.Id);
        var version=active?.Version??0;
        definition=definition with{Migration=active is null?null:this.runtime.DeriveMigration(active,running,development).Definition};
        // 起動時の候補は専用の所有者に保存し、Manager の対話的な下書きと分ける。
        var owner=this.AuthenticateLocal("local-owner");
        using var use=this.SourceBuilds.Use();
        var context=DevelopmentContext(input,definition,version);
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
                throw new ManagementException("Validation",string.Join(Environment.NewLine,preview.Diagnostics.Where(item=>item.Severity=="Error").Select(item=>item.Message)));
            }
            cancellation.ThrowIfCancellationRequested();
            var operation=this.ApplyPublication(owner,new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()){
                BundleHash=build.BundleHash,ConfirmDataLoss=true,SourceIsKept=true
            },null,cancellation,()=>database.VerifyInputs(build,cancellation));
            if(operation.State!=OperationState.Succeeded){
                cancellation.ThrowIfCancellationRequested();
                throw new ManagementException("MigrationFailed",operation.Error??"テスト世代に切り替えられませんでした。");
            }
        }else{
            database.VerifyInputs(build,cancellation);
        }
        var published=this.GetDefinition(owner,definition.Id);
        if(published.ArtifactHash!=build.BundleHash||running.Module.ModuleVersionId!=build.ModuleVersionId){
            throw new ManagementException("BuildMismatch","テスト用 DB が読み込んだ DLL とビルド成果物が一致しません。");
        }
        this.TestDatabaseId=definition.Id;
    }
}

