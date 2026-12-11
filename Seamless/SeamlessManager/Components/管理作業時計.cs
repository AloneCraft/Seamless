namespace Seamless.Management.Components;

internal sealed class 管理作業時計{
    internal event Action? 変更時;
    internal CancellationToken 終了{get;set;}
    internal long 受付番号{get;private set;}
    internal string? キー{get;private set;}
    internal string? 対象{get;private set;}
    internal string? 案内{get;private set;}
    internal string 状態{get;private set;}="idle";
    internal bool 実行中か=>this.状態 is "running" or "paused" or "unknown";
    internal long 経過ミリ秒=>this.実行中か?Environment.TickCount64-this.開始時刻:this.確定時間;
    /// <summary>サーバーから受け取った工程ごとの進み具合。作業が終われば(時計が消えれば)すぐ空になる。</summary>
    internal OperationProgress? 進捗{get;private set;}
    private long 開始時刻;
    private long 確定時間;

    internal IDisposable? 開始(string キー,string 案内,string? 対象){
        if(this.実行中か){return null;}
        this.受付番号++;
        this.開始時刻=Environment.TickCount64;
        this.確定時間=0;
        this.キー=キー;
        this.対象=対象;
        this.進捗=null;
        this.段階を変更("running",案内);
        return new 受付(this,this.受付番号);
    }

    internal void 段階を変更(string 状態,string? 案内){
        this.案内=案内;
        this.状態=状態;
        if(状態=="idle"){this.進捗=null;}
        this.変更時?.Invoke();
    }

    /// <summary>進み具合を更新する。作業が終わったあとに遅れて届いた分は捨てる。</summary>
    internal void 進捗を設定(OperationProgress? 値){
        if(!this.実行中か||値 is null){return;}
        this.進捗=値;
        this.変更時?.Invoke();
    }

    internal void 終了時(OperationState 結果,string? 案内=null){
        if(!this.実行中か||結果==OperationState.Running){return;}
        this.確定時間=this.経過ミリ秒;
        this.段階を変更(結果 switch{
            OperationState.Succeeded=>"succeeded",OperationState.Cancelled=>"cancelled",_=>"failed"
        },案内);
    }

    private sealed class 受付(管理作業時計 時計,long 番号):IDisposable{
        public void Dispose(){if(時計.受付番号==番号&&時計.実行中か){時計.段階を変更("idle",null);}}
    }
}
