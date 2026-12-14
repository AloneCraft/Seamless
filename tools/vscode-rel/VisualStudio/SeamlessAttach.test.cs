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
    }
    private static async Task RunAsync(){
        var options=DebugLaunchOptions.TerminateOnStop;
        var count=0;
        string message=null;
        var ready=await SeamlessAttach.PrepareAsync(options,()=>{count++;return Task.FromResult(Data);},text=>{
            message=text;
            return Task.FromResult(true);
        });
        var first=ready[0];
        if(count!=2||ready.Count!=1||first.ProcessId!=129||first.LaunchOperation!=DebugLaunchOperation.AlreadyRunning||
            first.LaunchDebugEngineGuid!=DebuggerEngines.ManagedCoreEngine||first.LaunchOptions!=DebugLaunchOptions.DetachOnStop||
            !message.Contains("PID 129")||!message.Contains("顧客 v18")||!message.Contains("Debug-O2")||!message.Contains("mvid")||!message.Contains("hash")){
            throw new Exception("アタッチ設定の不一致");
        }
        Console.WriteLine("PASS: AlreadyRunning PID 129, ManagedCoreEngine, DetachOnStop");
        try{
            await SeamlessAttach.PrepareAsync(options,()=>Task.FromResult(Data),_=>Task.FromResult(false));
            throw new Exception("取消後に接続した");
        }
        catch(OperationCanceledException){Console.WriteLine("PASS: cancel");}
        count=0;
        try{
            await SeamlessAttach.PrepareAsync(options,()=>Task.FromResult(count++==0?Data:Data.Replace("01:00","01:01")),_=>Task.FromResult(true));
            throw new Exception("生成時刻の変化を見逃した");
        }
        catch(InvalidOperationException){Console.WriteLine("PASS: same PID after restart");}
        try{
            await SeamlessAttach.PrepareAsync(DebugLaunchOptions.NoDebug,()=>throw new Exception("接続情報を取得した"),_=>Task.FromResult(true));
            throw new Exception("デバッグなし起動を許可した");
        }
        catch(InvalidOperationException){Console.WriteLine("PASS: no debug");}
    }
}
