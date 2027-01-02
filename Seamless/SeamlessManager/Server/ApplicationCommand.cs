using System.Diagnostics;
using System.Text.Json;
namespace Seamless.Management.Server;
/// <summary>公開・複製・検査のために Server を1回だけ動かすときの指示。環境変数で受け取り、終わったら終了する。</summary>
internal sealed record ApplicationCommand(string Action,string? Approval,string? Source,string? ResultPath){
    internal const string Variable="SEAMLESS_APPLICATION_COMMAND";
    internal const string ApprovalVariable="SEAMLESS_APPLICATION_APPROVAL";
    internal const string SourceVariable="SEAMLESS_APPLICATION_SOURCE";
    internal const string ResultVariable="SEAMLESS_APPLICATION_RESULT";
    internal const string PhasePrefix="#phase ";
    internal const string CancelLine="cancel";
    internal const string Cancelled="Cancelled";
    internal static readonly System.Text.Encoding Encoding=new System.Text.UTF8Encoding(false);
    /// <summary>IDE の橋渡しから呼ばれたか。このときだけ、標準入力の中止の指示と、進み具合の行を使う。</summary>
    internal bool FromIde=>this.ResultPath is not null&&this.Action!="verify";
    internal static ApplicationCommand? Read(){
        if(Take(Variable) is not{} action){return null;}
        return new(action,Take(ApprovalVariable),Take(SourceVariable),Take(ResultVariable));
    }
    // 再開する Server などの子プロセスへ、同じ指示を引き継がせない。
    private static string? Take(string name){
        var value=Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name,null);
        if(string.IsNullOrWhiteSpace(value)){return null;}
        return value;
    }
    /// <summary>実行ファイルが版のフォルダーにあるとき、その隣の Store を返す。単一ファイルの展開先ではなく元の場所で判断する。</summary>
    internal static string? ProductionStore(bool staging=false){
        var directory=Path.GetDirectoryName(Environment.ProcessPath);
        if(directory is null||Path.GetFileName(Path.GetDirectoryName(directory))!="generations"){return null;}
        var name=Path.GetFileName(directory);
        if(staging&&name.EndsWith(".tmp",StringComparison.Ordinal)){name=name[..^4];}
        if(SolutionGenerations.Number(name) is null){return null;}
        return Path.Combine(directory,SolutionGenerations.StoreFolder);
    }
    internal static void RequireCurrentGeneration(string store){
        var directory=Path.GetDirectoryName(store)!;
        var generations=new SolutionGenerations(Path.GetDirectoryName(Path.GetDirectoryName(directory)!)!);
        if(generations.Current is{} current&&Path.GetFileName(directory)!=Path.GetFileName(generations.PathOf(current))){
            throw new ManagementException("Conflict","この Server は古い版です。現行の版は "+generations.PathOf(current)+" です。");
        }
    }
    internal static void InitializeStore(string root){
        // 利用者は所有者専用の接続口だけを使う。最初のパスワードは残さない。
        using var store=ManagementStore.Initialize(root,"local-owner",Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
    }
    /// <summary>開発用 DB の管理領域を作る。別の場所で作り終えてから1回の移動で置くので、途中で止められても作りかけの領域は残らない。</summary>
    internal static async Task InitializeDevelopmentStoreAsync(DevelopmentProjects projects,CancellationToken cancellation,Action? prepared=null){
        var root=projects.DevelopmentStore;
        await using var work=new WorkFolder(projects.Root,"store");
        InitializeStore(work.DirectoryPath);
        prepared?.Invoke();
        // 利用者が置いたビルド作業先(Temp)を残すため、管理領域の本体である system だけを移す。ほかは開くときに作られる。
        Directory.CreateDirectory(root);
        try{NativeRuntime.MoveDirectory(Path.Combine(work.DirectoryPath,"system"),Path.Combine(root,"system"),cancellation);}
        // 同時に起動した別の Server が先に置いた場合は、その領域を使う。
        catch(IOException)when(!ManagementStore.CanInitialize(root)){}
    }
}
internal sealed record ReleasePlan(int? Current,int Candidate,string Database,string[] Changes,DiscardedData[] Discarded,Dictionary<string,long> Rows,bool Running,string Approval);
internal sealed record ReleaseOutcome(bool Ok,ReleasePlan? Plan=null,int? Generation=null,bool Restarted=false,Dictionary<string,long>? Rows=null,string[]? Notices=null,string? ErrorCode=null,string? Message=null,MigrationDraft[]? Drafts=null);
/// <summary>版のフォルダーにある Server の起動と停止。</summary>
internal static class ProductionProcess{
    private static readonly TimeSpan Limit=TimeSpan.FromSeconds(90);
    internal static string Executable(string directory){
        var suffix=OperatingSystem.IsWindows()?".Server.exe":".Server";
        var files=Directory.GetFiles(directory).Where(path=>path.EndsWith(suffix,StringComparison.Ordinal)).ToArray();
        if(files.Length!=1){throw new ManagementException("NotFound","Server の実行ファイルを確認できません: "+directory);}
        return files[0];
    }
    internal static async Task<int> StartAsync(string directory,string[] arguments,string? workingDirectory,CancellationToken cancellation){
        var store=Path.Combine(directory,SolutionGenerations.StoreFolder);
        if(LocalManagerConnection.Read(store) is not null){throw new ManagementException("Conflict","運用用の Server は起動しています。");}
        var executable=Executable(directory);
        var start=new ProcessStartInfo{WorkingDirectory=workingDirectory??directory};
        if(OperatingSystem.IsWindows()){
            // 呼び出し元の標準出力を握ると、ビルドがいつまでも終わらない。
            start.FileName=executable;
            start.UseShellExecute=true;
            start.WindowStyle=ProcessWindowStyle.Hidden;
            foreach(var argument in arguments){start.ArgumentList.Add(argument);}
        }else{
            start.FileName="/bin/sh";
            foreach(var argument in new[]{"-c","nohup \"$0\" \"$@\" </dev/null >/dev/null 2>&1 &",executable}.Concat(arguments)){start.ArgumentList.Add(argument);}
        }
        using var process=Process.Start(start)??throw new ManagementException("StartFailed","運用用の Server を起動できませんでした。");
        var clock=Stopwatch.StartNew();
        while(clock.Elapsed<Limit){
            cancellation.ThrowIfCancellationRequested();
            if(LocalManagerConnection.Read(store) is{} connection){return connection.Pid;}
            if(OperatingSystem.IsWindows()&&process.HasExited){break;}
            await Task.Delay(100,cancellation).ConfigureAwait(false);
        }
        throw new ManagementException("StartFailed","運用用の Server が起動しませんでした。"+executable+" を直接実行して、表示される理由を確認してください。");
    }
    /// <summary>止まっているときは null。止めたときは、同じ条件で起動するための状態を返す。</summary>
    internal static async Task<ApplicationState?> StopAsync(string store,CancellationToken cancellation){
        if(LocalManagerConnection.Read(store) is not{} connection){return null;}
        using var client=ManagementClient.ForLocalPipe(connection.GetPipeEndpoint());
        var state=await client.CallAsync<ApplicationState>("stopApplication","",new{},cancellation).ConfigureAwait(false);
        var clock=Stopwatch.StartNew();
        while(LocalManagerConnection.Read(store) is not null||IsRunning(connection)){
            if(clock.Elapsed>Limit){throw new ManagementException("Busy","Server が停止しません。処理中の仕事が終わってから、もう一度実行してください。");}
            await Task.Delay(50,cancellation).ConfigureAwait(false);
        }
        return state;
    }
    private static bool IsRunning(LocalManagerConnection connection)=>LocalProcessIdentity.Matches(connection.Pid,connection.CreationUtc,connection.ProcessIdentity);
}
