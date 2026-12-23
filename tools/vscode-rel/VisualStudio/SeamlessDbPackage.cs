using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task=System.Threading.Tasks.Task;

namespace Seamless.VisualStudio;

/// <summary>
/// SeamlessDB の Visual Studio パッケージ (D12)。
/// 「表示」「表示 → その他のウィンドウ」「ツール」に SeamlessDB の画面を開く項目を、コードの右クリックメニューに選択範囲の実行を加える。
/// </summary>
[PackageRegistration(UseManagedResourcesOnly=true,AllowsBackgroundLoading=true)]
[ProvideMenuResource("Menus.ctmenu",1)]
[ProvideToolWindow(typeof(SeamlessDbToolWindow),Style=VsDockStyle.MDI)]
[Guid(PackageGuidString)]
public sealed class SeamlessDbPackage:AsyncPackage{
    public const string PackageGuidString="8A6E4D12-5B3C-4E91-9A2F-7C1D3E5F8B01";
    private static readonly Guid CommandSetGuid=new Guid("8A6E4D12-5B3C-4E91-9A2F-7C1D3E5F8B02");
    private const int OpenExplorerCommandId=0x0100;
    private const int OpenExplorerToolsCommandId=0x0101;
    private const int RunSelectionCommandId=0x0102;
    private const int OpenExplorerViewCommandId=0x0103;

    protected override async Task InitializeAsync(CancellationToken cancellationToken,IProgress<ServiceProgressData> progress){
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var commandService=await this.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
        if(commandService==null){return;}
        commandService.AddCommand(new MenuCommand((_,__)=>this.OpenToolWindow(),new CommandID(CommandSetGuid,OpenExplorerCommandId)));
        commandService.AddCommand(new MenuCommand((_,__)=>this.OpenToolWindow(),new CommandID(CommandSetGuid,OpenExplorerToolsCommandId)));
        commandService.AddCommand(new MenuCommand((_,__)=>this.OpenToolWindow(),new CommandID(CommandSetGuid,OpenExplorerViewCommandId)));
        var run=new OleMenuCommand((_,__)=>this.RunSelection(),new CommandID(CommandSetGuid,RunSelectionCommandId));
        run.BeforeQueryStatus+=(_,__)=>run.Visible=SeamlessDbToolWindow.CurrentSolutionRoot()!=null;
        commandService.AddCommand(run);
    }

    private SeamlessDbToolWindow OpenToolWindow(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var window=this.FindToolWindow(typeof(SeamlessDbToolWindow),0,create:true) as SeamlessDbToolWindow;
        if(window?.Frame==null){
            throw new NotSupportedException("SeamlessDB の画面を作成できません。");
        }
        var frame=(IVsWindowFrame)window.Frame;
        Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(frame.Show());
        return window;
    }
    private void RunSelection(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var document=(GetGlobalService(typeof(EnvDTE.DTE)) as EnvDTE.DTE)?.ActiveDocument;
        if(document?.Selection is not EnvDTE.TextSelection selection){return;}
        var code=selection.Text;
        if(string.IsNullOrWhiteSpace(code)&&document.Object("TextDocument") is EnvDTE.TextDocument text){
            code=text.StartPoint.CreateEditPoint().GetText(text.EndPoint);
        }
        if(!string.IsNullOrWhiteSpace(code)){
            // エディターからの実行は、必ず開発用を対象にする。
            var relational=string.Equals(System.IO.Path.GetExtension(document.FullName),".rel",StringComparison.OrdinalIgnoreCase);
            this.OpenToolWindow().Open("クエリ",new{code,relational,run=true},"development");
        }
    }
}
