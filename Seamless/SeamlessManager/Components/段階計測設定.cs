namespace Seamless.Management.Components;

internal sealed class 段階計測設定{
    internal bool 計測ありか{
        get;
        set{
            field=value;
            if(!value){this.記録するか=false;}
        }
    }
    internal bool 記録するか{
        get;
        set{
            field=value;
            if(value){this.計測ありか=true;}
            else{this.採取を解除();}
        }
    }
    internal bool 出力を採取するか{get;set;}
    private QueryStageWhereSampleRequest? 絞り込み;
    private QueryStageJoinSampleRequest? 結合;
    private QueryStageOperatorSampleRequest? 演算;

    internal static string 段階名(QueryOptimizationStage 段階)=>表示文言.取得(実行計画ビュー.段階名(段階));
    internal string? 採取先{
        get{
            if(this.絞り込み is {} a){return 説明(a.Stage,a.NodeId,段階絞り込み流量.ポート名(a.Port));}
            if(this.結合 is {} b){return 説明(b.Stage,$"Join {b.JoinNumber}",段階結合流量.ポート名(b.Port));}
            if(this.演算 is {} c){return 説明(c.Stage,c.NodeId,表示文言.取得(c.Output?"出力":"入力"));}
            return null;
        }
    }
    private static string 説明(QueryOptimizationStage 段階,string ノード,string ポート)=>
        表示文言.取得("採取するポート · {0} / {1} / {2}",段階名(段階),ノード,ポート);

    internal void 指定(QueryStageWhereSampleRequest 値){this.ポートを解除();this.絞り込み=値;this.記録するか=true;}
    internal void 指定(QueryStageJoinSampleRequest 値){this.ポートを解除();this.結合=値;this.記録するか=true;}
    internal void 指定(QueryStageOperatorSampleRequest 値){this.ポートを解除();this.演算=値;this.記録するか=true;}
    internal void ポートを解除(){this.絞り込み=null;this.結合=null;this.演算=null;}
    internal void 採取を解除(){this.出力を採取するか=false;this.ポートを解除();}

    internal 段階採取 比較を開始(QueryOptimizationStage[]? 段階,bool ノード実測可能か){
        if(段階 is null||!this.記録するか){return default;}
        var 採取=new 段階採取(true,this.出力を採取するか,
            ノード実測可能か&&this.絞り込み is {} a&&段階.Contains(a.Stage)?a:null,
            ノード実測可能か&&this.結合 is {} b&&段階.Contains(b.Stage)?b:null,
            ノード実測可能か&&this.演算 is {} c&&段階.Contains(c.Stage)?c:null);
        this.採取を解除();
        return 採取;
    }
}

internal readonly record struct 段階採取(bool 記録するか,bool 出力を採取するか,
    QueryStageWhereSampleRequest? 絞り込み,QueryStageJoinSampleRequest? 結合,QueryStageOperatorSampleRequest? 演算){
    internal bool 採取失敗か(QueryOptimizationComparison? 比較)=>
        this.絞り込み is not null&&比較?.Executions.Any(項目=>項目.Replay?.WhereSamples is not null)!=true
        ||this.結合 is not null&&比較?.Executions.Any(項目=>項目.Replay?.JoinSamples is not null)!=true
        ||this.演算 is not null&&比較?.Executions.Any(項目=>項目.Replay?.OperatorSamples is not null)!=true;
}
