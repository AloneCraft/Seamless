using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private bool DB一括適用対応か;
    private string? 適用バックアップ先,未公開DB読込エラー;
    private Task? 初回未公開DB読込;
    private bool 未公開DB読込済みか;
    private bool 未公開DB一覧使用可能か=>!this.DB一括適用対応か||this.未公開DB読込済みか;

    private async Task 初回未公開DBを読むAsync(){
        if(!this.DB一括適用対応か){return;}
        var 終了=this.寿命.Token;
        try{await this.未公開DBを読むAsync();}
        catch(OperationCanceledException) when(終了.IsCancellationRequested){}
        catch(Exception 例外) when(例外 is ManagementException||一覧通信エラーか(例外)){
            this.未公開DB読込エラー=例外.Message;
        }
    }

    private static bool 未公開DBか(CatalogDatabase DB)=>DB.Version==0&&!DB.IsSystem&&DB.DefinitionId.Length>0;
    private long 未公開DB取得番号;
    private async Task 未公開DBを読むAsync(){
        var 取得者=this.利用者?.Name;
        var 番号=++this.未公開DB取得番号;
        var 終了=this.寿命.Token;
        var 未公開=new Dictionary<string,CatalogDatabase>(StringComparer.Ordinal);
        long カーソル=0;
        while(true){
            Page<DraftSummary> ページ;
            try{ページ=await this.管理操作.UnpublishedDatabasesAsync(カーソル,終了);}
            catch(Exception 例外)when(this.旧一覧の取得失敗か(例外,取得者,番号!=this.未公開DB取得番号)){
                旧一覧の取得失敗を記録(例外);
                return;
            }
            if(番号!=this.未公開DB取得番号||終了.IsCancellationRequested||!this.一覧の取得者が現行か(取得者)){return;}
            foreach(var 下書き in ページ.Items){
                var 定義=下書き.Definition;
                var ID="db:"+定義.Id;
                未公開[ID]=new(ID,定義.Database,定義.Id,0,"",false);
            }
            if(!ページ.HasMore){break;}
            カーソル=ページ.NextCursor;
        }
        foreach(var 文書 in this.文書一覧.Values){
            if(未公開DBか(文書.DB)&&(文書.未確定操作 is not null||this.DBに未保管の変更があるか(文書))){未公開[文書.DB.Id]=文書.DB;}
        }
        var 公開件数=0;
        foreach(var DB in this.DB一覧){
            if(未公開DBか(DB)){
                if(!未公開.ContainsKey(DB.Id)){this.DB文書を外す(DB);}
            }else{
                公開件数++;未公開.Remove(DB.Id);
            }
        }
        if(公開件数!=this.DB一覧.Length||未公開.Count!=0){
            var 一覧=new CatalogDatabase[公開件数+未公開.Count];
            var 次=0;
            foreach(var DB in this.DB一覧){if(!未公開DBか(DB)){一覧[次++]=DB;}}
            未公開.Values.CopyTo(一覧,公開件数);
            this.DB一覧=一覧;
        }
        this.未公開DB読込済みか=true;
        this.未公開DB読込エラー=null;
    }

    private string DB表示名(CatalogDatabase DB)=>this.文書一覧.GetValueOrDefault(DB.Id)?.DB変更?.NewName??DB.Name;
    private string DBの言語名(CatalogDatabase DB){
        if(DB.IsSystem){return "システムDB";}
        var 文書=this.文書一覧.GetValueOrDefault(DB.Id);
        if(DB.HasRelationalSource||文書?.DB変更?.RelationalSource is not null||
            文書?.定義.Source.Files.Any(file=>SourceEditor.IsRelationalPath(file.Path))==true){
            return "rel";
        }
        return "C#";
    }
    private bool DB名が使えるか(CatalogDatabase? 対象,string 名前)=>
        this.未公開DB一覧使用可能か&&DatabaseDesigner.IsManagedDatabaseName(名前)&&
        !this.DB一覧.Any(DB=>DB.Id!=対象?.Id&&(DB.Name.Equals(名前,StringComparison.OrdinalIgnoreCase)||this.DB表示名(DB).Equals(名前,StringComparison.OrdinalIgnoreCase)));

    private async Task 新規DBを下書きに追加Async(string 名前){
        名前=名前.Trim();
        if(!this.DB名が使えるか(null,名前)||!this.権限があるか(名前,ManagementPermission.Edit)){
            this.案内=表示文言.取得(DatabaseDesigner.IsManagedDatabaseName(名前)?"DB名の重複・使用できない名前・権限を確認してください。":"DB名にはC#の名前空間とファイル名に使える名前を入力してください。");this.エラーか=true;return;
        }
        var 定義=DatabaseDesigner.EmptyManagedDatabase("db-"+Guid.NewGuid().ToString("N"),名前);
        定義=DatabaseDesigner.Apply(定義,new("Sample","",[new("Id","int",true)],[]));
        var DB=new CatalogDatabase("db:"+定義.Id,名前,定義.Id,0,"",false);
        this.文書一覧.Add(DB.Id,new(DB,null,new(定義,this.利用者!.Name,0,0,DateTimeOffset.UtcNow){DatabaseChange=new(null)},this.寿命.Token));
        this.DB一覧=[..this.DB一覧,DB];this.DB名編集中か=false;
        this.DBツリー状態(DB.Id).展開中か=true;
        await this.DBを開くAsync(DB.Id);
        this.案内=表示文言.取得("データベースを下書きに追加しました。");this.エラーか=false;
    }

    private void 未公開DB名を同期(文書状態 文書){
        var DB=文書.DB;
        if(!未公開DBか(DB)||DB.Name==文書.定義.Database||!ReferenceEquals(this.文書一覧.GetValueOrDefault(DB.Id),文書)){return;}
        var 更新=DB with{Name=文書.定義.Database};
        文書.DB情報を更新(更新);
        this.DB一覧=this.DB一覧.Select(項目=>項目.Id==DB.Id?更新:項目).ToArray();
    }

    private Task DB名前変更を下書きに追加Async(CatalogDatabase DB,string 名前)=>this.処理Async(async()=>{
        名前=名前.Trim();
        if(!this.DB名が使えるか(DB,名前)){
            throw new ManagementException("Validation",表示文言.取得(DatabaseDesigner.IsManagedDatabaseName(名前)?"DB名の重複・使用できない名前・権限を確認してください。":"DB名にはC#の名前空間とファイル名に使える名前を入力してください。"));
        }
        await this.DB文書を読み込むAsync(DB);
        var 文書=this.文書一覧[DB.Id];
        if(文書.未確定操作 is not null||文書.DB変更 is{Delete:true}){return;}
        var 修正後=await this.名前変更候補を確認Async(文書,DatabaseDesigner.PrepareManagedDatabase(文書.定義,名前));
        if(修正後 is null){return;}
        if(DB.Version==0){
            if(!this.権限があるか(名前,ManagementPermission.Edit)){throw new ManagementException("Permission",表示文言.取得("権限がありません。"));}
            文書.定義=修正後 with{Database=名前};
            this.未公開DB名を同期(文書);
        }else{
            文書.定義=修正後;
            文書.DB変更=DB.Name==名前?null:new(DB.Name,名前);
        }
        文書.プレビュー=null;this.DB名前変更ID=null;
        this.案内=表示文言.取得("DB名の変更を下書きに反映しました。");
    },"DB 名の変更を下書きに反映中",時計対象:DB.Name);

    private bool DB削除予定か(CatalogDatabase DB)=>this.文書一覧.TryGetValue(DB.Id,out var 文書)
        ?文書.DB変更 is{Delete:true}:DB.DeletionPending;

    private bool DLL不一致のDB削除を開けるか(CatalogDatabase DB)=>DB.HostCompatibilityError is not null&&
        !DB.IsSystem&&DB.DefinitionId.Length>0&&this.権限があるか(DB.Name,ManagementPermission.Edit)&&this.DB削除予定か(DB);

    private bool DB削除を下書きにできるか(CatalogDatabase DB)=>this.DB一括適用対応か&&!DB.IsSystem&&!DB.DeletionProtected&&DB.DefinitionId.Length>0
        &&this.権限があるか(DB.Name,DB.Version==0?ManagementPermission.Edit:ManagementPermission.Manage|ManagementPermission.Edit)
        &&this.文書一覧.GetValueOrDefault(DB.Id)?.未確定操作 is null;

    private Task DB削除を切り替えるAsync(CatalogDatabase DB)=>this.処理Async(async()=>{
        if(!this.DB削除を下書きにできるか(DB)){return;}
        var 選択世代=this.対象選択世代;
        var 場所=this.作業場所;
        if(DB.Version==0){
            // 別の画面で保管された下書きは、開いている文書の版が 0 でも保存先に存在する。
            var 保存済み=await this.管理操作.FindDraftAsync(DB.DefinitionId,this.寿命.Token);
            if(保存済み is not null&&this.文書一覧.TryGetValue(DB.Id,out var 編集中)&&!編集中.破棄前に照合できたか(保存済み)){
                編集中.競合した下書き=保存済み;
                throw new ManagementException("Conflict",表示文言.取得("保管済みの下書きが更新されました。差分を確認してください。"));
            }
            this.作業時計.段階を変更("paused",表示文言.取得("確認待ち"));
            if(!await this.スクリプト.InvokeAsync<bool>("confirm",this.寿命.Token,[表示文言.取得("「{0}」の下書きを破棄しますか？",DB.Name)])){return;}
            this.作業時計.段階を変更("running",表示文言.取得("DB の下書きを破棄中"));
            if(!await this.管理操作.DiscardUnpublishedDatabaseAsync(保存済み?.DiscardKey()??new(DB.DefinitionId,0),this.寿命.Token)){
                throw new ManagementException("Conflict","下書きを破棄できませんでした。DB 一覧を更新してください。");
            }
            this.未公開DB取得番号++;
            this.DB文書を外す(DB);
            this.DB一覧=this.DB一覧.Where(項目=>項目.Id!=DB.Id).ToArray();
            this.案内=表示文言.取得("未公開DBの下書きを破棄しました。");
            return;
        }
        await this.DB文書を読み込むAsync(DB);
        var 文書=this.文書一覧[DB.Id];
        var 変更前=文書.DB変更;
        if(文書.DB変更 is{Delete:true} 削除){
            文書.DB変更=削除.NameBeforeDeletion is{} 名前?new(DB.Name,名前):null;
        }else{
            this.ツリーの入力を確認(文書);
            if(this.対象文書一覧.Values.Any(項目=>項目.DBID==DB.Id&&項目.データ編集中か)){
                throw new ManagementException("Validation",表示文言.取得("行の編集を保存するか取り消してからDBを削除してください。"));
            }
            文書.DB変更=new(DB.Name,Delete:true){NameBeforeDeletion=文書.DB変更?.NewName};
        }
        try{
            var 保存=await this.下書き保管本体Async(文書);
            文書.管理ソースの下書きを反映(保存);
        }catch{文書.DB変更=変更前;throw;}
        文書.プレビュー=null;
        if(選択世代==this.対象選択世代&&場所==this.作業場所){this.文書を選ぶ(DB.Id);}
        this.案内=表示文言.取得(文書.DB変更 is{Delete:true}?"DBの削除を下書きに追加しました。":"DBの削除予定を取り消しました。");
    },DB.Version==0?"DB の下書きを破棄中":"削除予定を保存中","delete-draft:"+DB.Id,DB.Name);

    private async Task DB適用完了時Async(文書状態 文書,OperationInfo 結果){
        this.適用バックアップ先=結果.BackupPath;
        var DB=文書.DB;
        if(結果.PublishedVersion is{} 公開版){
            var 現在名=結果.Database;
            if(文書.定義.Kind==DefinitionKind.Database&&this.DB確認時ビルド対応か){
                var 残り=await this.管理操作.FindDraftAsync(文書.定義.Id,this.寿命.Token);
                var 公開=await this.管理操作.GetDefinitionAsync(文書.定義.Id,this.寿命.Token);
                if(文書.未確定操作 is not{} 要求||要求.OperationId!=結果.Id||公開.Version<公開版||
                    公開.Version==公開版&&公開.AppliedDraftRevision is{} 改訂&&改訂!=要求.DraftRevision){
                    throw new InvalidOperationException("適用した版を確認できません。適用結果を再照会してください。");
                }
                文書.公開後の下書きを照合(公開,残り);
                現在名=公開.Database;
            }else{文書.公開完了(公開版,文書.未確定操作?.DraftRevision);}
            if(文書.定義.Kind==DefinitionKind.Database){
                文書.DB情報を更新(DB with{Name=現在名,Version=文書.公開版,ArtifactHash=文書.公開成果物ハッシュ});
                if(DB.Name!=現在名){
                    this.開いた管理ソース.Remove(DB.Id);
                    if(this.利用者 is{} 利用者){this.利用者=利用者 with{Grants=利用者.Grants.Select(許可=>許可.Database==DB.Name?許可 with{Database=現在名}:許可).ToArray()};}
                    this.公開項目読込番号.Remove(DB.Id);this.登録関数一覧.Remove(DB.Id);
                }
            }
            await this.更新Async();
            this.案内=表示文言.取得("変更を公開しました · v")+公開版;
        }else if(文書.DB変更 is{Delete:true}){
            this.DB文書を外す(DB);
            await this.更新Async();
            this.案内=表示文言.取得("データベースを削除しました。");
        }else{throw new InvalidOperationException(表示文言.取得("公開版を確認できませんでした。"));}
        if(結果.Error is{} 警告){this.案内=警告;this.エラーか=true;}
    }

    private void DB文書を外す(CatalogDatabase DB){
        if(this.DB文書読込中.Remove(DB.Id,out var 読込中)){読込中.取消.Cancel();}
        foreach(var 項目 in this.対象文書一覧.Values.Where(項目=>項目.DBID==DB.Id).ToArray()){
            this.タブ順序.削除(項目.ID);this.対象文書一覧.Remove(項目.ID);this.対象画面.Remove(項目.ID);
        }
        foreach(var ID in this.関数定義文書.Where(項目=>項目.Value.DB.Id==DB.Id).Select(項目=>項目.Key).ToArray()){this.関数定義文書.Remove(ID);}
        if(this.文書一覧.Remove(DB.Id,out var 文書)){
            this.DB比較欄.Remove((文書,false));this.DB比較欄.Remove((文書,true));
            if(this.スキーマ比較欄?.定義.Id==文書.定義.Id){this.スキーマ比較欄=null;}
        }
        this.DBツリー画面.Remove(DB.Id);this.DBツリー一覧.Remove(DB.Id);this.ツリー操作一覧.Remove(DB.Id);
        this.表示状態復元待ちDB.Remove(DB.Id);this.一括選択表.Remove(DB.Id);this.リレーションシップCSharp表示.Remove(DB.Id);
        this.選択DBタブ.Remove(DB.Id);this.クエリ入力一覧.Remove(DB.Id);
        this.公開項目読込番号.Remove(DB.Id);this.登録関数一覧.Remove(DB.Id);this.公開DB一覧.Remove(DB.Id);this.開いた管理ソース.Remove(DB.Id);
        if(this.選択DBID==DB.Id){this.選択DBID=null;this.選択作業文書ID=null;}
    }
}
