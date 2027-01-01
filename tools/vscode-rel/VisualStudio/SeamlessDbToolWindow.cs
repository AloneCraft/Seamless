using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Data.Services;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
using SolutionEvents=Microsoft.VisualStudio.Shell.Events.SolutionEvents;
using Task=System.Threading.Tasks.Task;

namespace Seamless.VisualStudio;

/// <summary>
/// SeamlessDB の画面を載せる Tool Window。画面は VS Code と共通の HTML(ui/)で、WebView2 に拡張機能のフォルダーから直接読ませる。
/// 待ち受けるポートは作らない。
/// </summary>
[Guid("8A6E4D12-5B3C-4E91-9A2F-7C1D3E5F8B03")]
public sealed class SeamlessDbToolWindow:ToolWindowPane,ISeamlessDbHost{
    private readonly TextBlock message=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,8)};
    private readonly Grid area=new Grid();
    // ソリューションが開かれていないときの案内とボタン。
    private readonly StackPanel start=new StackPanel{Margin=new Thickness(16)};
    private readonly List<IVsDataExplorerConnection> connections=new List<IVsDataExplorerConnection>();
    private WebView2 view;
    private SeamlessDbAppBridge bridge;
    private FileSystemWatcher running;
    private readonly System.Windows.Threading.DispatcherTimer changed=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(300)};
    // 保存された C# と .rel。続けて保存したときは、最後の1回だけ調べる。
    private readonly List<FileSystemWatcher> sources=new List<FileSystemWatcher>();
    private readonly System.Windows.Threading.DispatcherTimer saved=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(500)};
    private string root;
    private string schemaPrefix;
    private EnvDTE.TextEditorEvents textEvents;
    private EnvDTE.DocumentEvents documentEvents;
    private readonly System.Windows.Threading.DispatcherTimer typing=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(350)};
    private Tuple<string,object,string> requested;
    // 作るために閉じて開き直す間は、ソリューションの出入りに反応しない。
    private bool creating;

    public SeamlessDbToolWindow():base(null){
        this.Caption="SeamlessDB";
        this.area.SetResourceReference(Panel.BackgroundProperty,EnvironmentColors.ToolWindowBackgroundBrushKey);
        this.message.SetResourceReference(TextBlock.ForegroundProperty,EnvironmentColors.ToolWindowTextBrushKey);
        this.start.Children.Add(this.message);
        this.area.Children.Add(this.start);
        this.Content=this.area;
    }
    protected override void Initialize(){
        ThreadHelper.ThrowIfNotOnUIThread();
        base.Initialize();
        SolutionEvents.OnAfterOpenSolution+=this.OnSolutionChanged;
        SolutionEvents.OnAfterCloseSolution+=this.OnSolutionChanged;
        SolutionEvents.OnAfterOpenFolder+=this.OnSolutionChanged;
        SolutionEvents.OnAfterCloseFolder+=this.OnSolutionChanged;
        VSColorTheme.ThemeChanged+=this.OnThemeChanged;
        this.changed.Tick+=this.OnRunningChanged;
        this.saved.Tick+=this.OnSourceSaved;
        this.typing.Tick+=(_,__)=>{this.typing.Stop();this.bridge?.SchemaChanged();};
        KnownUIContexts.DebuggingContext.UIContextChanged+=this.OnDebuggingChanged;
        this.Reload();
    }
    protected override void Dispose(bool disposing){
        if(disposing){
            SolutionEvents.OnAfterOpenSolution-=this.OnSolutionChanged;
            SolutionEvents.OnAfterCloseSolution-=this.OnSolutionChanged;
            SolutionEvents.OnAfterOpenFolder-=this.OnSolutionChanged;
            SolutionEvents.OnAfterCloseFolder-=this.OnSolutionChanged;
            VSColorTheme.ThemeChanged-=this.OnThemeChanged;
            KnownUIContexts.DebuggingContext.UIContextChanged-=this.OnDebuggingChanged;
            this.CloseView();
        }
        base.Dispose(disposing);
    }
    private void OnSolutionChanged(object sender,EventArgs args)=>this.Reload();
    // Server は、使える間だけ接続用のファイルを置く。その出入りで、起動と停止を画面へ映す。
    private void WatchServers(string folder){
        this.running=new FileSystemWatcher(folder,"manager-connection.json"){IncludeSubdirectories=true};
        FileSystemEventHandler restart=(_,__)=>this.changed.Dispatcher.BeginInvoke(new Action(()=>{
            this.changed.Stop();
            this.changed.Start();
        }));
        this.running.Created+=restart;
        this.running.Changed+=restart;
        this.running.Deleted+=restart;
        // Server は、別の名前で書き終えてから、この名前へ変える。
        this.running.Renamed+=(_,args)=>restart(_,args);
        this.running.EnableRaisingEvents=true;
        if(SeamlessDbAppBridge.SchemaFolder(folder) is not{} schema){return;}
        this.schemaPrefix=schema+Path.DirectorySeparatorChar;
        var events=Automation().Events;
        this.textEvents=events.get_TextEditorEvents(null);
        this.documentEvents=events.DocumentEvents;
        this.textEvents.LineChanged+=this.OnLineChanged;
        this.documentEvents.DocumentClosing+=this.ScheduleSchemaRefresh;
        // 保存した C# と DB の違いを、一覧の印へ映す。ビルドが作るファイルでは調べない。
        FileSystemEventHandler edited=(_,args)=>{
            var first=args.Name?.Split(Path.DirectorySeparatorChar)[0];
            if(first=="obj"||first=="bin"){return;}
            this.saved.Dispatcher.BeginInvoke(new Action(()=>{
                this.saved.Stop();
                this.saved.Start();
            }));
        };
        foreach(var filter in new[]{"*.cs","*.rel"}){
            var watcher=new FileSystemWatcher(schema,filter){IncludeSubdirectories=true};
            watcher.Created+=edited;
            watcher.Changed+=edited;
            watcher.Deleted+=edited;
            watcher.Renamed+=(_,args)=>edited(_,args);
            watcher.EnableRaisingEvents=true;
            this.sources.Add(watcher);
        }
    }
    // デバッグを止めた Server は強制終了になり、接続用のファイルが残る。終了そのものでも読み直す。
    private void OnDebuggingChanged(object sender,UIContextChangedEventArgs args){
        if(args.Activated){return;}
        this.changed.Stop();
        this.changed.Start();
    }
    private void OnRunningChanged(object sender,EventArgs args){
        this.changed.Stop();
        this.bridge?.Refresh();
    }
    private void OnSourceSaved(object sender,EventArgs args){
        this.saved.Stop();
        this.bridge?.SourceChanged();
        this.bridge?.SchemaChanged();
    }
    private void OnThemeChanged(ThemeChangedEventArgs args){
        if(this.view?.CoreWebView2 is{} core){
            this.ApplyScheme(core);
            core.PostWebMessageAsJson(new JObject{["type"]="theme",["colors"]=Colors()}.ToString());
        }
    }

    internal static string CurrentSolutionRoot(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var folder=OpenedFolder();
        return folder!=null&&SeamlessDbAppBridge.IsSolutionFolder(folder)?folder:null;
    }
    /// <summary>画面を出す場所。SeamlessDB のソリューションか、これから作れる空の場所。</summary>
    internal static string CurrentPageRoot(){
        ThreadHelper.ThrowIfNotOnUIThread();
        var folder=OpenedFolder();
        return folder!=null&&(SeamlessDbAppBridge.IsSolutionFolder(folder)||SeamlessDbAppBridge.IsEmptyPlace(folder))?folder:null;
    }
    /// <summary>「新しいプロジェクト」が作った外側のソリューションを開いているときの、内側の SeamlessDB のソリューション。</summary>
    internal static string CurrentInnerSolution(){
        ThreadHelper.ThrowIfNotOnUIThread();
        if(ServiceProvider.GlobalProvider.GetService(typeof(SVsSolution)) is not IVsSolution solution||
            ErrorHandler.Failed(solution.GetProjectFilesInSolution(0,0,null,out var count))||count!=4){return null;}
        var projects=new string[count];
        ErrorHandler.ThrowOnFailure(solution.GetProjectFilesInSolution(0,count,projects,out _));
        return SeamlessDbAppBridge.InnerSolution(OpenedFolder(),projects);
    }
    /// <summary>開いているソリューションまたはフォルダー。</summary>
    private static string OpenedFolder(){
        ThreadHelper.ThrowIfNotOnUIThread();
        // フォルダーを開いたときも、そのフォルダーが返る。
        if(ServiceProvider.GlobalProvider.GetService(typeof(SVsSolution)) is not IVsSolution solution||
            ErrorHandler.Failed(solution.GetSolutionInfo(out var folder,out _,out _))||string.IsNullOrEmpty(folder)){return null;}
        return folder.TrimEnd(Path.DirectorySeparatorChar);
    }
    // 開いていないときは、作る・開くのボタンを出す。親のフォルダーを開いたときは、下のソリューションも並べる。
    private void ShowStart(){
        ThreadHelper.ThrowIfNotOnUIThread();
        this.Show("SeamlessDB のソリューションを開くと、ここで DB を操作できます。空のフォルダーか空のソリューションを開くと、そこに作れます。");
        var folder=OpenedFolder();
        if(folder!=null&&Directory.Exists(folder)){
            foreach(var child in Directory.GetDirectories(folder).Where(SeamlessDbAppBridge.IsSolutionFolder)){
                var solution=Directory.GetFiles(child,"*.slnx").First();
                this.AddStartButton(Path.GetFileName(child)+" を開く",dte=>dte.Solution.Open(solution));
            }
        }
        this.AddStartButton("新しく作る",dte=>dte.ExecuteCommand("File.NewProject"));
        this.AddStartButton("ソリューションを開く",dte=>dte.ExecuteCommand("File.OpenProject"));
        this.start.Children.Add(new TextBlock{Text="新しく作るときは、テンプレートの一覧で「SeamlessDB」を検索してください。",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0),Foreground=this.message.Foreground});
    }
    private void AddStartButton(string text,Action<EnvDTE.DTE> run){
        var button=new Button{Content=text,Margin=new Thickness(0,0,0,4),Padding=new Thickness(12,4,12,4),HorizontalAlignment=HorizontalAlignment.Left};
        button.SetResourceReference(FrameworkElement.StyleProperty,VsResourceKeys.ButtonStyleKey);
        button.Click+=(_,__)=>{
            ThreadHelper.ThrowIfNotOnUIThread();
            if(ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) is not EnvDTE.DTE dte){return;}
            try{run(dte);}
            // 開く画面を閉じただけのときも、ここへ来る。
            catch(COMException){}
        };
        this.start.Children.Add(button);
    }
    /// <summary>画面の中の1つを開く。まだ読み込み中なら、準備ができてから開く。</summary>
    internal void Open(string name,object args,string target){
        ThreadHelper.ThrowIfNotOnUIThread();
        this.requested=Tuple.Create(name,args,target);
        this.Reload();
        this.OpenRequested();
    }
    private void OpenRequested(){
        if(this.bridge!=null&&this.requested is{} next){
            this.requested=null;
            this.bridge.Open(next.Item1,next.Item2,next.Item3);
        }
    }
    private void Reload(){
        ThreadHelper.ThrowIfNotOnUIThread();
        if(this.creating){return;}
        var current=CurrentPageRoot();
        if(current!=null&&current==this.root){return;}
        this.CloseView();
        this.root=current;
        if(current==null){
            this.ShowStart();
            return;
        }
        this.Show("画面を準備しています。");
        ThreadHelper.JoinableTaskFactory.RunAsync(()=>this.StartAsync(current)).FileAndForget("seamlessdb/start");
    }
    private async Task StartAsync(string solutionRoot){
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        WebView2 control=null;
        try{
            var server=ServerPath();
            var ui=Path.Combine(ExtensionFolder,"ui");
            if(!File.Exists(server)||!Directory.Exists(ui)){throw new FileNotFoundException("拡張機能のファイルが足りません。拡張機能を入れ直してください。");}
            control=new WebView2();
            this.view=control;
            this.area.Children.Insert(0,control);
            var data=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SeamlessDB","VisualStudio","WebView2");
            await SeamlessDbPage.PrepareAsync(control,data,ui,Colors().ToString());
            // 準備を待つ間に、別のソリューションへ変わることがある。
            if(this.view!=control){return;}
            var core=control.CoreWebView2;
            core.ProcessFailed+=(_,args)=>{
                if(args.ProcessFailedKind==CoreWebView2ProcessFailedKind.BrowserProcessExited&&this.view==control){
                    this.CloseView();
                    this.root=null;
                    this.Show("画面を表示する処理が止まりました。「表示」メニューから SeamlessDB を開き直してください。");
                }
            };
            this.ApplyScheme(core);
            var current=new SeamlessDbAppBridge(server,solutionRoot,json=>{if(this.view==control){core.PostWebMessageAsJson(json);}},this);
            this.bridge=current;
            SeamlessDbPage.Start(core,json=>ThreadHelper.JoinableTaskFactory.RunAsync(()=>current.ReceiveAsync(json)).FileAndForget("seamlessdb/message"));
            this.WatchServers(solutionRoot);
            this.start.Visibility=Visibility.Collapsed;
            this.OpenRequested();
        }catch(Exception error){
            // 別のソリューションへ変わると、準備中の画面は閉じられて失敗になる。後から始めた画面には触らない。
            if(this.view!=control){return;}
            this.CloseView();
            this.root=null;
            var reason=error is WebView2RuntimeNotFoundException?"Microsoft Edge WebView2 ランタイムが必要です。":error.Message;
            this.Show("画面を開けませんでした。\n"+reason);
        }
    }
    private void Show(string text){
        while(this.start.Children.Count>1){this.start.Children.RemoveAt(1);}
        this.message.Text=text;
        this.start.Visibility=Visibility.Visible;
    }
    private void CloseView(){
        this.running?.Dispose();
        this.running=null;
        this.sources.ForEach(watcher=>watcher.Dispose());
        this.sources.Clear();
        if(this.textEvents!=null){this.textEvents.LineChanged-=this.OnLineChanged;this.textEvents=null;}
        if(this.documentEvents!=null){this.documentEvents.DocumentClosing-=this.ScheduleSchemaRefresh;this.documentEvents=null;}
        this.schemaPrefix=null;
        this.typing.Stop();
        this.saved.Stop();
        this.changed.Stop();
        this.bridge?.Dispose();
        this.bridge=null;
        if(this.view!=null){
            this.area.Children.Remove(this.view);
            this.view.Dispose();
            this.view=null;
        }
    }

    // 画面は VS Code の色の名前を使う。Visual Studio のテーマの色を、同じ名前で渡す。
    private static JObject Colors(){
        var colors=new JObject();
        void Add(string name,ThemeResourceKey key){
            var color=VSColorTheme.GetThemedColor(key);
            colors[name]="#"+color.R.ToString("x2")+color.G.ToString("x2")+color.B.ToString("x2");
        }
        Add("foreground",EnvironmentColors.ToolWindowTextColorKey);
        Add("editor-background",EnvironmentColors.ToolWindowBackgroundColorKey);
        Add("sideBar-background",EnvironmentColors.ToolWindowBackgroundColorKey);
        Add("panel-border",EnvironmentColors.ToolWindowBorderColorKey);
        Add("descriptionForeground",EnvironmentColors.SystemGrayTextColorKey);
        Add("list-activeSelectionBackground",TreeViewColors.SelectedItemActiveColorKey);
        Add("list-activeSelectionForeground",TreeViewColors.SelectedItemActiveTextColorKey);
        Add("list-hoverBackground",EnvironmentColors.CommandBarMouseOverBackgroundBeginColorKey);
        Add("button-background",EnvironmentColors.SystemHighlightColorKey);
        Add("button-foreground",EnvironmentColors.SystemHighlightTextColorKey);
        Add("button-secondaryBackground",EnvironmentColors.CommandBarMouseOverBackgroundBeginColorKey);
        Add("button-secondaryForeground",EnvironmentColors.ToolWindowTextColorKey);
        Add("input-background",EnvironmentColors.ComboBoxBackgroundColorKey);
        Add("input-foreground",EnvironmentColors.ComboBoxTextColorKey);
        Add("input-border",EnvironmentColors.ComboBoxBorderColorKey);
        Add("focusBorder",EnvironmentColors.SystemHighlightColorKey);
        return colors;
    }
    private void ApplyScheme(CoreWebView2 core)=>
        core.Profile.PreferredColorScheme=VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey).GetBrightness()<0.5f?CoreWebView2PreferredColorScheme.Dark:CoreWebView2PreferredColorScheme.Light;

    string[] ISeamlessDbHost.ConnectionNames(){
        ThreadHelper.ThrowIfNotOnUIThread();
        this.connections.Clear();
        if(ServiceProvider.GlobalProvider.GetService(typeof(IVsDataExplorerConnectionManager)) is IVsDataExplorerConnectionManager manager){
            // SQL Server 用の .NET データ プロバイダーで登録した接続だけを出す。接続文字列は画面へ渡さない。
            this.connections.AddRange(manager.Connections.Values.Where(item=>SqlServerProviders.Contains(item.Provider)));
        }
        return this.connections.Select(item=>string.IsNullOrWhiteSpace(item.DisplayName)?"(名前のない接続)":item.DisplayName).ToArray();
    }
    private static readonly Guid[] SqlServerProviders={new Guid("91510608-8809-4020-8897-FBA057E22D54"),new Guid("067EA0D9-BA62-43f7-9106-34930C60C528")};
    string ISeamlessDbHost.ConnectionString(int index){
        if(index<0||index>=this.connections.Count){throw new InvalidOperationException("接続の一覧が変わりました。画面を開き直してください。");}
        // SafeConnectionString にはパスワードがない。利用者が選んだ接続の保存済みの値を、この PC の橋渡しだけへ渡す。
        return DataProtection.DecryptString(this.connections[index].EncryptedConnectionString);
    }
    void ISeamlessDbHost.Copy(string text)=>Clipboard.SetDataObject(text,true);
    int? ISeamlessDbHost.ShowError(string text,string[] actions){
        ThreadHelper.ThrowIfNotOnUIThread();
        var dialog=new SeamlessDbErrorWindow(text,actions);
        dialog.ShowModal();
        // 閉じた後に、直す欄へそのまま入力できるようにする。
        this.view?.Focus();
        return dialog.Chosen;
    }
    string ISeamlessDbHost.SelectFolder(string title){
        using var dialog=new System.Windows.Forms.FolderBrowserDialog{Description=title,ShowNewFolderButton=true,SelectedPath=this.root};
        return dialog.ShowDialog()==System.Windows.Forms.DialogResult.OK?dialog.SelectedPath:null;
    }
    string ISeamlessDbHost.SelectFile(string title){
        var dialog=new Microsoft.Win32.OpenFileDialog{Title=title,CheckFileExists=true};
        return dialog.ShowDialog()==true?dialog.FileName:null;
    }
    string ISeamlessDbHost.SaveFile(string name,string filter,string extension){
        var dialog=new Microsoft.Win32.SaveFileDialog{FileName=name,DefaultExt=extension,Filter=filter+"|*."+extension,InitialDirectory=Path.GetDirectoryName(this.root)};
        return dialog.ShowDialog()==true?dialog.FileName:null;
    }
    void ISeamlessDbHost.ShowInFolder(string path){
        if(!File.Exists(path)&&!Directory.Exists(path)){throw new FileNotFoundException("見つかりません: "+path);}
        Process.Start(new ProcessStartInfo("explorer.exe","/select,\""+path+"\""){UseShellExecute=true})?.Dispose();
    }
    void ISeamlessDbHost.StartDevelopment(){
        ThreadHelper.ThrowIfNotOnUIThread();
        // 開発用は Server。利用者が選んだ起動の対象 (Client など) には左右されず、その選択も変えない。
        if(this.root!=null&&SeamlessDbAppBridge.FindSolution(this.root) is{} found&&
            ServiceProvider.GlobalProvider.GetService(typeof(SVsSolution)) is IVsSolution solution&&
            ServiceProvider.GlobalProvider.GetService(typeof(SVsSolutionBuildManager)) is IVsSolutionBuildManager builds&&
            ErrorHandler.Succeeded(solution.GetProjectOfUniqueName(Path.Combine(this.root,found.Item1+".Server",found.Item1+".Server.csproj"),out var server))&&server!=null){
            ErrorHandler.ThrowOnFailure(builds.StartSimpleUpdateProjectConfiguration(server,null,null,
                (uint)(VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_BUILD|VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_LAUNCHDEBUG),0,0));
            return;
        }
        // フォルダーとして開いたときは、プロジェクトが読み込まれていない。
        (ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE)?.ExecuteCommand("Debug.Start");
    }
    void ISeamlessDbHost.NewSolution(){
        ThreadHelper.ThrowIfNotOnUIThread();
        (ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE)?.ExecuteCommand("File.NewProject");
    }
    private static string ExtensionFolder=>Path.GetDirectoryName(typeof(SeamlessDbToolWindow).Assembly.Location);
    private static string ServerPath(){
        var file=Path.Combine(ExtensionFolder,"server-path.txt");
        return File.Exists(file)?File.ReadAllText(file).Trim():"";
    }
    void ISeamlessDbHost.CreateHere(string name,string sample,bool rename,JObject then){
        var folder=this.root;
        ThreadHelper.JoinableTaskFactory.RunAsync(()=>this.CreateHereAsync(folder,name,sample,rename,then)).FileAndForget("seamlessdb/create");
    }
    // 開いたままでは名前もソリューションの中身も変えられないので、閉じてから作り、開き直す。
    private async Task CreateHereAsync(string folder,string name,string sample,bool rename,JObject then){
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        // 画面への返事を送り終えてから、画面を片付ける。
        await Task.Yield();
        if(ServiceProvider.GlobalProvider.GetService(typeof(SVsSolution)) is not IVsSolution solution){return;}
        var target=folder;
        this.creating=true;
        try{
            this.CloseView();
            this.root=null;
            this.Show("「"+name+"」を作っています。");
            ErrorHandler.ThrowOnFailure(solution.CloseSolutionElement((uint)__VSSLNSAVEOPTIONS.SLNSAVEOPT_SaveIfDirty,null,0));
            if(rename){
                var to=Path.Combine(Path.GetDirectoryName(folder),name);
                // Visual Studio が今のフォルダーを掴んだままだと、名前を変えられない。
                Directory.SetCurrentDirectory(Path.GetDirectoryName(folder));
                for(var count=0;;count++){
                    try{target=SeamlessDbAppBridge.RenameSolution(folder,to);break;}
                    catch(Exception error)when(error is IOException or UnauthorizedAccessException){
                        // 閉じた直後は、掴んでいたものが少し遅れて離れる。
                        if(count<20&&!Directory.Exists(to)){await Task.Delay(250);await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();continue;}
                        if(!Ask("名前を変えられませんでした。今の名前のまま作りますか？\n"+error.Message)){return;}
                        break;
                    }
                }
            }
            using(var client=new SeamlessDbBridgeClient(ServerPath(),target)){
                await client.RequestAsync("createSolution",new{name,sample});
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            this.requested=Tuple.Create(then.Value<string>("view")??"ホーム",(object)(then["args"] as JObject??new JObject()),(string)null);
        }catch(Exception error){
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            VsShellUtilities.ShowMessageBox(ServiceProvider.GlobalProvider,"作れませんでした。\n"+error.Message,"SeamlessDB",
                OLEMSGICON.OLEMSGICON_CRITICAL,OLEMSGBUTTON.OLEMSGBUTTON_OK,OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        }finally{
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var file=Directory.Exists(target)?Directory.GetFiles(target,"*.slnx").FirstOrDefault():null;
            this.creating=false;
            if(file!=null){ErrorHandler.ThrowOnFailure(solution.OpenSolutionFile(0,file));}
            else if(solution is IVsSolution7 folders){folders.OpenFolder(target);}
            this.Reload();
            this.OpenRequested();
        }
    }
    private static bool Ask(string text){
        ThreadHelper.ThrowIfNotOnUIThread();
        const int yes=6;
        return VsShellUtilities.ShowMessageBox(ServiceProvider.GlobalProvider,text,"SeamlessDB",
            OLEMSGICON.OLEMSGICON_QUERY,OLEMSGBUTTON.OLEMSGBUTTON_YESNO,OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND)==yes;
    }
    private static string SettingsPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SeamlessDB","VisualStudio","screen-settings.json");
    JObject ISeamlessDbHost.Recall()=>File.Exists(SettingsPath)?JObject.Parse(File.ReadAllText(SettingsPath)):new JObject();
    void ISeamlessDbHost.Remember(string name,JToken value){
        var settings=((ISeamlessDbHost)this).Recall();
        settings[name]=value;
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
        File.WriteAllText(SettingsPath,settings.ToString());
    }
    void ISeamlessDbHost.ShowUnsaved(int count)=>this.Caption=(count>0?"● ":"")+"SeamlessDB";
    private static EnvDTE.DTE Automation(){
        ThreadHelper.ThrowIfNotOnUIThread();
        return (EnvDTE.DTE)ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE));
    }
    private void OnLineChanged(EnvDTE.TextPoint start,EnvDTE.TextPoint end,int hint)=>this.ScheduleSchemaRefresh(start?.Parent?.Parent);
    private void ScheduleSchemaRefresh(EnvDTE.Document document){
        ThreadHelper.ThrowIfNotOnUIThread();
        if(document==null||this.schemaPrefix==null||!document.FullName.StartsWith(this.schemaPrefix,StringComparison.OrdinalIgnoreCase)||!(document.Name.EndsWith(".cs",StringComparison.OrdinalIgnoreCase)||document.Name.EndsWith(".rel",StringComparison.OrdinalIgnoreCase))){return;}
        this.typing.Stop();
        this.typing.Start();
    }
    JObject ISeamlessDbHost.SchemaDocuments(string folder){
        ThreadHelper.ThrowIfNotOnUIThread();
        var documents=new JObject();
        foreach(EnvDTE.Document doc in Automation().Documents){
            if(doc.Saved||SeamlessDbAppBridge.SchemaPath(folder,doc.FullName) is not{} relative){continue;}
            if(doc.Object("TextDocument") is not EnvDTE.TextDocument text){throw new InvalidOperationException(relative+" の編集内容を読み取れません。");}
            documents[relative]=text.StartPoint.CreateEditPoint().GetText(text.EndPoint);
        }
        return documents;
    }
    private static string Contents(IVsTextLines lines){
        ErrorHandler.ThrowOnFailure(lines.GetLastLineIndex(out var line,out var column));
        ErrorHandler.ThrowOnFailure(lines.GetLineText(0,0,line,column,out var text));
        return text;
    }
    void ISeamlessDbHost.ApplySchemaChanges(IReadOnlyList<(string Path,string Before,string After)> changes){
        ThreadHelper.ThrowIfNotOnUIThread();
        var buffers=new List<IVsTextLines>();
        foreach(var change in changes){
            VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider,change.Path,VSConstants.LOGVIEWID_Code,out _,out _,out IVsWindowFrame frame);
            ErrorHandler.ThrowOnFailure(frame.ShowNoActivate());
            var view=VsShellUtilities.GetTextView(frame)??throw new InvalidOperationException(change.Path+" の編集画面を開けません。");
            ErrorHandler.ThrowOnFailure(view.GetBuffer(out var buffer));
            buffers.Add(buffer);
        }
        for(var i=0;i<changes.Count;i++){
            if(Contents(buffers[i])!=changes[i].Before){throw new InvalidOperationException(changes[i].Path+" が変更されました。読み直してください。");}
        }
        var undo=(IVsLinkedUndoTransactionManager)ServiceProvider.GlobalProvider.GetService(typeof(SVsLinkedUndoTransactionManager));
        ErrorHandler.ThrowOnFailure(undo.OpenLinkedUndo((uint)LinkedTransactionFlags2.mdtGlobal,"スキーマの変更"));
        try{
            for(var i=0;i<changes.Count;i++){
                var (path,before,after)=changes[i];
                var lines=buffers[i];
                if(Contents(lines)!=before){throw new InvalidOperationException(path+" が変更されました。");}
                var (start,end,replacement)=SeamlessDbAppBridge.Difference(before,after);
                ErrorHandler.ThrowOnFailure(lines.GetLineIndexOfPosition(start,out var firstLine,out var firstColumn));
                ErrorHandler.ThrowOnFailure(lines.GetLineIndexOfPosition(end,out var lastLine,out var lastColumn));
                var memory=Marshal.StringToCoTaskMemUni(replacement);
                try{
                    ErrorHandler.ThrowOnFailure(lines.ReplaceLines(firstLine,firstColumn,lastLine,lastColumn,memory,replacement.Length,new TextSpan[1]));
                }finally{Marshal.FreeCoTaskMem(memory);}
                if(Contents(lines)!=after){throw new InvalidOperationException(path+" を指定どおりに変更できません。");}
            }
            ErrorHandler.ThrowOnFailure(undo.CloseLinkedUndo());
        }catch{
            ErrorHandler.ThrowOnFailure(undo.AbortLinkedUndo());
            throw;
        }
    }
    void ISeamlessDbHost.OpenDocument(string path,int start,int length,string find,int line,int column){
        ThreadHelper.ThrowIfNotOnUIThread();
        VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider,path,VSConstants.LOGVIEWID_Code,out _,out _,out IVsWindowFrame frame);
        ErrorHandler.ThrowOnFailure(frame.Show());
        if(VsShellUtilities.GetTextView(frame) is not{} text){return;}
        if(line>0){
            text.SetCaretPos(line-1,column-1);
            text.EnsureSpanVisible(new TextSpan{iStartLine=line-1,iStartIndex=column-1,iEndLine=line-1,iEndIndex=column-1});
            return;
        }
        if(find!=null&&ErrorHandler.Succeeded(text.GetBuffer(out var buffer))&&ErrorHandler.Succeeded(buffer.GetLastLineIndex(out var endLine,out var endColumn))&&
            ErrorHandler.Succeeded(buffer.GetLineText(0,0,endLine,endColumn,out var content))){
            (start,length)=SeamlessDbAppBridge.Locate(content,start,length,find);
        }
        if(length>0&&
            ErrorHandler.Succeeded(text.GetLineAndColumn(start,out var firstLine,out var firstColumn))&&ErrorHandler.Succeeded(text.GetLineAndColumn(start+length,out var lastLine,out var lastColumn))){
            text.SetSelection(firstLine,firstColumn,lastLine,lastColumn);
            text.EnsureSpanVisible(new TextSpan{iStartLine=firstLine,iStartIndex=firstColumn,iEndLine=lastLine,iEndIndex=lastColumn});
        }
    }
}
