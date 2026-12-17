namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    // 接続文字列の履歴の鍵。画面の表示状態と同じ「インスタンス・利用者」ごと(外部DBの取り込みの決定2)。表示状態の保存先と認証中の利用者が一致するときだけ履歴を使う。
    private string? 外部接続履歴キー=>this.表示状態の保存先が同じか()?this.表示状態保存先?.キー.Replace("Seamless.Manager.Sidebar.v1.","Seamless.Manager.ExternalConnections.v1.",StringComparison.Ordinal):null;
    private bool 外部取り込みを開始できるか=>this.認証有効か&&this.外部取り込みできるか&&(this.Gateway公開カタログか||this.DB作成できるか);
    private Task 外部取り込み開始時Async()=>this.処理Async(()=>{
        if(!this.外部取り込みを開始できるか){this.案内=表示文言.取得("外部DBの取り込みには、DB作成の権限と、OS の所有者として開いた Manager が必要です。");this.エラーか=true;}
        else{this.外部取り込み表示か=true;}
        return Task.CompletedTask;
    },"外部DBの取り込み画面を開いています…");
    private Task 外部取り込み閉じる時Async(ExternalImportReport? 報告){
        this.外部取り込み表示か=false;
        if(報告 is null){return Task.CompletedTask;}
        return this.外部取り込み結果Async(報告,DBを開くか:false);
    }
    private Task 外部取り込み完了時Async(ExternalImportReport 報告)=>this.外部取り込み結果Async(報告,DBを開くか:true);
    private Task 外部取り込み結果Async(ExternalImportReport 報告,bool DBを開くか)=>this.処理Async(async()=>{
        this.外部取り込み表示か=false;
        await this.更新Async();
        if(DBを開くか&&this.DB一覧.FirstOrDefault(DB=>DB.DefinitionId==報告.DefinitionId) is{} DB){
            await this.DBを開くAsync(DB.Id);
            var ツリー=this.DBツリー状態(DB.Id);
            ツリー.展開中か=true;
            this.DBツリーのスキーマを初期表示(DB.Id,ツリー);
        }
        this.案内=報告.DraftRevision is{} 版
            ?表示文言.取得("外部DBの定義を「{0}」の下書き r{1} として取り込みました。",報告.Database,版)
            :表示文言.取得("外部DBを「{0}」として取り込みました。",報告.Database);
    },報告.DraftRevision is not null?(DBを開くか?"取り込んだ下書きを開くため、DB 一覧を更新中":"DB 一覧に取り込んだ下書きを反映中")
        :(DBを開くか?"取り込んだ DB を開くため、DB 一覧を更新中":"DB 一覧に取り込み結果を反映中"),時計対象:報告.Database);
}
