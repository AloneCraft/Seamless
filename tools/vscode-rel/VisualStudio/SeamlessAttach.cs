using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.VisualStudio.ProjectSystem;
using Microsoft.VisualStudio.ProjectSystem.Debug;
using Microsoft.VisualStudio.ProjectSystem.VS.Debug;
using Microsoft.VisualStudio.Shell;

namespace Seamless.VisualStudio;

[Export(typeof(IDebugProfileLaunchTargetsProvider))]
[AppliesTo("LaunchProfiles")]
[Order(100)]
internal sealed class SeamlessAttach:IDebugProfileLaunchTargetsProvider,IDebugProfileLaunchTargetsProvider2,IDebugProfileLaunchTargetsProvider3{
    private readonly UnconfiguredProject project;
    private readonly IProjectThreadingService threading;
    private readonly IServiceProvider services;

    [ImportingConstructor]
    public SeamlessAttach(UnconfiguredProject project,IProjectThreadingService threading,[Import(typeof(SVsServiceProvider))] IServiceProvider services){
        this.project=project;
        this.threading=threading;
        this.services=services;
    }

    public bool SupportsProfile(ILaunchProfile profile)=>profile.CommandName=="SeamlessAttach";
    public Task<bool> CanBeStartupProjectAsync(DebugLaunchOptions options,ILaunchProfile profile)=>Task.FromResult(SupportsProfile(profile));
    public Task OnBeforeLaunchAsync(DebugLaunchOptions options,ILaunchProfile profile)=>Task.CompletedTask;
    public Task OnAfterLaunchAsync(DebugLaunchOptions options,ILaunchProfile profile)=>Task.CompletedTask;

    // 起動候補の列挙時に Server へ接続したり、確認ダイアログを出したりしない。
    public Task<IReadOnlyList<IDebugLaunchSettings>> QueryDebugTargetsAsync(DebugLaunchOptions options,ILaunchProfile profile)
        =>Task.FromResult<IReadOnlyList<IDebugLaunchSettings>>(Array.Empty<IDebugLaunchSettings>());

    public Task<IReadOnlyList<IDebugLaunchSettings>> QueryDebugTargetsForDebugLaunchAsync(DebugLaunchOptions options,ILaunchProfile profile){
        var root=Path.GetDirectoryName(Path.GetDirectoryName(project.FullPath));
        return PrepareAsync(options,()=>InspectAsync(root,profile.CommandLineArgs),ConfirmAsync,AttachAsync);
    }

    private async Task AttachAsync(int processId,DateTime creationUtc){
        await threading.JoinableTaskFactory.SwitchToMainThreadAsync();
        var ide=(EnvDTE.DTE)services.GetService(typeof(EnvDTE.DTE));
        using(var server=Process.GetProcessById(processId)){
            foreach(EnvDTE80.Process2 process in ide.Debugger.LocalProcesses){
                if(process.ProcessID!=processId){continue;}
                if(server.StartTime.ToUniversalTime()!=creationUtc||server.HasExited){break;}
                process.Attach2(DebuggerEngines.ManagedCoreEngine.ToString("B"));
                return;
            }
        }
        throw new InvalidOperationException("確認した Server が終了または再起動しました。もう一度選んでください。");
    }

    private async Task<bool> ConfirmAsync(string message){
        await threading.JoinableTaskFactory.SwitchToMainThreadAsync();
        return MessageBox.Show(message,"実行中の Server にアタッチ",MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)==DialogResult.OK;
    }

    private sealed class Target{
        public int processId{get;set;}
        public DateTime creationUtc{get;set;}
        public string instanceId{get;set;}
        public string database{get;set;}
        public long version{get;set;}
        public string bundleHash{get;set;}
        public string configuration{get;set;}
        public string moduleVersionId{get;set;}
        public bool isTest{get;set;}
        public bool? matchesFiles{get;set;}
        public bool? matchesOutput{get;set;}
    }

    internal static async Task<IReadOnlyList<IDebugLaunchSettings>> PrepareAsync(DebugLaunchOptions options,Func<Task<string>> read,Func<string,Task<bool>> confirm,Func<int,DateTime,Task> attach){
        if((options&DebugLaunchOptions.NoDebug)!=0){throw new InvalidOperationException("デバッグを開始するには F5 を押してください。");}
        var snapshot=await read();
        var target=new JavaScriptSerializer().Deserialize<Target>(snapshot);
        if(target==null||target.processId<=0||target.creationUtc==default||string.IsNullOrWhiteSpace(target.instanceId)||string.IsNullOrWhiteSpace(target.bundleHash)){
            throw new InvalidDataException("Server の識別情報が不足しています。");
        }
        var environment=target.isTest?"テスト":"共有 Server";
        var message=$"{environment} (PID {target.processId})  {target.database} v{target.version}\n";
        if(target.configuration!=null){message+=target.configuration+"\n";}
        if(target.moduleVersionId!=null){message+="MVID "+target.moduleVersionId+"\n";}
        message+="BundleHash "+target.bundleHash+"\n";
        if(target.matchesFiles==false||target.matchesOutput==false){message+="保存済みのファイルや出力と実行中の版に差があります。\n";}
        message+="アタッチでは実行中の DLL を入れ替えません。\n";
        message+="ブレークポイントで停止すると、この Server を共有する他の処理も停止します。\nアタッチしますか？";
        if(!await confirm(message)){throw new OperationCanceledException();}
        if(await read()!=snapshot){throw new InvalidOperationException("確認中に Server または DB の世代が変わりました。もう一度確認してください。");}
        // VS 18 の CPS はこの条件の AlreadyRunning を拒否するため、IDE から接続して追加の起動対象を返さない。
        await attach(target.processId,target.creationUtc.ToUniversalTime());
        return Array.Empty<IDebugLaunchSettings>();
    }

    private static Task<string> InspectAsync(string solution,string storage)=>Task.Run(async ()=>{
        var folder=Path.GetDirectoryName(typeof(SeamlessAttach).Assembly.Location);
        var dll=File.ReadAllText(Path.Combine(folder,"server-path.txt")).Trim();
        if(!Path.IsPathRooted(dll)||!File.Exists(dll)){throw new FileNotFoundException("拡張機能を再インストールしてください。",dll);}
        var args="\""+dll+"\" development-attach --solution \""+solution+"\"";
        if(!string.IsNullOrWhiteSpace(storage)){
            var root=Path.Combine(solution,storage.Trim());
            if(root.IndexOf('"')>=0){throw new ArgumentException("アタッチ先の管理領域は引用符なしで指定してください。");}
            args+=" --root \""+Path.GetFullPath(Path.Combine(root,"."))+"\"";
        }
        var start=new ProcessStartInfo("dotnet",args){
            WorkingDirectory=Path.GetDirectoryName(dll),UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
        };
        using(var process=Process.Start(start)){
            var output=process.StandardOutput.ReadToEndAsync();
            var error=process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            if(process.ExitCode!=0){throw new InvalidOperationException((await error).Trim());}
            return (await output).Trim();
        }
    });
}
