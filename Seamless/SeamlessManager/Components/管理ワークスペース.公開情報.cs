namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private bool Gateway下書き対応か;
    private bool GatewaySQL実行履歴対応か;
    private string? 公開一覧読込エラー;
    private async Task 公開カタログ監視Async(CancellationToken cancellation){
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
        try{
            while(await timer.WaitForNextTickAsync(cancellation)){
                if(this.操作中か||!this.認証有効か){continue;}
                if(await this.公開カタログを照合Async()&&!this.破棄済みか){await this.InvokeAsync(this.StateHasChanged);}
            }
        }catch(OperationCanceledException)when(cancellation.IsCancellationRequested){}
    }
    private async Task<bool> 公開カタログを照合Async(){
        var 取得者=this.利用者?.Name;
        long? 番号=null;
        try{
            番号=await this.公開一覧を更新Async(強制か:this.公開一覧読込エラー is not null);
            if(番号 is null){return false;}
            foreach(var db in this.DB一覧){
                if(!this.一覧が現行か(番号.Value)||!this.一覧の取得者が現行か(取得者)){return false;}
                if(this.公開DB一覧.ContainsKey(db.Id)){await this.公開DBを読むAsync(db,一覧番号:番号);}
            }
            if(!this.一覧が現行か(番号.Value)||!this.一覧の取得者が現行か(取得者)){return false;}
            this.公開一覧読込エラー=null;
        }catch(Exception error)when(this.旧一覧の取得失敗か(error,取得者,番号 is{} 旧番号&&!this.一覧が現行か(旧番号))){
            旧一覧の取得失敗を記録(error);
            return false;
        }catch(Exception error)when(error is ManagementException||一覧通信エラーか(error)){
            this.公開一覧読込エラー=error.Message;
            if(error is ManagementException{Code:"Authentication" or "Permission"}){
                this.認証有効か=false;this.反映済み一覧番号=++this.一覧要求番号;this.次ページがあるか=false;
                foreach(var db in this.DB一覧){this.DB文書を外す(db);}
                this.DB一覧=[];
            }
        }
        return true;
    }
    private readonly Dictionary<string,公開DB表示状態> 公開DB一覧=new(StringComparer.Ordinal);
    private bool 公開情報表示か(string ID)=>this.公開DB一覧.ContainsKey(ID)&&!this.権限があるか(this.公開DB一覧[ID].DB.Name,ManagementPermission.Edit);
    private async Task 公開DBを読むAsync(CatalogDatabase DB,CancellationToken 取消=default,long? 一覧番号=null){
        if(!取消.CanBeCanceled){取消=this.寿命.Token;}
        if(!this.権限があるか(DB.Name,ManagementPermission.View)){throw new ManagementException("Permission",表示文言.取得("権限がありません。"));}
        if(一覧番号 is null&&this.公開DB一覧.TryGetValue(DB.Id,out var 既存)&&既存.DB==DB){return;}
        var 要求=this.公開項目読込開始(DB.Id);
        var スキーマ=new List<string>();var 一覧=new List<CatalogObject>();var 版=this.カタログ版;long 次=0;
        while(true){
            var 頁=await this.管理操作.SchemasAsync(new(DB.Id,版,次),取消);
            取消.ThrowIfCancellationRequested();
            if(!this.公開項目読込中か(DB,要求,一覧番号)){return;}
            foreach(var 項目 in 頁.Items){if(項目.Name.Length>0){スキーマ.Add(項目.Name);}}
            版=頁.VersionToken;
            if(スキーマ.Count>8192){throw new ManagementException("Limit","公開カタログの表示件数が上限を超えています。");}
            if(!頁.HasMore){break;}
            次=頁.NextCursor;
        }
        次=0;
        while(true){
            var 頁=await this.管理操作.ObjectsAsync(new(DB.Id,版,次),取消);
            取消.ThrowIfCancellationRequested();
            if(!this.公開項目読込中か(DB,要求,一覧番号)){return;}
            一覧.AddRange(頁.Items);
            if(一覧.Count>8192){throw new ManagementException("Limit","公開カタログの表示件数が上限を超えています。");}
            if(!頁.HasMore){break;}
            次=頁.NextCursor;
        }
        // 表だけを取得済みにすると、登録クエリの通信失敗後に開き直しても再取得されない。
        await this.登録関数を読むAsync(DB,取消,一覧番号,new(DB,版,スキーマ.ToArray(),一覧.ToArray()));
    }
    private CatalogObject[] 公開ツリー項目(公開DB表示状態 文書)=>[..文書.オブジェクト,..this.登録関数一覧.GetValueOrDefault(文書.DB.Id,[]).Select(関数=>new CatalogObject("registered:"+関数.Target.DefinitionId,関数.Name,"","RegisteredFunction",""))];
    private bool 文書は未適用か(対象文書状態 文書){if(this.公開情報表示か(文書.DBID)){return false;}return this.対象の定義文書(文書).未適用か;}
    private bool 行変更権限があるか(string DB)=>this.権限があるか(DB,ManagementPermission.WriteRows)||this.権限があるか("*",ManagementPermission.View|ManagementPermission.Execute|ManagementPermission.Edit|ManagementPermission.Validate|ManagementPermission.Apply|ManagementPermission.Manage);
    private bool 公開メニュー操作か(管理対象 対象,string ID){
        if(!this.公開情報表示か(対象.ID)){return true;}
        return ID is "DB表示上" or "DB表示下" or "DB表示既定" or "開く" or "更新" or "表データ" or "登録関数データ" or "前のタブ" or "次のタブ" or "閉じる" or "ロール" or "設定" or "利用者" or "監査";
    }
    private void 公開対象を開く(string ID,CatalogObject 項目)=>this.公開対象を選ぶ(ID,項目,null);
    private void 公開対象を選ぶ(string ID,CatalogObject 項目,string? 表示){
        var 関数=this.登録関数一覧.GetValueOrDefault(ID,[]).FirstOrDefault(関数=>"registered:"+関数.Target.DefinitionId==項目.Id);
        var 文書=this.対象文書を取得(ID,項目,関数:関数);
        文書.表示="データ";
        文書.公開表示=表示??"データ";
        this.作業文書を選ぶ(文書.ID);
    }
    private ブラウザー保存文書? 公開文書参照(対象文書状態 対象){
        var DB=this.公開DB一覧[対象.DBID].DB;if(!this.権限があるか(DB.Name,ManagementPermission.View)){return null;}
        var 定義=DB.DefinitionId;var 版=DB.Version;var 成果物=DB.ArtifactHash;
        if(対象.登録関数か){定義=対象.関数!.Target.DefinitionId;版=対象.関数.Version;成果物=対象.関数.ArtifactHash;}
        var 種類=対象.対象?.Kind??"Database";var 表示="データ";if(対象.対象 is null){表示="DB情報";}if(対象.スキーマか){種類="Schema";}
        var 参照=new ブラウザー保存文書(DB.Id,DB.Version,DB.ArtifactHash,定義,版,成果物,"",種類,対象.対象?.Id??"",対象.スキーマ??対象.対象?.Schema??"",表示){PublishedOnly=true};
        try{参照.検証();return 参照;}catch(InvalidOperationException){this.文書保存診断="版と成果物を確認できない文書は復元情報に含めません。";return null;}
    }
    private async Task<(CatalogObject? 対象,string? スキーマ,FunctionSummary? 関数)?> 公開復元対象を読むAsync(CatalogDatabase DB,ブラウザー保存文書 参照){
        if(this.権限があるか(DB.Name,ManagementPermission.Edit)){this.文書復元案内.Add("公開文書の表示権限が変わりました。対象を選び直してください。");return null;}
        await this.公開DBを読むAsync(DB);
        if(!this.文書復元を続けられるか()||!this.復元対象を確認(DB,参照)){return null;}
        if(!this.公開DB一覧.TryGetValue(DB.Id,out var 公開)||公開.DB!=DB){this.文書復元案内.Add("保存された文書の対象が見つからないため、復元しませんでした。");return null;}
        FunctionSummary? 関数=null;CatalogObject? 対象=null;string? スキーマ=null;
        if(参照.Kind=="RegisteredFunction"){
            関数=this.登録関数一覧.GetValueOrDefault(DB.Id,[]).SingleOrDefault(関数=>関数.Target.DefinitionId==参照.DefinitionId&&"registered:"+関数.Target.DefinitionId==参照.ObjectId&&関数.Version==参照.Version&&関数.ArtifactHash==参照.ArtifactHash);
            if(関数 is null){this.文書復元案内.Add("定義版・成果物または下書きが変わった文書は復元しませんでした。");return null;}
        }else if(参照.DefinitionId!=DB.DefinitionId||参照.Version!=DB.Version||参照.ArtifactHash!=DB.ArtifactHash){this.文書復元案内.Add("定義版・成果物または下書きが変わった文書は復元しませんでした。");return null;}
        if(参照.Kind=="Schema"){
            if(!公開.スキーマ.Contains(参照.Schema,StringComparer.Ordinal)){this.文書復元案内.Add("保存された文書の対象が見つからないため、復元しませんでした。");return null;}スキーマ=参照.Schema;
        }else if(参照.Kind!="Database"){
            対象=this.公開ツリー項目(公開).SingleOrDefault(項目=>項目.Id==参照.ObjectId&&項目.Kind==参照.Kind&&項目.Schema==参照.Schema);
            if(対象 is null){this.文書復元案内.Add("保存された文書の対象が見つからないため、復元しませんでした。");return null;}
        }
        return(対象,スキーマ,関数);
    }
}
