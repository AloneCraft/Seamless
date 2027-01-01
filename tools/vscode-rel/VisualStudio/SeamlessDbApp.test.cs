using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
namespace Seamless.VisualStudio;
internal static class SeamlessDbAppTests{
    private sealed class FakeHost:ISeamlessDbHost{
        internal string Saved;
        internal readonly JObject Documents=new JObject{["Views.cs"]="編集中"};
        internal int Applied;
        public JObject SchemaDocuments(string folder)=>(JObject)this.Documents.DeepClone();
        public void ApplySchemaChanges(IReadOnlyList<(string Path,string Before,string After)> changes){
            Check(changes.Count==2&&changes[0].Before=="編集中"&&changes[1].After=="受注","変更の受け渡しが違います。");
            this.Applied++;
        }
        internal string Opened;
        public string[] ConnectionNames()=>new[]{"社内の DB"};
        public string ConnectionString(int index)=>index==0?"Data Source=.;Password=秘密":throw new InvalidOperationException("範囲外");
        public void Copy(string text){}
        internal string Error;
        public int? ShowError(string text,string[] actions){this.Error=text+"|"+string.Join(",",actions);return actions.Length>0?0:(int?)null;}
        public string SelectFolder(string title)=>null;
        public string SelectFile(string title)=>null;
        public string SaveFile(string name,string filter,string extension)=>this.Saved;
        public void ShowInFolder(string path)=>this.Opened=path;
        public void OpenDocument(string path,int start,int length,string find,int line,int column)=>this.Opened=path+"|"+start+"|"+length;
        public void ShowUnsaved(int count){}
        internal readonly JObject Settings=new JObject();
        public JObject Recall()=>(JObject)this.Settings.DeepClone();
        public void Remember(string name,JToken value)=>this.Settings[name]=value.DeepClone();
        public void StartDevelopment(){}
        public void NewSolution(){}
        internal string Created;
        public void CreateHere(string name,string sample,bool rename,JObject then)=>this.Created=name+"|"+sample+"|"+rename+"|"+then.Value<string>("view");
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
            var thread=new Thread(()=>{try{ErrorWindow();Page(root);}catch(Exception error){failure=error;}});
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
        File.WriteAllText(Path.Combine(root,"Shop.Schema","Data.rel"),"注文");
        var mode="read";
        using var bridge=new SeamlessDbAppBridge(root,text=>posted.Add(JObject.Parse(text)),host,async(method,parameters,token,target,progress,isLong)=>{
            sent.Add((method,parameters,isLong));
            if(method=="previewSchemaBuffers"){
                var changes=new JArray();
                if(mode!="read"){
                    changes.Add(new JObject{["path"]="Views.cs",["before"]="編集中",["after"]="更新"});
                    changes.Add(new JObject{["path"]=mode=="outside"?"../Shop.slnx":mode=="server"?"../Shop.Server/Program.cs":"Data.rel",["before"]="注文",["after"]="受注"});
                }
                if(mode=="stale"){host.Documents["Views.cs"]="新しい文";}
                return new JObject{["diagram"]=new JObject{["revision"]="1"},["objects"]=new JArray("受注"),["changes"]=changes};
            }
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
        Check(SeamlessDbAppBridge.Difference("a😀b","a😁b")==(1,3,"😁"),"サロゲートペアを分割しました。");
        Check(SeamlessDbAppBridge.Difference("a\r\nb","a\nb")==(1,3,"\n"),"改行を分割しました。");
        Check(SeamlessDbAppBridge.Difference("","列")==(0,0,"列"),"空ファイルへ追記できません。");
        Check(SeamlessDbAppBridge.Difference("列","")==(0,1,""),"空にできません。");
        const string read="{type:'request',id:20,method:'schemaDiagram',target:'development'}";
        const string edit="{type:'request',id:21,method:'editSchemaDiagram',params:{revision:'1'},target:'development'}";
        var diagram=await Host(read);
        Check(diagram.Value<bool>("ok")&&(string)diagram["result"]["objects"][0]=="受注"&&sent.Last().Method=="previewSchemaBuffers"&&(string)sent.Last().Parameters["documents"]["Views.cs"]=="編集中","未保存の文を反映できません。");
        await Host("{type:'request',id:22,method:'sourceLocation',params:{objectId:'受注'},target:'development'}");
        Check((string)sent.Last().Parameters["documents"]["Views.cs"]=="編集中","未保存の宣言へ移動できません。");
        mode="edit";
        var proposed=await Host("{type:'request',id:23,method:'previewSchemaEdit',params:{revision:'1'},target:'development'}");
        Check(proposed.Value<bool>("ok")&&((JArray)proposed["result"]["changes"]).Count==2&&host.Applied==0,"確認の前に書き換えました。");
        Check(!(await Host(read)).Value<bool>("ok")&&host.Applied==0,"読み取りで書き込みました。");
        Check((await Host(edit)).Value<bool>("ok")&&host.Applied==1&&(string)sent.Last().Parameters["edit"]["revision"]=="1","複数ファイルを一括で渡せません。");
        File.WriteAllText(Path.Combine(root,"Shop.Server","Program.cs"),"注文");
        mode="server";
        Check((await Host(edit)).Value<bool>("ok")&&host.Applied==2,"Server の参照を直せません。");
        mode="outside";
        Check(!(await Host(edit)).Value<bool>("ok")&&host.Applied==2,"範囲外を含む編集を受け付けました。");
        mode="stale";
        Check(!(await Host(edit)).Value<bool>("ok")&&host.Applied==2,"競合した編集を適用しました。");
        posted.Clear();
        bridge.SchemaChanged();
        Check((string)posted.Single()["type"]=="schemaChanged","編集中の変更を通知できません。");
        Console.WriteLine("PASS: schema buffer preview, linked edit request, conflict and path checks, UTF-16 boundaries");
        var connections=await Host("{type:'host',id:3,action:'connections'}");
        Check(connections["result"][0].Value<string>("name")=="社内の DB"&&!connections.ToString().Contains("秘密"),"接続文字列を画面へ渡しました。");
        var shown=await Host("{type:'host',id:10,action:'showError',params:{text:'整数を入力してください。',actions:['読み直す']}}");
        Check(shown.Value<int>("result")==0&&host.Error=="整数を入力してください。|読み直す","エラーの窓へ文と操作を渡せません。");
        Check((await Host("{type:'host',id:11,action:'showError',params:{text:'x'}}"))["result"].Type==JTokenType.Null,"閉じただけのときに、操作を選んだことにしました。");
        host.Saved=Path.Combine(root,"check.pub");
        const string save="{type:'host',id:4,action:'saveBytes',params:{name:'check.pub',filter:'f',extension:'pub',base64:'AAH/'}}";
        Check((await Host(save)).Value<bool>("ok")&&File.ReadAllBytes(host.Saved).SequenceEqual(new byte[]{0,1,255}),"確認ファイルを保存できません。");
        Check(!(await Host(save)).Value<bool>("ok"),"確認ファイルを上書きしました。");
        Check((await Host("{type:'host',id:5,action:'openSource',params:{file:'Views.cs',start:3,length:2}}")).Value<bool>("ok")&&host.Opened.EndsWith(@"Shop.Schema\Views.cs|3|2"),"ソースを開けません。");
        Check(!(await Host("{type:'host',id:6,action:'openSource',params:{file:'../Shop.slnx'}}")).Value<bool>("ok"),"Schema プロジェクトの外を開きました。");
        Check(!(await Host("{type:'host',id:8,action:'openSource',params:{file:'Program.cs',project:'Server'}}")).Value<bool>("ok"),"許していないプロジェクトを開きました。");
        Check(!(await Host("{type:'host',id:7,action:'openEverything'}")).Value<bool>("ok"),"知らない操作を受け入れました。");
        await Host("{type:'host',id:12,action:'remember',params:{name:'関係のある表だけ',value:true}}");
        Check((await Host("{type:'host',id:13,action:'recall'}"))["result"].Value<bool>("関係のある表だけ"),"画面の切り替えを覚えていません。");
        var made=await Host("{type:'host',id:9,action:'createHere',params:{name:'A',sample:'edgecase',rename:true,then:{view:'取り込み'}}}");
        Check(made.Value<string>("result")=="reopening"&&host.Created=="A|edgecase|True|取り込み","作る操作を渡せません。");
        Console.WriteLine("PASS: page protocol, cancellation, registered connections and files");
    }
    // エラーの窓を画面の外に出し、文・ボタン・押した結果を確かめる。
    private static void ErrorWindow(){
        int? chosen=-1;
        Window Show(string text,params string[] actions){
            Window window=null;
            window=new Window{
                Content=new SeamlessDbErrorPanel(text,actions,value=>{chosen=value;window.Close();}),SizeToContent=SizeToContent.WidthAndHeight,Left=-20000,Top=-20000,
                ShowActivated=false,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual
            };
            window.Show();
            window.UpdateLayout();
            return window;
        }
        T[] Find<T>(DependencyObject parent) where T:DependencyObject=>Enumerable.Range(0,System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent))
            .Select(index=>System.Windows.Media.VisualTreeHelper.GetChild(parent,index)).SelectMany(child=>(child is T found?new[]{found}:new T[0]).Concat(Find<T>(child))).ToArray();
        void Press(Button button)=>button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var error=Show("列「Id」の「ｇｇ」: 整数を入力してください。","入力を残して読み直す");
        var content=(FrameworkElement)error.Content;
        var buttons=Find<Button>(content).Where(button=>button.Content is string).ToArray();
        Check(Find<TextBox>(content).Single().Text.Contains("整数を入力")&&buttons.Select(button=>(string)button.Content).SequenceEqual(new[]{"入力を残して読み直す","閉じる"}),"エラーの窓の内容が違います。");
        if(Environment.GetEnvironmentVariable("SEAMLESS_ERROR_IMAGE") is{Length:>0} image){
            var picture=new System.Windows.Media.Imaging.RenderTargetBitmap((int)error.ActualWidth,(int)error.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
            picture.Render(error);
            var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(picture));
            using var file=File.Create(image);
            encoder.Save(file);
        }
        Press(buttons[0]);
        Check(chosen==0,"押した操作の番号が違います。");
        Press(Find<Button>((FrameworkElement)Show("閉じるだけ").Content).Single(button=>button.IsCancel));
        Check(chosen==null,"閉じただけなのに、操作を選んだことにしました。");
        var tall=Show(string.Join("\n",Enumerable.Repeat("とても長い誤りの行です。",400)));
        Check(tall.ActualHeight<600&&Find<Button>((FrameworkElement)tall.Content).Single(button=>button.IsCancel).TranslatePoint(new Point(0,0),tall).Y<tall.ActualHeight-20,"長い文で、ボタンが窓の外へ出ました。");
        tall.Close();
        Console.WriteLine("PASS: native error window");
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
