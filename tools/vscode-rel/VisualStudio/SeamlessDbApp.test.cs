using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
namespace Seamless.VisualStudio;
internal static class SeamlessDbAppTests{
    private sealed class FakeHost:ISeamlessDbHost{
        internal string Saved;
        internal string Opened;
        public string[] ConnectionNames()=>new[]{"社内の DB"};
        public string ConnectionString(int index)=>index==0?"Data Source=.;Password=秘密":throw new InvalidOperationException("範囲外");
        public void Copy(string text){}
        public string SelectFolder(string title)=>null;
        public string SelectFile(string title)=>null;
        public string SaveFile(string name,string filter,string extension)=>this.Saved;
        public void ShowInFolder(string path)=>this.Opened=path;
        public void OpenDocument(string path,int start,int length)=>this.Opened=path+"|"+start+"|"+length;
        public void StartDevelopment(){}
        public void NewSolution(){}
        internal string Created;
        public void CreateHere(string name,bool sample,bool rename,JObject then)=>this.Created=name+"|"+sample+"|"+rename+"|"+then.Value<string>("view");
    }
    internal static void Run(){
        var root=Path.Combine(Path.GetTempPath(),"seamless-app-"+Guid.NewGuid().ToString("N"));
        try{
            foreach(var role in new[]{"Schema","Server","Client","Migration"}){
                Directory.CreateDirectory(Path.Combine(root,"Shop."+role));
                File.WriteAllText(Path.Combine(root,"Shop."+role,"Shop."+role+".csproj"),"");
            }
            Check(!SeamlessDbAppBridge.IsSolutionFolder(root),"ソリューションのないフォルダーを受け入れました。");
            File.WriteAllText(Path.Combine(root,"Shop.slnx"),"");
            Check(SeamlessDbAppBridge.IsSolutionFolder(root),"4プロジェクト構成を見分けられません。");
            var outer=Path.GetDirectoryName(root);
            var projects=new[]{"Schema","Server","Client","Migration"}.Select(role=>Path.Combine(root,"Shop."+role,"Shop."+role+".csproj")).ToArray();
            Check(SeamlessDbAppBridge.InnerSolution(outer,projects)==Path.Combine(root,"Shop.slnx"),"新規作成が作る外側から、内側のソリューションを見つけられません。");
            Check(SeamlessDbAppBridge.InnerSolution(root,projects)==null&&SeamlessDbAppBridge.InnerSolution(outer,projects.Concat(new[]{Path.Combine(outer,"Other","Other.csproj")}))==null&&
                SeamlessDbAppBridge.InnerSolution(outer,projects.Take(3))==null,"利用者が組んだソリューションを、開き直す対象にしました。");
            var empty=Path.Combine(root,"empty","Import2");
            Directory.CreateDirectory(empty);
            File.WriteAllText(Path.Combine(empty,"Import2.slnx"),"<Solution />");
            Check(SeamlessDbAppBridge.IsEmptyPlace(empty)&&!SeamlessDbAppBridge.IsEmptyPlace(root),"作れる空の場所を見分けられません。");
            var renamed=SeamlessDbAppBridge.RenameSolution(empty,Path.Combine(root,"empty","AdventureWorks2016"));
            Check(!Directory.Exists(empty)&&File.Exists(Path.Combine(renamed,"AdventureWorks2016.slnx")),"フォルダーと .slnx の名前を変えられません。");
            File.WriteAllText(Path.Combine(root,"Shop.Schema","Views.cs"),"");
            BridgeAsync(root).GetAwaiter().GetResult();
            Exception failure=null;
            var thread=new Thread(()=>{try{Page(root);}catch(Exception error){failure=error;}});
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if(failure!=null){throw new Exception("共通の画面を表示できません: "+failure.Message,failure);}
        }finally{
            // WebView2 は、窓を閉じた少し後にデータのフォルダーを放す。
            for(var count=0;Directory.Exists(root);count++){
                try{Directory.Delete(root,true);}
                catch(Exception error)when(count<100&&(error is IOException or UnauthorizedAccessException)){Thread.Sleep(100);}
            }
        }
    }
    private static async Task BridgeAsync(string root){
        var posted=new List<JObject>();
        var sent=new List<(string Method,JToken Parameters,bool Long)>();
        var host=new FakeHost();
        using var bridge=new SeamlessDbAppBridge(root,text=>posted.Add(JObject.Parse(text)),host,async(method,parameters,token,target,progress,isLong)=>{
            sent.Add((method,parameters,isLong));
            if(method=="applyRelease"){
                progress("写しています");
                await Task.Delay(Timeout.Infinite,token);
            }
            return new JObject{["target"]=target};
        });
        bridge.Open("表",new{名="dbo.Orders"},"production");
        Check(posted.Count==0,"準備の前に画面を開こうとしました。");
        await bridge.ReceiveAsync("{type:'ready'}");
        Check(posted.Single().Value<string>("view")=="表","ためた指示が届きません。");
        posted.Clear();
        var running=bridge.ReceiveAsync("{type:'request',id:1,method:'applyRelease',target:'production',long:true}");
        await bridge.ReceiveAsync("{type:'request',id:2,method:'externalExport',params:{connection:{registered:0},table:'t'},target:'development'}");
        await bridge.ReceiveAsync("{type:'cancel',id:1}");
        await running;
        Check(sent[0].Long&&!sent[1].Long,"長い処理を分けていません。");
        var registered=sent[1].Parameters["connection"];
        Check(registered.Value<string>("connectionString")=="data source=."&&registered.Value<string>("password")=="秘密"&&sent[1].Parameters.Value<string>("table")=="t","登録済みの接続を、パスワードを分けて渡していません。");
        Check(posted.Any(message=>message.Value<string>("type")=="progress"&&message.Value<long>("id")==1),"進み具合が届きません。");
        Check(posted.Single(message=>message.Value<string>("type")=="response"&&message.Value<long>("id")==1).Value<string>("code")=="Cancelled","取り消しを返していません。");
        async Task<JObject> Host(string json){
            posted.Clear();
            await bridge.ReceiveAsync(json);
            return posted.Single();
        }
        var connections=await Host("{type:'host',id:3,action:'connections'}");
        Check(connections["result"][0].Value<string>("name")=="社内の DB"&&!connections.ToString().Contains("秘密"),"接続文字列を画面へ渡しました。");
        host.Saved=Path.Combine(root,"check.pub");
        const string save="{type:'host',id:4,action:'saveBytes',params:{name:'check.pub',filter:'f',extension:'pub',base64:'AAH/'}}";
        Check((await Host(save)).Value<bool>("ok")&&File.ReadAllBytes(host.Saved).SequenceEqual(new byte[]{0,1,255}),"確認ファイルを保存できません。");
        Check(!(await Host(save)).Value<bool>("ok"),"確認ファイルを上書きしました。");
        Check((await Host("{type:'host',id:5,action:'openSource',params:{file:'Views.cs',start:3,length:2}}")).Value<bool>("ok")&&host.Opened.EndsWith(@"Shop.Schema\Views.cs|3|2"),"ソースを開けません。");
        Check(!(await Host("{type:'host',id:6,action:'openSource',params:{file:'../Shop.slnx'}}")).Value<bool>("ok"),"Schema プロジェクトの外を開きました。");
        Check(!(await Host("{type:'host',id:8,action:'openSource',params:{file:'Program.cs',project:'Server'}}")).Value<bool>("ok"),"許していないプロジェクトを開きました。");
        Check(!(await Host("{type:'host',id:7,action:'openEverything'}")).Value<bool>("ok"),"知らない操作を受け入れました。");
        var made=await Host("{type:'host',id:9,action:'createHere',params:{name:'A',sample:false,rename:true,then:{view:'取り込み'}}}");
        Check(made.Value<string>("result")=="reopening"&&host.Created=="A|False|True|取り込み","作る操作を渡せません。");
        Console.WriteLine("PASS: page protocol, cancellation, registered connections and files");
    }
    // 実際の WebView2 に本物の画面を読ませ、最初の要求と返事を確かめる。窓は画面の外に置き、前に出さない。
    private static void Page(string root){
        var view=new WebView2();
        var window=new Window{Content=view,Width=900,Height=600,Left=-20000,Top=-20000,ShowActivated=false,ShowInTaskbar=false,WindowStyle=WindowStyle.None,WindowStartupLocation=WindowStartupLocation.Manual};
        Exception failure=null;
        string shown=null;
        var requests=new List<string>();
        var limit=new DispatcherTimer{Interval=TimeSpan.FromSeconds(60)};
        limit.Tick+=(_,__)=>{failure??=new TimeoutException("要求: "+string.Join(", ",requests));window.Close();};
        window.Closed+=(_,__)=>Dispatcher.CurrentDispatcher.InvokeShutdown();
        window.Loaded+=async(_,__)=>{
            try{
                await SeamlessDbPage.PrepareAsync(view,Path.Combine(root,"browser"),Environment.GetEnvironmentVariable("SEAMLESS_UI"),"{'foreground':'#010203'}");
                var core=view.CoreWebView2;
                var bridge=new SeamlessDbAppBridge(root,core.PostWebMessageAsJson,new FakeHost(),(method,parameters,token,target,progress,isLong)=>{
                    requests.Add(method);
                    return Task.FromResult<JToken>(method=="applicationStatus"?new JObject{["database"]="見本の DB",["production"]=null,["development"]=new JObject{["exists"]=false}}:new JArray());
                });
                bridge.Open("公開");
                SeamlessDbPage.Start(core,async json=>{
                    await bridge.ReceiveAsync(json);
                    if(JObject.Parse(json).Value<string>("type")!="ready"){return;}
                    for(var count=0;count<50&&(shown==null||!shown.Contains("まだ公開していません"));count++){
                        await Task.Delay(100);
                        shown=JToken.Parse(await core.ExecuteScriptAsync("document.body.innerText+getComputedStyle(document.body).color")).ToString();
                    }
                    window.Close();
                });
            }catch(Exception error){
                failure=error;
                window.Close();
            }
        };
        limit.Start();
        window.Show();
        Dispatcher.Run();
        view.Dispose();
        if(failure!=null){throw failure;}
        Check(shown.Contains("見本の DB")&&shown.Contains("まだ公開していません")&&shown.Contains("rgb(1, 2, 3)"),"画面の内容が違います: "+shown);
        Console.WriteLine("PASS: shared page in WebView2 without a listening port");
    }
    private static void Check(bool condition,string message){
        if(!condition){throw new Exception(message);}
    }
}
