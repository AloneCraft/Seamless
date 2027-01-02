using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using SolutionEvents=Microsoft.VisualStudio.Shell.Events.SolutionEvents;
using Task=System.Threading.Tasks.Task;

namespace Seamless.VisualStudio;

/// <summary>
/// SeamlessDB の Visual Studio パッケージ (D12)。
/// 「表示」「表示 → その他のウィンドウ」「ツール」に SeamlessDB の画面を開く項目を、コードの右クリックメニューに選択範囲の実行を加える。
/// SeamlessDB のソリューションか、これから作れる空の場所を開いたときは、画面を自動で出す。
/// </summary>
[PackageRegistration(UseManagedResourcesOnly=true,AllowsBackgroundLoading=true)]
[ProvideMenuResource("Menus.ctmenu",1)]
[ProvideToolWindow(typeof(SeamlessDbToolWindow),Style=VsDockStyle.MDI)]
[ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string,PackageAutoLoadFlags.BackgroundLoad)]
[ProvideAutoLoad(VSConstants.UICONTEXT.FolderOpened_string,PackageAutoLoadFlags.BackgroundLoad)]
[Guid(PackageGuidString)]
public sealed class SeamlessDbPackage:AsyncPackage{
    public const string PackageGuidString="8A6E4D12-5B3C-4E91-9A2F-7C1D3E5F8B01";
    private static readonly Guid CommandSetGuid=new Guid("8A6E4D12-5B3C-4E91-9A2F-7C1D3E5F8B02");
    private const int OpenExplorerCommandId=0x0100;
    private const int OpenExplorerToolsCommandId=0x0101;
    private const int RunSelectionCommandId=0x0102;
    private const int OpenExplorerViewCommandId=0x0103;
    private string shownRoot;
    private string debuggedRoot;
    // 新規作成はプロジェクトを1つずつ加える。加え終わってから、内側のソリューションを開き直す。
    private DispatcherTimer added;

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
        // パッケージは画面と別のスレッドで作られるので、画面のスレッドへ移ってから用意する。
        this.added=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        this.added.Tick+=(_,__)=>this.OpenInnerSolution();
        SolutionEvents.OnAfterOpenProject+=(_,__)=>this.WaitForProjects();
        SolutionEvents.OnAfterOpenSolution+=(_,__)=>{this.WaitForProjects();this.ShowForSolution();};
        SolutionEvents.OnAfterOpenFolder+=(_,__)=>this.ShowForSolution();
        SolutionEvents.OnAfterCloseSolution+=(_,__)=>this.shownRoot=this.debuggedRoot=null;
        SolutionEvents.OnAfterCloseFolder+=(_,__)=>this.shownRoot=this.debuggedRoot=null;
        KnownUIContexts.DebuggingContext.UIContextChanged+=(_,args)=>{
            // 窓の配置が切り替わり終わってから出す。
            if(args.Activated){_=Dispatcher.CurrentDispatcher.BeginInvoke(new Action(this.ShowWhileDebugging),DispatcherPriority.ApplicationIdle);}
        };
    }
    // パッケージは、最初のソリューションを開いた後に読み込まれる。その分はここで出す。
    // 画面を作る処理は InitializeAsync の終わりを待つので、InitializeAsync の中で出すと待ち合って止まる。
    protected override async Task OnAfterPackageLoadedAsync(CancellationToken cancellationToken){
        await base.OnAfterPackageLoadedAsync(cancellationToken);
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        this.WaitForProjects();
        this.ShowForSolution();
    }
    private void WaitForProjects(){
        this.added.Stop();
        this.added.Start();
    }
    private void OpenInnerSolution(){
        ThreadHelper.ThrowIfNotOnUIThread();
        this.added.Stop();
        if(SeamlessDbToolWindow.CurrentInnerSolution() is not{} inner||GetGlobalService(typeof(SVsSolution)) is not IVsSolution solution){return;}
        // 作っている途中のソリューションは、まだファイルに書かれていない。
        if(GetGlobalService(typeof(EnvDTE.DTE)) is not EnvDTE.DTE dte||!dte.Solution.Saved||!System.IO.File.Exists(dte.Solution.FullName)){
            this.added.Start();
            return;
        }
        Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(solution.CloseSolutionElement((uint)__VSSLNSAVEOPTIONS.SLNSAVEOPT_SaveIfDirty,null,0));
        Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(solution.OpenSolutionFile(0,inner));
    }
    // 1回開くごとに1度だけ出す。利用者が閉じた画面を、開いている間に出し直さない。
    private void ShowForSolution(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var root=SeamlessDbToolWindow.CurrentPageRoot();
        if(root==null||root==this.shownRoot){return;}
        this.shownRoot=root;
        this.OpenToolWindow();
    }
    // Visual Studio は、デバッグ中だけ別の窓の配置を使う。そちらにはまだこの画面がないので、起動したとたんに見えなくなる。
    // 出した後は Visual Studio がその配置を覚える。デバッグ中に利用者が閉じた画面は、出し直さない。
    private void ShowWhileDebugging(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var root=SeamlessDbToolWindow.CurrentSolutionRoot();
        if(root==null||root==this.debuggedRoot){return;}
        this.debuggedRoot=root;
        this.OpenToolWindow();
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
