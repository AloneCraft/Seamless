using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private readonly Dictionary<string,ツリー対象操作> ツリー操作一覧=new(StringComparer.Ordinal);

    // 左ツリーのメニュー(ボタン・右クリック・Shift+F10)に出す操作。作成は子ノードの末尾の新規行で行うため、メニューには出さない。
    // 見出し・DBは全ソース、分類・スキーマ・テーブル・ビュー・関数はその対象の生成コードを表示できる。
    // コマンドパレットの候補は、右クリックメニューとは別に絞り込む。
    private bool ツリーメニュー操作か(管理対象 対象,string ID){
        if(this.パレットか){return true;}
        if(ID is "ビルドソースコピー" or "プロジェクト保存"){return ビルドソースノードか(対象);}
        if(対象.種類=="DB"){return ID is "DB削除" or "全ソース" or "プロジェクト" or "プロジェクト保存" or "関係代数変換";}
        if(対象.種類=="分類"){return ID=="全ソース";}
        if(対象.種類 is "表" or "問い合わせ"){return ID is "対象コピー" or "対象削除" or "生成コード";}
        if(対象.種類=="スキーマ"){return ID is "生成コード" or "スキーマ削除";}
        if(対象.種類=="オブジェクト分類"){return ID=="生成コード";}
        return true;
    }

    private ツリー対象操作 ツリー操作(string DBID){
        if(!this.ツリー操作一覧.TryGetValue(DBID,out var 操作)){
            操作=new(){
                作成=(所属,分類,名前)=>this.ツリー作成Async(DBID,所属,分類,名前),
                表作成開始=所属=>{
                    if(this.編集できる文書(DBID,out var 拒否) is not{} 文書){return Task.FromResult(拒否!);}
                    this.表作成開始時(文書,所属);
                    return Task.FromResult(ツリー操作結果.成功);
                },
                リレーション作成開始=所属=>{
                    if(this.編集できる文書(DBID,out var 拒否) is not{} 文書){return Task.FromResult(拒否!);}
                    this.表作成開始時(文書,所属,リレーションか:true);
                    return Task.FromResult(ツリー操作結果.成功);
                },
                スキーマ作成=名前=>this.ツリースキーマ作成Async(DBID,名前),
                名前変更=(項目,名前)=>this.ツリー名前変更Async(DBID,項目,名前),
                名前と型を変更=(基準,名前,型)=>this.ツリー名前変更Async(DBID,基準.Object,名前,型,型編集基準:基準),
                変更取消=項目=>this.ツリー変更取消Async(DBID,項目),
                削除取消=(ID,種類)=>this.ツリー削除取消Async(DBID,ID,種類),
                コピー=項目=>this.ツリーコピーAsync(DBID,項目),
                削除=項目=>this.ツリー削除Async(DBID,項目),
                スキーマ削除=名前=>this.ツリースキーマ削除Async(DBID,名前),
            };
            this.ツリー操作一覧.Add(DBID,操作);
        }
        return 操作;
    }

    private 文書状態? 編集できる文書(string DBID,out ツリー操作結果? 拒否,bool メニューから=false){
        拒否=null;
        if(!this.文書一覧.TryGetValue(DBID,out var 文書)){拒否=new(表示文言.取得("DBの下書きを読み込んでから操作してください。"));return null;}
        // メニュー選択を包む処理1件は、このツリー操作自身の実行。
        var 編集処理中か=メニューから?this.処理中数>1||this.ソース下書き処理中か:this.操作中か;
        if(文書.未確定操作 is not null||!this.権限があるか(文書.DB.Name,ManagementPermission.Edit)||編集処理中か){拒否=new(表示文言.取得("現在この操作はできません。権限または実行中の操作を確認してください。"));return null;}
        return 文書;
    }

    private async Task<ツリー操作結果> 下書きを更新Async(文書状態 文書,Func<Definition,Definition> 変更,bool 名前を検査=false,(string Old,string New)? 改名=null){
        try{
            var 候補=変更(文書.定義);
            if(名前を検査){
                var 選択=await this.名前変更候補を確認Async(文書,候補,改名);
                if(選択 is null){return new(){キャンセルか=true};}
                候補=選択;
            }
            文書.下書き定義を変更(Server.ExternalTransferService.PrepareImportedDefinition(候補));
        }catch(ManagementException 例外){return new(例外.Message);}
        // 再描画は、操作したツリー部品からの未保存変更の通知で行う。
        return ツリー操作結果.成功;
    }

    private async Task<Definition?> 名前変更候補を確認Async(文書状態 文書,Definition 候補,(string Old,string New)? 改名=null){
        var 元=文書.定義;
        var 結果=Server.NameChangeBindings.Analyze(元,候補,new Server.RuntimeCompiler().CompileSchemaForEditing,改名);
        if(!結果.NeedsChoice){return 結果.Candidate;}
        var モジュール=this.モジュール??throw new ManagementException("Busy","確認画面の準備が完了してから再度操作してください。");
        var 選択=await モジュール.InvokeAsync<string>("名前参照確認",this.寿命.Token,this.根,結果.Short?.Preview,結果.Full?.Preview);
        if(選択 is not ("short" or "full")){return null;}
        if(!ReferenceEquals(元,文書.定義)||文書.未確定操作 is not null||!this.権限があるか(文書.DB.Name,ManagementPermission.Edit)){
            throw new ManagementException("Conflict","確認中に定義が変わりました。入力した名前のまま、もう一度確定してください。");
        }
        return (選択=="short"?結果.Short:結果.Full)?.Definition;
    }

    private async Task<ツリー操作結果> ツリー作成Async(string DBID,string 所属,string 分類,string 名前){
        if(this.編集できる文書(DBID,out var 拒否) is not{} 文書){return 拒否!;}
        ツリー操作結果 結果;
        if(分類=="Table"){
            結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.Apply(定義,new TableDesign(名前,所属,[new ColumnDesign("Id","int",true)],[])),名前を検査:true);
        }else if(分類=="Property"){
            結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.ApplyQuery(定義,new(名前,所属,DatabaseQueryKind.Property,[new("Value","int",false)],[],"int","return default;")),名前を検査:true);
        }else if(分類=="View"){
            結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.CreateStarterView(定義,名前,所属,新規ビュー本体,new Server.RuntimeCompiler().CompileSchemaForEditing),名前を検査:true);
        }else{
            結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.ApplyQuery(定義,new(名前,所属,DatabaseQueryKind.ScalarFunction,[new("Id","int",false)],[],"int","return default;")),名前を検査:true);
        }
        if(結果 is{案内:null,キャンセルか:false}){
            var 経路=所属.Length==0?名前:所属+"."+名前;
            var 項目=文書.オブジェクト.Single(対象=>対象.Id==経路);
            this.DBツリー状態(DBID).テーブルを開閉(項目.Id,true);
            await this.ツリー項目選択時(DBID,項目,新規か:true);
        }
        return 結果;
    }

    private async Task<ツリー操作結果> ツリースキーマ作成Async(string DBID,string 名前){
        if(this.編集できる文書(DBID,out var 拒否) is not{} 文書){return 拒否!;}
        var 結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.AddSchema(定義,名前),名前を検査:true);
        if(結果 is{案内:null,キャンセルか:false}){
            this.DBツリー状態(DBID).分類を開閉("",ツリー展開状態.スキーマ分類,true);
            await this.ツリースキーマ選択時(DBID,名前);
        }
        return 結果;
    }

    // 空のスキーマを下書きから消す。消したスキーマを開いている文書のタブは閉じる。
    private async Task<ツリー操作結果> ツリースキーマ削除Async(string DBID,string 名前,bool メニューから=false){
        if(this.編集できる文書(DBID,out var 拒否,メニューから) is not{} 文書){return 拒否!;}
        var 結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.RemoveSchema(定義,名前));
        if(結果.案内 is null){
            foreach(var 開いた文書 in this.対象文書一覧.Values.Where(項目=>項目.DBID==DBID&&項目.対象 is null&&項目.スキーマ==名前).ToArray()){this.作業文書を閉じる(開いた文書.ID);}
            if(this.選択DBID==DBID&&this.選択スキーマ名==名前){this.選択スキーマ名="";}
        }
        return 結果;
    }
    private async Task スキーマ削除をメニューから実行Async(管理対象 対象){
        var 結果=await this.ツリースキーマ削除Async(対象.ID,対象.スキーマ,メニューから:true);
        if(結果.案内 is{} 案内){this.案内=案内;this.エラーか=true;}
        await this.InvokeAsync(this.StateHasChanged);
    }

    private async Task<ツリー操作結果> ツリー名前変更Async(string DBID,CatalogObject 項目,string 名前,string? 変更後の型=null,bool 関係図から=false,ObjectDefinitionDesign? 型編集基準=null){
        if(項目.Kind=="Set"){return new(表示文言.取得("取引を通さない表の名前の変更・コピー・削除は、C#で編集してください。"),true);}
        if(this.編集できる文書(DBID,out var 拒否) is not{} 文書){return 拒否!;}
        await this.定義編集を同期Async(文書);
        var 結果=await this.下書きを更新Async(文書,定義=>{
            if(項目.Kind=="Table"){
                if(関係図から){return DatabaseDesigner.RenameRelationshipTable(定義,項目.Id,名前);}
                return DatabaseDesigner.Apply(定義,DatabaseDesigner.Read(定義,項目.Id) with{Name=名前,OriginalPath=項目.Id});
            }
            if(型編集基準 is not null&&変更後の型!=型編集基準.ReturnType){
                var 現在=DatabaseDesigner.ReadObjectDefinition(定義,項目);
                if(現在.ReturnType!=型編集基準.ReturnType){throw new ManagementException("Conflict",表示文言.取得("編集中に定義が変わりました。入力を取り消して開き直してください。"));}
                if(項目.Kind=="ScalarFunction"&&DatabaseDesigner.FunctionElementType(変更後の型!) is not null){
                    throw new ManagementException("Validation",表示文言.取得("レコードの集合を返すには、関数に結果列を追加してください。"));
                }
            }
            if(項目.Name!=名前){定義=DatabaseDesigner.RenameQuery(定義,項目.Id,名前,new Server.RuntimeCompiler().CompileSchemaForEditing(定義.Source));}
            if(変更後の型 is not null&&(型編集基準 is null||変更後の型!=型編集基準.ReturnType)){
                var 次の項目=DatabaseDesigner.Objects(定義).Single(候補=>候補.Schema==項目.Schema&&候補.Name==名前&&候補.Kind==項目.Kind);
                var 設計=DatabaseDesigner.ReadObjectDefinition(定義,次の項目);
                var 編集=DatabaseDesigner.ApplyObjectStructure(定義,設計,設計.Columns,設計.Parameters,変更後の型);
                if(!編集.Succeeded){throw new ManagementException("Validation",string.Join("\n",編集.Diagnostics.Select(診断=>診断.Message)));}
                定義=編集.Definition!;
            }
            return 定義;
        },名前を検査:true,改名:(項目.Id,項目.Schema.Length==0?名前:項目.Schema+"."+名前));
        if(結果.案内 is not null||結果.キャンセルか){return 結果;}
        var 次=文書.オブジェクト.Single(対象=>対象.Schema==項目.Schema&&対象.Name==名前);
        if(項目.Kind!="Table"){文書.問い合わせ改名を記録(項目.Id,次.Id);}
        foreach(var 開いた文書 in this.対象文書一覧.Values.Where(対象=>対象.DBID==DBID&&対象.対象?.Id==項目.Id&&対象.対象.Kind==項目.Kind)){開いた文書.対象=次;}
        var 状態=this.DBツリー状態(DBID);
        if(状態.テーブル展開中か(項目.Id)){状態.テーブルを開閉(項目.Id,false);状態.テーブルを開閉(次.Id,true);}
        if(!文書.定義.Source.Files.Any(ファイル=>ファイル.Path==文書.選択ファイル)){文書.選択ファイル=文書.定義.Source.Files[0].Path;}
        return 結果;
    }
    private Task<ツリー操作結果> ツリー変更取消Async(string DBID,CatalogObject 項目){
        if(this.編集できる文書(DBID,out var 拒否) is not{} 文書){return Task.FromResult(拒否!);}
        if(文書.公開時の項目(項目) is not{} 旧){return Task.FromResult(new ツリー操作結果("公開時の定義がありません。"));}
        string? 復元型=null;
        if(項目.Kind=="ScalarFunction"&&旧.Kind==項目.Kind&&旧.RecordType!=項目.RecordType){
            復元型=DatabaseDesigner.ReadObjectDefinition(文書.公開定義!,旧).ReturnType;
        }
        return this.ツリー名前変更Async(DBID,項目,旧.Name,復元型);
    }
    private Task<ツリー操作結果> ツリー削除取消Async(string DBID,string ID,string 種類){
        if(this.編集できる文書(DBID,out var 拒否) is not{} 文書){return Task.FromResult(拒否!);}
        if(文書.公開定義 is not{} 公開){return Task.FromResult(new ツリー操作結果("公開時の定義がありません。"));}
        return this.下書きを更新Async(文書,定義=>DatabaseDesigner.RestoreRemoved(定義,公開,ID,種類));
    }

    private Task<ツリー操作結果> ツリーコピーAsync(string DBID,CatalogObject 項目,bool メニューから=false){
        if(項目.Kind=="Set"){return Task.FromResult(new ツリー操作結果(表示文言.取得("取引を通さない表の名前の変更・コピー・削除は、C#で編集してください。"),true));}
        if(this.編集できる文書(DBID,out var 拒否,メニューから) is not{} 文書){return Task.FromResult(拒否!);}
        var 名前=this.コピー名(文書.定義,項目);
        if(項目.Kind=="Table"){
            // 構造だけを複製する。行データは複製しない。
            return this.下書きを更新Async(文書,定義=>DatabaseDesigner.CopyTable(定義,項目.Id,名前));
        }
        return this.下書きを更新Async(文書,定義=>DatabaseDesigner.ApplyQuery(定義,DatabaseDesigner.ReadQuery(定義,項目.Id) with{Name=名前,OriginalPath=null}));
    }

    private string コピー名(Definition 定義,CatalogObject 項目){
        var 既存=DatabaseDesigner.Objects(定義).Where(対象=>対象.Schema==項目.Schema).Select(対象=>対象.Name).ToHashSet(StringComparer.Ordinal);
        var 名前=項目.Name+"Copy";var 番号=2;
        while(既存.Contains(名前)){名前=項目.Name+"Copy"+番号++;}
        return 名前;
    }

    private CatalogObject? メニューの項目(管理対象 対象){
        if(対象.表 is not{} 経路||!this.文書一覧.TryGetValue(対象.ID,out var 文書)){return null;}
        return 文書.オブジェクト.FirstOrDefault(項目=>項目.Id==経路&&(対象.種類=="表")==(項目.Kind=="Table"));
    }
    private async Task ツリー操作をメニューから実行Async(管理対象 対象,Func<ツリー対象操作,CatalogObject,Task<ツリー操作結果>> 操作){
        if(this.メニューの項目(対象) is not{} 項目){return;}
        var 結果=await 操作(this.ツリー操作(対象.ID),項目);
        if(結果.案内 is{} 案内){this.案内=案内;this.エラーか=true;}
    }

    private async Task<ツリー操作結果> ツリー削除Async(string DBID,CatalogObject 項目,bool メニューから=false){
        if(項目.Kind=="Set"){return new(表示文言.取得("取引を通さない表の名前の変更・コピー・削除は、C#で編集してください。"),true);}
        if(this.編集できる文書(DBID,out var 拒否,メニューから) is not{} 文書){return 拒否!;}
        var 開いた文書=this.対象文書一覧.Values.Where(対象=>対象.DBID==DBID&&対象.対象?.Id==項目.Id&&対象.対象.Kind==項目.Kind&&!対象.登録関数か).ToArray();
        if(開いた文書.Any(対象=>対象.編集中か||対象.データ編集中か)||this.DBツリー画面.GetValueOrDefault(DBID)?.未保存か is true){
            return new(表示文言.取得("編集中の入力を確定するか取り消してから削除してください。"));
        }
        var 結果=await this.下書きを更新Async(文書,定義=>項目.Kind=="Table"?DatabaseDesigner.Remove(定義,項目.Id):DatabaseDesigner.RemoveQuery(定義,項目.Id));
        if(結果.案内 is not null){return 結果;}
        文書.問い合わせ改名を解除(項目.Id);
        if(!文書.定義.Source.Files.Any(ファイル=>ファイル.Path==文書.選択ファイル)){文書.選択ファイル=文書.定義.Source.Files[0].Path;}
        var DBを選ぶか=開いた文書.Any(対象=>対象.ID==this.選択作業文書ID);
        foreach(var 対象 in 開いた文書){
            this.タブ順序.削除(対象.ID);this.対象文書一覧.Remove(対象.ID);this.対象画面.Remove(対象.ID);
        }
        if(DBを選ぶか){this.作業文書を選ぶ(this.対象文書を取得(DBID).ID);}
        this.案内=表示文言.取得("「{0}」の削除を下書きに追加しました。",項目.Id);this.エラーか=false;
        return 結果;
    }
}
