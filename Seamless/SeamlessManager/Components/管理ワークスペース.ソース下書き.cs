namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private (文書状態 文書,Definition 定義)? ソース反映基準;
    private async Task ソース成果物取込後Async(ImportedSourceBuild 成果物){
        var 下書き=await this.管理操作.GetDraftAsync(成果物.Build.DefinitionId,this.寿命.Token);
        await this.ソース下書き反映後Async(下書き);
        var 文書=this.全定義文書.Single(候補=>候補.定義.Id==成果物.Build.DefinitionId);
        if(!文書.成果物を選択(成果物)){throw new ManagementException("Conflict","取り込んだ成果物と表示中の下書きが異なります。再検査してください。");}
        if(文書.未適用か&&this.現在のDBタブ(文書)!=DBタブ.REL定義){this.DB表示変更時(文書.DB.Id,DBタブ.定義);}
        this.プロジェクト表示か=false;
        this.案内=表示文言.取得(文書.未適用か?"成果物を選択しました。DB画面で検証結果を確認できます。":"定義と成果物が公開版と一致");
    }
    private async Task ソース下書き反映前Async(string ID){
        if(this.処理中数>0||this.コマンド?.実行中か==true||this.表入力中か){
            throw new ManagementException("Busy","実行中の操作、または入力中のテーブル編集を確定してから反映してください。");
        }
        var 文書=this.全定義文書.FirstOrDefault(候補=>候補.定義.Id==ID);
        if(文書 is null){return;}
        await this.定義編集を同期Async(文書);
        if(文書.未確定操作 is not null){throw new ManagementException("Busy","適用操作の結果を確認してください。");}
        if(文書.未保管か){await this.同期済み下書きを保管Async(文書);}
        if(文書.未保管か){throw new ManagementException("Conflict","保管中の追加入力を確認してから反映してください。");}
        this.ソース反映基準=(文書,文書.定義.Freeze());
    }
    private async Task ソース下書き反映後Async(Draft 下書き){
        var 定義=下書き.Definition.Freeze();
        var 基準=this.ソース反映基準;
        var 既存=基準?.文書??this.全定義文書.FirstOrDefault(候補=>候補.定義.Id==定義.Id);
        DefinitionVersion? 公開=null;
        if(下書き.BaseVersion>0){公開=await this.管理操作.GetDefinitionAsync(下書き.Definition.Id,this.寿命.Token);}
        var DB=既存?.DB;
        if(DB is null&&公開 is null){DB=new("db:"+定義.Id,定義.Database,定義.Id,0,"",false);}
        if(DB is null){
            long カーソル=0;var 版="";
            while(true){
                var ページ=await this.管理操作.DatabasesAsync(カーソル,版,this.寿命.Token);
                DB=ページ.Items.FirstOrDefault(候補=>候補.DefinitionId==下書き.Definition.Id||公開?.Definition.Kind==DefinitionKind.Query&&候補.Name==公開.Database);
                if(DB is not null||!ページ.HasMore){break;}
                カーソル=ページ.NextCursor;版=ページ.VersionToken;
            }
        }
        if(DB is null){throw new ManagementException("NotFound","反映先DBの一覧を更新してください。");}
        // 公開版やDB一覧を待つ間に届いた入力も、差し替えの直前に統合する。
        var 関数か=公開?.Definition.Kind==DefinitionKind.Query;
        var 現在=関数か?this.関数定義文書.GetValueOrDefault(定義.Id):this.文書一覧.GetValueOrDefault(DB.Id);
        if(既存!=現在||既存 is not null&&(既存.定義.Id!=定義.Id||既存.下書き版>下書き.Revision)){
            throw new ManagementException("Conflict","反映先の文書が切り替わりました。下書きを確認してください。");
        }
        if(基準 is{} 開始時){
            定義=SourceWorkspace.MergeDefinitions(開始時.定義,定義,開始時.文書.定義);
        }else if(既存?.未保管か==true){
            throw new ManagementException("Conflict","反映先に未保管の変更があります。下書きを確認してください。");
        }
        if(関数か){this.関数定義文書[定義.Id]=new(DB,公開,下書き){定義=定義};}
        else{this.文書一覧[DB.Id]=new(DB,公開,下書き,this.寿命.Token){定義=定義};}
        if(!this.DB一覧.Any(候補=>候補.Id==DB.Id)){this.DB一覧=[..this.DB一覧,DB];}
        this.タブ順序.追加(DB.Id);this.文書を選ぶ(DB.Id);
        this.プロジェクト表示か=false;
        this.案内=表示文言.取得("{0} · 下書き r{1}に反映しました。",DB.Name,下書き.Revision);
    }
}
