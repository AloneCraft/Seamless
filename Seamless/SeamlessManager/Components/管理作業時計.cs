namespace Seamless.Management.Components;

internal sealed class 管理作業時計{
    internal event Action? 変更時;
    internal CancellationToken 終了{get;set;}
    internal long 受付番号{get;private set;}
    internal string? キー{get;private set;}
    internal string? 対象{get;private set;}
    internal string? 案内{get;private set;}
    internal string 状態{get;private set;}="idle";
    internal bool 実行中か=>this.状態!="idle";
    internal long 経過ミリ秒=>this.実行中か?Environment.TickCount64-this.開始時刻:0;
    /// <summary>サーバーから受け取った工程ごとの進み具合。作業が終われば(時計が消えれば)すぐ空になる。</summary>
    internal OperationProgress? 進捗{get;private set;}
    private long 開始時刻;

    internal IDisposable? 開始(string キー,string 案内,string? 対象){
        if(this.実行中か){return null;}
        this.受付番号++;
        this.開始時刻=Environment.TickCount64;
        this.キー=キー;
        this.対象=対象;
        this.進捗=null;
        this.段階を変更("running",案内);
        return new 受付(this);
    }

    internal void 段階を変更(string 状態,string? 案内){
        this.案内=案内;
        this.状態=状態;
        if(状態=="idle"){this.進捗=null;}
        this.変更時?.Invoke();
    }

    /// <summary>進み具合を更新する。作業が終わったあとに遅れて届いた分は捨てる。</summary>
    internal void 進捗を設定(OperationProgress? 値){
        if(!this.実行中か){return;}
        if(this.進捗 is null&&値 is null){return;}
        this.進捗=値;
        this.変更時?.Invoke();
    }

    private sealed class 受付(管理作業時計 時計):IDisposable{
        public void Dispose()=>時計.段階を変更("idle",null);
    }
}
