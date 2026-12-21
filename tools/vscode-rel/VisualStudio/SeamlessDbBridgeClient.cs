using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Seamless.VisualStudio;

/// <summary>VS拡張から共通.NET管理基盤(ide-management-bridge)を呼ぶための薄いstdio JSON-Linesクライアント(D7/D12)。</summary>
internal sealed class SeamlessDbBridgeClient:IDisposable{
    private readonly string serverDll;
    private readonly string solutionRoot;
    private readonly object gate=new object();
    private Process process;
    private int sequence;
    private bool disposed;

    public SeamlessDbBridgeClient(string serverDll,string solutionRoot){
        this.serverDll=serverDll??throw new ArgumentNullException(nameof(serverDll));
        this.solutionRoot=solutionRoot;
    }

    private void EnsureStarted(){
        if(this.disposed){throw new ObjectDisposedException(nameof(SeamlessDbBridgeClient));}
        if(this.process!=null&&!this.process.HasExited){return;}
        var args=new StringBuilder("\"").Append(this.serverDll).Append("\" ide-management-bridge");
        if(!string.IsNullOrWhiteSpace(this.solutionRoot)){
            args.Append(" --solution \"").Append(this.solutionRoot).Append('"');
        }
        var start=new ProcessStartInfo("dotnet",args.ToString()){
            WorkingDirectory=Path.GetDirectoryName(this.serverDll),
            CreateNoWindow=true,
            UseShellExecute=false,
            RedirectStandardInput=true,
            RedirectStandardOutput=true,
            StandardOutputEncoding=new UTF8Encoding(false)
        };
        this.process=Process.Start(start)??throw new InvalidOperationException("ide-management-bridge を起動できませんでした。");
    }

    public Task<JToken> RequestAsync(string method,object parameters=null,CancellationToken cancellationToken=default){
        if(string.IsNullOrWhiteSpace(method)){throw new ArgumentException("method が必要です。",nameof(method));}
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(()=>{
            lock(this.gate){
                cancellationToken.ThrowIfCancellationRequested();
                this.EnsureStarted();
                var id=(++this.sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var payload=new JObject{["id"]=id,["method"]=method};
                if(parameters!=null){payload["params"]=JToken.FromObject(parameters);}
                // Visual Studio の既定コードページに依存せず日本語の DB 名・表名を送る。
                var requestBytes=Encoding.UTF8.GetBytes(payload.ToString(Formatting.None)+"\n");
                var input=this.process.StandardInput.BaseStream;
                input.Write(requestBytes,0,requestBytes.Length);
                input.Flush();
                var line=this.process.StandardOutput.ReadLine();
                if(line==null){throw new IOException("ide-management-bridge が応答前に終了しました。");}
                var response=JObject.Parse(line);
                if(response.Value<bool>("ok")){return response["result"];}
                var code=response.Value<string>("errorCode")??"Error";
                var message=response.Value<string>("message")??code;
                throw new InvalidOperationException(code+": "+message);
            }
        },cancellationToken);
    }

    public void Dispose(){
        lock(this.gate){
            if(this.disposed){return;}
            this.disposed=true;
            var current=this.process;
            this.process=null;
            if(current!=null){
                try{current.StandardInput.Close();}catch{}
                try{if(!current.HasExited){current.Kill();}}catch{}
                current.Dispose();
            }
        }
    }
}
