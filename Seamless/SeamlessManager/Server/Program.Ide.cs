using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Seamless.Management.Server;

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
        for(var i=1;i<args.Length;i+=2){
            if(i+1>=args.Length||args[i] is not("--root" or "--stop-file")||!options.TryAdd(args[i],args[i+1])){
                throw new ArgumentException("開発用起動の引数を確認してください。");
            }
        }
        var executableRoot=!options.TryGetValue("--root",out var path);
        if(executableRoot){path=AppContext.BaseDirectory;}
        if(string.IsNullOrWhiteSpace(path)){throw new ArgumentException("--root に開発用データの保存先を指定してください。");}
        var root=Path.IsPathFullyQualified(path)?Path.GetFullPath(path):
            Path.GetFullPath(path,Path.GetDirectoryName(ManagementLaunchConfiguration.WorkspacePath())!);
        var defaults=new ManagementServerSettings{Address="127.0.0.1",Port=0};
        // 開発用起動は運用と並べて動かすことがあるため、取り違えないよう常に「開発」と名乗る。
        var hostOptions=new ManagementHostOptions(root,ManagementExecutionMode.Server){Defaults=defaults,EnvironmentName="開発",DevelopmentCalibrationComparison=true,
            Certificate=Path.Combine(root,"server.pfx")};
        var started=Environment.TickCount64;
        var config=Path.Combine(root,ManagementLaunchConfiguration.FileName);
        if(executableRoot){InitializeIdeExecutableRoot(root,config);}
        else if(ManagementStore.CanInitialize(root)){
            LocalServerSetup.Initialize(root,"local-owner",Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),config);
        }
        ManagementStartupTiming.Write("resolve-management-root",started);
        started=Environment.TickCount64;
        await using var host=await ManagementApplicationHost.OpenAsync(hostOptions);
        ManagementStartupTiming.Write("host-ready",started);
        using var stop=new CancellationTokenSource();
        ConsoleCancelEventHandler cancel=(_,eventArgs)=>{eventArgs.Cancel=true;stop.Cancel();};
        Console.CancelKeyPress+=cancel;
        try{
            Console.WriteLine($"開発用サーバーを起動しました。保存先: {root}");
            Console.WriteLine("Visual Studio または VS Code の拡張機能から接続してください。");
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
}
