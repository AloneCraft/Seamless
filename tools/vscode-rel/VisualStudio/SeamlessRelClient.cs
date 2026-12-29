using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
namespace Seamless.Rel.Editor;
[Export(typeof(ILanguageClient))]
[ContentType("seamless-rel")]
internal sealed class SeamlessRelClient:ILanguageClient,ILanguageClientCustomMessage2{
    [ImportingConstructor]
    public SeamlessRelClient([Import(typeof(SVsServiceProvider))] IServiceProvider services,IVsEditorAdaptersFactoryService adapters,JoinableTaskContext threading){
        var editor=new RelationalEditor(services,adapters,threading);
        this.MiddleLayer=new RelationalWorkspaceEdit(editor.ConfirmAsync);
    }
    public object MiddleLayer{get;}
    public object CustomMessageTarget=>null;
    public Task AttachForCustomMessageAsync(StreamJsonRpc.JsonRpc rpc)=>Task.CompletedTask;
    [Export]
    [Name("seamless-rel")]
    [BaseDefinition(CodeRemoteContentDefinition.CodeRemoteContentTypeName)]
    internal static ContentTypeDefinition Content=null;
    [Export]
    [FileExtension(".rel")]
    [ContentType("seamless-rel")]
    internal static FileExtensionToContentTypeDefinition Extension=null;
    public string Name=>"Seamless REL";
    public IEnumerable<string> ConfigurationSections=>Array.Empty<string>();
    public object InitializationOptions=>new{_seamlessApplyChanges=true};
    public IEnumerable<string> FilesToWatch=>new[]{"**/*.cs","**/*.rel"};
    public bool ShowNotificationOnInitializeFailed=>true;
    public event AsyncEventHandler<EventArgs> StartAsync;
    public event AsyncEventHandler<EventArgs> StopAsync{add{}remove{}}
    public async Task OnLoadedAsync(){
        if(this.StartAsync is{} start){await start.InvokeAsync(this,EventArgs.Empty);}
    }
    public Task OnServerInitializedAsync()=>Task.CompletedTask;
    public Task<InitializationFailureContext> OnServerInitializeFailedAsync(ILanguageClientInitializationInfo info)=>
        Task.FromResult<InitializationFailureContext>(null);
    public Task<Connection> ActivateAsync(CancellationToken token){
        token.ThrowIfCancellationRequested();
        var folder=Path.GetDirectoryName(typeof(SeamlessRelClient).Assembly.Location);
        var path=File.ReadAllText(Path.Combine(folder,"server-path.txt")).Trim();
        if(!Path.IsPathRooted(path)||!File.Exists(path)){throw new FileNotFoundException("Seamless の言語サーバーが見つかりません。",path);}
        var options=new ProcessStartInfo("dotnet","\""+path+"\" rel-language-server"){
            WorkingDirectory=Path.GetDirectoryName(path),CreateNoWindow=true,UseShellExecute=false,
            RedirectStandardInput=true,RedirectStandardOutput=true
        };
        var process=Process.Start(options);
        process.EnableRaisingEvents=true;
        process.Exited+=(_,__)=>process.Dispose();
        return Task.FromResult(new Connection(process.StandardOutput.BaseStream,process.StandardInput.BaseStream));
    }
}
