using System;
using System.Collections.Generic;
using System.Data.Common;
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
    /// <summary>エラーを独立した窓で出し、閉じるまで待つ。押した操作の番号を返し、閉じただけなら null。</summary>
    int? ShowError(string text,string[] actions);
    string SelectFolder(string title);
    string SelectFile(string title);
    string SaveFile(string name,string filter,string extension);
    void ShowInFolder(string path);
    /// <summary>find があり、その位置の文字と違うときは、近い所の同じ名前を選ぶ。line は1から数え、0なら start を使う。</summary>
    void OpenDocument(string path,int start,int length,string find=null,int line=0,int column=1);
    JObject SchemaDocuments(string folder);
    void ApplySchemaChanges(IReadOnlyList<(string Path,string Before,string After)> changes);
    void StartDevelopment();
    /// <summary>保存していない行の数を、画面の題に示す。</summary>
    void ShowUnsaved(int count);
    /// <summary>次に開いたときも同じにする画面の切り替え。利用者ごとに保存する。</summary>
    JObject Recall();
    void Remember(string name,JToken value);
    void NewSolution();
    /// <summary>開いている場所に作る。閉じて開き直すので、返事を待たない。then は開き直した後に出す画面。</summary>
    void CreateHere(string name,bool sample,bool rename,JObject then);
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
    internal void SchemaChanged(){
        if(this.ready){this.Post(new JObject{["type"]="schemaChanged"});}
    }
    /// <summary>C# や .rel の保存を知らせる。画面は、DB との違いの印だけを付け直す。</summary>
    public void SourceChanged(){
        if(this.ready){this.Post(new JObject{["type"]="sourceChanged"});}
    }
    /// <summary>画面から届いた1件を処理する。UI スレッドから呼ぶ。</summary>
    public async Task ReceiveAsync(string json){
        var message=SeamlessDbBridgeClient.Parse(json);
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
                await this.AnswerAsync(id,async()=>{
                    var action=message.Value<string>("action");
                    // 窓を開いている間は返らない。画面から届いた知らせの処理を終えてから開く。
                    if(action=="showError"){await Task.Yield();}
                    return this.Host(action,message["params"] as JObject??new JObject());
                });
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
            var method=message.Value<string>("method");
            var target=message.Value<string>("target");
            var parameters=this.WithConnection(message["params"]);
            // 直る場所を先に見せるため、書き換えずに変更内容だけを返す。
            if(method=="previewSchemaEdit"){
                var preview=new JObject{["documents"]=this.EditableDocuments(this.ProjectFolder("Schema")),["edit"]=parameters??throw new InvalidDataException("変更を指定してください。")};
                var proposed=await this.send("previewSchemaBuffers",preview,source.Token,target,Progress,false);
                return new JObject{["changes"]=proposed?["changes"] as JArray??throw new InvalidDataException("スキーマの解析結果が不正です。"),["unresolved"]=proposed["unresolved"]};
            }
            if(method is "schemaDiagram" or "editSchemaDiagram"){
                var folder=this.ProjectFolder("Schema");
                var documents=this.EditableDocuments(folder);
                var request=new JObject{["documents"]=documents};
                if(method=="editSchemaDiagram"){request["edit"]=parameters??throw new InvalidDataException("変更を指定してください。");}
                var result=await this.send("previewSchemaBuffers",request,source.Token,target,Progress,false);
                source.Token.ThrowIfCancellationRequested();
                if(this.disposed){throw new OperationCanceledException();}
                if(result?["diagram"] is not JObject diagram||result["changes"] is not JArray changes){throw new InvalidDataException("スキーマの解析結果が不正です。");}
                if(changes.Count!=0){
                    if(method!="editSchemaDiagram"){throw new InvalidDataException("読み取り要求に変更が含まれています。");}
                    if(!JToken.DeepEquals(documents,this.EditableDocuments(folder))){throw new InvalidOperationException("編集中にソースが変わりました。読み直してください。");}
                    var files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var edits=new List<(string Path,string Before,string After)>();
                    foreach(var change in changes){
                        var relative=change.Value<string>("path");
                        // before がないのは、名前の変更の記録を新しく作るとき。ほかの名前のファイルは作らせない。
                        var created=change["before"]?.Type==JTokenType.Null&&relative=="名前の変更の記録.cs"&&!File.Exists(Path.Combine(folder,relative));
                        if(created){File.WriteAllText(Path.Combine(folder,relative),"");}
                        var path=this.EditableFile(folder,relative);
                        if(!files.Add(path)||!created&&change["before"]?.Type!=JTokenType.String||change["after"]?.Type!=JTokenType.String){
                            throw new InvalidDataException("スキーマの変更対象が不正です。");
                        }
                        edits.Add((path,created?"":(string)change["before"],(string)change["after"]));
                    }
                    this.host.ApplySchemaChanges(edits);
                }
                diagram["objects"]=result["objects"];
                return diagram;
            }
            if(method=="sourceLocation"&&target!="production"&&parameters is JObject location){
                location["documents"]=this.host.SchemaDocuments(this.ProjectFolder("Schema"));
            }
            return await this.send(method,parameters,source.Token,target,Progress,message.Value<bool?>("long")==true);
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
    private JObject Registered(JObject connection){
        // Server は、パスワードの入った接続文字列を断る。保存されているパスワードは、別の項目に分けて渡す。
        var text=new DbConnectionStringBuilder{ConnectionString=this.host.ConnectionString(connection.Value<int>("registered"))};
        var result=new JObject{["provider"]="SqlServer"};
        foreach(var name in new[]{"Password","Pwd"}){
            if(text.TryGetValue(name,out var password)){
                result["password"]=(string)password;
                text.Remove(name);
            }
        }
        result["connectionString"]=text.ConnectionString;
        return result;
    }
    private JToken Host(string action,JObject parameters){
        string Text(string name)=>parameters.Value<string>(name)??"";
        switch(action){
            case "copy":
                this.host.Copy(Text("text"));
                return true;
            case "showError":
                return this.host.ShowError(Text("text"),(parameters["actions"] as JArray??new JArray()).Select(item=>item.Value<string>()).ToArray());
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
            case "createHere":
                this.host.CreateHere(Text("name"),parameters.Value<bool>("sample"),parameters.Value<bool>("rename"),parameters["then"] as JObject??new JObject());
                return "reopening";
            case "openGeneration":
                this.host.ShowInFolder(Path.Combine(this.solutionRoot,"generations",parameters.Value<int>("generation").ToString(System.Globalization.CultureInfo.InvariantCulture)));
                return true;
            case "openServerSettings":
                this.host.OpenDocument(Path.Combine(this.ProjectFolder("Server"),"Program.cs"),0,0);
                return true;
            case "openSource":
                this.host.OpenDocument(this.SourceFile(parameters.Value<string>("project")??"Schema",Text("file")),parameters.Value<int?>("start")??0,parameters.Value<int?>("length")??0,
                    parameters.Value<string>("find"),parameters.Value<int?>("line")??0,parameters.Value<int?>("column")??1);
                return true;
            case "recall":
                return this.host.Recall();
            case "remember":
                this.host.Remember(parameters.Value<string>("name"),parameters["value"]);
                return true;
            case "unsaved":
                this.host.ShowUnsaved(parameters.Value<int>("count"));
                return true;
            default:
                throw new NotSupportedException("この IDE で使えない操作です: "+action);
        }
    }
    private string ProjectFolder(string role)=>FindProjectFolder(this.solutionRoot,role)??throw new FileNotFoundException(role+" プロジェクトが見つかりません。");
    // 名前の変更は Server・Client・Migration の参照も直す。パスはどれも Schema から見た形にする。
    private IEnumerable<(string Folder,string Prefix)> SiblingFolders(){
        foreach(var role in new[]{"Server","Client","Migration"}){
            var sibling=FindProjectFolder(this.solutionRoot,role);
            if(sibling!=null){yield return (sibling,"../"+Path.GetFileName(sibling)+"/");}
        }
    }
    private JObject EditableDocuments(string schema){
        var documents=this.host.SchemaDocuments(schema);
        foreach(var (sibling,prefix) in this.SiblingFolders()){
            foreach(var item in this.host.SchemaDocuments(sibling).Properties()){documents[prefix+item.Name]=item.Value;}
        }
        return documents;
    }
    private string EditableFile(string schema,string file){
        var owner=schema;
        var name=file??"";
        foreach(var (sibling,prefix) in this.SiblingFolders()){
            if(name.StartsWith(prefix,StringComparison.Ordinal)){
                owner=sibling;
                name=name.Substring(prefix.Length);
            }
        }
        var full=Path.GetFullPath(Path.Combine(owner,name));
        if(SchemaPath(owner,full)!=name){throw new InvalidDataException("スキーマの変更対象が不正です。");}
        return full;
    }
    private string SourceFile(string project,string file){
        if(project!="Schema"&&project!="Migration"){throw new InvalidOperationException("開けないプロジェクトです: "+project);}
        var root=this.ProjectFolder(project)+Path.DirectorySeparatorChar;
        var full=Path.GetFullPath(Path.Combine(root,file));
        if(!full.StartsWith(root,StringComparison.OrdinalIgnoreCase)||!File.Exists(full)){throw new FileNotFoundException("ソースが見つかりません: "+file);}
        return full;
    }
    // サーバーとのパスは Schema からの相対パスを使う。リンクをたどって外部のファイルを変更しない。
    internal static string SchemaPath(string folder,string path){
        if(string.IsNullOrEmpty(path)||!Path.IsPathRooted(path)){return null;}
        var root=Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        var full=Path.GetFullPath(path);
        if(!full.StartsWith(root,StringComparison.OrdinalIgnoreCase)||!File.Exists(full)||
            !(full.EndsWith(".cs",StringComparison.OrdinalIgnoreCase)||full.EndsWith(".rel",StringComparison.OrdinalIgnoreCase))){return null;}
        var relative=full.Substring(root.Length);
        var current=folder;
        foreach(var part in relative.Split(Path.DirectorySeparatorChar)){
            current=Path.Combine(current,part);
            if(part.Equals("bin",StringComparison.OrdinalIgnoreCase)||part.Equals("obj",StringComparison.OrdinalIgnoreCase)||
                (File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0){return null;}
        }
        return relative.Replace('\\','/');
    }
    internal static (int Start,int End,string Replacement) Difference(string before,string after){
        static bool Splits(string text,int offset)=>offset>0&&offset<text.Length&&
            (text[offset-1]=='\r'&&text[offset]=='\n'||char.IsSurrogatePair(text,offset-1));
        var length=Math.Min(before.Length,after.Length);
        var start=0;
        var end=0;
        while(start<length&&before[start]==after[start]){start++;}
        if(Splits(before,start)||Splits(after,start)){start--;}
        while(end<length-start&&before[before.Length-end-1]==after[after.Length-end-1]){end++;}
        if(Splits(before,before.Length-end)||Splits(after,after.Length-end)){end--;}
        return(start,before.Length-end,after.Substring(start,after.Length-start-end));
    }
    /// <summary>表の定義を書くプロジェクトのフォルダー。無ければ null。</summary>
    internal static string SchemaFolder(string root)=>FindProjectFolder(root,"Schema");
    /// <summary>前に調べた位置に、その名前がまだあるか。ソースが変わって動いていたら、近い所の同じ名前を探す。</summary>
    internal static (int Start,int Length) Locate(string text,int start,int length,string find){
        if(start+length<=text.Length&&text.Substring(start,length)==find){return(start,length);}
        var places=System.Text.RegularExpressions.Regex.Matches(text,@"(?<![\w])"+System.Text.RegularExpressions.Regex.Escape(find)+@"(?![\w])")
            .Cast<System.Text.RegularExpressions.Match>().Select(match=>match.Index).OrderBy(place=>Math.Abs(place-start)).ToArray();
        return places.Length==0?(0,0):(places[0],find.Length);
    }
    private static string FindProjectFolder(string root,string role){
        return FindSolution(root) is{} found?Path.Combine(root,found.Item1+"."+role):null;
    }
    /// <summary>4プロジェクトの名前(DB の名前)と、それを含むソリューション。ソリューション名は違ってよい。</summary>
    internal static Tuple<string,string> FindSolution(string root){
        if(string.IsNullOrEmpty(root)||!Directory.Exists(root)){return null;}
        try{
            var solutions=Directory.GetFiles(root,"*.slnx").OrderBy(path=>path,StringComparer.OrdinalIgnoreCase).ToArray();
            foreach(var schema in Directory.GetDirectories(root,"*.Schema")){
                var name=Path.GetFileName(schema);
                name=name.Substring(0,name.Length-".Schema".Length);
                if(name.Length==0||!new[]{"Schema","Server","Client","Migration"}.All(role=>File.Exists(Path.Combine(root,name+"."+role,name+"."+role+".csproj")))){continue;}
                var solution=solutions.FirstOrDefault(path=>string.Equals(Path.GetFileNameWithoutExtension(path),name,StringComparison.OrdinalIgnoreCase))
                    ??solutions.FirstOrDefault(path=>File.ReadAllText(path).IndexOf(name+".Schema.csproj",StringComparison.OrdinalIgnoreCase)>=0);
                if(solution!=null){return Tuple.Create(name,solution);}
            }
        }catch(IOException){}
        catch(UnauthorizedAccessException){}
        return null;
    }
    /// <summary>SeamlessDB を作れる空の場所か。プロジェクトの無いソリューションか、空のフォルダー。</summary>
    internal static bool IsEmptyPlace(string folder){
        if(string.IsNullOrEmpty(folder)||!Directory.Exists(folder)){return false;}
        try{
            var solutions=Directory.GetFiles(folder,"*.slnx");
            if(solutions.Length>1||Directory.GetFiles(folder,"*.sln").Any(path=>path.EndsWith(".sln",StringComparison.OrdinalIgnoreCase))||HasProject(folder,2)){return false;}
            return solutions.Length==1
                ?!System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(solutions[0]),@"<Project\s")
                :Directory.GetFileSystemEntries(folder).All(path=>Path.GetFileName(path).StartsWith(".",StringComparison.Ordinal));
        }catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
    }
    private static bool HasProject(string folder,int depth)=>
        Directory.GetFiles(folder,"*.*proj").Length>0||depth>0&&Directory.GetDirectories(folder)
            .Where(path=>!Path.GetFileName(path).StartsWith(".",StringComparison.Ordinal)&&Path.GetFileName(path)!="node_modules")
            .Any(path=>HasProject(path,depth-1));
    /// <summary>フォルダーと .slnx を同じ名前に変え、新しい場所を返す。</summary>
    internal static string RenameSolution(string from,string to){
        var name=Path.GetFileName(to);
        if(!string.Equals(from,to,StringComparison.OrdinalIgnoreCase)){
            if(Directory.Exists(to)||File.Exists(to)){throw new IOException("同じ名前のフォルダーがあります: "+to);}
            Directory.Move(from,to);
        }else{to=from;}
        var solutions=Directory.GetFiles(to,"*.slnx");
        if(solutions.Length==1&&!string.Equals(Path.GetFileNameWithoutExtension(solutions[0]),name,StringComparison.Ordinal)){
            var old=Path.GetFileNameWithoutExtension(solutions[0]);
            foreach(var extension in new[]{".slnx",".slnLaunch"}){
                var file=Path.Combine(to,old+extension);
                if(File.Exists(file)){File.Move(file,Path.Combine(to,name+extension));}
            }
        }
        return to;
    }
    /// <summary>4プロジェクト構成の SeamlessDB のソリューションか。</summary>
    internal static bool IsSolutionFolder(string root)=>FindSolution(root)!=null;
    /// <summary>
    /// 「新しいプロジェクト」は、SeamlessDB のソリューションの外側に、4プロジェクトだけを並べた別のソリューションを作る。
    /// 外側には運用用の構成も起動の設定も無いので、内側のソリューションを返す。ほかのプロジェクトも入っていれば null。
    /// </summary>
    internal static string InnerSolution(string folder,IEnumerable<string> projects){
        if(string.IsNullOrEmpty(folder)||IsSolutionFolder(folder)){return null;}
        var opened=new HashSet<string>(projects.Where(path=>!string.IsNullOrEmpty(path)).Select(Path.GetFullPath),StringComparer.OrdinalIgnoreCase);
        var parents=opened.Select(path=>Path.GetDirectoryName(Path.GetDirectoryName(path))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(opened.Count!=4||parents.Length!=1||!string.Equals(Path.GetDirectoryName(parents[0]),Path.GetFullPath(folder),StringComparison.OrdinalIgnoreCase)||
            FindSolution(parents[0]) is not{} found){return null;}
        return new[]{"Schema","Server","Client","Migration"}.All(role=>opened.Contains(Path.Combine(parents[0],found.Item1+"."+role,found.Item1+"."+role+".csproj")))?found.Item2:null;
    }
    private void Post(JObject message){
        if(!this.disposed){this.post(message.ToString(Newtonsoft.Json.Formatting.None));}
    }
    public void Dispose(){
        this.disposed=true;
        foreach(var client in this.clients){client.Dispose();}
    }
}
