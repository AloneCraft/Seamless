using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.VisualStudio.ProjectSystem.Debug;
using Microsoft.VisualStudio.ProjectSystem.VS.Debug;
namespace Seamless.VisualStudio;
internal static class AttachTests{
    private const string Data="{\"processId\":129,\"creationUtc\":\"2026-12-14T01:00:00Z\",\"instanceId\":\"instance\",\"version\":18,\"database\":\"顧客\",\"isTest\":true,\"configuration\":\"Debug-O2\",\"moduleVersionId\":\"mvid\",\"bundleHash\":\"hash\"}";
    public static void Main(string[] libraries){
        AppDomain.CurrentDomain.AssemblyResolve+=(_,eventArgs)=>{
            var file=new AssemblyName(eventArgs.Name).Name+".dll";
            foreach(var folder in libraries){
                var path=Path.Combine(folder,file);
                if(File.Exists(path)){return Assembly.LoadFrom(path);}
            }
            return null;
        };
        RunAsync().GetAwaiter().GetResult();
        CheckBuildProperties();
        Seamless.Rel.Editor.RelationalWorkspaceEditTests.RunAsync().GetAwaiter().GetResult();
    }
    private static void CheckBuildProperties(){
        const string attach="SeamlessAttach";
        const uint build=0x10000;
        const uint debug=build|0x80000;
        const string server=@"Server\Server.csproj";
        const string client=@"Client\Client.csproj";
        static bool Skip(string profile,uint flags,params object[] startup){
            var properties=SeamlessAttachBuild.BuildProperties(profile,flags,startup,@"F:\開発\見本.slnx",@"F:\開発\Server\Server.csproj");
            if(properties.Count==0){return false;}
            if(properties.Count!=1||properties["BuildDependsOn"]!=""){throw new Exception("アタッチ時のビルド設定が不正です。");}
            return true;
        }
        if(!Skip(attach,debug,server)||Skip(attach,build,server)||Skip(attach,0,server)||Skip("Project",debug,server)||
            Skip(attach,debug,client)||Skip(attach,debug,server,client)||Skip(attach,debug)||Skip(attach,debug,@"別\Server.csproj")){
            throw new Exception("アタッチ以外のビルドまで省略したか、アタッチ用の事前ビルドが残っています。");
        }
        var startup=new object[]{@"Shop.Server\Shop.Server.csproj"};
        var generated=SeamlessAttachBuild.BuildProperties(attach,debug,startup,@"F:\開発\Shop.slnx",@"F:\開発\Shop.Server\Shop.Server.csproj");
        if(!generated.ContainsKey("BuildDependsOn")){throw new Exception("生成した Server のアタッチ時にビルドが残っています。");}
        Console.WriteLine("PASS: skip pre-build only for the selected Server attach profile");
    }
    private static async Task RunAsync(){
        var options=DebugLaunchOptions.TerminateOnStop;
        var count=0;
        var attached=0;
        Task Attach(int pid,DateTime created){
            if(count!=2||pid!=129||created!=new DateTime(2026,12,14,1,0,0,DateTimeKind.Utc)){throw new Exception("アタッチ先が違います。");}
            attached++;
            return Task.CompletedTask;
        }
        Task Reject(int pid,DateTime created)=>throw new Exception("無効な対象に接続しました。");
        string message=null;
        var ready=await SeamlessAttach.PrepareAsync(options,()=>{count++;return Task.FromResult(Data);},text=>{
            message=text;
            return Task.FromResult(true);
        },Attach);
        if(count!=2||ready.Count!=0||attached!=1||
            !message.Contains("PID 129")||!message.Contains("顧客 v18")||!message.Contains("Debug-O2")||!message.Contains("mvid")||!message.Contains("hash")||
            !message.Contains("DLL を入れ替えません")||!message.Contains("他の処理も停止します")){
            throw new Exception("アタッチ設定の不一致");
        }
        Console.WriteLine("PASS: attach once to verified PID 129, no additional launch");
        try{
            await SeamlessAttach.PrepareAsync(options,()=>Task.FromResult(Data),_=>Task.FromResult(false),Reject);
            throw new Exception("取消後に接続した");
        }
        catch(OperationCanceledException){Console.WriteLine("PASS: cancel");}
        count=0;
        try{
            await SeamlessAttach.PrepareAsync(options,()=>Task.FromResult(count++==0?Data:Data.Replace("01:00","01:01")),_=>Task.FromResult(true),Reject);
            throw new Exception("生成時刻の変化を見逃した");
        }
        catch(InvalidOperationException){Console.WriteLine("PASS: same PID after restart");}
        try{
            await SeamlessAttach.PrepareAsync(options,()=>Task.FromResult(Data.Replace("creationUtc","missing")),_=>throw new Exception("作成日時なしで確認に進んだ"),Reject);
            throw new Exception("作成日時なしで接続した");
        }
        catch(InvalidDataException){Console.WriteLine("PASS: missing process creation time");}
        try{
            await SeamlessAttach.PrepareAsync(DebugLaunchOptions.NoDebug,()=>throw new Exception("接続情報を取得した"),_=>Task.FromResult(true),Reject);
            throw new Exception("デバッグなし起動を許可した");
        }
        catch(InvalidOperationException){Console.WriteLine("PASS: no debug");}
    }
}
