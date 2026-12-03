using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Seamless.Management.Server;

internal sealed record ManagerSolutionStartup(string? Solution=null,string? ManagementRoot=null,string? Project=null,string Configuration="Debug",string TargetFramework=""){
    internal const string FileName="Manager.solution.json";

    internal static ManagerSolutionStartup Load(string? explicitSolution){
        var directory=AppContext.BaseDirectory;
        var file=Path.Combine(directory,FileName);
        var descriptor=File.Exists(file)?JsonSerializer.Deserialize<ManagerSolutionStartup>(File.ReadAllText(file),ManagementJson.Options)
            ??throw new ArgumentException("Manager.solution.json の内容を確認してください。"):new();
        var solution=explicitSolution is not null?Path.GetFullPath(explicitSolution):Resolve(descriptor.Solution);
        var root=Resolve(descriptor.ManagementRoot);
        var project=explicitSolution is null&&solution is not null&&descriptor.Project is not null
            ?Path.GetFullPath(descriptor.Project,Path.GetDirectoryName(solution)!):null;
        return new(solution,root,project,descriptor.Configuration,descriptor.TargetFramework);

        string? Resolve(string? path)=>string.IsNullOrWhiteSpace(path)?null:Path.GetFullPath(path,directory);
    }
}

internal static class ManagementStartupTiming{
    internal static void Write(string phase,long started){
        if(Environment.GetEnvironmentVariable("MANAGER_STARTUP_TIMINGS")=="1"){
            Console.WriteLine($"[manager-startup] {phase} {Environment.TickCount64-started} ms");
        }
    }
}

public static partial class Program{
    private static async Task<int> RunIdeAsync(string[] args){
        var options=new Dictionary<string,string>(StringComparer.Ordinal);
        var https=false;
        for(var i=1;i<args.Length;i+=2){
            if(args[i]=="--manager-https"&&!https){https=true;i--;continue;}
            if(i+1>=args.Length||args[i] is not("--root" or "--stop-file" or "--launch-file" or "--build-work-memfs" or "--solution" or "--manager-port" or "--manager-public-port")||!options.TryAdd(args[i],args[i+1])){
                throw new ArgumentException("開発用起動の引数を確認してください。");
            }
        }
        var managerPort=IdePort(options,"--manager-port");
        var publicPort=IdePort(options,"--manager-public-port");
        if(publicPort is not null&&(managerPort is null||managerPort==publicPort)){
            throw new ArgumentException("--manager-public-port には、別の値の --manager-port を一緒に指定してください。");
        }
        // 比較試験で中継を通すときに使う。中継の転送先は --manager-port、画面の起点は中継のポートになる。
        using var managerCertificate=https?LoadHttpsDevelopmentCertificate():null;
        options.TryGetValue("--solution",out var explicitSolution);
        var standalone=args[0]=="ide-standalone";
        var startup=standalone?ManagerSolutionStartup.Load(explicitSolution):new();
        if(!standalone&&explicitSolution is not null){throw new ArgumentException("--solution はStandaloneで使用できます。");}
        var path=options.GetValueOrDefault("--root")??startup.ManagementRoot;
        var executableRoot=!standalone&&path is null;
        if(executableRoot){path=AppContext.BaseDirectory;}
        if(path is null&&startup.Solution is{} solution&&File.Exists(solution)&&SourceProjectService.IsSolution(solution)){
            path=Path.Combine(Path.GetDirectoryName(solution)!,".seamless","manager");
        }
        if(string.IsNullOrWhiteSpace(path)){
            throw new ArgumentException("--root に開発用データの保存先を指定してください。");
        }
        var root=Path.IsPathFullyQualified(path)?Path.GetFullPath(path):
            Path.GetFullPath(path,Path.GetDirectoryName(ManagementLaunchConfiguration.WorkspacePath())!);
        if(options.TryGetValue("--build-work-memfs",out var drive)){
            if(!standalone){throw new ArgumentException("--build-work-memfs はStandaloneの開発用起動で使えます。");}
            await ConfigureIdeMemfsAsync(root,drive);
        }
        var mode=standalone?ManagementExecutionMode.Embedded:ManagementExecutionMode.Server;
        var defaults=new ManagementServerSettings{Address="127.0.0.1",Port=0,ManagerPort=0};
        // 開発用起動は運用と並べて動かすことがあるため、取り違えないよう常に「開発」と名乗る。
        var hostOptions=new ManagementHostOptions(root,mode){Defaults=defaults,SolutionStartup=startup,EnvironmentName="開発",DevelopmentCalibrationComparison=true,
            ManagerCertificate=managerCertificate,ManagerPort=managerPort,ManagerPublicPort=publicPort};
        var started=Environment.TickCount64;
        var create=!executableRoot&&ManagementStore.CanInitialize(root);
        if(!standalone){
            var config=Path.Combine(root,ManagementLaunchConfiguration.FileName);
            if(executableRoot){
                InitializeIdeExecutableRoot(root,config);
            }else if(create){
                LocalServerSetup.Initialize(root,"local-owner",Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),config);
            }
            hostOptions=hostOptions with{Certificate=Path.Combine(root,"server.pfx")};
            create=false;
        }
        ManagementStartupTiming.Write("resolve-management-root",started);
        started=Environment.TickCount64;
        await using var host=await (create?ManagementApplicationHost.CreateAsync(hostOptions):ManagementApplicationHost.OpenAsync(hostOptions));
        ManagementStartupTiming.Write("host-ready",started);
        using var stop=new CancellationTokenSource();
        ConsoleCancelEventHandler cancel=(_,eventArgs)=>{eventArgs.Cancel=true;stop.Cancel();};
        Console.CancelKeyPress+=cancel;
        try{
            var launch=host.Manager.Sessions.CreateLaunch();
            if(options.TryGetValue("--launch-file",out var launchFile)){
                await using var output=new FileStream(launchFile,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                await output.WriteAsync(Encoding.UTF8.GetBytes(launch.Url));
            }else{
                ManagerBrowserLauncher.Open(launch);
            }
            Console.WriteLine($"開発用 {mode} を起動しました。保存先: {root}");
            options.TryGetValue("--stop-file",out var stopFile);
            while(!stop.IsCancellationRequested&&(stopFile is null||!File.Exists(stopFile))){
                try{await Task.Delay(250,stop.Token);}
                catch(OperationCanceledException) when(stop.IsCancellationRequested){break;}
            }
            return 0;
        }finally{
            Console.CancelKeyPress-=cancel;
        }
    }

    private static int? IdePort(Dictionary<string,string> options,string name){
        if(!options.TryGetValue(name,out var text)){return null;}
        if(!int.TryParse(text,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var port)||port is <1 or >65535){
            throw new ArgumentException(name+" には 1〜65535 のポート番号を指定してください。");
        }
        return port;
    }

    // 現在の利用者の証明書ストアから、信頼済みの .NET 開発用 HTTPS 証明書を探す。見つからなければ HTTP へ戻さず止める。
    private static System.Security.Cryptography.X509Certificates.X509Certificate2 LoadHttpsDevelopmentCertificate(){
        const string developmentOid="1.3.6.1.4.1.311.84.1.1";
        using var store=new System.Security.Cryptography.X509Certificates.X509Store(System.Security.Cryptography.X509Certificates.StoreName.My,System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser);
        using var roots=new System.Security.Cryptography.X509Certificates.X509Store(System.Security.Cryptography.X509Certificates.StoreName.Root,System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser);
        store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
        roots.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
        var trusted=roots.Certificates.Select(root=>{var thumbprint=root.Thumbprint;root.Dispose();return thumbprint;}).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now=DateTime.Now;
        System.Security.Cryptography.X509Certificates.X509Certificate2? found=null;
        foreach(var candidate in store.Certificates){
            var usable=found is null&&candidate.HasPrivateKey&&candidate.NotBefore<=now&&now<candidate.NotAfter&&trusted.Contains(candidate.Thumbprint)
                &&candidate.Extensions.Any(extension=>extension.Oid?.Value==developmentOid);
            if(usable){found=candidate;}else{candidate.Dispose();}
        }
        return found??throw new ManagementException("Unsupported","--manager-https には信頼済みの .NET 開発用証明書が必要です。dotnet dev-certs https --trust を実行してください。");
    }

    // ビルド済みの実行ファイルがあるフォルダーへ、保護された新規ストアと証明書を配置する。
    private static void InitializeIdeExecutableRoot(string root,string config){
        if(File.Exists(config)){return;}
        using var initialization=new FileStream(Path.Combine(root,".management-initialize.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        if(File.Exists(config)){return;}
        foreach(var name in new[]{"system","generations","drafts","backups","management.lock","server.pfx"}){
            if(Path.Exists(Path.Combine(root,name))){
                throw new IOException("実行フォルダーに既存の管理データがあります。初期化を中止しました。"+root);
            }
        }
        var staging=Path.Combine(root,".management-initialize-"+Guid.NewGuid().ToString("N"));
        var stagedConfig=Path.Combine(staging,ManagementLaunchConfiguration.FileName);
        LocalServerSetup.Initialize(staging,"local-owner",Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),stagedConfig);
        var entries=Directory.GetFileSystemEntries(staging)
            .Where(entry=>Path.GetFileName(entry) is not (ManagementLaunchConfiguration.FileName or "management.lock")).ToArray();
        foreach(var entry in entries){
            if(Path.Exists(Path.Combine(root,Path.GetFileName(entry)))){throw new IOException("管理データの配置先がすでにあります。"+entry);}
        }
        foreach(var entry in entries){
            var destination=Path.Combine(root,Path.GetFileName(entry));
            if(Directory.Exists(entry)){Directory.Move(entry,destination);}
            else{File.Move(entry,destination);}
        }
        LocalServerSetup.Register(root,Path.Combine(root,"server.pfx"),config,"local-owner");
        File.Delete(stagedConfig);
        File.Delete(Path.Combine(staging,"management.lock"));
        Directory.Delete(staging);
    }

    private static async Task ConfigureIdeMemfsAsync(string root,string drive){
        if(!OperatingSystem.IsWindows()){return;}
        if(drive.Length!=2||!char.IsAsciiLetter(drive[0])||drive[1]!=':'){
            throw new ArgumentException("--build-work-memfs には R: のようなドライブ名を指定してください。");
        }
        var volume=new DriveInfo(drive);
        var temp=Path.Combine(root,"Temp");
        if(ManagementStore.HasBuildWorkLink(temp+".link")){return;}
        var shortcut=temp+".lnk";
        var alreadyLinked=File.Exists(shortcut);
        if(!alreadyLinked&&ManagementStore.HasBuildWorkLink(temp)){return;}
        var identity=Path.TrimEndingDirectorySeparator(root).ToUpperInvariant();
        var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
        var workRoot=Path.Combine(volume.RootDirectory.FullName,"SeamlessBuild",key);
        if(alreadyLinked&&!string.Equals(ManagementPlacement.ReadShortcut(shortcut),workRoot,StringComparison.OrdinalIgnoreCase)){return;}
        var architecture=RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant().Replace("arm64","a64",StringComparison.Ordinal);
        var executable=new[]{Environment.SpecialFolder.ProgramFilesX86,Environment.SpecialFolder.ProgramFiles}
            .Select(Environment.GetFolderPath)
            .Where(folder=>folder.Length!=0)
            .Select(folder=>Path.Combine(folder,"WinFsp","bin","memfs-"+architecture+".exe"))
            .FirstOrDefault(File.Exists);
        if(executable is null){return;}
        if(!Directory.Exists(volume.RootDirectory.FullName)){
            var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true};
            foreach(var argument in new[]{"-i","-m",drive}){start.ArgumentList.Add(argument);}
            using var process=Process.Start(start)??throw new InvalidOperationException("WinFsp MEMFSを起動できません。");
            // Keep the mount available between debug sessions, including after Shift+F5.
            var timeout=Stopwatch.StartNew();
            while(!Directory.Exists(volume.RootDirectory.FullName)&&!process.HasExited&&timeout.Elapsed<TimeSpan.FromSeconds(10)){
                await Task.Delay(100);
            }
            if(!Directory.Exists(volume.RootDirectory.FullName)){
                if(!process.HasExited){process.Kill();}
                throw new InvalidOperationException($"WinFsp MEMFSを {drive} にマウントできません。");
            }
        }
        if(!ManagementPlacement.IsMemfs(volume)){
            throw new InvalidOperationException($"{drive} はMEMFSではありません。F5の起動構成で空いているドライブ文字を指定してください。");
        }
        Directory.CreateDirectory(workRoot);
        if(!alreadyLinked){
            Directory.CreateDirectory(root);
            ManagementPlacement.CreateShortcut(shortcut,workRoot);
        }
        Console.WriteLine($"ビルド作業先: {workRoot} (WinFsp MEMFS)");
    }
}
