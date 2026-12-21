using System;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.ProjectSystem;
using Microsoft.VisualStudio.ProjectSystem.Build;
using Microsoft.VisualStudio.ProjectSystem.Debug;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Seamless.VisualStudio;

// VS の起動に伴うビルドだけを対象にする。設計時評価や手動ビルドには指定を残さない。
[ExportBuildGlobalPropertiesProvider(false)]
[AppliesTo("LaunchProfiles")]
internal sealed class SeamlessAttachBuild:StaticGlobalPropertiesProviderBase{
    private readonly UnconfiguredProject project;
    private readonly ILaunchSettingsProvider profiles;
    private readonly IProjectThreadingService threading;
    private readonly IServiceProvider services;

    [ImportingConstructor]
    public SeamlessAttachBuild(UnconfiguredProject project,ILaunchSettingsProvider profiles,IProjectThreadingService threading,
        [Import(typeof(SVsServiceProvider))] IServiceProvider services):base(project.Services){
        this.project=project;
        this.profiles=profiles;
        this.threading=threading;
        this.services=services;
    }

    public override async Task<IImmutableDictionary<string,string>> GetGlobalPropertiesAsync(CancellationToken cancellationToken){
        if(profiles.ActiveProfile?.CommandName!="SeamlessAttach"){return ImmutableDictionary<string,string>.Empty;}
        await threading.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var manager=(IVsSolutionBuildManager3)services.GetService(typeof(SVsSolutionBuildManager));
        var ide=(EnvDTE.DTE)services.GetService(typeof(EnvDTE.DTE));
        if(manager==null||manager.QueryBuildManagerBusyEx(out var flags)<0||ide?.Solution==null){return ImmutableDictionary<string,string>.Empty;}
        return BuildProperties(profiles.ActiveProfile?.CommandName,flags,ide.Solution.SolutionBuild.StartupProjects as object[],
            ide.Solution.FullName,project.FullPath);
    }

    internal static IImmutableDictionary<string,string> BuildProperties(string command,uint flags,object[] startup,string solution,string project){
        const uint launch=(uint)(VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_LAUNCH|VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_LAUNCHDEBUG);
        // Client だけを起動する場合も依存する Server に直前のプロファイルが残り得る。
        var fileName=Path.GetFileName(project);
        var isServerProject=string.Equals(fileName,"Server.csproj",StringComparison.OrdinalIgnoreCase)
            ||string.Equals(fileName,"SeamlessDbApp.Server.csproj",StringComparison.OrdinalIgnoreCase)
            ||(!string.IsNullOrEmpty(solution)&&string.Equals(fileName,Path.GetFileNameWithoutExtension(solution)+".Server.csproj",StringComparison.OrdinalIgnoreCase));
        if(command!="SeamlessAttach"||(flags&launch)==0||startup?.Length!=1||startup[0] is not string name||
            string.IsNullOrEmpty(solution)||!isServerProject||
            !string.Equals(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(solution),name)),project,StringComparison.OrdinalIgnoreCase)){
            return ImmutableDictionary<string,string>.Empty;
        }
        // 実行中の DLL を上書きしない。コンパイル・出力コピーを開始する前に依存ターゲットを外す。
        return ImmutableDictionary<string,string>.Empty.Add("BuildDependsOn",string.Empty);
    }
}
