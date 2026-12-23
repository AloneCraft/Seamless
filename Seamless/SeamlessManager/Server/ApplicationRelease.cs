using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Seamless.Database;
namespace Seamless.Management.Server;
/// <summary>運用用の版を作る処理。確定はフォルダー名の変更だけで、それまでは今の版を変えない。</summary>
internal static class ApplicationRelease<T> where T:DatabaseContainer{
    private static Action<string> report=_=>{};
    internal static async Task<int> RunAsync(ApplicationCommand command,CancellationToken cancellation){
        ReleaseOutcome outcome;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        cancellation=stop.Token;
        if(command.FromIde){
            Console.OutputEncoding=ApplicationCommand.Encoding;
            var input=Console.In;
            _=Task.Run(()=>{
                // 入力が閉じただけなら続ける。承認済みの切り替えを、IDE の終了で止めない。
                if(input.ReadLine()==ApplicationCommand.CancelLine){stop.Cancel();}
            },CancellationToken.None);
        }
        report=text=>Console.WriteLine((command.FromIde?ApplicationCommand.PhasePrefix:"")+text);
        try{
            outcome=command.Action switch{
                "preview"=>new(true,await PreviewAsync(Projects(),command.Source,cancellation).ConfigureAwait(false)),
                "apply"=>await ApplyAsync(Projects(),command.Approval,command.Source,cancellation).ConfigureAwait(false),
                "clone"=>await CloneAsync(Projects(),cancellation).ConfigureAwait(false),
                "verify"=>await VerifyAsync().ConfigureAwait(false),
                _=>throw new ManagementException("InvalidRequest","Server への指示が不正です: "+command.Action)
            };
        }catch(MigrationRequiredException error){outcome=new(false,ErrorCode:error.Code,Message:error.Message,Drafts:error.Drafts);}
        catch(ManagementException error){outcome=new(false,ErrorCode:error.Code,Message:error.Message);}
        catch(OperationCanceledException){outcome=new(false,ErrorCode:ApplicationCommand.Cancelled,Message:"中止しました。運用用の版は変えていません。");}
        catch(Exception error){outcome=new(false,ErrorCode:"Error",Message:error.Message);}
        if(command.ResultPath is{} path){StartupFile.Publish(path,JsonSerializer.Serialize(outcome,ManagementJson.Options),overwrite:true);}
        if(command.Action!="verify"){Print(outcome);}
        return outcome.Ok?0:1;
    }
    private static void Print(ReleaseOutcome outcome){
        if(outcome.Plan is{} plan){
            var current=plan.Current is{} number?"版 "+number:"なし";
            Console.WriteLine("運用用 DB "+plan.Database+": "+current+" → 版 "+plan.Candidate);
            foreach(var change in plan.Changes){Console.WriteLine("  "+change);}
            foreach(var item in plan.Discarded){Console.WriteLine("  消えるデータ: "+item.Table+(item.Column is null?"":"."+item.Column)+"（"+item.Rows+" 行）");}
            foreach(var row in plan.Rows){Console.WriteLine("  今の行数: "+row.Key+" "+row.Value+" 行");}
        }
        if(outcome.Generation is{} generation){Console.WriteLine("版 "+generation+" に切り替えました。"+(outcome.Restarted?"Server を再開しました。":"Server は停止しています。"));}
        foreach(var notice in outcome.Notices??[]){Console.WriteLine(notice);}
        if(!outcome.Ok){Console.Error.WriteLine("SeamlessDB : error "+outcome.ErrorCode+": "+outcome.Message?.ReplaceLineEndings(" "));}
        else if(outcome.Generation is null&&outcome.Plan is{} next){Console.WriteLine("承認値: "+next.Approval);}
    }
    private static DevelopmentProjects Projects()=>DevelopmentProjects.Find(AppContext.BaseDirectory)
        ??throw new ManagementException("NotFound","SeamlessDB のソリューションが見つかりません。");
    private static async Task<ReleaseOutcome> VerifyAsync(){
        var store=ApplicationCommand.ProductionStore(staging:true)??throw new ManagementException("InvalidRequest","版のフォルダーにある Server で検査してください。");
        await using var application=await ApplicationServer<T>.OpenProductionAsync(store,false).ConfigureAwait(false);
        return new(true,Rows:application.ReadRowCounts());
    }
    /// <summary>移行元の写しを作る。稼働中なら業務を止めず、1つの時点にそろった写しを受け取る。</summary>
    private static async Task CopySourceAsync(string source,string destination,string work,CancellationToken cancellation){
        SourceWorkspace.CheckLinks(source);
        if(LocalManagerConnection.Read(source) is{} connection){
            var backup=Path.Combine(work,"snapshot");
            using var client=ManagementClient.ForLocalPipe(connection.GetPipeEndpoint());
            var key=await client.CallAsync<byte[]>("copyApplication","",new{destination=backup},cancellation).ConfigureAwait(false);
            using var trusted=ECDsa.Create();
            trusted.ImportSubjectPublicKeyInfo(key,out _);
            ApplicationCommand.InitializeStore(destination);
            using var store=new ManagementStore(destination);
            using var runtime=new NativeRuntime(store,startAuditWorker:false);
            runtime.AcceptHostUpdate=true;
            runtime.RestoreOnlineBackup(Path.GetDirectoryName(Directory.GetFiles(backup,"manifest.sig",SearchOption.AllDirectories).Single())!,trusted,"local-owner",cancellation);
            return;
        }
        // 止まっている Store は開かない。開くだけで、確定前に新しい部品が書き込むことがある。
        using var owner=ManagementStore.OpenExclusiveLock(source);
        GenerationFiles.CopyStore(source,destination,cancellation);
    }
    private static byte[] ReadMigrationCode(DevelopmentProjects projects){
        var schema=typeof(T).Assembly.Location;
        var candidate=new SolutionGenerations(projects.Root).Candidate;
        if(typeof(T).Assembly.GetName().Name!=projects.Name+".Schema_G"+candidate){
            throw new ManagementException("BuildRequired","前の版を作ったときのビルドのままです。次の版 "+candidate+" を作るには、ソリューション全体をビルドし直してください。");
        }
        // 例: X.Server/bin/Release/net10.0。Migration も同じ構成の出力を使う。
        var output=Path.GetRelativePath(Path.GetDirectoryName(projects.ServerProject)!,Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var project=Path.GetDirectoryName(projects.MigrationProject)!;
        var path=Path.Combine(project,output,Path.GetFileNameWithoutExtension(projects.MigrationProject)+".dll");
        var reference=Path.Combine(project,output,Path.GetFileName(schema));
        SourceWorkspace.CheckLinks(path);
        var written=File.GetLastWriteTimeUtc(path);
        var newer=Directory.EnumerateFiles(project,"*.cs",SearchOption.AllDirectories)
            .Any(file=>Path.GetRelativePath(project,file).Split(Path.DirectorySeparatorChar)[0] is not("bin" or "obj")&&File.GetLastWriteTimeUtc(file)>written);
        if(!File.Exists(path)||newer||SourceProjectService.HashSourceFile(reference)!=SourceProjectService.HashSourceFile(schema)){
            throw new ManagementException("BuildRequired","Migration プロジェクトの出力が古いままです。ソリューション全体をビルドし直してください。");
        }
        return File.ReadAllBytes(path);
    }
    private static Task<SourceProjectService.SolutionInput> ReadInputAsync(DevelopmentProjects projects,CancellationToken cancellation)=>
        ManagementService.ReadApplicationInputAsync(projects,typeof(T),cancellation);
    private static Task<ReleasePlan> PreviewAsync(DevelopmentProjects projects,string? source,CancellationToken cancellation)=>
        PlanAsync(projects,source,ReadInputAsync(projects,cancellation),cancellation);
    private static async Task<ReleasePlan> PlanAsync(DevelopmentProjects projects,string? source,Task<SourceProjectService.SolutionInput> input,CancellationToken cancellation){
        var generations=new SolutionGenerations(projects.Root);
        var current=generations.Current;
        if(source is not null&&current is not null){throw new ManagementException("Conflict","運用用の版があるため、取り込みから新しく作れません。");}
        var code=ReadMigrationCode(projects);
        var origin=current is{} number?generations.StoreOf(number):source;
        var running=current is not null&&LocalManagerConnection.Read(origin!) is not null;
        report("変更内容を確認しています。");
        await using var folder=new WorkFolder(projects.Root,"plan");
        var work=folder.DirectoryPath;
        var copy=Path.Combine(work,"store");
        if(origin is null){ApplicationCommand.InitializeStore(copy);}
        else{await CopySourceAsync(origin,copy,work,cancellation).ConfigureAwait(false);}
        using var store=new ManagementStore(copy);
        using var service=new ManagementService(store,null,startAuditWorker:false);
        var change=service.PlanApplication(await input.ConfigureAwait(false),projects,typeof(T),code,cancellation);
        // 行数は業務で変わり続けるので、承認の対象は版と変更内容だけにする。
        var approval=ManagementJson.Hash(new{current,change.Base,change.Bundle,Migration=Convert.ToHexString(SHA256.HashData(code)),change.Changes,
            Discarded=change.Discarded.Select(item=>item.Table+"/"+item.Column).ToArray()});
        return new(current,generations.Candidate,projects.Name,change.Changes,change.Discarded,change.Rows,running,approval);
    }
    private static async Task<ReleaseOutcome> ApplyAsync(DevelopmentProjects projects,string? approval,string? source,CancellationToken cancellation){
        var generations=new SolutionGenerations(projects.Root);
        using var hold=GenerationFiles.Lock(generations);
        var input=ReadInputAsync(projects,cancellation);
        var plan=await PlanAsync(projects,source,input,cancellation).ConfigureAwait(false);
        if(string.IsNullOrWhiteSpace(approval)){
            return new(false,plan,ErrorCode:"ApprovalRequired",Message:"内容を確認し、承認する場合は -p:SeamlessApproval="+plan.Approval+" を付けて、もう一度ビルドしてください。");
        }
        if(!string.Equals(approval,plan.Approval,StringComparison.OrdinalIgnoreCase)){
            return new(false,plan,ErrorCode:"Conflict",Message:"確認した後に、版または変更内容が変わりました。もう一度確認してください。");
        }
        var staging=generations.StagingOf(plan.Candidate);
        GenerationFiles.DeleteUnfinished(generations);
        ApplicationState? stopped=null;
        var previous=plan.Current is{} number?generations.PathOf(number):null;
        Dictionary<string,long> rows;
        try{
            report("新しい版のファイルを作っています。");
            await PublishFilesAsync(projects,staging,cancellation).ConfigureAwait(false);
            var target=Path.Combine(staging,SolutionGenerations.StoreFolder);
            var origin=previous is null?source:Path.Combine(previous,SolutionGenerations.StoreFolder);
            report("データを新しい版へ移しています。");
            if(origin is null){ApplicationCommand.InitializeStore(target);rows=Migrate(projects,await input.ConfigureAwait(false),target,cancellation);}
            else{
                if(previous is not null){
                    stopped=await ProductionProcess.StopAsync(origin,default).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                }
                // 切り替えが終わるまで、前の版をほかの Server に開かせない。
                using var owner=ManagementStore.OpenExclusiveLock(origin);
                GenerationFiles.CopyStore(origin,target,cancellation);
                rows=Migrate(projects,await input.ConfigureAwait(false),target,cancellation);
            }
            report("新しい版で開けるか確かめています。");
            await CheckExecutableAsync(staging,rows,cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            GenerationFiles.Move(staging,generations.PathOf(plan.Candidate));
        }catch{
            // 確定していないので、動いていた前の版をそのまま再開する。
            if(stopped is not null){await ProductionProcess.StartAsync(previous!,stopped.Arguments,stopped.WorkingDirectory,default).ConfigureAwait(false);}
            try{GenerationFiles.Delete(staging);}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){Trace.TraceWarning("作りかけの版を片付けられませんでした: "+staging);}
            throw;
        }
        var notices=new List<string>();
        generations.WriteCandidate();
        RemoveUsedMigrations(projects,generations.PathOf(plan.Candidate),notices);
        var restarted=false;
        if(stopped is not null){
            try{
                await ProductionProcess.StartAsync(generations.PathOf(plan.Candidate),stopped.Arguments,stopped.WorkingDirectory,default).ConfigureAwait(false);
                restarted=true;
            }catch(ManagementException error){notices.Add("切り替えは終わりましたが、再開できませんでした。"+error.Message);}
        }
        try{
            var test=projects.DevelopmentStore;
            if(Directory.Exists(test)){
                using(ManagementStore.OpenExclusiveLock(test)){}
                GenerationFiles.Delete(test);
            }
        }catch(IOException){notices.Add("開発用 DB は使用中のため残しました。開発用 Server を止めてから、作り直してください。");}
        return new(true,plan,plan.Candidate,restarted,rows,notices.ToArray());
    }
    private static Dictionary<string,long> Migrate(DevelopmentProjects projects,SourceProjectService.SolutionInput input,string target,CancellationToken cancellation){
        using var store=new ManagementStore(target);
        using var service=new ManagementService(store,null,startAuditWorker:false);
        return service.MigrateApplication(input,projects,typeof(T),ReadMigrationCode(projects),cancellation);
    }
    private static async Task PublishFilesAsync(DevelopmentProjects projects,string staging,CancellationToken cancellation){
        var schema=typeof(T).Assembly;
        var configuration=projects.ReadConfiguration(schema);
        // 試したビルドをそのまま使う。--no-build なので DLL は作り直されない。
        await SolutionCommands.DotnetAsync(["publish",projects.ServerProject,"-c",configuration,"--no-build","-nologo","-v","quiet","-p:PublishSingleFile=true","-p:EnableSingleFileAnalyzer=false",
            "-p:NuGetAudit=false","-o",staging],projects.Root,"Server の実行ファイルを作れませんでした。",cancellation).ConfigureAwait(false);
        foreach(var symbol in Directory.GetFiles(staging,"*.pdb")){File.Delete(symbol);}
        var reference=Path.Combine(staging,SolutionGenerations.ReferenceFolder);
        Directory.CreateDirectory(reference);
        File.Copy(schema.Location,Path.Combine(reference,Path.GetFileName(schema.Location)));
        CopySources(projects.Root,Path.Combine(staging,SolutionGenerations.SourceFolder));
    }
    private static void CopySources(string source,string destination){
        Directory.CreateDirectory(destination);
        foreach(var path in Directory.EnumerateFileSystemEntries(source)){
            var name=Path.GetFileName(path);
            var attributes=File.GetAttributes(path);
            if((attributes&FileAttributes.ReparsePoint)!=0){continue;}
            if((attributes&FileAttributes.Directory)!=0){
                if(name is "bin" or "obj" or "generations"||name.StartsWith('.')){continue;}
                CopySources(path,Path.Combine(destination,name));
            }else if(Path.GetExtension(name) is ".cs" or ".csproj" or ".slnx" or ".props" or ".targets" or ".json" or ".rel" or ".config"){
                File.Copy(path,Path.Combine(destination,name));
            }
        }
    }
    /// <summary>使い終わった移行コードを消す。版の Source に同じ内容の控えがあるものだけを対象にする。</summary>
    private static void RemoveUsedMigrations(DevelopmentProjects projects,string generation,List<string> notices){
        var project=Path.GetDirectoryName(projects.MigrationProject)!;
        var saved=Path.Combine(generation,SolutionGenerations.SourceFolder,Path.GetFileName(project));
        var removed=0;
        foreach(var path in Directory.GetFiles(saved,"*.cs",SearchOption.AllDirectories)){
            var current=Path.Combine(project,Path.GetRelativePath(saved,path));
            if(!File.Exists(current)||SourceProjectService.HashSourceFile(current)!=SourceProjectService.HashSourceFile(path)){continue;}
            File.Delete(current);
            removed++;
        }
        if(removed>0){notices.Add("使い終わった移行コード "+removed+" 件を Migration から消しました。控えは "+saved+" にあります。");}
    }
    /// <summary>新しい実行ファイルで新しい Store を開き、行数が移行の結果と同じかを確かめる。</summary>
    private static async Task CheckExecutableAsync(string staging,Dictionary<string,long> rows,CancellationToken cancellation){
        var actual=await GenerationFiles.VerifyAsync(staging,cancellation).ConfigureAwait(false);
        if(actual.Count!=rows.Count||rows.Any(item=>actual.GetValueOrDefault(item.Key,-1)!=item.Value)){
            throw new ManagementException("MigrationFailed","新しい Server で数えた行数が、移行の結果と一致しません。");
        }
    }
    /// <summary>運用用の行を開発用へ写し、今の定義へ移す。運用用は変えない。</summary>
    private static async Task<ReleaseOutcome> CloneAsync(DevelopmentProjects projects,CancellationToken cancellation){
        var generations=new SolutionGenerations(projects.Root);
        var current=generations.Current??throw new ManagementException("NotFound","運用用の版がまだありません。");
        var target=projects.DevelopmentStore;
        SourceWorkspace.CheckLinks(target);
        if(LocalManagerConnection.Read(target) is not null){throw new ManagementException("Busy","開発用の Server を止めてから実行してください。");}
        report("運用用の写しを作っています。");
        await using var folder=new WorkFolder(projects.Root,"clone");
        var work=folder.DirectoryPath;
        var input=ReadInputAsync(projects,cancellation);
        var copy=Path.Combine(work,"store");
        await CopySourceAsync(generations.StoreOf(current),copy,work,cancellation).ConfigureAwait(false);
        var rows=Migrate(projects,await input.ConfigureAwait(false),copy,cancellation);
        var old=Path.Combine(work,"previous");
        if(Directory.Exists(target)){
            using(ManagementStore.OpenExclusiveLock(target)){}
            GenerationFiles.Move(target,old);
        }
        try{GenerationFiles.Move(copy,target);}
        catch{
            if(Directory.Exists(old)){GenerationFiles.Move(old,target);}
            throw;
        }
        return new(true,Rows:rows,Notices:["開発用 DB を、運用用の版 "+current+" の写しに置き換えました。"]);
    }
}
