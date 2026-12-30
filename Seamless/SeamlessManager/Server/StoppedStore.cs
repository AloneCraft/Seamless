namespace Seamless.Management.Server;

/// <summary>
/// 停止中の DB は、開くのにも閉じるのにも1秒以上かかる。画面は1つの一覧のために続けて何度も読むので、読み終えた後も短い間だけ開いたままにする。
/// 長くつかむと、F5 の起動やほかの画面を待たせる。
/// </summary>
internal static class StoppedStore{
    private static readonly TimeSpan keepOpen=TimeSpan.FromSeconds(1);
    // ほかの画面が読み終えるのを待つ。起動した Server がつかんでいるときは、待たずに終わる。
    private static readonly TimeSpan waitForReaders=TimeSpan.FromSeconds(10);
    private static readonly Lock gate=new();
    private static Kept? kept;
    private static Task closing=Task.CompletedTask;
    private sealed record Kept(string Root,InProcessManagementHost Host){
        internal Timer? Expiry{get;set;}
    }
    internal static bool CanKeep(string? method)=>method is "applicationStatus" or "sourceChanges" or "status" or "info" or "databases" or "definition" or "schemas" or "objects" or "functions" or "objectDetails" or "readRows" or "serverHealth";
    internal static async Task<T> UseAsync<T>(string root,Func<IManagementOperations,Task<T>> action,CancellationToken cancellation){
        var (current,closed)=Take();
        // 混んだディスクでは閉じるのに何秒もかかる。自分が閉じている間は、時間で諦めない。
        await closed.ConfigureAwait(false);
        if(current is not null&&current.Root!=root){
            current.Host.Dispose();
            current=null;
        }
        var host=current?.Host??await InProcessManagementHost.OpenWhenFreeAsync(root,waitForReaders,cancellation).ConfigureAwait(false);
        T result;
        try{result=await action(host).ConfigureAwait(false);}
        catch(ManagementException){
            // 版が合わないなどの断りでは、DB は開いたまま使える。
            Keep(root,host);
            throw;
        }catch{
            host.Dispose();
            throw;
        }
        Keep(root,host);
        return result;
    }
    /// <summary>開いたままの DB を閉じ、閉じ終わるまで待つ。</summary>
    internal static void Release(){
        var (current,closed)=Take();
        current?.Host.Dispose();
        closed.GetAwaiter().GetResult();
    }
    private static (Kept? Current,Task Closed) Take(){
        lock(gate){
            var taken=(kept,closing);
            kept?.Expiry?.Dispose();
            kept=null;
            closing=Task.CompletedTask;
            return taken;
        }
    }
    private static void Keep(string root,InProcessManagementHost host){
        var next=new Kept(root,host);
        lock(gate){
            kept=next;
            next.Expiry=new(static state=>{
                var expired=(Kept)state!;
                lock(gate){
                    // 次の要求が先に取っていれば、閉じるのはその要求の役目になる。
                    if(!ReferenceEquals(kept,expired)){return;}
                    expired.Expiry!.Dispose();
                    kept=null;
                    closing=Task.Run(expired.Host.Dispose);
                }
            },next,keepOpen,Timeout.InfiniteTimeSpan);
        }
    }
}
