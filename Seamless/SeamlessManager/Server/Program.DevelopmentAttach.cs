using System.Text.Json;
namespace Seamless.Management.Server;
public static partial class Program{
    /// <summary>デバッガーを接続できる、動作中の Server。BundleHash は実行中の DB の識別値で、確認の前後で変わっていないかを照合する。</summary>
    internal sealed record AttachTarget(int ProcessId,DateTime CreationUtc,Guid InstanceId,bool Development,string Database,long Version,string BundleHash);
    private static async Task<int> DescribeAttachTargetAsync(string[] args){
        if(args.Length!=3||args[1]!="--solution"){throw new ArgumentException("development-attach --solution <ソリューションのフォルダー>");}
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Console.OutputEncoding=ApplicationCommand.Encoding;
        Console.WriteLine(JsonSerializer.Serialize(await FindAttachTargetsAsync(args[2],timeout.Token),ManagementJson.Options));
        return 0;
    }
    /// <summary>ソリューションの運用用と開発用のうち、動いているものを探す。Server の起動や DB の変更は行わない。</summary>
    internal static async Task<AttachTarget[]> FindAttachTargetsAsync(string directory,CancellationToken cancellation){
        var projects=DevelopmentProjects.Read(directory)??throw new ManagementException("InvalidRequest","SeamlessDB のソリューションを指定してください。");
        var generations=new SolutionGenerations(projects.Root);
        var targets=new List<AttachTarget>();
        if(generations.Current is{} number){await AddAsync(generations.StoreOf(number),number).ConfigureAwait(false);}
        await AddAsync(projects.DevelopmentStore,null).ConfigureAwait(false);
        if(targets.Count==0){throw new ManagementException("NotFound","動いている Server がありません。Server を起動してから、もう一度選んでください。");}
        return targets.ToArray();

        async Task AddAsync(string store,int? generation){
            SourceWorkspace.CheckLinks(Path.Combine(store,LocalManagerConnection.FileName));
            if(LocalManagerConnection.Read(store) is not{} connection){return;}
            using var client=ManagementClient.ForLocalPipe(connection.GetPipeEndpoint());
            var info=await client.InfoAsync(cancellation).ConfigureAwait(false);
            var database=(await client.DatabasesAsync(cancellationToken:cancellation).ConfigureAwait(false)).Items.Single(item=>!item.IsSystem);
            if(info.InstanceId!=connection.InstanceId||LocalManagerConnection.Read(store)!=connection){
                throw new ManagementException("Conflict","確認中に Server が入れ替わりました。もう一度選んでください。");
            }
            targets.Add(new(connection.Pid,connection.CreationUtc,connection.InstanceId,generation is null,database.Name,generation??database.Version,database.ArtifactHash));
        }
    }
}
