using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

namespace Seamless.Management.Server;

internal sealed class 公開結合校正ワーカー:IDisposable{
    private static readonly TimeSpan クエリごとの校正時間上限=TimeSpan.FromSeconds(60);
    private readonly ManagementStore 管理ストア;
    private readonly ConcurrentDictionary<string,byte> 待機中の定義=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string,long> 受付世代=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string 定義ID,string ObjectId),(long 待機開始時の利用期間,校正周回 処理する周回)> 待機解除後の再試行=new();
    private readonly Channel<校正周回> 校正待ちキュー=Channel.CreateUnbounded<校正周回>(new(){SingleReader=true});
    private readonly CancellationTokenSource 停止要求=new();
    private readonly Task 処理タスク;

    internal 公開結合校正ワーカー(ManagementStore 管理ストア,Func<string,CancellationToken,公開校正対象[]> 対象を探す,
        Func<公開校正対象,TimeSpan,CancellationToken,Task<公開結合校正試行?>> 校正を測定する){
        this.管理ストア=管理ストア;
        this.管理ストア.公開校正を予約したとき+=this.校正を予約する;
        this.管理ストア.前景クエリの活動状態.前景処理の終了通知+=this.中断した校正を再予約する;
        this.処理タスク=Task.Run(()=>this.校正を処理するAsync(対象を探す,校正を測定する,this.停止要求.Token));
    }

    private void 校正を予約する(string 対象の定義ID){
        this.受付世代.AddOrUpdate(対象の定義ID,1,static(_,直前の値)=>checked(直前の値+1));
        if(this.待機中の定義.TryAdd(対象の定義ID,0)){this.校正待ちキュー.Writer.TryWrite(new(対象の定義ID,0,null));}
    }

    private void 中断した校正を再予約する(){
        var 完了した利用期間=this.管理ストア.前景クエリの活動状態.終了した前景処理の回数;
        foreach(var 項目記録 in this.待機解除後の再試行){
            if(完了した利用期間>項目記録.Value.待機開始時の利用期間&&this.待機解除後の再試行.TryRemove(項目記録)){this.校正待ちキュー.Writer.TryWrite(項目記録.Value.処理する周回);}
        }
    }

    private async Task 校正を処理するAsync(Func<string,CancellationToken,公開校正対象[]> 対象を探す,
        Func<公開校正対象,TimeSpan,CancellationToken,Task<公開結合校正試行?>> 校正を測定する,CancellationToken 取消){
        try{
            foreach(var 識別子 in this.管理ストア.公開校正対象の定義一覧()){this.校正を予約する(識別子);}
            await foreach(var 校正作業 in this.校正待ちキュー.Reader.ReadAllAsync(取消).ConfigureAwait(false)){
                var 処理中の定義ID=校正作業.定義ID;
                try{
                    await this.管理ストア.前景クエリの活動状態.前景処理が終わるまで待つ(取消).ConfigureAwait(false);
                    if(校正作業.校正候補 is null){
                        this.待機中の定義.TryRemove(処理中の定義ID,out _);
                        var 受付世代=this.受付世代[処理中の定義ID];
                        foreach(var グループ in 対象を探す(処理中の定義ID,取消).GroupBy(校正対象=>校正対象.ObjectId,StringComparer.Ordinal)){
                            this.校正待ちキュー.Writer.TryWrite(new(処理中の定義ID,受付世代,グループ.ToArray()));
                        }
                        continue;
                    }
                    if(校正作業.受付時の世代!=this.受付世代[処理中の定義ID]){continue;}
                    var 校正対象=校正作業.校正候補[校正作業.次の候補位置];
                    var 利用期間=this.管理ストア.前景クエリの活動状態.終了した前景処理の回数;
                    var 校正試行=await 校正を測定する(校正対象,クエリごとの校正時間上限,取消).ConfigureAwait(false);
                    if(校正試行 is{State:公開結合校正の状態.中断}||校正試行 is null){
                        this.待機解除後の再試行[(処理中の定義ID,校正対象.ObjectId)]=(利用期間,校正作業);
                        this.中断した校正を再予約する();
                    }else if(校正作業.次の候補位置+1<校正作業.校正候補.Length){
                        // 他のクエリの待ち行列の後ろから、次の一箇所を評価する。
                        this.校正待ちキュー.Writer.TryWrite(校正作業 with{次の候補位置=校正作業.次の候補位置+1});
                    }
                }catch(Exception 例外) when(!取消.IsCancellationRequested){
                    Trace.TraceError("公開ビューのバックグラウンド校正に失敗しました。DB={0} {1}",処理中の定義ID,例外);
                }
            }
        }catch(OperationCanceledException) when(取消.IsCancellationRequested){}
    }

    public void Dispose(){
        this.管理ストア.公開校正を予約したとき-=this.校正を予約する;
        this.管理ストア.前景クエリの活動状態.前景処理の終了通知-=this.中断した校正を再予約する;
        this.校正待ちキュー.Writer.TryComplete();
        this.停止要求.Cancel();
        try{this.処理タスク.GetAwaiter().GetResult();}finally{this.停止要求.Dispose();}
    }

    private sealed record 校正周回(string 定義ID,long 受付時の世代,公開校正対象[]? 校正候補,int 次の候補位置=0);
}
