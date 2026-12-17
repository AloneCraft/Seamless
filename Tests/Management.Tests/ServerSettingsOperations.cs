using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management;
using Seamless.Management.Server;
using SettingsView=Seamless.Management.Components.サーバー設定ビュー;
using ServerProgram=Seamless.Management.Server.Program;

namespace Management.Tests;

public sealed class ServerSettingsOperations{
    [Fact]public async Task SharedOperationsValidateAuthorizeRejectConflictsAndPreserveOverrides(){
        var root=Root("settings");var bootstrap=new ManagementServerSettings();var running=bootstrap with{Port=0};
        using(var store=ManagementStore.Initialize(root,"admin","TestPassword-123"))
        using(var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false)){
            service.AttachServerSettings(new(bootstrap,running,[nameof(ManagementServerSettings.Port)],"certificate.pfx",null,12345,"http://127.0.0.1:24503/"));
            await using var operations=new ConcurrentManagementOperations(service);await Check(operations);
            await using var server=Seamless.Management.Server.ManagementServer.ForLocalOwner(service);server.Start();using var ipc=ManagementClient.ForLocalPipe(server.PipeName!);await Check(ipc);
            using var sessions=new LocalBrowserSessions(store.InstanceId);sessions.BindOrigin(new("http://127.0.0.1:24503/"));
            var session=sessions.Redeem(new Uri(sessions.CreateLaunch().Url).Fragment[1..],"http://127.0.0.1:24503");
            IManagementOperations browser=new BrowserManagementOperations(sessions,operations,()=>Task.FromResult<string?>(session.Id));await Check(browser);
            sessions.RevokeAll();Assert.Equal("Authentication",(await Assert.ThrowsAsync<ManagementException>(()=>browser.ServerSettingsAsync())).Code);
            var admin=service.Authenticate(service.Login(new("admin","TestPassword-123")).Token);
            service.ChangeUser(admin,new("editor","TestPassword-123",[new("*",ManagementPermission.All)]));
            using var userSessions=new UserBrowserSessions(service);var userSession=userSessions.SignIn(new("editor","TestPassword-123"));
            IManagementOperations authenticated=new AuthenticatedManagementOperations(operations,userSessions,()=>Task.FromResult<string?>(userSession.Id));await Check(authenticated);
            var current=await operations.ServerSettingsAsync();
            service.ChangeUser(admin,new("editor",null,[new("Sample",ManagementPermission.View)]));
            Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>authenticated.ServerSettingsAsync())).Code);
            Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>authenticated.SaveServerSettingsAsync(new(current.Version,current.Next)))).Code);
            Assert.Equal(14336,Seamless.Management.Server.ManagementService.SavedServerSettings(store)!.Settings.Port);
        }
        using var embedded=InProcessManagementHost.Open(root);
        Assert.DoesNotContain("ServerSettingsV1",(await embedded.InfoAsync()).Capabilities);
        Assert.Equal("Unsupported",(await Assert.ThrowsAsync<ManagementException>(()=>embedded.ServerSettingsAsync())).Code);
        embedded.Invoke((service,_)=>{service.AttachServerSettings(new(bootstrap,running,[nameof(ManagementServerSettings.Port)],"certificate.pfx",null,12345,"http://127.0.0.1:24503/"));return true;});
        await Check(embedded);

        static async Task Check(IManagementOperations operations){
            Assert.Contains("ServerSettingsV1",(await operations.InfoAsync()).Capabilities);
            var before=await operations.ServerSettingsAsync();
            var saved=await operations.SaveServerSettingsAsync(new(before.Version,before.Next with{ReadAuditWindowSeconds=before.Next.ReadAuditWindowSeconds+1,MaximumPendingWriteBytes=1048576}));
            Assert.Equal(before.Version+1,saved.Version);Assert.Equal(before.Running,saved.Running);Assert.True(saved.RestartRequired);
            Assert.Equal("Conflict",(await Assert.ThrowsAsync<ManagementException>(()=>operations.SaveServerSettingsAsync(new(before.Version,before.Next)))).Code);
            Assert.Equal("ConfigurationOverride",(await Assert.ThrowsAsync<ManagementException>(()=>operations.SaveServerSettingsAsync(new(saved.Version,saved.Next with{Port=1000})))).Code);
            foreach(var invalid in new[]{saved.Next with{Address="invalid"},saved.Next with{ManagerPort=65536},saved.Next with{MaximumPendingWriteBytes=0},saved.Next with{ResponseWriteTimeout=TimeSpan.Zero},saved.Next with{ReadAuditSaveSeconds=0},saved.Next with{ExternalManagerOrigin="http://example.test/"}}){
                Assert.Equal("Validation",(await Assert.ThrowsAsync<ManagementException>(()=>operations.SaveServerSettingsAsync(new(saved.Version,invalid)))).Code);
            }
            var after=await operations.ServerSettingsAsync();Assert.Equal(saved.Version,after.Version);Assert.Equal(saved.Next,after.Next);
            var attempts=await Task.WhenAll(Save(120),Save(121));Assert.Single(attempts,item=>item is null);Assert.Equal("Conflict",Assert.Single(attempts,item=>item is not null));
            async Task<string?> Save(int seconds){try{await operations.SaveServerSettingsAsync(new(saved.Version,saved.Next with{ReadAuditWindowSeconds=seconds}));return null;}catch(ManagementException error){return error.Code;}}
        }
    }

    [Fact]public async Task EditorPreservesDirtyInputAndConflictsAndCanUndo(){
        using var store=ManagementStore.Initialize(Root("settings-ui"),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        using var key=System.Security.Cryptography.RSA.Create(2048);
        var request=new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost",key,System.Security.Cryptography.HashAlgorithmName.SHA256,System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var san=new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        var defaults=new ManagementServerSettings{ManagerPort=24503,ReadAuditWindowSeconds=120,ReadAuditSaveSeconds=10,MaximumPendingWriteBytes=1048576};
        service.AttachServerSettings(new(defaults,defaults with{Port=0},[nameof(ManagementServerSettings.Port)],"certificate.pfx",null,23456,"http://127.0.0.1:24503/"){PublicationCertificate=certificate});
        await using var operations=new ConcurrentManagementOperations(service);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IManagementOperations>(operations).AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestView? view=null;var dirty=false;
            var parameters=new Dictionary<string,object?>{{"表示中か",true},{"Capture",(Action<TestView>)(component=>view=component)},{"未保存変更時",EventCallback.Factory.Create<bool>(new object(),value=>dirty=value)}};
            var rendered=await renderer.RenderComponentAsync<TestView>(ParameterView.FromDictionary(parameters));
            Assert.DoesNotContain("ローカルManagerのポート",Html(rendered.ToHtmlString()));
            Assert.DoesNotContain("受信バッファ予算",Html(rendered.ToHtmlString()));
            await Invoke(view!,"値変更時Async","https://wrong.example:24504/");Assert.True(dirty);
            await view!.保存Async();Assert.True(dirty);
            Assert.Contains("HTTPS証明書の名前",Html(rendered.ToHtmlString()));
            var url="https://localhost:24504/";
            await Invoke(view,"値変更時Async",url);
            parameters["表示中か"]=false;await view.SetParametersAsync(ParameterView.FromDictionary(parameters));
            parameters["表示中か"]=true;await view.SetParametersAsync(ParameterView.FromDictionary(parameters));Assert.True(dirty);
            await view.保存Async();Assert.False(dirty);Assert.Contains("再起動",Html(rendered.ToHtmlString()));
            var saved=await operations.ServerSettingsAsync();
            Assert.Equal(defaults with{ExternalManagerOrigin=url},Seamless.Management.Server.ManagementService.SavedServerSettings(store)!.Settings);
            await Invoke(view,"値変更時Async",(object)null!);
            await operations.SaveServerSettingsAsync(new(saved.Version,saved.Next with{ReadAuditWindowSeconds=180}));
            await view.保存Async();Assert.True(dirty);Assert.Null(Get(view,"公開起点"));Assert.Contains("入力は保持",Html(rendered.ToHtmlString()));
            await view.再取得Async();Assert.True(dirty);await Invoke(view,"取消時Async");await view.再取得Async();Assert.False(dirty);
            Assert.Equal(url,Get(view,"公開起点"));
            await Invoke(view,"値変更時Async",(object)null!);await view.保存Async();Assert.False(dirty);
            Assert.Equal(defaults with{ReadAuditWindowSeconds=180},Seamless.Management.Server.ManagementService.SavedServerSettings(store)!.Settings);
        });
    }

    [Fact]public async Task CancelledEditorCannotRestoreOrSaveItsDelayedInput(){
        using var store=ManagementStore.Initialize(Root("settings-late-input"),"admin","TestPassword-123");
        using var service=new Seamless.Management.Server.ManagementService(store,null,startAuditWorker:false);
        using var key=System.Security.Cryptography.RSA.Create(2048);
        var request=new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost",key,System.Security.Cryptography.HashAlgorithmName.SHA256,System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var san=new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        const string original="https://localhost:24504/";
        const string replacement="https://localhost:24505/";
        var defaults=new ManagementServerSettings{ManagerPort=24503,ExternalManagerOrigin=original};
        service.AttachServerSettings(new(defaults,defaults with{Port=0},[],"certificate.pfx",null,23456,"http://127.0.0.1:24503/"){PublicationCertificate=certificate});
        await using var operations=new ConcurrentManagementOperations(service);
        using var provider=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new PendingRender<TestView>(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestView? view=null;
            var dirty=false;
            renderer.Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
            try{
                await renderer.Render(new(){{"表示中か",true},{"Capture",(Action<TestView>)(component=>view=component)},
                    {"未保存変更時",EventCallback.Factory.Create<bool>(new object(),value=>dirty=value)}});
                var before=await operations.ServerSettingsAsync();
                await renderer.Change(renderer.Handlers("oninput").Single(),replacement);
                var oldInput=renderer.Handlers("oninput").Single();
                var oldSubmit=renderer.Handlers("onsubmit").Single();
                var cancel=renderer.Clicks().Last();
                await renderer.Click(cancel);
                Assert.False(dirty);
                await renderer.Change(oldInput,replacement);
                Assert.Equal(original,Get(view!,"公開起点"));
                Assert.False(dirty);
                await renderer.Change(renderer.Handlers("oninput").Single(),replacement);
                Assert.True(dirty);
                await renderer.Submit(oldSubmit);
                Assert.Equal(before.Version,(await operations.ServerSettingsAsync()).Version);
                Assert.True(dirty);
                await renderer.Submit(renderer.Handlers("onsubmit").Single());
                Assert.Equal(replacement,(await operations.ServerSettingsAsync()).Next.ExternalManagerOrigin);
                Assert.False(dirty);
                var beforeToggle=renderer.Handlers("oninput").Single();
                await renderer.Change(renderer.Handlers("onchange").Single(),false);
                await renderer.Change(renderer.Handlers("onchange").Single(),true);
                await renderer.Change(beforeToggle,original);
                Assert.Equal("",Get(view!,"公開起点"));
                await renderer.Change(renderer.Handlers("oninput").Single(),original);
                Assert.Equal(original,Get(view!,"公開起点"));
            }finally{renderer.Pending.TrySetCanceled();}
        });
    }

    [Fact]public async Task SavedSettingsAreAppliedByTheRealServerAfterRestart(){
        var directory=Root("settings-live");var root=Path.Combine(directory,"db");var config=Path.Combine(directory,"launch.json");
        Seamless.Management.Server.LocalServerSetup.Initialize(root,"admin","SetupPassword-123",config);
        int managerPort=0;
        for(var iteration=0;iteration<2;iteration++){
            var ready=Path.Combine(directory,$"ready{iteration}.json");var stop=Path.Combine(directory,$"stop{iteration}");
            var server=ServerProgram.Main(["serve","--config",config,"--port","0","--ready-file",ready,"--stop-file",stop]);
            try{
                using var startup=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while(!File.Exists(ready)&&!server.IsCompleted){await Task.Delay(10,startup.Token);}
                Assert.True(File.Exists(ready),"設定検証用サーバーの起動が完了しませんでした。");
                var connection=Seamless.Management.LocalServerConnection.Read(root)!;using var client=ManagementClient.ForLocalPipe(connection.PipeName!);
                var current=await client.ServerSettingsAsync();var audit=await client.ReadAuditStatusAsync();
                if(iteration==0){
                    managerPort=new Uri(current.ManagerOrigin).Port;
                    var saved=await client.SaveServerSettingsAsync(new(current.Version,current.Next with{ManagerPort=managerPort,ReadAuditWindowSeconds=120,ReadAuditSaveSeconds=10,MaximumPendingWriteBytes=1048576}));
                    Assert.True(saved.RestartRequired);Assert.Equal(0,saved.Running.ManagerPort);Assert.Equal(60,audit.WindowSeconds);Assert.Equal(5,audit.SaveIntervalSeconds);
                }else{
                    Assert.False(current.RestartRequired);Assert.Equal(managerPort,current.Running.ManagerPort);Assert.Equal(managerPort,new Uri(current.ManagerOrigin).Port);
                    Assert.Equal(1048576,current.Running.MaximumPendingWriteBytes);Assert.Equal(120,audit.WindowSeconds);Assert.Equal(10,audit.SaveIntervalSeconds);
                }
            }finally{await LocalServerSetup.StopAndConfirmClosedAsync(server,stop,root);}
        }
        using var reopened=new ManagementStore(root);var persisted=Seamless.Management.Server.ManagementService.SavedServerSettings(reopened)!;
        Assert.Equal(14336,persisted.Settings.Port);Assert.Equal(managerPort,persisted.Settings.ManagerPort);
        Assert.Contains(reopened.History(0,100,static _=>true).Items,item=>item.Action=="ServerSettingsChanged");
    }

    public sealed class TestView:SettingsView{
        [Parameter]public Action<TestView> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
    }
    private static string Root(string prefix)=>Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,prefix+"-"+Guid.NewGuid().ToString("N"));
    private static string Html(string value)=>System.Net.WebUtility.HtmlDecode(value);
    private static object? Get(SettingsView target,string name)=>typeof(SettingsView).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(target);
    private static Task Invoke(SettingsView target,string name,params object[] args)=>(Task)typeof(SettingsView).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(target,args)!;
}
