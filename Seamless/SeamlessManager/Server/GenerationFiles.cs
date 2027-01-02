using System.Diagnostics;
using System.Text.Json;
namespace Seamless.Management.Server;
internal sealed record GenerationInfo(int Number,DateTimeOffset PublishedAt,bool Current,bool Running);
/// <summary>処理が終わったら消える作業用フォルダー。強制終了で残ったものは、次の処理が片付ける。</summary>
internal sealed class WorkFolder:IAsyncDisposable{
    private readonly FileStream mark;
    internal string DirectoryPath{get;}
    internal WorkFolder(string root,string role){
        var parent=Path.Combine(root,".seamless");
        ManagedFiles.CheckLinks(parent);
        Directory.CreateDirectory(parent);
        foreach(var path in Directory.GetDirectories(parent,role+"-*")){
            if(!Guid.TryParseExact(Path.GetFileName(path)[(role.Length+1)..],"N",out _)){continue;}
            try{
                // 印を開けないフォルダーは、別の処理が使っている。
                using var abandoned=Mark(path);
                GenerationFiles.Delete(path);
            }catch(Exception error)when(error is IOException or UnauthorizedAccessException){}
        }
        this.DirectoryPath=Path.Combine(parent,role+"-"+Guid.NewGuid().ToString("N"));
        this.mark=Mark(this.DirectoryPath);
    }
    private static FileStream Mark(string path)=>new(path+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
    /// <summary>ほかの処理が、同じ役割のフォルダーを使っているか。停電などで残っただけの印は数えない。</summary>
    internal static bool InUse(string root,string role){
        var parent=Path.Combine(root,".seamless");
        return Directory.Exists(parent)&&Directory.GetFiles(parent,role+"-*.lock").Any(static path=>{
            try{using var mark=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);return false;}
            catch(FileNotFoundException){return false;}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){return true;}
        });
    }
    public async ValueTask DisposeAsync(){
        using var hold=this.mark;
        await RemoveAsync(this.DirectoryPath).ConfigureAwait(false);
    }
    /// <summary>
    /// フォルダーかファイルを消す。中止した直後の Server や、IDE で開いた場所を見ているほかのプログラムが、まだ開いていることがあるので、手を放すまで待つ。
    /// 片付けられなくても、元の処理の結果は変えない。
    /// </summary>
    internal static async Task RemoveAsync(string path){
        var clock=Stopwatch.StartNew();
        while(true){
            try{
                if(File.Exists(path)){File.Delete(path);}
                else{GenerationFiles.Delete(path);}
                return;
            }catch(Exception error)when(error is IOException or UnauthorizedAccessException){
                if(clock.Elapsed>TimeSpan.FromSeconds(30)){Trace.TraceWarning("作業用の物を片付けられませんでした: "+path);return;}
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
    }
}
/// <summary>版のフォルダーの複製・検査・片付けと、前の版へ戻す処理。</summary>
internal static class GenerationFiles{
    /// <summary>公開と復元を同時に動かさないための鍵。</summary>
    internal static FileStream Lock(SolutionGenerations generations){
        ManagedFiles.CheckLinks(generations.DirectoryPath);
        Directory.CreateDirectory(generations.DirectoryPath);
        try{return new(Path.Combine(generations.DirectoryPath,"publish.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
        catch(IOException){throw new ManagementException("Busy","別の公開または復元が動いています。終わってから実行してください。");}
    }
    internal static void Delete(string path){
        ManagedFiles.CheckLinks(path);
        if(Directory.Exists(path)){Directory.Delete(path,true);}
    }
    /// <summary>フォルダーの名前を変える。IDE で開いたソリューションの中では、ほかのプログラムが読んでいることがある。</summary>
    internal static void Move(string source,string destination){
        try{NativeRuntime.MoveDirectory(source,destination,CancellationToken.None);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){
            throw new ManagementException("Busy","フォルダーの名前を変えられませんでした。中のファイルを開いているプログラムを閉じてから、もう一度実行してください。"+source);
        }
    }
    /// <summary>途中で終わった処理が残した「番号.tmp」を片付ける。公開済みの版には触れない。</summary>
    internal static void DeleteUnfinished(SolutionGenerations generations){
        foreach(var path in Directory.GetDirectories(generations.DirectoryPath,"*.tmp")){
            if(SolutionGenerations.Number(Path.GetFileNameWithoutExtension(path)) is not null){Delete(path);}
        }
    }
    internal static void CopyStore(string source,string destination,CancellationToken cancellation){
        Directory.CreateDirectory(destination);
        foreach(var path in Directory.EnumerateFileSystemEntries(source)){
            cancellation.ThrowIfCancellationRequested();
            var name=Path.GetFileName(path);
            var attributes=File.GetAttributes(path);
            if((attributes&FileAttributes.ReparsePoint)!=0||name.EndsWith(".lnk",StringComparison.OrdinalIgnoreCase)){
                throw new ManagementException("Unsupported","別の場所に置いたデータは、まだ複製できません: "+path);
            }
            if((attributes&FileAttributes.Directory)!=0){CopyStore(path,Path.Combine(destination,name),cancellation);}
            else if(name!="management.lock"&&name!=LocalManagerConnection.FileName){File.Copy(path,Path.Combine(destination,name));}
        }
    }
    // 見本のひな形(DatabaseFactory)は、この名前のファイルが無い開発用 DB に見本の行を入れる。
    private const string SampleMark="sample-seeded";
    /// <summary>開発用 DB を、運用用の写しに置き換える。置けなかった場合は前の開発用 DB を戻す。</summary>
    internal static void ReplaceDevelopmentStore(string copy,string target,string previous){
        if(Directory.Exists(target)){
            using(ManagementStore.OpenExclusiveLock(target)){}
            Move(target,previous);
        }
        try{
            // 写した行に見本の行が混ざったり、上書きされたりしないようにする。
            File.WriteAllText(Path.Combine(copy,SampleMark),"");
            Move(copy,target);
        }
        catch{
            if(Directory.Exists(previous)){Move(previous,target);}
            throw;
        }
    }
    /// <summary>版の実行ファイルで隣の Store を開き、読めた行数を返す。</summary>
    internal static async Task<Dictionary<string,long>> VerifyAsync(string directory,CancellationToken cancellation){
        var result=Path.Combine(directory,"verify.json");
        var start=new ProcessStartInfo(ProductionProcess.Executable(directory)){WorkingDirectory=directory,UseShellExecute=false,CreateNoWindow=true};
        start.Environment[ApplicationCommand.Variable]="verify";
        start.Environment[ApplicationCommand.ResultVariable]=result;
        using(var process=Process.Start(start)??throw new ManagementException("StartFailed","検査する Server を起動できませんでした。")){
            try{await process.WaitForExitAsync(cancellation).ConfigureAwait(false);}
            catch(OperationCanceledException){process.Kill(true);throw;}
        }
        if(!File.Exists(result)){throw new ManagementException("StartFailed","検査する Server が途中で終了しました。");}
        var outcome=JsonSerializer.Deserialize<ReleaseOutcome>(File.ReadAllText(result),ManagementJson.Options)!;
        File.Delete(result);
        if(!outcome.Ok||outcome.Rows is null){throw new ManagementException(outcome.ErrorCode??"Error","版の Server で DB を開けませんでした。"+outcome.Message);}
        return outcome.Rows;
    }
    internal static GenerationInfo[] List(SolutionGenerations generations){
        var current=generations.Current;
        return [..generations.Numbers.OrderDescending().Select(number=>new GenerationInfo(number,Directory.GetCreationTimeUtc(generations.PathOf(number)),
            number==current,LocalManagerConnection.Read(generations.StoreOf(number)) is not null))];
    }
    /// <summary>
    /// 前の版へ戻す。戻す版より新しい版は、その後の更新を含めて消える。
    /// 確定は、現行の版の名前を変える1回だけ。それまでは今の版が現行のまま残る。
    /// </summary>
    internal static async Task<ReleaseOutcome> RestoreAsync(DevelopmentProjects projects,int target,int current,Action<string> progress,CancellationToken cancellation){
        var generations=new SolutionGenerations(projects.Root);
        using var hold=Lock(generations);
        if(generations.Current!=current){throw new ManagementException("Conflict","確認した後に現行の版が変わりました。もう一度確認してください。");}
        if(target>=current||!generations.Numbers.Contains(target)){throw new ManagementException("InvalidRequest","現行より前の、保管中の版を指定してください。");}
        DeleteUnfinished(generations);
        progress("戻す版を写しで検査しています。");
        Dictionary<string,long> rows;
        await using(var folder=new WorkFolder(projects.Root,"restore")){
            var work=folder.DirectoryPath;
            // 開くだけで書き込むことがあるので、保管中の版ではなく写しで検査する。
            var trial=new SolutionGenerations(work).PathOf(target);
            Directory.CreateDirectory(trial);
            foreach(var file in Directory.GetFiles(generations.PathOf(target))){File.Copy(file,Path.Combine(trial,Path.GetFileName(file)));}
            using(ManagementStore.OpenExclusiveLock(generations.StoreOf(target))){
                CopyStore(generations.StoreOf(target),Path.Combine(trial,SolutionGenerations.StoreFolder),cancellation);
            }
            rows=await VerifyAsync(trial,cancellation).ConfigureAwait(false);
        }
        cancellation.ThrowIfCancellationRequested();
        // ここから先は、途中で取り消さない。
        progress("版 "+target+" へ切り替えています。");
        foreach(var number in generations.Numbers.Where(number=>number>target&&number<current).Order()){
            Move(generations.PathOf(number),generations.StagingOf(number));
            Delete(generations.StagingOf(number));
        }
        var stopped=await ProductionProcess.StopAsync(generations.StoreOf(current),default).ConfigureAwait(false);
        try{Move(generations.PathOf(current),generations.StagingOf(current));}
        catch{
            if(stopped is not null){await ProductionProcess.StartAsync(generations.PathOf(current),stopped.Arguments,stopped.WorkingDirectory,default).ConfigureAwait(false);}
            throw;
        }
        generations.WriteCandidate();
        try{Delete(generations.StagingOf(current));}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){throw new ManagementException("CleanupFailed","版 "+target+" に戻しましたが、前の現行版を片付けられませんでした。"+generations.StagingOf(current)+" を使っているプログラムを閉じてから、Server を起動してください。");}
        if(stopped is not null){await ProductionProcess.StartAsync(generations.PathOf(target),stopped.Arguments,stopped.WorkingDirectory,default).ConfigureAwait(false);}
        return new(true,Generation:target,Restarted:stopped is not null,Rows:rows,Notices:["開発中のソースと開発用 DB は変えていません。次の版を作る前に、ソリューション全体をビルドし直してください。"]);
    }
}
