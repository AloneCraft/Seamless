namespace Seamless.Management.Components;

internal static class ソース照合{
    // 同じ SourceSnapshot でも配列内の要素は変更できる。比較先は Freeze した入力に限る。
    internal static bool 配列が一致(SourceSnapshot 現在,SourceSnapshot 固定)=>
        現在.Files.AsSpan().SequenceEqual(固定.Files)&&現在.References.AsSpan().SequenceEqual(固定.References)&&
        現在.Defines.AsSpan().SequenceEqual(固定.Defines);
}

internal sealed class クエリ検証記録(CancellationToken 寿命=default){
    // 同じ DB 文書の同じ版だけを対象に、各入力欄の直近一件を保持する。
    private (AdHocQueryRequest 要求,Task<DiagnosticInfo[]> 処理)? CSharp,REL;
    internal Task<DiagnosticInfo[]>? 送信済み(AdHocQueryRequest 要求){
        var 最新=要求.IsRelational?this.REL:this.CSharp;
        return 最新 is{} 記録&&記録.要求==要求&&!記録.処理.IsFaulted&&!記録.処理.IsCanceled?記録.処理:null;
    }
    internal Task<DiagnosticInfo[]> 検証Async(AdHocQueryRequest 要求,IManagementOperations 管理){
        if(this.送信済み(要求) is{} 処理){return 処理;}
        var 他方=要求.IsRelational?this.CSharp:this.REL;
        if(他方 is{} 記録&&(記録.要求.Database!=要求.Database||記録.要求.ExpectedVersion!=要求.ExpectedVersion||記録.要求.Draft!=要求.Draft)){
            this.CSharp=this.REL=null;
        }
        処理=this.送信Async(要求,管理);
        if(要求.IsRelational){this.REL=(要求,処理);}
        else{this.CSharp=(要求,処理);}
        return 処理;
    }
    private async Task<DiagnosticInfo[]> 送信Async(AdHocQueryRequest 要求,IManagementOperations 管理)=>
        (await 管理.ExecuteAdHocQueryAsync(要求,寿命)).Diagnostics;
}
// 定義文書の再生成をまたいで入力を保ち、DB を外したときに三言語まとめて解放する。
internal sealed class DBクエリ入力{
    internal string CSharp="",REL="",SQL="";
}
internal sealed class 文書状態{
    internal クエリ検証記録 クエリ検証{get;}
    public CatalogDatabase DB{get;private set;}
    public void DB情報を更新(CatalogDatabase 情報){
        if(情報.Id!=this.DB.Id){throw new ArgumentException("異なるDBの情報です。",nameof(情報));}
        this.DB=情報;
    }
    public Definition 定義{
        get;
        set{
            if(!ReferenceEquals(field,value)){this.読取用=null;}
            if(!ReferenceEquals(field?.Source,value.Source)){this.型一覧=null;this.生成ソースを解放();}
            field=value;
        }
    }
    // 文書が所有する直近の一件だけを再利用する。配列は同じ定義のまま要素を差し替えられる。
    private Definition? 読取用;
    private string? 照合済み;
    internal Definition 読取定義{
        get{
            var 現在=this.定義;
            if(this.読取用 is{} 固定&&ソース照合.配列が一致(現在.Source,固定.Source)){return 固定;}
            this.照合済み=null;
            return this.読取用=現在 with{Source=現在.Source.Freeze()};
        }
    }
    private (SourceSnapshot 入力,string[] 参照,string[] 候補)? 型一覧;
    internal string[] 型候補((string? 定義ID,string[] 型) プロジェクト){
        var 参照=プロジェクト.定義ID is null||プロジェクト.定義ID==this.定義.Id?プロジェクト.型:Array.Empty<string>();
        var 入力=this.読取定義.Source;
        if(this.型一覧 is{} 前&&ReferenceEquals(参照,前.参照)&&ReferenceEquals(入力,前.入力)){return 前.候補;}
        string[] 宣言;
        try{宣言=SourceStructure.Read(入力).Types;}
        catch(ManagementException){宣言=[];}
        var 候補=CSharpTypeCompletion.CommonTypes.Concat(参照).Concat(宣言).Distinct(StringComparer.Ordinal).ToArray();
        this.型一覧=(入力,参照,候補);
        return 候補;
    }
    internal string 定義ハッシュ{
        get{
            var 定義=this.読取定義;
            if(定義.Migration is not null){return 定義.Hash();}
            return this.照合済み??=定義.Hash();
        }
    }
    private readonly List<下書き履歴> 取り消し履歴=[];
    private readonly List<下書き履歴> やり直し履歴=[];
    private sealed record 下書き履歴(Definition 定義,QueryDraftRename[] 問い合わせ改名);
    public bool 取り消し可能か=>this.取り消し履歴.Count>0;
    public bool やり直し可能か=>this.やり直し履歴.Count>0;
    public void 下書き定義を変更(Definition 更新){
        if(ReferenceEquals(this.定義,更新)){return;}
        this.取り消し履歴.Add(new(this.定義,this.問い合わせ改名));
        if(this.取り消し履歴.Count>32){this.取り消し履歴.RemoveAt(0);}
        this.やり直し履歴.Clear();
        this.下書き履歴を反映(new(更新,this.問い合わせ改名));
    }
    public bool 下書き履歴を移動(bool 取り消すか){
        var 元=取り消すか?this.取り消し履歴:this.やり直し履歴;
        var 先=取り消すか?this.やり直し履歴:this.取り消し履歴;
        if(元.Count==0){return false;}
        var 変更=元[^1];
        元.RemoveAt(元.Count-1);
        先.Add(new(this.定義,this.問い合わせ改名));
        this.下書き履歴を反映(変更);
        return true;
    }
    private void 下書き履歴を反映(下書き履歴 変更){
        this.定義=変更.定義;
        this.問い合わせ改名=変更.問い合わせ改名;
        if(!this.定義.Source.Files.Any(ファイル=>ファイル.Path==this.選択ファイル)){this.選択ファイル=this.定義.Source.Files[0].Path;}
        this.プレビュー=null;
    }
    public Definition? 公開定義{get;private set;}
    private Definition? 比較元の定義;
    private SourceSnapshot? 比較元のソース;
    private string? 比較先の主パス;
    private bool 比較元を単一化したか;
    internal SourceSnapshot? 比較元ソース(){
        var 元=this.競合した下書き?.Definition??this.公開定義;
        if(元 is null){return null;}
        var 単一化=this.定義.Source.Files.Length==1||this.DB変更 is{Delete:true};
        var 主パス=改名後の主パス(元,this.定義);
        if(!単一化&&主パス is null){return 元.Source;}
        if(!ReferenceEquals(this.比較元の定義,元)||this.比較先の主パス!=主パス||this.比較元を単一化したか!=単一化){
            var ソース=単一化?Server.ExternalTransferService.PrepareImportedDefinition(元).Source:元.Source;
            if(主パス is not null){
                var ファイル=ソース.Files.ToArray();
                ファイル[0]=ファイル[0] with{Path=主パス};
                ソース=ソース with{Files=ファイル};
            }
            this.比較元のソース=ソース;
            this.比較元の定義=元;
            this.比較先の主パス=主パス;
            this.比較元を単一化したか=単一化;
        }
        return this.比較元のソース;
    }
    // 管理 DB の主ファイルだけを同じ比較行に置く。旧名・新名を別ファイルが使う場合は通常のパス比較を維持する。
    private static string? 改名後の主パス(Definition 元,Definition 先){
        var 左=元.Source.Files;var 右=先.Source.Files;
        if(元.Id!=先.Id||左.Length==0||右.Length==0||左[0].Path==右[0].Path||
            !ManagedDatabaseFiles.HasLayout(元)||!ManagedDatabaseFiles.HasLayout(先)){return null;}
        foreach(var 項目 in 左){if(項目.Path==右[0].Path){return null;}}
        foreach(var 項目 in 右){if(項目.Path==左[0].Path){return null;}}
        return 右[0].Path;
    }
    private CatalogObject[]? 公開オブジェクト;
    private string[]? 公開スキーマ;
    private QueryDraftRename[] 問い合わせ改名=[];
    public QueryDraftRename[]? 保管する問い合わせ改名=>this.基準版>0&&this.定義.Kind==DefinitionKind.Database?this.問い合わせ改名:null;
    public string[] 公開スキーマ一覧{get{this.公開構造を解析();return this.公開スキーマ!;}}
    public CatalogObject[] 公開オブジェクト一覧{get{this.公開構造を解析();return this.公開オブジェクト!;}}
    private void 公開構造を解析(){
        if(this.公開オブジェクト is not null){return;}
        (this.公開オブジェクト,this.公開スキーマ)=this.公開定義 is{} 公開?DatabaseDesigner.ReadDatabaseStructure(公開):([],[]);
    }
    public CatalogObject? 公開時の項目(CatalogObject 項目){
        var ID=項目.Id;
        if(項目.Kind=="Table"){
            if(this.定義.Migration?.NewTables?.Contains(ID,StringComparer.Ordinal) is true){return null;}
            ID=this.定義.Migration?.Tables.FirstOrDefault(表=>表.Target==ID)?.Source??ID;
        }else{
            if(this.問い合わせ改名.FirstOrDefault(行=>行.Part==QueryDraftRenamePart.Query&&行.Query==ID) is{} 改名){ID=改名.Before;}
            else if(this.問い合わせ改名.Any(行=>行.Part==QueryDraftRenamePart.Query&&行.Before==ID)){return null;}
        }
        return this.公開オブジェクト一覧.FirstOrDefault(旧=>旧.Id==ID&&同種か(旧.Kind,項目.Kind));
    }
    public void 問い合わせ改名を記録(string 元,string 次){
        if(元==次){return;}
        var 公開名=this.問い合わせ改名.FirstOrDefault(行=>行.Part==QueryDraftRenamePart.Query&&行.Query==元)?.Before;
        if(公開名 is null&&!this.問い合わせ改名.Any(行=>行.Part==QueryDraftRenamePart.Query&&行.Before==元)&&
            this.公開オブジェクト一覧.Any(項目=>項目.Id==元&&項目.Kind is "View" or "ScalarFunction" or "TableFunction")){公開名=元;}
        this.問い合わせ改名=this.問い合わせ改名.Where(行=>行.Part!=QueryDraftRenamePart.Query||行.Query!=元)
            .Select(行=>行.Query==元?行 with{Query=次}:行).ToArray();
        if(公開名 is not null&&公開名!=次){this.問い合わせ改名=[..this.問い合わせ改名,new(次,公開名,次,QueryDraftRenamePart.Query)];}
    }
    public void 問い合わせ改名を解除(string ID)=>this.問い合わせ改名=this.問い合わせ改名.Where(行=>行.Query!=ID).ToArray();
    public string? 公開時の問い合わせ列(CatalogObject 項目,bool 引数か,string 名前){
        var 種類=引数か?QueryDraftRenamePart.Parameter:QueryDraftRenamePart.ResultColumn;
        var 行=this.問い合わせ改名.FirstOrDefault(候補=>候補.Query==項目.Id&&候補.Part==種類&&候補.After==名前);
        if(行 is not null){return 行.Before;}
        if(this.問い合わせ改名.Any(候補=>候補.Query==項目.Id&&候補.Part==種類&&候補.Before==名前)){return null;}
        return 名前;
    }
    public void 問い合わせ列の改名を記録(CatalogObject 項目,bool 引数か,string 元,string? 次){
        if(元==次){return;}
        var 元の名前=this.公開時の問い合わせ列(項目,引数か,元);
        var 種類=引数か?QueryDraftRenamePart.Parameter:QueryDraftRenamePart.ResultColumn;
        this.問い合わせ改名=this.問い合わせ改名.Where(行=>行.Query!=項目.Id||行.Part!=種類||行.After!=元).ToArray();
        if(次 is null||元の名前 is null||元の名前==次||this.公開定義 is not{} 公開||this.公開時の項目(項目) is not{} 公開項目){return;}
        try{
            var 設計=DatabaseDesigner.ReadObjectDefinition(公開,公開項目);
            if(引数か?設計.Parameters.Any(列=>列.Name==元の名前):設計.Columns.Any(列=>列.Name==元の名前)){
                this.問い合わせ改名=[..this.問い合わせ改名,new(項目.Id,元の名前,次,種類)];
            }
        }catch(ManagementException){/* 比較できない公開定義には元の列を割り当てない。 */}
    }
    public CatalogObject[] 削除したオブジェクト(){
        var 残す=this.オブジェクト.Select(this.公開時の項目).ToHashSet();
        return this.公開オブジェクト一覧.Where(項目=>!残す.Contains(項目)).ToArray();
    }
    private static bool 同種か(string 左,string 右)=>左==右||(左 is "ScalarFunction" or "TableFunction")&&(右 is "ScalarFunction" or "TableFunction");
    public bool 公開済みか(string 種類,string ID){
        return this.公開オブジェクト一覧.Any(項目=>項目.Kind==種類&&項目.Id==ID);
    }
    private string 公開ハッシュ;
    internal DraftContent 保存済み{get;private set;}
    public DatabaseDraftChange? DB変更{get;set;}
    internal Draft? 競合した下書き{get;set;}
    public long 下書き版{get;private set;}
    public long 基準版{get;private set;}
    public long 公開版{get;private set;}
    public string 選択ファイル{get;set;}
    public ChangePreview? プレビュー{get;set;}
    public ApplyRequest? 未確定操作{get;set;}
    private ImportedSourceBuild? 取込済み成果物;
    public SourceProjectBuild? 選択成果物{
        get{
            var 成果物=this.取込済み成果物?.Build;
            if(成果物 is not null&&成果物.DefinitionId==this.定義.Id&&成果物.DraftRevision==this.下書き版&&成果物.BaseVersion==this.基準版&&成果物.DefinitionHash==this.定義ハッシュ&&!this.未保管か){return 成果物;}
            return null;
        }
    }
    public DraftKey 検証キー=>new(this.定義.Id,this.下書き版){BundleHash=this.選択成果物?.BundleHash};
    public bool 成果物を選択(ImportedSourceBuild 成果物){
        var 前=this.取込済み成果物;this.取込済み成果物=成果物;
        if(this.選択成果物 is null||this.未確定操作 is not null){this.取込済み成果物=前;return false;}
        if(前?.Build.BundleHash!=成果物.Build.BundleHash){this.生成ソースを解放();}
        this.プレビュー=null;return true;
    }
    internal string 公開成果物ハッシュ{get;private set;}
    internal bool 定義が未適用か=>this.基準版==0||this.DB変更 is not null||this.定義ハッシュ!=this.公開ハッシュ;
    public bool 未適用か=>this.定義が未適用か||this.選択成果物 is{} 成果物&&成果物.BundleHash!=this.公開成果物ハッシュ;
    public bool 未保管か=>this.DB変更!=this.保存済み.DatabaseChange||this.定義ハッシュ!=this.保存済み.DefinitionHash;
    public string コード=>this.定義.Source.Files.First(ファイル=>ファイル.Path==this.選択ファイル).Text;
    public string 状態{
        get{
            if(this.未保管か){return "未保管の変更";}
            if(this.定義が未適用か){return "下書き · 稼働DBへ未適用";}
            if(this.選択成果物 is{} 成果物&&成果物.BundleHash!=this.公開成果物ハッシュ){return "定義一致・成果物相違";}
            return "すべての変更を公開済み";
        }
    }
    public 文書状態(CatalogDatabase DB,DefinitionVersion? 公開,Draft? 下書き,CancellationToken 寿命=default){
        this.クエリ検証=new(寿命);
        this.DB=DB;
        this.定義=公開 is null?下書き!.Definition.Freeze():公開.Definition.Freeze() with{Migration=null};
        this.公開定義=公開 is null?null:this.読取定義;
        this.基準版=公開?.Version??0;this.公開版=this.基準版;
        this.公開ハッシュ=公開 is null?"":this.定義ハッシュ;
        this.公開成果物ハッシュ=公開?.ArtifactHash??"";
        if(下書き is not null){
            this.下書き版=下書き.Revision;
            if(公開 is null||下書き.Definition.Hash()!=公開.Definition.Hash()){
                this.定義=下書き.Definition.Freeze();
                this.基準版=下書き.BaseVersion;
            }
            this.DB変更=下書き.DatabaseChange;
            if(公開?.Version==下書き.BaseVersion){this.問い合わせ改名=下書き.QueryRenames??[];}
        }
        this.保存済み=new(公開 is null&&this.下書き版==0?"":this.定義ハッシュ,this.DB変更,下書き?.QueryRenames??[]);
        this.選択ファイル=this.定義.Source.Files[0].Path;
    }
    public void 保管完了(Definition 保存対象,Draft 結果){
        if(ReferenceEquals(this.定義,保存対象)){this.定義=結果.Definition.Freeze();}
        this.下書き版=結果.Revision;
        this.保存済み=DraftContent.From(結果);
        this.競合した下書き=null;
        this.プレビュー=null;
    }
    internal bool 破棄前に照合できたか(Draft 保存){
        if(this.競合した下書き is not null||保存.BaseVersion!=this.基準版){return false;}
        var hash=保存.Definition.Hash();
        var 改名=保存.QueryRenames??[];
        return hash==this.保存済み.DefinitionHash&&保存.DatabaseChange==this.保存済み.DatabaseChange&&改名.SequenceEqual(this.保存済み.QueryRenames)||
            保存.DatabaseChange==this.DB変更&&改名.SequenceEqual(this.保管する問い合わせ改名??[])&&hash==this.定義ハッシュ;
    }
    internal bool 下書き版を照合(Draft 保存){
        if(保存.BaseVersion!=this.基準版){return false;}
        var hash=保存.Definition.Hash();
        var renames=保存.QueryRenames??[];
        var 同じ保管内容=hash==this.保存済み.DefinitionHash&&保存.DatabaseChange==this.保存済み.DatabaseChange&&renames.SequenceEqual(this.保存済み.QueryRenames);
        if(保存.Revision==this.下書き版&&同じ保管内容){return false;}
        var 編集中の改名=this.保管する問い合わせ改名??[];
        if(hash==this.定義ハッシュ&&保存.DatabaseChange==this.DB変更&&renames.SequenceEqual(編集中の改名)||
            !this.未保管か&&編集中の改名.SequenceEqual(this.保存済み.QueryRenames)){
            this.管理ソースの下書きを反映(保存);
        }else if(同じ保管内容){
            this.下書き版=保存.Revision;
            this.競合した下書き=null;
        }else{
            this.競合した下書き=保存;
        }
        return true;
    }
    internal void 競合した下書きの版を採用(Draft 保存){
        this.下書き版=保存.Revision;
        this.保存済み=DraftContent.From(保存);
        this.競合した下書き=null;
    }
    internal void 管理ソースの下書きを反映(Draft 下書き){
        if(this.定義ハッシュ!=下書き.Definition.Hash()||!(下書き.QueryRenames??[]).SequenceEqual(this.問い合わせ改名)){
            this.取り消し履歴.Clear();this.やり直し履歴.Clear();
        }
        this.保管完了(this.定義,下書き);
        this.基準版=下書き.BaseVersion;
        this.DB変更=下書き.DatabaseChange;
        this.問い合わせ改名=下書き.QueryRenames??[];
        if(!this.定義.Source.Files.Any(ファイル=>ファイル.Path==this.選択ファイル)){this.選択ファイル=this.定義.Source.Files[0].Path;}
    }
    public bool プレビューを設定(Definition 検証対象,ChangePreview 結果,bool 確認時ビルドか=false){
        if(!ReferenceEquals(this.定義,検証対象)||!確認時ビルドか&&結果.BundleHash!=this.検証キー.BundleHash){return false;}
        this.プレビュー=結果;
        return true;
    }
    internal void 公開後の下書きを照合(DefinitionVersion 公開,Draft? 残り){
        var 要求=this.未確定操作;
        if(要求 is null||要求.Id!=this.定義.Id||公開.Definition.Id!=要求.Id||
            残り is not null&&(残り.Definition.Id!=要求.Id||残り.BaseVersion!=公開.Version)){
            throw new InvalidOperationException("公開版と適用後の下書きの対応を確認できません。適用結果を再照会してください。");
        }
        this.公開版を反映(公開,要求.Snapshot);
        if(残り is not null){this.下書き版を照合(残り);}
    }
    internal void 管理ソース終了時の公開版を反映(DefinitionVersion 公開){
        this.公開版を反映(公開,null);
        if(!this.定義.Source.Files.Any(ファイル=>ファイル.Path==this.選択ファイル)){this.選択ファイル=this.定義.Source.Files[0].Path;}
    }
    private void 公開版を反映(DefinitionVersion 公開,SaveDraftRequest? 適用入力){
        var 編集=this.定義;
        var 変更=this.DB変更;
        var 改名=this.問い合わせ改名;
        var 追加編集=適用入力 is{} 入力
            ?編集.Hash()!=入力.Definition.Hash()||変更!=入力.DatabaseChange||!改名.SequenceEqual(入力.QueryRenames??[])
            :this.未保管か;
        // 適用要求の改訂は公開した入力の版。保管領域ではその下書きが消えたり、新しい編集が残ったりする。
        this.定義=公開.Definition.Freeze();
        this.公開完了(公開.Version,0,公開.ArtifactHash);
        if(追加編集){
            this.定義=編集;
            this.DB変更=変更;
            this.問い合わせ改名=改名;
        }
    }
    public void 公開完了(long 版,long? 適用下書き版=null,string? 成果物ハッシュ=null){
        this.公開成果物ハッシュ=成果物ハッシュ??this.未確定操作?.BundleHash??this.選択成果物?.BundleHash??"";
        this.取り消し履歴.Clear();this.やり直し履歴.Clear();
        this.下書き版=適用下書き版??this.下書き版;
        this.未確定操作=null;
        this.基準版=版;this.公開版=版;
        this.DB変更=null;
        // 適用済みの移行設定を次の編集へ持ち越すと、既存の表を新規表として扱ってしまう。
        this.定義=this.定義 with{Migration=null};
        this.公開定義=this.読取定義;this.公開オブジェクト=null;this.公開スキーマ=null;this.問い合わせ改名=[];
        this.公開ハッシュ=this.定義ハッシュ;
        this.保存済み=new(this.公開ハッシュ,null,[]);
        this.競合した下書き=null;
        this.プレビュー=null;
        this.取込済み成果物=null;
    }
    private (SourceSnapshot ソース,string? 成果物,Task<GeneratedSourceFile[]> 作業)? 生成ソース;
    private CancellationTokenSource? 生成ソース取消;
    public Task<GeneratedSourceFile[]> 生成ソースを用意Async(I生成ソース取得 取得,CancellationToken 文書寿命){
        var ソース=this.読取定義.Source;
        var 成果物=this.選択成果物?.BundleHash;
        if(this.生成ソース is{} 現在&&ReferenceEquals(現在.ソース,ソース)&&現在.成果物==成果物&&
            !現在.作業.IsFaulted&&!現在.作業.IsCanceled){return 現在.作業;}
        this.生成ソースを解放();
        this.生成ソース取消=CancellationTokenSource.CreateLinkedTokenSource(文書寿命);
        var 作業=取得.取得Async(ソース,this.生成ソース取消.Token);
        this.生成ソース=(ソース,成果物,作業);
        return 作業;
    }
    public void 生成ソースを解放(){
        this.生成ソース=null;
        this.生成ソース取消?.Cancel();
        this.生成ソース取消?.Dispose();
        this.生成ソース取消=null;
    }
    private Definition? 解析した定義;
    private string[] 表一覧=[];
    private string[] スキーマ一覧=[];
    private CatalogObject[] オブジェクト一覧=[];
    public string[] スキーマ{get{this.構造を解析();return this.スキーマ一覧;}}
    public CatalogObject[] オブジェクト{get{this.構造を解析();return this.オブジェクト一覧;}}
    public string? 構造診断{get;private set;}
    public string[] テーブル{
        get{
            this.構造を解析();
            return this.表一覧;
        }
    }
    private void 構造を解析(){
        var 入力=this.読取定義;
        if(ReferenceEquals(this.解析した定義,入力)){return;}
        this.解析した定義=入力;this.構造診断=null;
        try{
            if(ReferenceEquals(this.公開定義,入力)){
                this.公開構造を解析();
                this.オブジェクト一覧=this.公開オブジェクト!;
                this.スキーマ一覧=this.公開スキーマ!;
            }else{
                (this.オブジェクト一覧,this.スキーマ一覧)=DatabaseDesigner.ReadDatabaseStructure(入力);
            }
            this.表一覧=this.オブジェクト一覧.Where(項目=>項目.Kind=="Table").Select(項目=>項目.Id).ToArray();
        }
        catch(ManagementException 例外){this.表一覧=[];this.スキーマ一覧=[];this.オブジェクト一覧=[];this.構造診断=例外.Message;}
    }
}
