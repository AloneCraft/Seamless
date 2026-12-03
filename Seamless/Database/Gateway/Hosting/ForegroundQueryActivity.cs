namespace Seamless.Database.Gateway.Hosting;

internal sealed class ForegroundQueryActivity{
    private readonly object gate=new();
    private int foreground;
    private CalibrationLease? calibration;
    private TaskCompletionSource? idleWaiter;
    private long completedForegroundPeriods;
    internal event Action? ForegroundBecameIdle;
    internal long CompletedForegroundPeriods=>Interlocked.Read(ref this.completedForegroundPeriods);

    internal IDisposable BeginQuery(){
        lock(this.gate){
            this.foreground++;
            this.calibration?.Interrupt();
        }
        return new QueryLease(this);
    }

    internal CalibrationLease? TryStartCalibration(){
        lock(this.gate){
            if(this.foreground!=0||this.calibration is not null){return null;}
            return this.calibration=new(this);
        }
    }

    internal async Task WaitForIdleAsync(CancellationToken cancellation){
        while(true){
            Task pending;
            lock(this.gate){
                if(this.foreground==0&&this.calibration is null){return;}
                pending=(this.idleWaiter??=new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await pending.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private void SignalIdle(){
        if(this.foreground!=0||this.calibration is not null){return;}
        var pending=this.idleWaiter;
        this.idleWaiter=null;
        pending?.TrySetResult();
    }

    private sealed class QueryLease(ForegroundQueryActivity owner):IDisposable{
        private ForegroundQueryActivity? owner=owner;

        public void Dispose(){
            var activity=Interlocked.Exchange(ref this.owner,null);
            if(activity is not null){
                lock(activity.gate){
                    if(--activity.foreground!=0){return;}
                    Interlocked.Increment(ref activity.completedForegroundPeriods);
                    activity.SignalIdle();
                }
                activity.ForegroundBecameIdle?.Invoke();
            }
        }
    }

    internal sealed class CalibrationLease(ForegroundQueryActivity owner):IAsyncDisposable{
        private readonly CancellationTokenSource source=new();
        private Task? cancellation;
        private bool closing;

        internal CancellationToken Token=>this.source.Token;

        internal void Interrupt(){
            if(!this.closing){this.cancellation??=this.source.CancelAsync();}
        }

        public async ValueTask DisposeAsync(){
            Task? pending;
            lock(owner.gate){
                if(this.closing){return;}
                this.closing=true;
                pending=this.cancellation;
            }
            try{
                if(pending is not null){await pending.ConfigureAwait(false);}
            }finally{
                this.source.Dispose();
                lock(owner.gate){owner.calibration=null;owner.SignalIdle();}
            }
        }
    }
}
