using System;
using System.ComponentModel.Design;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task=System.Threading.Tasks.Task;

namespace Seamless.VisualStudio;

/// <summary>
/// SeamlessDB の Visual Studio パッケージ (D12)。
/// 「表示 → その他のウィンドウ → SeamlessDB エクスプローラー」および「ツール」メニューを登録し、
/// 現在のソリューションと VS 既存データ接続サービスを Tool Window へ渡す。
/// </summary>
[PackageRegistration(UseManagedResourcesOnly=true,AllowsBackgroundLoading=true)]
[ProvideMenuResource("Menus.ctmenu",1)]
[ProvideToolWindow(typeof(SeamlessDbToolWindow))]
[Guid(PackageGuidString)]
public sealed class SeamlessDbPackage:AsyncPackage{
    public const string PackageGuidString="8A6E4D12-5B3C-4E91-9A2F-7C1D3E5F8B01";
    private static readonly Guid CommandSetGuid=new Guid("8A6E4D12-5B3C-4E91-9A2F-7C1D3E5F8B02");
    private const int OpenExplorerCommandId=0x0100;
    private const int OpenExplorerToolsCommandId=0x0101;

    protected override async Task InitializeAsync(CancellationToken cancellationToken,IProgress<ServiceProgressData> progress){
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var commandService=await this.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
        if(commandService==null){return;}
        commandService.AddCommand(new MenuCommand((_,__)=>this.OpenToolWindow(),new CommandID(CommandSetGuid,OpenExplorerCommandId)));
        commandService.AddCommand(new MenuCommand((_,__)=>this.OpenToolWindow(),new CommandID(CommandSetGuid,OpenExplorerToolsCommandId)));
    }

    private void OpenToolWindow(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var window=this.FindToolWindow(typeof(SeamlessDbToolWindow),0,create:true) as SeamlessDbToolWindow;
        if(window?.Frame==null){
            throw new NotSupportedException("SeamlessDB エクスプローラー Tool Window を作成できません。");
        }
        var folder=Path.GetDirectoryName(typeof(SeamlessDbPackage).Assembly.Location);
        var serverPathFile=Path.Combine(folder,"server-path.txt");
        var serverDll=File.Exists(serverPathFile)?File.ReadAllText(serverPathFile).Trim():null;
        var dte=this.GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
        var solutionFullName=dte?.Solution?.FullName;
        var solutionRoot=!string.IsNullOrEmpty(solutionFullName)?Path.GetDirectoryName(solutionFullName):null;
        window.Configure(this,serverDll,solutionRoot);
        var frame=(IVsWindowFrame)window.Frame;
        Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(frame.Show());
    }
}
