namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private readonly Dictionary<string,対象文書状態> 対象文書一覧=new(StringComparer.Ordinal);
    private readonly Dictionary<string,文書状態> 関数定義文書=new(StringComparer.Ordinal);
    private readonly Dictionary<string,FunctionSummary[]> 登録関数一覧=new(StringComparer.Ordinal);
    private readonly Dictionary<string,対象文書ビュー> 対象画面=new(StringComparer.Ordinal);
    private string? 選択作業文書ID;
    private string? 共有描画方式;
    private void 計画描画方式を記憶(string 方式)=>this.共有描画方式=方式;
    private bool 資源計測対応か;
    private long 対象選択世代;
    private IEnumerable<文書状態> 全定義文書=>this.文書一覧.Values.Concat(this.関数定義文書.Values);
    private bool DBに変更があるか(string ID){
        if(this.DBツリー画面.GetValueOrDefault(ID)?.未保存か is true||this.対象文書一覧.Values.Any(文書=>文書.DBID==ID&&文書.編集中か)){return true;}
        if(this.公開情報表示か(ID)){return false;}
        return this.文書一覧.GetValueOrDefault(ID)?.未適用か is true||this.関数定義文書.Values.Any(文書=>文書.DB.Id==ID&&文書.未適用か);
    }
    private static long? 適用前の版(文書状態 文書){if(文書.未適用か&&文書.下書き版>0){return 文書.下書き版;}return null;}
    private bool DBに未保管の変更があるか(文書状態 文書){
        var ID=文書.DB.Id;
        return 文書.未保管か||this.DBツリー画面.GetValueOrDefault(ID)?.未保存か is true||
            this.対象文書一覧.Values.Any(対象=>対象.DBID==ID&&対象.編集中か)||
            this.関数定義文書.Values.Any(関数=>関数.DB.Id==ID&&関数.未保管か);
    }
    private string DB行の保存状態(文書状態 文書){
        var ID=文書.DB.Id;
        if(this.DBに未保管の変更があるか(文書)){return "未保管の変更";}
        if(this.関数定義文書.Values.Any(関数=>関数.DB.Id==ID&&関数.未適用か)){return "下書き · 稼働DBへ未適用";}
        if(文書.未適用か){return 文書.状態;}
        if(this.開いた管理ソース.Contains(ID)){return "編集中・変更なし";}
        return 文書.状態;
    }
    private string 対象の保存状態(文書状態 文書){if(this.対象文書一覧.Values.Any(対象=>対象.定義ID==文書.定義.Id&&対象.編集中か)){return "未保管の変更";}return 文書.状態;}
    private Task 対象表示を開くAsync(string ID,string 名前,string 表示){
        var 対象=this.公開情報表示か(ID)?this.公開ツリー項目(this.公開DB一覧[ID]):
            this.文書一覧.TryGetValue(ID,out var 文書)?this.ツリーオブジェクト(文書):[];
        var 項目=対象.FirstOrDefault(値=>値.Id==名前);
        return 項目 is null?Task.CompletedTask:this.ツリー項目選択時(ID,項目,表示:表示);
    }
    private Task 対象タブを開くAsync(対象文書状態 文書,string 表示){
        if(this.対象画面.TryGetValue(文書.ID,out var 画面)){return 画面.表示変更時Async(表示);}
        文書.表示=表示;return Task.CompletedTask;
    }
    private 対象文書状態? 現在対象文書{get{if(this.選択作業文書ID is{} ID&&this.対象文書一覧.TryGetValue(ID,out var 文書)){return 文書;}return null;}}
    private 文書状態 対象の定義文書(対象文書状態 対象){if(対象.登録関数か){return this.関数定義文書[対象.定義ID];}return this.文書一覧[対象.DBID];}
    private Definition? クエリのビルド用公開DB(文書状態 文書)=>
        文書.定義.Kind==DefinitionKind.Query&&this.権限があるか(文書.DB.Name,ManagementPermission.View)
            &&this.権限があるか(文書.DB.Name,ManagementPermission.Edit)
            ?this.文書一覧.GetValueOrDefault(文書.DB.Id)?.公開定義:null;
    private 対象文書状態 対象文書を取得(string DBID,CatalogObject? 対象=null,string? スキーマ=null,FunctionSummary? 関数=null){
        var 定義ID=this.文書一覧.GetValueOrDefault(DBID)?.定義.Id;if(this.公開情報表示か(DBID)){定義ID=this.公開DB一覧[DBID].DB.DefinitionId;}if(定義ID is null){throw new ManagementException("NotFound",表示文言.取得("データベースがありません。"));}if(関数?.Target.Origin==FunctionOrigin.RegisteredEntry){定義ID=関数.Target.DefinitionId;}
        var DB文書か=対象 is null&&スキーマ is null;
        対象文書状態? 文書=null;
        if(DB文書か){
            this.対象文書一覧.TryGetValue(DBID,out 文書);
            if(文書 is not null&&!文書.一致するか(DBID,定義ID,null,null)){throw new InvalidOperationException("DB文書の識別子と定義が一致しません。");}
        }else{
            foreach(var 候補 in this.対象文書一覧.Values){
                if(候補.一致するか(DBID,定義ID,対象,スキーマ)){文書=候補;break;}
            }
        }
        if(文書 is null){
            文書=new(DBID,定義ID,対象,スキーマ,DB文書か?DBID:null);this.対象文書一覧.Add(文書.ID,文書);
        }
        文書.関数=関数;return 文書;
    }
    private void 作業文書を選ぶ(string ID){
        if(!this.対象文書一覧.TryGetValue(ID,out var 対象)){return;}
        this.文書を選ぶ(対象.DBID);this.選択作業文書ID=対象.ID;
        this.ツリー所属選択中か=対象.対象 is null;this.選択スキーマ名=対象.スキーマ??対象.対象?.Schema??"";
        if(対象.対象?.Kind is "Table" or "Set"){this.選択表名=対象.対象.Id;this.実行問い合わせ=null;}
        else if(対象.対象 is not null){this.選択表名=null;}
        this.タブ順序.追加(ID);
    }
    private void 対象を文書で開く(CatalogObject 項目,string 表示="データ"){
        if(this.選択DBID is not{} ID||!this.文書一覧.ContainsKey(ID)&&!this.公開情報表示か(ID)){return;}
        var 対象=this.対象文書を取得(ID,項目);var 初回=!this.タブ順序.順序.Contains(対象.ID);
        this.作業文書を選ぶ(対象.ID);
        if(項目.Kind is "Table" or "View" or "ScalarFunction" or "TableFunction" or "Property"&&表示=="構造"){this.左の構造を開く(ID,項目);}
        else if(初回){対象.表示=表示;}
    }
    private FunctionSummary 登録関数を照合(string DBID,string 項目ID)=>this.登録関数を探す(DBID,項目ID)??throw 登録関数の変更エラー();
    private FunctionSummary? 登録関数を探す(string DBID,string 項目ID){
        const string 接頭辞="registered:";
        FunctionSummary? 一致=null;
        if(項目ID.StartsWith(接頭辞,StringComparison.Ordinal)&&this.登録関数一覧.TryGetValue(DBID,out var 一覧)){
            var ID=項目ID.AsSpan(接頭辞.Length);
            foreach(var 候補 in 一覧){
                if(!ID.SequenceEqual(候補.Target.DefinitionId)){continue;}
                if(一致 is not null){throw new InvalidOperationException("登録関数の識別子が重複しています。");}
                一致=候補;
            }
        }
        return 一致;
    }
    private static ManagementException 登録関数の変更エラー()=>new("CatalogChanged",表示文言.取得("登録関数が変更されました。選び直してください。"));
    private async Task 登録関数を開くAsync(string DBID,CatalogObject 項目,string? 表示=null,対象文書状態? 元=null){
        var 世代=++this.対象選択世代;
        var 取得者=this.利用者?.Name;
        if(!this.文書一覧.TryGetValue(DBID,out var 親)){throw new ManagementException("NotFound",表示文言.取得("データベースがありません。"));}
        var 関数=this.登録関数を照合(DBID,項目.Id);
        var 取得時一覧=this.登録関数一覧[DBID];
        bool 読込中か(){
            if(!this.ノード選択中か(世代)||!this.一覧の取得者が現行か(取得者)){return false;}
            if(!this.権限があるか(親.DB.Name,ManagementPermission.Edit)){throw new ManagementException("Permission",表示文言.取得("権限がありません。"));}
            if(this.文書一覧.GetValueOrDefault(DBID)!=親||this.登録関数一覧.GetValueOrDefault(DBID)!=取得時一覧&&this.登録関数を照合(DBID,項目.Id)!=関数){
                throw 登録関数の変更エラー();
            }
            return true;
        }
        if(!読込中か()){return;}
        if(!this.関数定義文書.ContainsKey(関数.Target.DefinitionId)){
            try{
                var 公開=await this.管理操作.GetDefinitionAsync(関数.Target.DefinitionId,this.寿命.Token);
                if(!読込中か()){return;}
                var 下書き=await this.管理操作.FindDraftAsync(関数.Target.DefinitionId,this.寿命.Token);
                if(!読込中か()){return;}
                this.関数定義文書[関数.Target.DefinitionId]=new(親.DB,公開,下書き);
            }catch(Exception 例外)when(this.旧一覧の取得失敗か(例外,取得者,!this.ノード選択中か(世代))){
                旧一覧の取得失敗を記録(例外);
                return;
            }
        }
        this.ツリー文書を選ぶ(DBID);
        var 文書=this.対象文書を取得(DBID,項目,関数:関数);this.作業文書を選ぶ(文書.ID);
        await this.対象タブを開くAsync(文書,表示??文書.表示を引き継ぐ(元));
    }
    private async Task 登録関数表示時Async(管理対象 対象,string 表示){
        if(this.公開情報表示か(対象.ID)){
            if(表示!="データ"){throw new ManagementException("Permission",表示文言.取得("権限がありません。"));}
            var 公開項目=this.公開ツリー項目(this.公開DB一覧[対象.ID]).Single(項目=>項目.Id==対象.表);this.公開対象を開く(対象.ID,公開項目);return;
        }
        var 項目=this.ツリーオブジェクト(this.文書一覧[対象.ID]).Single(項目=>項目.Id==対象.表);
        await this.登録関数を開くAsync(対象.ID,項目,表示);
    }
    // 一覧の版が同じでも登録クエリは変わる。DB ごとに最後に開始した読み取りだけを採用する。
    private readonly Dictionary<string,long> 公開項目読込番号=new(StringComparer.Ordinal);
    private long 公開項目連番;
    private (long 番号,string? 取得者) 公開項目読込開始(string ID)=>(this.公開項目読込番号[ID]=++this.公開項目連番,this.利用者?.Name);
    // 一覧の順序が変わると、同じ DB の次の読込が始まる前にも旧一覧の応答が届く。
    private bool 公開項目読込中か(CatalogDatabase DB,(long 番号,string? 取得者) 要求,long? 一覧番号){
        if(this.公開項目読込番号.GetValueOrDefault(DB.Id)!=要求.番号||一覧番号 is{} 世代&&!this.一覧が現行か(世代)){return false;}
        if(this.破棄済みか||要求.取得者!=this.利用者?.Name||!this.権限があるか(DB.Name,ManagementPermission.View)){
            throw new ManagementException("Permission",表示文言.取得("権限がありません。"));
        }
        return true;
    }
    private async Task 登録関数を読むAsync(CatalogDatabase DB,CancellationToken 取消=default,long? 一覧番号=null,公開DB表示状態? 公開=null){
        if(!取消.CanBeCanceled){取消=this.寿命.Token;}
        var 要求=this.公開項目読込開始(DB.Id);
        try{
            List<FunctionSummary>? 一覧=null;long 次=0;var 版=公開?.カタログ版??"";
            while(true){
                var 頁=await this.管理操作.QueriesAsync(new(DB.Id,版,次),取消);
                取消.ThrowIfCancellationRequested();
                if(!this.公開項目読込中か(DB,要求,一覧番号)){return;}
                if(一覧 is null&&!頁.HasMore){
                    FunctionSummary[] 結果=頁.Items.Length==0?[]:new FunctionSummary[頁.Items.Length];
                    for(var i=0;i<結果.Length;i++){結果[i]=要約(頁.Items[i]);}
                    反映(結果);
                    return;
                }
                一覧??=new(頁.Items.Length);
                foreach(var 項目 in 頁.Items){一覧.Add(要約(項目));}
                if(!頁.HasMore){反映(一覧.ToArray());return;}
                次=頁.NextCursor;版=頁.VersionToken;
            }
        }catch(ManagementException 例外)when(例外.Code=="Unsupported"){
            取消.ThrowIfCancellationRequested();
            if(this.公開項目読込中か(DB,要求,一覧番号)){反映([]);}
        }
        void 反映(FunctionSummary[] 関数){
            if(公開 is not null){this.公開DB一覧[DB.Id]=公開;}
            this.登録関数一覧[DB.Id]=関数;
        }
        FunctionSummary 要約(DefinitionSummary 項目)=>new(new(FunctionOrigin.RegisteredEntry,DB.Id,項目.Definition.Id,項目.Definition.Id),
            項目.Definition.Id,"",項目.Version,項目.ArtifactHash,項目.Definition.WritesData){DeclaringType=項目.Definition.EntryType,EntryMember=項目.Definition.EntryMember};
    }
    private CatalogObject[] ツリーオブジェクト(文書状態 文書)=>[..文書.オブジェクト,
        ..(文書.DB.Version>0?DatabaseSystemObjects.Visible(this.権限があるか("*",ManagementPermission.Manage),
            this.権限があるか(文書.DB.Name,ManagementPermission.Manage)):[]),
        ..this.登録関数一覧.GetValueOrDefault(文書.DB.Id,[]).Select(関数=>new CatalogObject("registered:"+関数.Target.DefinitionId,関数.Name,"","RegisteredFunction",""))];
    private bool 対象公開済みか(対象文書状態 対象){if(対象.登録関数か||対象.対象?.Kind is "SystemView" or "SystemProperty"){return true;}return this.文書一覧[対象.DBID].公開済みか(対象.対象!.Kind,対象.対象.Id);}
    private Task 対象定義変更時Async(対象文書状態 対象,Definition 定義){
        var 文書=this.対象の定義文書(対象);
        文書.下書き定義を変更(Server.ExternalTransferService.PrepareImportedDefinition(定義));
        return Task.CompletedTask;
    }
    private readonly Dictionary<(文書状態 文書,bool RELか),変更ソース表示> DB比較欄=[];
    private 構造クラス表示? スキーマ比較欄;
    private async Task 比較編集後の処理Async(文書状態? 文書,Func<Task> 処理,string 待機案内,string? 時計キー=null,string? 時計対象=null,OperationProgress? 進捗=null){
        if(文書 is not null&&!await this.比較編集を待つAsync(文書)){return;}
        await this.処理Async(処理,待機案内,時計キー,時計対象,進捗);
    }
    private async Task<bool> 比較編集を待つAsync(文書状態 文書){
        if(this.DB比較欄.TryGetValue((文書,false),out var CSharp欄)&&!await CSharp欄.入力を待つAsync()){return false;}
        if(this.DB比較欄.TryGetValue((文書,true),out var REL欄)&&!await REL欄.入力を待つAsync()){return false;}
        return this.スキーマ比較欄 is not{} スキーマ欄||スキーマ欄.定義.Id!=文書.定義.Id||await スキーマ欄.入力を待つAsync();
    }
    private async Task<bool> 定義編集を同期Async(文書状態 文書,bool DBへ移動か=false){
        if(!await this.比較編集を待つAsync(文書)){
            if(DBへ移動か){return false;}
            throw new ManagementException("Validation",変更ソース表示.同期未確認の案内);
        }
        var 完了か=true;
        foreach(var 対象 in this.対象文書一覧.Values.Where(対象=>対象.定義ID==文書.定義.Id&&対象.編集中か)){
            if(this.対象画面.TryGetValue(対象.ID,out var 画面)&&await 画面.同期Async(DBへ移動か)){continue;}
            if(DBへ移動か){完了か=false;continue;}
            this.作業文書を選ぶ(対象.ID);
            throw new ManagementException("Validation",表示文言.取得("C#の入力を確認してください。"));
        }
        return 完了か;
    }
    private async Task SQL更新後Async(string DBID){
        var 選択済み表=this.対象画面.Where(項目=>this.対象文書一覧.GetValueOrDefault(項目.Key)?.DBID==DBID)
            .Select(項目=>項目.Value.行データ).OfType<結果グリッド>().Distinct().ToArray();
        foreach(var 表 in 選択済み表){await 表.SQL更新後の再読込Async();}
    }
    private void 作業文書を閉じる(string ID){
        this.タブ順序.削除(ID);
        if(this.対象文書一覧.TryGetValue(ID,out var 対象)){
            if(!this.タブ順序.順序.Any(キー=>this.対象文書一覧.GetValueOrDefault(キー)?.DBID==対象.DBID)&&
                this.文書一覧.TryGetValue(対象.DBID,out var 文書)){
                文書.生成ソースを解放();
                if(this.定義の生成コード?.DBID==対象.DBID){this.定義の生成コードを閉じる時();}
                if(this.生成コード?.DBID==対象.DBID){this.生成コードを閉じる時();}
                this.対象生成取消?.Cancel();
                this.対象の生成コード=null;
            }
            if(対象.登録関数か){this.対象の定義文書(対象).生成ソースを解放();}
        }
        var 次=this.タブ順序.順序.LastOrDefault();
        if(次 is not null){this.作業文書を選ぶ(次);}else{this.選択作業文書ID=null;this.選択DBID=null;}
        this.案内=表示文言.取得("閉じた文書の作業はこの画面内に保持しています。");
    }
}
