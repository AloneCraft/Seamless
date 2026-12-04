namespace Seamless.Database.Gateway.Hosting;

internal sealed class 前景クエリの活動{
    private readonly object 排他制御=new();
    private int 前景処理数;
    private 校正リース? 校正中のリース;
    private TaskCompletionSource? 空き状態を待つ処理;
    private TaskCompletionSource? 校正終了を待つ処理;
    private long 前景処理を終えた回数;
    internal event Action? 前景処理の終了通知;
    internal long 終了した前景処理の回数=>Interlocked.Read(ref this.前景処理を終えた回数);

    internal IDisposable 前景クエリを始める(){
        lock(this.排他制御){
            this.前景処理数++;
            this.校正中のリース?.中断する();
        }
        return new 前景処理のリース(this);
    }

    internal 校正リース? 校正を開始できるか(bool 中断できるか=true){
        lock(this.排他制御){
            if(this.前景処理数!=0||this.校正中のリース is not null){return null;}
            return this.校正中のリース=new(this,中断できるか);
        }
    }

    internal void 校正を中断する(){lock(this.排他制御){this.校正中のリース?.中断する();}}

    internal Task 校正の終了を待つ(CancellationToken 取消トークン){
        lock(this.排他制御){
            if(this.校正中のリース is null){return Task.CompletedTask;}
            return (this.校正終了を待つ処理??=new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(取消トークン);
        }
    }

    internal async Task 前景処理が終わるまで待つ(CancellationToken 取消トークン){
        while(true){
            Task 一時保存先;
            lock(this.排他制御){
                if(this.前景処理数==0&&this.校正中のリース is null){return;}
                一時保存先=(this.空き状態を待つ処理??=new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await 一時保存先.WaitAsync(取消トークン).ConfigureAwait(false);
        }
    }

    private void 空き状態を通知する(){
        if(this.前景処理数!=0||this.校正中のリース is not null){return;}
        var 一時保存先=this.空き状態を待つ処理;
        this.空き状態を待つ処理=null;
        一時保存先?.TrySetResult();
    }

    private sealed class 前景処理のリース(前景クエリの活動 活動の所有元):IDisposable{
        private 前景クエリの活動? 活動の所有元=活動の所有元;

        public void Dispose(){
            var 校正活動=Interlocked.Exchange(ref this.活動の所有元,null);
            if(校正活動 is not null){
                lock(校正活動.排他制御){
                    if(--校正活動.前景処理数!=0){return;}
                    Interlocked.Increment(ref 校正活動.前景処理を終えた回数);
                    校正活動.空き状態を通知する();
                }
                校正活動.前景処理の終了通知?.Invoke();
            }
        }
    }

    internal sealed class 校正リース(前景クエリの活動 活動の所有元,bool 中断できるか):IAsyncDisposable{
        private readonly CancellationTokenSource 取消要求元=new();
        private Task? 取消トークン;
        private bool 終了中か;

        internal CancellationToken 中断トークン=>this.取消要求元.Token;

        internal void 中断する(){
            if(中断できるか&&!this.終了中か){this.取消トークン??=this.取消要求元.CancelAsync();}
        }

        public async ValueTask DisposeAsync(){
            Task? 一時保存先;
            lock(活動の所有元.排他制御){
                if(this.終了中か){return;}
                this.終了中か=true;
                一時保存先=this.取消トークン;
            }
            try{
                if(一時保存先 is not null){await 一時保存先.ConfigureAwait(false);}
            }finally{
                this.取消要求元.Dispose();
                lock(活動の所有元.排他制御){
                    活動の所有元.校正中のリース=null;
                    var 待機元=活動の所有元.校正終了を待つ処理;
                    活動の所有元.校正終了を待つ処理=null;
                    待機元?.TrySetResult();
                    活動の所有元.空き状態を通知する();
                }
            }
        }
    }
}
