using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Seamless.VisualStudio;

/// <summary>共通の画面(ui/)が使う Visual Studio の機能。ファイルの選択をやめたときは null を返す。</summary>
internal interface ISeamlessDbHost{
    string[] ConnectionNames();
    string ConnectionString(int index);
    void Copy(string text);
    string SelectFolder(string title);
    string SelectFile(string title);
    string SaveFile(string name,string filter,string extension);
    void ShowInFolder(string path);
    void OpenDocument(string path,int start,int length);
    void StartDevelopment();
    void NewSolution();
}

/// <summary>画面1枚の受け渡し。長い処理は別の橋渡しで動かし、ほかの操作を待たせない。VS Code の appPanel.js と同じ約束に従う。</summary>
internal sealed class SeamlessDbAppBridge:IDisposable{
    private readonly string solutionRoot;
    private readonly Action<string> post;
    private readonly ISeamlessDbHost host;
    private readonly Func<string,JToken,CancellationToken,string,Action<string>,bool,Task<JToken>> send;
    private readonly IDisposable[] clients;
    private readonly Dictionary<long,CancellationTokenSource> cancels=new Dictionary<long,CancellationTokenSource>();
    private readonly List<JObject> queued=new List<JObject>();
    private bool ready;
    private bool disposed;

    public SeamlessDbAppBridge(string serverDll,string solutionRoot,Action<string> post,ISeamlessDbHost host){
        var brief=new SeamlessDbBridgeClient(serverDll,solutionRoot);
        var lengthy=new SeamlessDbBridgeClient(serverDll,solutionRoot);
        this.clients=new IDisposable[]{brief,lengthy};
        this.solutionRoot=solutionRoot;
        this.post=post;
        this.host=host;
        this.send=(method,parameters,token,target,progress,isLong)=>(isLong?lengthy:brief).RequestAsync(method,parameters,token,target,progress);
    }
    /// <summary>試験用。橋渡しのプロセスを起動せずに、画面との約束だけを確かめる。</summary>
    internal SeamlessDbAppBridge(string solutionRoot,Action<string> post,ISeamlessDbHost host,Func<string,JToken,CancellationToken,string,Action<string>,bool,Task<JToken>> send){
        this.clients=Array.Empty<IDisposable>();
        this.solutionRoot=solutionRoot;
        this.post=post;
        this.host=host;
        this.send=send;
    }

    public void Open(string view,object args=null,string target=null){
        var message=new JObject{["type"]="open",["view"]=view,["args"]=args==null?new JObject():JObject.FromObject(args),["target"]=target};
        if(this.ready){this.Post(message);}else{this.queued.Add(message);}
    }
    public void Refresh(){
        if(this.ready){this.Post(new JObject{["type"]="refresh"});}
    }
    /// <summary>画面から届いた1件を処理する。UI スレッドから呼ぶ。</summary>
    public async Task ReceiveAsync(string json){
        var message=JObject.Parse(json);
        var id=message.Value<long?>("id")??0;
        switch(message.Value<string>("type")){
            case "ready":
                this.ready=true;
                foreach(var waiting in this.queued){this.Post(waiting);}
                this.queued.Clear();
                break;
            case "cancel":
                if(this.cancels.TryGetValue(id,out var source)){source.Cancel();}
                break;
            case "request":
                await this.AnswerAsync(id,()=>this.RequestAsync(id,message));
                break;
            case "host":
                await this.AnswerAsync(id,()=>Task.FromResult(this.Host(message.Value<string>("action"),message["params"] as JObject??new JObject())));
                break;
        }
    }
    private async Task AnswerAsync(long id,Func<Task<JToken>> run){
        JObject answer;
        try{
            answer=new JObject{["type"]="response",["id"]=id,["ok"]=true,["result"]=await run()};
        }catch(Exception error){
            var code="Error";
            var text=error.Message;
            if(error is OperationCanceledException){(code,text)=("Cancelled","中止しました。");}
            if(error is SeamlessDbBridgeException known){code=known.Code;}
            answer=new JObject{["type"]="response",["id"]=id,["ok"]=false,["code"]=code,["message"]=text};
        }
        this.Post(answer);
    }
    private async Task<JToken> RequestAsync(long id,JObject message){
        using var source=new CancellationTokenSource();
        this.cancels[id]=source;
        var context=SynchronizationContext.Current;
        void Progress(string text){
            var progress=new JObject{["type"]="progress",["id"]=id,["text"]=text};
            if(context==null){this.Post(progress);}else{context.Post(_=>this.Post(progress),null);}
        }
        try{
            return await this.send(message.Value<string>("method"),this.WithConnection(message["params"]),source.Token,message.Value<string>("target"),Progress,message.Value<bool?>("long")==true);
        }finally{this.cancels.Remove(id);}
    }
    // 画面は、登録済みの接続を番号で指す。接続文字列は画面へ渡さず、ここで置き換える。
    private JToken WithConnection(JToken parameters){
        if(parameters is not JObject values){return parameters;}
        if(values["registered"]!=null){return this.Registered(values);}
        if(values["connection"] is JObject{} connection&&connection["registered"]!=null){
            var copy=(JObject)values.DeepClone();
            copy["connection"]=this.Registered(connection);
            return copy;
        }
        return parameters;
    }
    private JObject Registered(JObject connection)=>new JObject{["provider"]="SqlServer",["connectionString"]=this.host.ConnectionString(connection.Value<int>("registered"))};
    private JToken Host(string action,JObject parameters){
        string Text(string name)=>parameters.Value<string>(name)??"";
        switch(action){
            case "copy":
                this.host.Copy(Text("text"));
                return true;
            case "connections":
                return new JArray(this.host.ConnectionNames().Select(name=>new JObject{["name"]=name}));
            case "selectFolder":
                return this.host.SelectFolder(Text("title"));
            case "selectFile":
                return this.host.SelectFile(Text("title"));
            case "saveFile":
                return this.host.SaveFile(Text("name"),Text("filter"),Text("extension"));
            case "saveBytes":{
                var file=this.host.SaveFile(Text("name"),Text("filter"),Text("extension"));
                if(file==null){return null;}
                // 前に保存した確認ファイルを、別の DB のもので失わせない。
                if(File.Exists(file)){throw new IOException("同じ名前のファイルがあります。上書きはしません。別の名前で保存してください。");}
                var bytes=Convert.FromBase64String(Text("base64"));
                using(var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write)){stream.Write(bytes,0,bytes.Length);}
                return file;
            }
            case "openFolder":
                this.host.ShowInFolder(Text("path"));
                return true;
            case "startDevelopment":
                this.host.StartDevelopment();
                return true;
            case "newSolution":
                this.host.NewSolution();
                return true;
            case "openGeneration":
                this.host.ShowInFolder(Path.Combine(this.solutionRoot,"generations",parameters.Value<int>("generation").ToString(System.Globalization.CultureInfo.InvariantCulture)));
                return true;
            case "openServerSettings":
                this.host.OpenDocument(Path.Combine(this.ProjectFolder("Server"),"Program.cs"),0,0);
                return true;
            case "openSource":
                this.host.OpenDocument(this.SourceFile(parameters.Value<string>("project")??"Schema",Text("file")),parameters.Value<int?>("start")??0,parameters.Value<int?>("length")??0);
                return true;
            default:
                throw new NotSupportedException("この IDE で使えない操作です: "+action);
        }
    }
    private string ProjectFolder(string role)=>FindProjectFolder(this.solutionRoot,role)??throw new FileNotFoundException(role+" プロジェクトが見つかりません。");
    private string SourceFile(string project,string file){
        if(project!="Schema"&&project!="Migration"){throw new InvalidOperationException("開けないプロジェクトです: "+project);}
        var root=this.ProjectFolder(project)+Path.DirectorySeparatorChar;
        var full=Path.GetFullPath(Path.Combine(root,file));
        if(!full.StartsWith(root,StringComparison.OrdinalIgnoreCase)||!File.Exists(full)){throw new FileNotFoundException("ソースが見つかりません: "+file);}
        return full;
    }
    private static string FindProjectFolder(string root,string role){
        try{
            return Directory.EnumerateFiles(root,"*.slnx").Select(solution=>Path.Combine(root,Path.GetFileNameWithoutExtension(solution)+"."+role))
                .FirstOrDefault(folder=>File.Exists(Path.Combine(folder,Path.GetFileName(folder)+".csproj")));
        }catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
    }
    /// <summary>4プロジェクト構成の SeamlessDB のソリューションか。</summary>
    internal static bool IsSolutionFolder(string root)=>!string.IsNullOrEmpty(root)&&Directory.Exists(root)&&
        new[]{"Schema","Server","Client","Migration"}.All(role=>FindProjectFolder(root,role)!=null);
    private void Post(JObject message){
        if(!this.disposed){this.post(message.ToString(Newtonsoft.Json.Formatting.None));}
    }
    public void Dispose(){
        this.disposed=true;
        foreach(var client in this.clients){client.Dispose();}
    }
}
