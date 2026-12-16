namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private readonly Dictionary<string,string> 一括選択表=new(StringComparer.Ordinal);
    private static string テーブル一覧ID(string ID)=>"table-data:"+ID;
    private bool テーブル一覧選択中か(string ID)=>this.選択作業文書ID==テーブル一覧ID(ID)&&
        !this.ロール表示か&&!this.設定表示か&&!this.利用者管理表示か&&!this.監査表示か&&!this.プロジェクト表示か;
    private bool テーブル一覧表示か=>this.選択DBID is{} ID&&this.テーブル一覧選択中か(ID);
    private static string リレーションシップID(string ID)=>"relationships:"+ID;
    private readonly HashSet<string> リレーションシップCSharp表示=new(StringComparer.Ordinal);
    private void リレーションシップ表示変更(string ID,bool ソースを表示){
        if(ソースを表示){this.リレーションシップCSharp表示.Add(ID);}
        else{this.リレーションシップCSharp表示.Remove(ID);}
    }
    private (string DB,(string 表,string 名前,long 回数) 項目)? ツリー関係選択;
    private void 図の関係選択を反映(string ID,(string 表,string 名前)? 項目){
        if(!this.リレーションシップ選択中か(ID)){return;}
        this.ツリー関係選択=項目 is{} 関係?(ID,(関係.表,関係.名前,(this.ツリー関係選択?.項目.回数??0)+1)):null;
        this.ツリーに表示する関係DB=項目 is null?null:ID;
        if(項目 is not null){
            var 状態=this.DBツリー状態(ID);
            状態.展開中か=true;
            状態.分類を開閉("",ツリー展開状態.関係分類,true);
            this.DBツリーのスキーマを初期表示(ID,状態);
        }
    }
    private Task ツリー関係選択Async(string ID,(string 表,string 名前) 項目)=>this.リレーションシップを開くAsync(ID,項目);
    private bool リレーションシップ選択中か(string ID)=>this.選択作業文書ID==リレーションシップID(ID)&&
        !this.ロール表示か&&!this.設定表示か&&!this.利用者管理表示か&&!this.監査表示か&&!this.プロジェクト表示か;
    private Task リレーションシップを開くAsync(string ID,(string 表,string 名前)? 項目=null)=>this.ノード選択処理Async(async 世代=>{
        if(!this.ノード選択中か(世代)||!this.文書一覧.ContainsKey(ID)){return;}
        this.文書を選ぶ(ID);
        this.選択作業文書ID=リレーションシップID(ID);
        this.図の関係選択を反映(ID,項目);
    },"リレーションシップの定義を読み込み中");
    private async Task<ツリー操作結果> リレーションシップ変更Async(文書状態 文書,string 表,ForeignKeyDesign[] 参照){
        if(this.編集できる文書(文書.DB.Id,out var 拒否) is null){return 拒否!;}
        if(文書.DB変更 is{Delete:true}){return new(表示文言.取得("このDBは削除予定です。"));}
        var 結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.ApplyRelationships(定義,表,参照));
        if(結果.案内 is null){await this.InvokeAsync(this.StateHasChanged);}
        return 結果;
    }
    private async Task<ツリー操作結果> リレーションシップ改名Async(文書状態 文書,string 表,string 旧名,string 名前){
        if(this.編集できる文書(文書.DB.Id,out var 拒否) is null){return 拒否!;}
        if(文書.DB変更 is{Delete:true}){return new(表示文言.取得("このDBは削除予定です。"));}
        var 結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.RenameRelationship(定義,表,旧名,名前));
        if(結果.案内 is null&&!結果.キャンセルか){
            this.図の関係選択を反映(文書.DB.Id,(表,名前));
            await this.InvokeAsync(this.StateHasChanged);
        }
        return 結果;
    }
    private async Task<ツリー操作結果> リレーション図位置変更Async(文書状態 文書,string 表,int X,int Y){
        if(this.編集できる文書(文書.DB.Id,out var 拒否) is null){return 拒否!;}
        await this.定義編集を同期Async(文書);
        var 結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.ApplyRelationshipPosition(定義,表,X,Y));
        if(結果.案内 is null){await this.InvokeAsync(this.StateHasChanged);}
        return 結果;
    }
    private async Task<ツリー操作結果> リレーション図表名変更Async(文書状態 文書,string 表,string 名前){
        if(文書.オブジェクト.SingleOrDefault(項目=>項目.Id==表&&項目.Kind=="Table") is not{} 対象){
            return new(表示文言.取得("テーブルがありません。"));
        }
        var 結果=await this.ツリー名前変更Async(文書.DB.Id,対象,名前,関係図から:true);
        await this.InvokeAsync(this.StateHasChanged);
        return 結果;
    }
    private async Task<ObjectDefinitionEdit> リレーション図列変更Async(string DBID,ツリー列編集要求 要求){
        var 結果=await this.ツリー列確定時Async(DBID,要求);
        await this.InvokeAsync(this.StateHasChanged);
        return 結果;
    }
    private IEnumerable<結果グリッド> 行変更表(string ID)=>this.対象文書一覧.Values.Where(文書=>文書.DBID==ID)
        .Select(文書=>this.対象画面.GetValueOrDefault(文書.ID)?.行データ).OfType<結果グリッド>().Where(表=>表.変更件数>0);
    private bool 単独行保存可能か(string ID)=>!this.操作中か&&!this.テーブル一覧選択中か(ID)&&this.行変更表(ID).Take(2).Count()<2;
    private static IEnumerable<CatalogObject> 一括編集対象(文書状態 文書)=>文書.オブジェクト
        .Where(項目=>項目.Kind is "Table" or "Set"&&文書.公開済みか(項目.Kind,項目.Id));
    private bool 一括表示表か(string ID,string 表)=>this.一括選択表.GetValueOrDefault(ID)==表;
    private Task テーブル一覧を開くAsync(string ID)=>this.ノード選択処理Async(async 世代=>{
        if(!this.ノード選択中か(世代)||!this.文書一覧.TryGetValue(ID,out var 文書)){return;}
        this.文書を選ぶ(ID);
        this.選択作業文書ID=テーブル一覧ID(ID);
        var 表一覧=一括編集対象(文書).ToArray();
        var 初期表=表一覧.FirstOrDefault(表=>this.一括表示表か(ID,表.Id))
            ??表一覧.FirstOrDefault(表=>表.Id==this.選択表名)??表一覧.FirstOrDefault();
        if(初期表 is not null){this.一括表示を切り替える(ID,初期表.Id);}
        else{this.一括選択表.Remove(ID);}
    },"テーブル一覧を読み込み中");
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
        if(表一覧.Any(表=>!表.変更取消可能か)){return;}
        foreach(var 表 in 表一覧){await 表.変更取消();}
    },"行の変更を取り消しています");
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
        結果グリッド.保存件数を確認(表一覧.Sum(表=>表.変更件数));
        var 変更=表一覧.Select(表=>表.保存する変更()).ToArray();
        foreach(var 表 in 表一覧){表.保存開始();}
        try{
            var 確定=await 結果グリッド.行変更を送信Async(this.管理操作,new(文書.DB.Name,文書.基準版,Guid.NewGuid(),変更.SelectMany(行=>行).ToArray()),this.寿命.Token);
            var 結果=await 結果グリッド.一括保存反映Async(表一覧,確定,変更);
            this.案内=結果.案内;
            this.操作音を通知(結果.警告か?"warning":"success");
        }catch(ManagementException error)when(error.Code=="OutcomeUnknown"){
            foreach(var 表 in 表一覧){表.保存結果不明(error.Message);}
            this.案内=error.Message;
            this.操作音を通知("warning");
        }catch(ManagementException error)when(error.Code=="SchemaMismatch"){
            foreach(var 表 in 表一覧){表.定義更新を通知();}
            throw;
        }finally{
            foreach(var 表 in 表一覧){表.保存終了();}
        }
    },"テーブルの行変更を保存中");
}
