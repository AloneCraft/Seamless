using System.Reflection;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class WorkspaceStartup{
    [Fact]
    public async Task PhysicalTopologyHeaderTracksTheServerDebuggerWithoutReloading(){
        var operations=DispatchProxy.Create<IManagementOperations,DebuggerStatusOperations>();
        var server=(DebuggerStatusOperations)(object)operations;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestWorkspace? component=null;
            var output=await renderer.RenderComponentAsync<TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestWorkspace>)(value=>component=value)},
                {"利用者",new UserInfo("owner",[new("*",ManagementPermission.Manage)],false)}
            }));
            await component!.ReadCatalogAsync();
            typeof(管理ワークスペース).GetField("操作受付中か",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(component,true);
            component.Refresh();
            string Header()=>Regex.Match(WebUtility.HtmlDecode(output.ToHtmlString()),"<header class=\"上部バー\">.*?</header>",RegexOptions.Singleline).Value;
            Assert.Contains("physical-topology",output.ToHtmlString());
            Assert.Contains("class=\"文書領域 物理構成\"",WebUtility.HtmlDecode(output.ToHtmlString()));
            Assert.Contains("data-sidebar-toggle",Header());
            Assert.DoesNotContain("物理構成",Header());
            Assert.DoesNotContain("開発",Header());
            Assert.DoesNotContain("data-debugger-attached",Header());
            Assert.DoesNotContain("data-ui-health-monitor",Header());
            Assert.Matches("<details[^>]*class=\"資源通知 物理構成の資源通知\"[^>]*data-ui-health-monitor",WebUtility.HtmlDecode(output.ToHtmlString()));
            using var cancellation=new CancellationTokenSource();
            var monitoring=(Task)typeof(管理ワークスペース).GetMethod("デバッガーを監視Async",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(component,[cancellation.Token])!;
            try{
                Assert.Contains("data-debugger-attached",Header());
                await server.Detached.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.DoesNotContain("data-debugger-attached",Header());
            }finally{
                await cancellation.CancelAsync();
                await monitoring;
            }
        });
    }
    [Fact]
    public async Task ClosingAnImportedDraftShowsTheNamedIndeterminateClockUntilTheCatalogReturns(){
        var operations=DispatchProxy.Create<IManagementOperations,DelayedCatalog>();
        var catalog=(DelayedCatalog)(object)operations;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestWorkspace? component=null;
            var output=await renderer.RenderComponentAsync<TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestWorkspace>)(value=>component=value)},{"利用者",new UserInfo("owner",[],false)}
            }));
            var workspace=typeof(管理ワークスペース);
            workspace.GetField("操作受付中か",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(component,true);
            var report=new ExternalImportReport("AdventureWorks2016","draft-id",0,[],[],[],null,null){DraftRevision=1};
            var pending=(Task)workspace.GetMethod("外部取り込み閉じる時Async",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(component,[report])!;
            await catalog.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try{
                var html=WebUtility.HtmlDecode(output.ToHtmlString());
                var clock=Regex.Match(html,"<manager-stopwatch[^>]*data-clock-key=\"workspace\"[^>]*>.*?</manager-stopwatch>",RegexOptions.Singleline).Value;
                Assert.Contains("DB 一覧に取り込んだ下書きを反映中",clock);
                Assert.Contains("AdventureWorks2016",clock);
                Assert.Contains("処理量確定率",clock);
                Assert.Contains("処理進捗率",clock);
                Assert.Contains("未確定",clock);
                Assert.DoesNotContain("aria-valuenow",clock);
            }finally{
                catalog.Result.SetResult(new([],0,false,""));
                await pending;
            }
            Assert.DoesNotContain("data-clock-key=\"workspace\"",output.ToHtmlString());
        });
    }

    [Theory][InlineData("Pending")][InlineData("Ready")][InlineData("Failed")]
    public async Task StartupSuppressesOperationsUntilReadyAndKeepsRecoveryOutsideTheInertRegion(string mode){
        var operations=DispatchProxy.Create<IManagementOperations,EmptyOperations>();
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestWorkspace? component=null;
            var output=await renderer.RenderComponentAsync<TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",(Action<TestWorkspace>)(value=>component=value)},{"利用者",new UserInfo("owner",[],false)}}));
            Assert.NotNull(component);
            if(mode=="Ready"){typeof(管理ワークスペース).GetField("操作受付中か",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(component,true);component!.Refresh();}
            if(mode=="Failed"){await(Task)typeof(管理ワークスペース).GetMethod("OnAfterRenderAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(component,[true])!;}
            var html=WebUtility.HtmlDecode(output.ToHtmlString());var root=Regex.Match(html,"<div[^>]*class=\"管理ワークスペース\"[^>]*>").Value;
            Assert.NotEmpty(root);
            if(mode=="Ready"){Assert.Contains("data-interactive-ready=\"true\"",root);Assert.Contains("aria-busy=\"false\"",root);Assert.DoesNotContain(" inert",root);Assert.DoesNotContain("class=\"起動状態案内\"",html);}
            else{
                Assert.Contains("data-interactive-ready=\"false\"",root);Assert.Contains("aria-busy=\"true\"",root);Assert.Contains(" inert",root);
                Assert.Contains("href=\"./\" data-enhance-nav=\"false\"",html);
                Assert.True(html.IndexOf("class=\"起動状態案内\"",StringComparison.Ordinal)<html.IndexOf("class=\"管理ワークスペース\"",StringComparison.Ordinal));
                var role="status";if(mode=="Failed"){role="alert";}Assert.Contains("class=\"起動状態案内\" role=\""+role+"\"",html);
                var clock=Regex.Match(html,"<manager-stopwatch[^>]*data-clock-key=\"manager-startup\"[^>]*>.*?</manager-stopwatch>",RegexOptions.Singleline).Value;
                if(mode=="Pending"){
                    Assert.NotEmpty(clock);
                    Assert.DoesNotContain(" hidden",clock[..clock.IndexOf('>')]);
                    Assert.Contains("接続を準備しています",clock);
                    Assert.Contains("role=\"progressbar\"",clock);
                    Assert.DoesNotContain("aria-valuenow",clock);
                }else{
                    Assert.Empty(clock);
                    Assert.Contains("画面の初期化に失敗しました",html);
                }
            }
        });
    }
    public sealed class TestWorkspace:管理ワークスペース{
        [Parameter]public Action<TestWorkspace> Capture{get;set;}=default!;
        protected override void OnInitialized(){base.OnInitialized();this.Capture(this);}
        public Task ReadCatalogAsync()=>(Task)typeof(管理ワークスペース).GetMethod("初期カタログを読むAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(this,null)!;
        public void Refresh()=>this.StateHasChanged();
    }
    public class EmptyOperations:DispatchProxy{
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.Name switch{
            nameof(IManagementOperations.InfoAsync)=>Task.FromResult(new ServerInfo(Guid.NewGuid(),"fixture","fixture",[])),
            nameof(IManagementOperations.DatabasesAsync)=>Task.FromResult(new CatalogPage<CatalogDatabase>([],0,false,"")),
            _=>throw new InvalidOperationException(method.Name)
        };
    }
    [Fact]public async Task CatalogRecoveryClearsOnlyTheMonitorAlert(){
        var operations=DispatchProxy.Create<IManagementOperations,CatalogOperations>();
        var server=(CatalogOperations)(object)operations;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestWorkspace? component=null;
            var output=await renderer.RenderComponentAsync<TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestWorkspace>)(value=>component=value)},
                {"利用者",new UserInfo("owner",[new("*",ManagementPermission.Manage)],false)}
            }));
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var monitor=typeof(管理ワークスペース).GetMethod("公開カタログを照合Async",flags)!;
            var error=typeof(管理ワークスペース).GetField("エラーか",flags)!;
            var message=typeof(管理ワークスペース).GetField("案内",flags)!;
            server.Failure=new IOException("catalog-disconnected");
            Assert.True(await (Task<bool>)monitor.Invoke(component,null)!);
            component!.Refresh();
            Assert.Contains("catalog-disconnected",output.ToHtmlString());
            message.SetValue(component,"save-conflict");error.SetValue(component,true);
            server.Failure=null;
            Assert.True(await (Task<bool>)monitor.Invoke(component,null)!);
            component.Refresh();
            Assert.DoesNotContain("catalog-disconnected",output.ToHtmlString());
            Assert.Equal("save-conflict",message.GetValue(component));
            Assert.True((bool)error.GetValue(component)!);
            Assert.False(await (Task<bool>)monitor.Invoke(component,null)!);
        });
    }
    public class CatalogOperations:EmptyOperations{
        internal Exception? Failure;
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>
            method!.Name==nameof(IManagementOperations.DatabasesAsync)&&this.Failure is{} error
                ?Task.FromException<CatalogPage<CatalogDatabase>>(error):base.Invoke(method,args);
    }
    public class DebuggerStatusOperations:EmptyOperations{
        private int reads;
        internal TaskCompletionSource Detached{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name==nameof(IManagementOperations.InfoAsync)){
                return Task.FromResult(new ServerInfo(Guid.NewGuid(),"fixture","fixture",["ServerSettingsV1","DebuggerStatusV1"]){EnvironmentName="開発"});
            }
            if(method.Name==nameof(IManagementOperations.ReadPhysicalHostAsync)){
                return Task.FromException<PhysicalHostReading>(new ManagementException("Unsupported","物理構成の計測は試験対象外です。"));
            }
            if(method.Name!=nameof(IManagementOperations.IsDebuggerAttachedAsync)){return base.Invoke(method,args);}
            if(++this.reads==1){return Task.FromResult(true);}
            this.Detached.TrySetResult();
            return Task.FromResult(false);
        }
    }
    public class DelayedCatalog:EmptyOperations{
        internal TaskCompletionSource Requested{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<CatalogPage<CatalogDatabase>> Result{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name!=nameof(IManagementOperations.DatabasesAsync)){return base.Invoke(method,args);}
            this.Requested.TrySetResult();
            return this.Result.Task;
        }
    }
}
