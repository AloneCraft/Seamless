using System.Diagnostics;
using System.Text.Json;
namespace Seamless.Management.Server;
/// <summary>両 IDE から使う、ソリューションのビルドと Server への指示。</summary>
internal static class SolutionCommands{
    // 復元に効く設定を足さない。F5 や IDE の復元と設定が違うと、obj を書き直し合い、重なったときに片方が失敗する。
    internal static Task BuildAsync(DevelopmentProjects projects,string configuration,CancellationToken cancellation)=>
        DotnetAsync(["build",projects.Solution,"-c",configuration,"-nologo","-v","quiet"],projects.Root,"ソリューションをビルドできませんでした。",cancellation);
    internal static async Task DotnetAsync(string[] arguments,string directory,string failure,CancellationToken cancellation){
        var start=new ProcessStartInfo("dotnet"){WorkingDirectory=directory,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var argument in arguments){start.ArgumentList.Add(argument);}
        // MSBuild や IDE から呼ばれたときの設定を、別のビルドへ持ち込まない。
        foreach(var name in start.Environment.Keys.Where(key=>key.StartsWith("MSBuild",StringComparison.OrdinalIgnoreCase)).ToArray()){start.Environment.Remove(name);}
        start.Environment["MSBUILDDISABLENODEREUSE"]="1";
        using var process=Process.Start(start)??throw new ManagementException("BuildFailed","dotnet を起動できませんでした。");
        try{
            var output=process.StandardOutput.ReadToEndAsync(cancellation);
            var error=process.StandardError.ReadToEndAsync(cancellation);
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
            var text=await output.ConfigureAwait(false)+await error.ConfigureAwait(false);
            if(process.ExitCode!=0){
                throw new ManagementException("BuildFailed",failure+Environment.NewLine+DescribeProblems(text));
            }
        }catch(OperationCanceledException){process.Kill(true);throw;}
    }
    /// <summary>ビルドの出力から誤りの行だけを選ぶ。警告の文に error という語があっても誤りとは数えない。</summary>
    internal static string DescribeProblems(string output){
        const int shown=10;
        // 例: C:\Shop\Schema.cs(3,5): error CS1002: ; が必要です [C:\Shop\Shop.Schema.csproj]
        var problems=output.Split('\n').Select(static line=>line.Trim())
            .Where(static line=>System.Text.RegularExpressions.Regex.IsMatch(line,@"(^|:)\s*(\w+\s+)?error(\s+[A-Za-z]+[0-9]+)?\s*:",System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .Select(static line=>System.Text.RegularExpressions.Regex.Replace(line,@"\s+\[[^\[\]]+(proj|\.slnx)(::[^\[\]]*)?\]$","")).Distinct().ToArray();
        if(problems.Length==0){return output.Trim();}
        var text=string.Join(Environment.NewLine,problems.Take(shown));
        return problems.Length>shown?text+Environment.NewLine+"ほかに "+(problems.Length-shown)+" 件あります。":text;
    }
    /// <summary>ビルド済みの Server に1つの処理をさせ、結果を受け取る。失敗は例外にする。</summary>
    internal static async Task<ReleaseOutcome> RunServerAsync(DevelopmentProjects projects,string configuration,string action,string? approval,string? source,Action<string>? phase,CancellationToken cancellation){
        var directory=Path.Combine(Path.GetDirectoryName(projects.ServerProject)!,"bin",configuration,"net10.0");
        var result=Path.Combine(projects.Root,".seamless","result-"+Guid.NewGuid().ToString("N")+".json");
        Directory.CreateDirectory(Path.GetDirectoryName(result)!);
        var start=new ProcessStartInfo("dotnet"){WorkingDirectory=projects.Root,UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardOutputEncoding=ApplicationCommand.Encoding,StandardErrorEncoding=ApplicationCommand.Encoding};
        start.ArgumentList.Add(Path.Combine(directory,projects.Name+".Server.dll"));
        start.Environment[ApplicationCommand.Variable]=action;
        start.Environment[ApplicationCommand.ApprovalVariable]=approval;
        start.Environment[ApplicationCommand.SourceVariable]=source;
        start.Environment[ApplicationCommand.ResultVariable]=result;
        try{
            using var process=Process.Start(start)??throw new ManagementException("StartFailed","Server を起動できませんでした。");
            // 切り替えの途中で強制終了すると止めた Server が戻らないので、中止を伝えて片付けを待つ。
            using var stop=cancellation.Register(()=>{
                try{process.StandardInput.WriteLine(ApplicationCommand.CancelLine);process.StandardInput.Flush();}
                catch(Exception error)when(error is IOException or InvalidOperationException){}
            });
            var problem=process.StandardError.ReadToEndAsync(CancellationToken.None);
            var text="";
            while(await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is{} line){
                if(line.StartsWith(ApplicationCommand.PhasePrefix,StringComparison.Ordinal)){phase?.Invoke(line[ApplicationCommand.PhasePrefix.Length..]);}
                else{text+=line+Environment.NewLine;}
            }
            text+=await problem.ConfigureAwait(false);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            if(!File.Exists(result)){throw new ManagementException("StartFailed","Server が処理の途中で終了しました。"+text.Trim());}
            var outcome=JsonSerializer.Deserialize<ReleaseOutcome>(File.ReadAllText(result),ManagementJson.Options)!;
            if(outcome.ErrorCode==ApplicationCommand.Cancelled){throw new OperationCanceledException(cancellation);}
            if(outcome.Drafts is{} drafts){throw new MigrationRequiredException(outcome.Message!,drafts);}
            if(!outcome.Ok){throw new ManagementException(outcome.ErrorCode??"Error",outcome.Message??"Server の処理に失敗しました。");}
            return outcome;
        }finally{File.Delete(result);}
    }
    /// <summary>外部 DB から取り込んだ行を最初の運用用の版にし、開発用にはその写しを置く。失敗したら取り込み前に戻す。</summary>
    internal static async Task<ReleaseOutcome> PlaceImportAsync(DevelopmentProjects projects,string stage,Action<string>? phase,CancellationToken cancellation){
        var generations=new SolutionGenerations(projects.Root);
        if(generations.Current is not null||Directory.Exists(projects.DevelopmentStore)){throw new ManagementException("Conflict","運用用または開発用の DB が既にあります。");}
        try{
            phase?.Invoke("取り込んだ定義をビルドしています。");
            await BuildAsync(projects,"Release",cancellation).ConfigureAwait(false);
            phase?.Invoke("運用用の版を作っています。");
            var preview=await RunServerAsync(projects,"Release","preview",null,stage,phase,cancellation).ConfigureAwait(false);
            if(preview.Plan!.Discarded.Length>0){throw new ManagementException("Conflict","取り込んだ行と定義が一致しません。");}
            var outcome=await RunServerAsync(projects,"Release","apply",preview.Plan.Approval,stage,phase,cancellation).ConfigureAwait(false);
            await CloneAsync(projects,phase,cancellation).ConfigureAwait(false);
            return outcome;
        }catch{
            // ここまでに作ったものは、この取り込みのものだけ。どちらの DB も残さない。
            foreach(var path in new[]{projects.DevelopmentStore,generations.DirectoryPath}){
                ManagedFiles.CheckLinks(path);
                if(Directory.Exists(path)){Directory.Delete(path,true);}
            }
            throw;
        }
    }
    internal static async Task<ReleaseOutcome> CloneAsync(DevelopmentProjects projects,Action<string>? phase,CancellationToken cancellation){
        phase?.Invoke("Debug 構成でビルドしています。");
        await BuildAsync(projects,"Debug",cancellation).ConfigureAwait(false);
        return await RunServerAsync(projects,"Debug","clone",null,null,phase,cancellation).ConfigureAwait(false);
    }
    /// <summary>開発用 DB を消す。次に開発用 Server を起動すると、空の状態から作られる。</summary>
    internal static void ResetDevelopment(DevelopmentProjects projects){
        var store=projects.DevelopmentStore;
        ManagedFiles.CheckLinks(store);
        if(!Directory.Exists(store)){return;}
        if(LocalManagerConnection.Read(store) is not null){throw new ManagementException("Busy","開発用の Server を止めてから実行してください。");}
        using(ManagementStore.OpenExclusiveLock(store)){}
        Directory.Delete(store,true);
    }
}
