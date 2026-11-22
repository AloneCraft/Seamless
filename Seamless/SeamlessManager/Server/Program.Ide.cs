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

public static partial class Program{
    private static async Task<int> RunIdeAsync(string[] args){
        var options=new Dictionary<string,string>(StringComparer.Ordinal);
        for(var i=1;i<args.Length;i+=2){
            if(i+1>=args.Length||args[i] is not("--root" or "--stop-file" or "--launch-file" or "--build-work-memfs" or "--solution")||!options.TryAdd(args[i],args[i+1])){
                throw new ArgumentException("開発用起動の引数を確認してください。");
            }
        }
        options.TryGetValue("--solution",out var explicitSolution);
        var standalone=args[0]=="ide-standalone";
        var startup=standalone?ManagerSolutionStartup.Load(explicitSolution):new();
        if(!standalone&&explicitSolution is not null){throw new ArgumentException("--solution はStandaloneで使用できます。");}
        var path=options.GetValueOrDefault("--root")??startup.ManagementRoot;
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
        var hostOptions=new ManagementHostOptions(root,mode){Defaults=defaults,SolutionStartup=startup};
        var create=ManagementStore.CanInitialize(root);
        if(!standalone){
            var config=Path.Combine(root,ManagementLaunchConfiguration.FileName);
            if(create){
                LocalServerSetup.Initialize(root,"local-owner",Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),config);
            }
            hostOptions=hostOptions with{Certificate=Path.Combine(root,"server.pfx")};
            create=false;
        }
        await using var host=await (create?ManagementApplicationHost.CreateAsync(hostOptions):ManagementApplicationHost.OpenAsync(hostOptions));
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
