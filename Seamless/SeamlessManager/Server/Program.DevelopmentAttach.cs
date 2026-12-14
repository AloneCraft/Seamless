using System.Text.Json;
namespace Seamless.Management.Server;
public static partial class Program{
    internal sealed record DevelopmentAttachTarget(int ProcessId,DateTime CreationUtc,Guid InstanceId,string DefinitionId,string Database,
        long Version,string BundleHash,string? Configuration,Guid? ModuleVersionId,bool IsTest,bool? MatchesFiles,bool? MatchesOutput);

    private static async Task<int> DescribeAttachTargetAsync(string[] args){
        if(args.Length is not (3 or 5)||args[1]!="--solution"||args.Length==5&&args[3]!="--root"){
            throw new ArgumentException("development-attach --solution <開発ソリューションのフォルダー> [--root <稼働領域>]");
        }
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var target=await ResolveAttachTargetAsync(args[2],args.Length==5?args[4]:null,timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(target,ManagementJson.Options));
        return 0;
    }

    internal static async Task<DevelopmentAttachTarget> ResolveAttachTargetAsync(string directory,string? serverRoot,CancellationToken cancellation){
        cancellation.ThrowIfCancellationRequested();
        var solution=Path.GetFullPath(directory);
        var project=Path.Combine(solution,"Server","Server.csproj");
        SourceWorkspace.CheckLinks(project);
        if(DevelopmentSolution.RootFor(project) is null||!File.Exists(project)){
            throw new ManagementException("InvalidRequest","Seamless の開発ソリューションを指定してください。");
        }
        // アタッチで同期処理、復旧処理、DB の起動は行わない。
        var file=Path.Combine(solution,".seamless","workspace.json");
        SourceWorkspace.CheckLinks(file);
        await using var input=File.OpenRead(file);
        var workspace=await JsonSerializer.DeserializeAsync<WorkspaceState>(input,ManagementJson.Options,cancellation);
        if(workspace is not{Format:1,ProjectBinding:{} binding}||workspace.Current.Definition.Kind!=DefinitionKind.Database||
            !string.Equals(Path.GetFullPath(binding.ProjectPath),project,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)){
            throw new ManagementException("Conflict","このソリューションの DB 同期記録を確認できません。");
        }
        var id=workspace.Current.Definition.Id;
        var root=serverRoot is null?Path.Combine(solution,".seamless","test"):Path.GetFullPath(serverRoot,solution);
        SourceWorkspace.CheckLinks(Path.Combine(root,LocalServerConnection.FileName));
        var endpoint=LocalServerConnection.Read(root)??throw new ManagementException("NotFound","対象の Server が起動していません。");
        using var client=ManagementClient.ForLocalPipe(endpoint.GetPipeEndpoint()??throw new ManagementException("Unavailable","所有者接続が必要です。"));
        var info=await client.InfoAsync(cancellation);
        var test=info.TestDatabase;
        if(info.InstanceId!=endpoint.InstanceId||info.OwnerPipeName!=endpoint.PipeName||serverRoot is null&&test is null||
            test is not null&&(test.DefinitionId!=id||test.ProcessId!=endpoint.Pid)){
            throw new ManagementException("Conflict","対象の DB または Server が一致しません。");
        }
        var active=await client.GetDefinitionAsync(id,cancellation);
        if(active.Definition.Id!=id||string.IsNullOrWhiteSpace(active.ArtifactHash)||LocalServerConnection.Read(root)!=endpoint||
            test is not null&&(test.Version!=active.Version||test.BundleHash!=active.ArtifactHash)){
            throw new ManagementException("Conflict","アタッチ先の確認中に Server または DB の世代が変わりました。");
        }
        return new(endpoint.Pid,endpoint.CreationUtc,endpoint.InstanceId,id,active.Database,active.Version,active.ArtifactHash,
            test?.Configuration,test?.ModuleVersionId,test is not null,test?.MatchesFiles,test?.MatchesOutput);
    }
}
