using System;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Seamless.VisualStudio;

/// <summary>共通の画面(ui/)を WebView2 に載せる準備。拡張機能のフォルダー以外は開かせない。</summary>
internal static class SeamlessDbPage{
    // 実在しない名前にして、拡張機能のフォルダーだけを指す。
    private const string HostName="seamlessdb.example";
    internal const string Home="https://"+HostName+"/";
    internal static async Task PrepareAsync(WebView2 control,string dataFolder,string uiFolder,string colors){
        var environment=await CoreWebView2Environment.CreateAsync(null,dataFolder);
        await control.EnsureCoreWebView2Async(environment);
        var core=control.CoreWebView2;
        core.Settings.AreDevToolsEnabled=false;
        core.Settings.AreHostObjectsAllowed=false;
        core.Settings.IsStatusBarEnabled=false;
        core.Settings.AreBrowserAcceleratorKeysEnabled=false;
        core.Settings.IsGeneralAutofillEnabled=false;
        core.Settings.IsPasswordAutosaveEnabled=false;
        core.SetVirtualHostNameToFolderMapping(HostName,uiFolder,CoreWebView2HostResourceAccessKind.DenyCors);
        core.NavigationStarting+=(_,args)=>args.Cancel=!args.Uri.StartsWith(Home,StringComparison.Ordinal);
        core.NewWindowRequested+=(_,args)=>args.Handled=true;
        core.PermissionRequested+=(_,args)=>args.State=CoreWebView2PermissionState.Deny;
        await core.AddScriptToExecuteOnDocumentCreatedAsync("addEventListener('DOMContentLoaded',()=>{for(const [n,v] of Object.entries("+colors+"))document.documentElement.style.setProperty('--vscode-'+n,v)})");
    }
    /// <summary>画面の読み込みを始め、画面からの1件ごとに receive を呼ぶ。</summary>
    internal static void Start(CoreWebView2 core,Action<string> receive){
        core.WebMessageReceived+=(_,args)=>{
            if(args.Source.StartsWith(Home,StringComparison.Ordinal)){receive(args.WebMessageAsJson);}
        };
        core.Navigate(Home+"index.html");
    }
}
