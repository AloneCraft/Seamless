namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private readonly Dictionary<string,string> 一括選択表=new(StringComparer.Ordinal);
    private static string テーブル一覧ID(string ID)=>"table-data:"+ID;
    private bool テーブル一覧選択中か(string ID)=>this.選択作業文書ID==テーブル一覧ID(ID)&&
        !this.ロール表示か&&!this.設定表示か&&!this.利用者管理表示か&&!this.監査表示か&&!this.プロジェクト表示か;
    private bool テーブル一覧表示か=>this.選択DBID is{} ID&&this.テーブル一覧選択中か(ID);
    private static string リレーションシップID(string ID)=>"relationships:"+ID;
    private bool リレーションシップ選択中か(string ID)=>this.選択作業文書ID==リレーションシップID(ID)&&
        !this.ロール表示か&&!this.設定表示か&&!this.利用者管理表示か&&!this.監査表示か&&!this.プロジェクト表示か;
    private Task リレーションシップを開くAsync(string ID)=>this.処理Async(async()=>{
        await this.DBを開くAsync(ID);
        if(this.選択DBID==ID&&this.文書一覧.ContainsKey(ID)){this.選択作業文書ID=リレーションシップID(ID);}
    });
    private async Task<ツリー操作結果> リレーションシップ変更Async(文書状態 文書,string 表,ForeignKeyDesign[] 参照){
        var 結果=await this.下書きを更新Async(文書,定義=>{
            var 元=DatabaseDesigner.Read(定義,表);
            return DatabaseDesigner.Apply(定義,元 with{ForeignKeys=参照});
        });
        if(結果.案内 is null){await this.InvokeAsync(this.StateHasChanged);}
        return 結果;
    }
    private IEnumerable<結果グリッド> 行変更表(string ID)=>this.対象文書一覧.Values.Where(文書=>文書.DBID==ID)
        .Select(文書=>this.対象画面.GetValueOrDefault(文書.ID)?.行データ).OfType<結果グリッド>().Where(表=>表.変更件数>0);
    private bool 単独行保存可能か(string ID)=>!this.操作中か&&!this.テーブル一覧選択中か(ID)&&this.行変更表(ID).Take(2).Count()<2;
    private static IEnumerable<CatalogObject> 一括編集対象(文書状態 文書)=>文書.オブジェクト
        .Where(項目=>項目.Kind is "Table" or "Set"&&文書.公開済みか(項目.Kind,項目.Id));
    private bool 一括表示表か(string ID,string 表)=>this.一括選択表.GetValueOrDefault(ID)==表;
    private Task テーブル一覧を開くAsync(string ID)=>this.処理Async(async()=>{
        await this.DBを開くAsync(ID);
        if(this.選択DBID!=ID||!this.文書一覧.TryGetValue(ID,out var 文書)){return;}
        this.選択作業文書ID=テーブル一覧ID(ID);
        var 表一覧=一括編集対象(文書).ToArray();
        var 初期表=表一覧.FirstOrDefault(表=>this.一括表示表か(ID,表.Id))
            ??表一覧.FirstOrDefault(表=>表.Id==this.選択表名)??表一覧.FirstOrDefault();
        if(初期表 is not null){this.一括表示を切り替える(ID,初期表.Id);}
        else{this.一括選択表.Remove(ID);}
    });
    private void 一括表示を切り替える(string ID,string? 表名){
        if(!this.テーブル一覧選択中か(ID)||!this.文書一覧.TryGetValue(ID,out var 文書)||
           一括編集対象(文書).FirstOrDefault(表=>表.Id==表名) is not{} 表){return;}
        this.一括選択表[ID]=表.Id;
        this.対象文書を取得(ID,表).データを開いたか=true;
    }
    private int 一括表の変更件数(string ID,string 表)=>this.対象文書一覧.Values
        .Where(文書=>文書.DBID==ID&&文書.対象?.Id==表&&文書.対象.Kind is "Table" or "Set")
        .Sum(文書=>this.対象画面.GetValueOrDefault(文書.ID)?.行データ?.変更件数??0);
    private Task 行変更を一括取消Async(string ID)=>this.処理Async(async()=>{
        if(!this.テーブル一覧選択中か(ID)){return;}
        var 表一覧=this.行変更表(ID).ToArray();
        if(表一覧.Any(表=>表.行確定中か)){return;}
        foreach(var 表 in 表一覧){await 表.変更取消();}
    });
    private Task 行変更を一括保存Async(string ID)=>this.処理Async(async()=>{
        if(!this.テーブル一覧選択中か(ID)||!this.文書一覧.TryGetValue(ID,out var 文書)||
           !this.行変更権限があるか(文書.DB.Name)){return;}
        var 表一覧=this.行変更表(ID).ToArray();
        if(表一覧.Length==0){return;}
        if(表一覧.Any(表=>!表.保存可能か||表.保存する版!=文書.基準版)){
            throw new ManagementException("Conflict",表示文言.取得("各テーブルの競合や公開版を確認してください。"));
        }
        if(表一覧.Length>1&&表一覧.Any(表=>表.取引なし表か)){
            throw new ManagementException("Unsupported",表示文言.取得("取引を通さない表は、複数テーブルと一緒に保存できません。"));
        }
        var 変更=表一覧.Select(表=>表.保存する変更()).ToArray();
        foreach(var 表 in 表一覧){表.保存開始();}
        try{
            var 確定=await this.管理操作.CommitRowsAsync(new(文書.DB.Name,文書.基準版,Guid.NewGuid(),変更.SelectMany(行=>行).ToArray()),this.寿命.Token);
            for(var 番号=0;番号<表一覧.Length;番号++){await 表一覧[番号].保存反映Async(確定,変更[番号].Length);}
            this.案内=表示文言.取得("{0} 行の変更を保存しました (v{1})。",確定.ChangedRows,確定.Version);
        }finally{
            foreach(var 表 in 表一覧){表.保存終了();}
        }
    });
}
