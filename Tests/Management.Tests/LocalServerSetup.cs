using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Seamless.Management;
using Seamless.Management.Server;
using ServerProgram=Seamless.Management.Server.Program;

namespace Management.Tests;

[Collection(SourceBuildBudgetCollection.Name)]
public sealed class LocalServerSetup{
    [Fact]public void StartupFilePreservesExistingLaunchAndCleansUpOnFailure(){
        var directory=Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N")));
        var path=Path.Combine(directory.FullName,"起動");
        StartupFile.Publish(path,"first");
        Assert.Throws<IOException>(()=>StartupFile.Publish(path,"second"));
        Assert.Equal("first",File.ReadAllText(path));
        Assert.Throws<OperationCanceledException>(()=>StartupFile.Publish(path,"cancelled",overwrite:true,cancellation:new(true)));
        Assert.Equal("first",File.ReadAllText(path));
        StartupFile.Publish(path,"準備完了",overwrite:true);
        Assert.Equal("準備完了"u8.ToArray(),File.ReadAllBytes(path));
        Assert.Single(directory.GetFiles());
    }
    // IDE は、Server の起動中や終了中にも接続情報を読む。
    [Fact]public async Task ReadingNeverBlocksPublishingOrRemoving(){
        var directory=Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N")));
        var path=Path.Combine(directory.FullName,"connection.json");
        using var stop=new CancellationTokenSource();
        var seen=new int[3];
        var readers=Enumerable.Range(0,seen.Length).Select(reader=>Task.Run(()=>{
            while(!stop.IsCancellationRequested){
                if(StartupFile.Read(path) is{} text){Assert.Equal("接続情報",text);Interlocked.Increment(ref seen[reader]);}
            }
        })).ToArray();
        // 読み手が動き出す前に書き終えることがあるので、すべての読み手が1回は読むまで続ける。
        var limit=Stopwatch.StartNew();
        try{
            for(var index=0;index<1000||Enumerable.Range(0,seen.Length).Any(reader=>Volatile.Read(ref seen[reader])==0&&!readers[reader].IsCompleted)
                &&limit.Elapsed<TimeSpan.FromMinutes(1);index++){
                StartupFile.Publish(path,"接続情報",overwrite:true);
                if(index%3==0){File.Delete(path);}
            }
        }finally{stop.Cancel();}
        await Task.WhenAll(readers);
        Assert.All(seen,count=>Assert.True(count>0));
    }
    [Fact]public async Task AnExpiredOwnerDoesNotOpenTheLocalStore(){
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));
        var root=Path.Combine(directory,"instance");
        var config=Path.Combine(directory,"launch.json");
        Seamless.Management.Server.LocalServerSetup.Initialize(root,"admin","SetupPassword-123",config);
        var ready=Path.Combine(directory,"ready.json");
        using var operatingStore=new ManagementStore(root);
        var result=await ServerProgram.Main(["serve","--config",config,"--port","0","--ready-file",ready,
            "--owner-pid",Environment.ProcessId.ToString(),"--owner-start","0"]);
        Assert.Equal(0,result);
        Assert.False(File.Exists(ready));
    }
    [Fact]public async Task Initialize(){
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));var root=Path.Combine(directory,"instance");var config=Path.Combine(directory,"launch.json");
        Assert.Equal("SetupRequired",Assert.Throws<ManagementException>(()=>ManagementLaunchConfiguration.Read(config)).Code);
        foreach(var password in new[]{"",new string('a',11)}){Assert.Equal("Validation",Assert.Throws<ManagementException>(()=>Seamless.Management.Server.LocalServerSetup.Initialize(root,"admin",password,config)).Code);Assert.False(Directory.Exists(root));Assert.False(File.Exists(config));}
        Seamless.Management.Server.LocalServerSetup.Initialize(root,"admin","SetupPassword-123",config);var settings=ManagementLaunchConfiguration.Read(config);Assert.Equal(root,settings.Root);Assert.Equal(14336,settings.Port);
        Assert.DoesNotContain("SetupPassword",File.ReadAllText(config));Assert.Throws<IOException>(()=>Seamless.Management.Server.LocalServerSetup.Initialize(root,"other","OtherPassword-123",config));
        using(var store=new ManagementStore(root))using(var service=new Seamless.Management.Server.ManagementService(store)){Assert.Equal("admin",service.Login(new("admin","SetupPassword-123")).User.Name);}
        var ready=Path.Combine(directory,"ready.json");var stop=Path.Combine(directory,"stop");var server=ServerProgram.Main(["serve","--config",config,"--port","0","--ready-file",ready,"--stop-file",stop]);
        try{
            using var startup=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while(!File.Exists(ready)&&!server.IsCompleted){await Task.Delay(10,startup.Token);}
            Assert.True(File.Exists(ready),"初期設定した起動設定でサーバーが起動しませんでした。");var local=Seamless.Management.LocalServerConnection.Read(root);Assert.NotNull(local);
            using var certificate=X509CertificateLoader.LoadCertificateFromFile(Path.Combine(root,Seamless.Management.LocalServerConnection.CertificateFileName));Assert.False(certificate.HasPrivateKey);
            var client=new ManagementClient("localhost",local.Port,certificate);var info=await client.InfoAsync();Assert.Equal(local.InstanceId,info.InstanceId);Assert.Equal("admin",(await client.LoginAsync("admin","SetupPassword-123")).User.Name);
            var collection=await client.ReadAuditStatusAsync();Assert.True(collection.Enabled);Assert.Equal(60,collection.WindowSeconds);Assert.Equal(5,collection.SaveIntervalSeconds);
        }finally{
            await StopAndConfirmClosedAsync(server,stop,root);
        }
        Assert.Null(Seamless.Management.LocalServerConnection.Read(root));
        await ConfirmClosedAsync(ServerProgram.Main(["serve","--config",config,"--port","0","--owner-pid",Environment.ProcessId.ToString(),"--owner-start","0"]),root);
        var second=Path.Combine(directory,"second.json");File.WriteAllText(second,JsonSerializer.Serialize(new ManagementLaunchConfiguration("instance","instance/server.pfx",LocalUser:settings.LocalUser),ManagementJson.Options));Assert.Equal(settings,ManagementLaunchConfiguration.Read(second));
        Assert.Equal(1,await ServerProgram.Main(["serve","--config",Path.Combine(directory,"missing.json")]));
    }

    /// <summary>環境名は置き場所ごとの起動設定から渡し、管理領域には残さない。管理領域を開発へ写しても、運用の名前を名乗らないため。</summary>
    [Fact]public async Task EnvironmentNameComesFromLaunchConfigurationOnly(){
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));var root=Path.Combine(directory,"instance");var config=Path.Combine(directory,"launch.json");
        Seamless.Management.Server.LocalServerSetup.Initialize(root,"admin","SetupPassword-123",config);
        var settings=ManagementLaunchConfiguration.Read(config);Assert.Null(settings.EnvironmentName);
        var named=Path.Combine(directory,"named.json");File.WriteAllText(named,JsonSerializer.Serialize(settings with{EnvironmentName="  開発  "},ManagementJson.Options));
        Assert.Equal("開発",ManagementLaunchConfiguration.Read(named).EnvironmentName);
        var invalid=Path.Combine(directory,"invalid.json");File.WriteAllText(invalid,JsonSerializer.Serialize(settings with{EnvironmentName=new string('x',ManagementLaunchConfiguration.MaximumEnvironmentNameLength+1)},ManagementJson.Options));
        Assert.Equal("Configuration",Assert.Throws<ManagementException>(()=>ManagementLaunchConfiguration.Read(invalid)).Code);

        Assert.Equal("開発",await ServeAndReadEnvironmentAsync(["serve","--config",named]));
        Assert.Equal("運用",await ServeAndReadEnvironmentAsync(["serve","--config",named,"--environment","運用"]));
        Assert.Null(await ServeAndReadEnvironmentAsync(["serve","--config",config]));

        async Task<string?> ServeAndReadEnvironmentAsync(string[] arguments){
            var ready=Path.Combine(directory,Guid.NewGuid().ToString("N")+".ready");var stop=Path.Combine(directory,Guid.NewGuid().ToString("N")+".stop");
            var server=ServerProgram.Main([..arguments,"--port","0","--ready-file",ready,"--stop-file",stop]);
            try{
                using var startup=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while(!File.Exists(ready)&&!server.IsCompleted){await Task.Delay(10,startup.Token);}
                Assert.True(File.Exists(ready),"サーバーが起動しませんでした。");var local=Seamless.Management.LocalServerConnection.Read(root);Assert.NotNull(local);
                using var certificate=X509CertificateLoader.LoadCertificateFromFile(Path.Combine(root,Seamless.Management.LocalServerConnection.CertificateFileName));
                using var client=new ManagementClient("localhost",local.Port,certificate);
                return (await client.InfoAsync()).EnvironmentName;
            }finally{
                await StopAndConfirmClosedAsync(server,stop,root);
            }
        }
    }

    internal static Task StopAndConfirmClosedAsync(Task<int> server,string stop,string root){
        File.WriteAllText(stop,"stop");
        return ConfirmClosedAsync(server,root);
    }

    private static async Task ConfirmClosedAsync(Task<int> server,string root){
        var connection=Path.Combine(root,Seamless.Management.LocalServerConnection.FileName);
        // 停止には管理ストアのチェックポイントが含まれる。起動の期限と分けて、保存後の終了を待つ。
        try{Assert.Equal(0,await server.WaitAsync(TimeSpan.FromMinutes(1)));}
        catch(TimeoutException error){
            throw new TimeoutException($"サーバーの終了を確認できませんでした。接続情報ファイルの有無={File.Exists(connection)}。",error);
        }
        Assert.False(File.Exists(connection));
    }
}
