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
    private readonly object writing=new object();
    private readonly StringBuilder reason=new StringBuilder();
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
            RedirectStandardError=true,
            StandardErrorEncoding=new UTF8Encoding(false),
            StandardOutputEncoding=new UTF8Encoding(false)
        };
        this.process=Process.Start(start)??throw new InvalidOperationException("ide-management-bridge を起動できませんでした。");
        lock(this.reason){this.reason.Clear();}
        this.process.ErrorDataReceived+=(_,args)=>{
            if(args.Data==null){return;}
            lock(this.reason){
                this.reason.AppendLine(args.Data);
                if(this.reason.Length>2000){this.reason.Remove(0,this.reason.Length-2000);}
            }
        };
        this.process.BeginErrorReadLine();
    }

    /// <summary>target は production(運用用)または development(開発用)。省略時は開発用。</summary>
    /// <remarks>取り消すと .NET 側へ中止を伝え、後片付けが終わってから OperationCanceledException になる。</remarks>
    public Task<JToken> RequestAsync(string method,object parameters=null,CancellationToken cancellationToken=default,string target=null,Action<string> progress=null){
        if(string.IsNullOrWhiteSpace(method)){throw new ArgumentException("method が必要です。",nameof(method));}
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(()=>{
            lock(this.gate){
                cancellationToken.ThrowIfCancellationRequested();
                this.EnsureStarted();
                var id=this.NextId();
                this.Write(id,method,parameters,target);
                using(cancellationToken.Register(()=>this.Write(this.NextId(),"cancel",new{id},null))){
                    while(true){
                        var line=this.process.StandardOutput.ReadLine();
                        if(line==null){
                            // 標準エラーを読み終えてから、起動できなかった理由を添える。次の要求で起動し直す。
                            var ended=this.process;
                            ended?.WaitForExit();
                            string reason;
                            lock(this.reason){reason=this.reason.ToString().Trim();}
                            throw new IOException("DB の管理プログラムが終了しました。"+reason);
                        }
                        var response=Parse(line);
                        // 取り消しの受付の返事など、この要求以外の行は読み飛ばす。
                        if(response.Value<string>("id")!=id){continue;}
                        if(response["progress"]!=null){
                            progress?.Invoke(response.Value<string>("progress"));
                            continue;
                        }
                        if(response.Value<bool>("ok")){return response["result"];}
                        var code=response.Value<string>("errorCode")??"Error";
                        if(code=="Cancelled"){throw new OperationCanceledException(cancellationToken);}
                        throw new SeamlessDbBridgeException(code,response.Value<string>("message")??code);
                    }
                }
            }
        });
    }

    /// <summary>日付に見える文字の値を、日付へ読み替えて書式や時差を変えてしまわないように読む。</summary>
    internal static JObject Parse(string json){
        using(var reader=new JsonTextReader(new StringReader(json)){DateParseHandling=DateParseHandling.None}){return JObject.Load(reader);}
    }

    private string NextId()=>Interlocked.Increment(ref this.sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void Write(string id,string method,object parameters,string target){
        var payload=new JObject{["id"]=id,["method"]=method};
        if(parameters!=null){payload["params"]=JToken.FromObject(parameters);}
        if(target!=null){payload["target"]=target;}
        // Visual Studio の既定コードページに依存せず日本語の DB 名・表名を送る。
        var bytes=Encoding.UTF8.GetBytes(payload.ToString(Formatting.None)+"\n");
        lock(this.writing){
            var input=this.process.StandardInput.BaseStream;
            input.Write(bytes,0,bytes.Length);
            input.Flush();
        }
    }

    public void Dispose(){
        // 応答待ちの要求があっても閉じられるよう、gate は取らない。
        lock(this.writing){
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

/// <summary>橋渡しが返した失敗。Message は利用者へそのまま見せられる文。</summary>
internal sealed class SeamlessDbBridgeException:InvalidOperationException{
    public string Code{get;}
    public SeamlessDbBridgeException(string code,string message):base(message){this.Code=code;}
}
