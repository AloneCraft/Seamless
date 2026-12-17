using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private Task 配置表を開くAsync((string DB,string 表) 選択)=>this.ノード選択処理Async(async 世代=>{
        if(!this.ノード選択中か(世代)){return;}
        var 取得者=this.利用者?.Name;
        CatalogDatabase? db;
        try{
            db=this.DB一覧.FirstOrDefault(item=>item.DefinitionId==選択.DB);
            while(db is null&&this.次ページがあるか){
                await this.DBの次ページを読むAsync();
                if(!this.ノード選択中か(世代)||!this.一覧の取得者が現行か(取得者)){return;}
                db=this.DB一覧.FirstOrDefault(item=>item.DefinitionId==選択.DB);
            }
            if(db is null){throw new ManagementException("Unavailable","対象のデータベースを開けません。");}
            await this.DB文書を読み込むAsync(db);
        }catch(Exception 例外)when(this.旧一覧の取得失敗か(例外,取得者,!this.ノード選択中か(世代))){
            旧一覧の取得失敗を記録(例外);
            return;
        }
        if(!this.ノード選択中か(世代)||!this.一覧の取得者が現行か(取得者)){return;}
        var items=this.公開情報表示か(db.Id)?this.公開DB一覧[db.Id].オブジェクト:this.文書一覧[db.Id].オブジェクト;
        var table=items.FirstOrDefault(item=>item.Kind is "Table" or "Set"&&item.Id==選択.表)
            ??throw new ManagementException("Unavailable","対象のテーブルを開けません。");
        await this.ツリー項目選択時(db.Id,table);
    },"ストアに配置されたテーブルを開いています",時計対象:選択.表);
    private bool ツリー所属選択中か;
    private sealed record 宣言文書(string ID,CatalogObject 対象,string 名前,string ソース,(int 開始,int 長さ)? 位置=null,string? 案内=null,bool 引数か=false,string? パス=null);
    private 宣言文書? 宣言選択;
    private (string DB,string スキーマ,string 種類)? 分類選択;
    private static readonly 表示タブ列.項目情報[] 定義だけのタブ=[new("source","C#","ソース")];
    private static 表示タブ列.項目情報[] 関係代数だけのタブ=>[new("source","rel","ソース")];
    private static readonly 表示タブ列.項目情報[] 表分類タブ=[new("source","C#","ソース"),new("data",表示文言.取得("データ"),"データ")];
    private static string 分類文書ID(string ID,string スキーマ,string 種類)=>$"group:{ID}:{スキーマ}:{種類}";
    private bool 分類選択中か(string ID,string スキーマ,string 種類)=>this.選択作業文書ID==分類文書ID(ID,スキーマ,種類);
    private async Task ツリー分類選択時Async(string ID,string スキーマ,string 種類){
        var 世代=await this.ノード選択を始めるAsync();
        if(!this.ノード選択中か(世代)){return;}
        this.文書を選ぶ(ID);
        this.分類選択=(ID,スキーマ,種類);
        this.選択作業文書ID=分類文書ID(ID,スキーマ,種類);
    }
    private CatalogObject[] 分類の子(string ID,string スキーマ,string 種類){
        var 項目=this.公開情報表示か(ID)?this.公開ツリー項目(this.公開DB一覧[ID]):
            this.文書一覧.TryGetValue(ID,out var 文書)&&this.権限があるか(文書.DB.Name,ManagementPermission.View|ManagementPermission.Edit)?this.ツリーオブジェクト(文書):[];
        return 項目.Where(対象=>対象.Schema==スキーマ&&オブジェクト表示順序.分類(対象)==種類).ToArray();
    }
    // 操作中は比較欄が読み取り専用になる。入力の受理を待ってから読み込みを開始する。
    private async Task ノード選択処理Async(Func<long,Task> 選択,string 待機案内,string? 時計対象=null){
        var 世代=await this.ノード選択を始めるAsync();
        if(!this.ノード選択中か(世代)){return;}
        await this.処理Async(()=>選択(世代),待機案内,時計対象:時計対象);
    }
    private bool ノード選択中か(long 世代)=>!this.破棄済みか&&世代==this.対象選択世代;
    private async Task<long> ノード選択を始めるAsync(){
        var 世代=++this.対象選択世代;
        this.定義移動先=null;
        if(this.現在文書 is{} 編集中&&!await this.比較編集を待つAsync(編集中)){
            if(this.ノード選択中か(世代)){this.対象選択世代++;}
            return 世代;
        }
        if(this.モジュール is not null){await this.モジュール.InvokeVoidAsync("作業スクロールを確保",this.根);}
        return 世代;
    }
    private async Task 物理構成を選ぶ(){
        var 世代=await this.ノード選択を始めるAsync();
        if(this.ノード選択中か(世代)){this.物理構成表示=true;}
    }
    private readonly Dictionary<string,ツリー展開状態> DBツリー一覧=new(StringComparer.Ordinal);
    private ツリー展開状態 DBツリー状態(string ID){
        if(!this.DBツリー一覧.TryGetValue(ID,out var 状態)){
            状態=new();this.DBツリー一覧.Add(ID,状態);
        }
        return 状態;
    }
    private Task DBツリー開閉時Async(string ID,bool 展開か){
        var 開始時刻=DateTimeOffset.UtcNow;
        OperationProgress? 進捗=展開か?new(Guid.NewGuid(),開始時刻,開始時刻,[
            new("公開一覧の照合",false,0,0,null,開始時刻,null),
            new("DB定義とスキーマの読み込み",false,0,0,null,null,null)
        ]):null;
        return this.比較編集後の処理Async(this.現在文書,async()=>{
            this.表示状態復元待ちDB.Remove(ID);
            if(進捗 is not null){
                var 開始=Environment.TickCount64;
                var 計測開始=System.Diagnostics.Stopwatch.GetTimestamp();
                var 開けるか=await this.DB選択を照合Async(ID);
                DB読込時間("公開一覧の照合",開始);
                if(!開けるか){return;}
                var 照合完了=開始時刻+System.Diagnostics.Stopwatch.GetElapsedTime(計測開始);
                進捗.Steps[0]=進捗.Steps[0] with{FinishedAt=照合完了};
                進捗.Steps[1]=進捗.Steps[1] with{StartedAt=照合完了};
                if(this.操作受付中か&&!this.破棄済みか){this.StateHasChanged();}
            }
            await this.DBツリーを開閉Async(ID,展開か);
        },展開か?"DB ツリーの定義を読み込み中":"DB ツリーを閉じています",時計対象:this.DB一覧.FirstOrDefault(DB=>DB.Id==ID)?.Name,進捗:進捗);
    }
    private async Task DBツリーを開閉Async(string ID,bool 展開か){
        var 状態=this.DBツリー状態(ID);状態.展開中か=展開か;
        if(!展開か){return;}
        try{
            var 開始=Environment.TickCount64;
            await this.DB文書を読み込むAsync(this.DB一覧.Single(DB=>DB.Id==ID));
            DB読込時間("文書取得全体",開始);
            開始=Environment.TickCount64;
            this.DBツリーのスキーマを初期表示(ID,状態);
            DB読込時間("スキーマ初期表示",開始);
        }
        catch{状態.展開中か=false;throw;}
    }
    [System.Diagnostics.Conditional("DEBUG")]
    private static void DB読込時間(string 工程,long 開始){
        System.Diagnostics.Debug.WriteLine($"[DBツリー] {工程} {Environment.TickCount64-開始} ms");
    }
    private void DBツリーのスキーマを初期表示(string ID,ツリー展開状態 状態){
        if(状態.スキーマ初期表示済みか){return;}
        var 項目=this.公開情報表示か(ID)?this.公開DB一覧[ID].オブジェクト:this.文書一覧.GetValueOrDefault(ID)?.オブジェクト;
        if(項目 is null){return;}
        状態.スキーマ初期表示済みか=true;
        if(項目.Any(項目=>項目.Schema.Length>0&&項目.Kind is not("SystemView" or "SystemProperty"))){
            状態.分類を開閉("",ツリー展開状態.スキーマ分類,true);
        }
    }
    private void ツリー文書を選ぶ(string ID){
        this.物理構成表示=false;
        if(this.選択DBID!=ID){this.文書を選ぶ(ID);}
        this.タブ順序.追加(ID);
    }
    private async Task ツリースキーマ選択時(string ID,string 名前){
        var 世代=await this.ノード選択を始めるAsync();
        if(!this.ノード選択中か(世代)){return;}
        this.ツリー文書を選ぶ(ID);this.スキーマを選ぶ(名前);
    }
    private (string DB,string スキーマ,(string パス,int 位置,bool 下書きか) 位置)? 定義移動先;
    private (string パス,int 位置,bool 下書きか)? 定義移動位置(string ID,string スキーマ)=>
        this.定義移動先 is{} 移動&&移動.DB==ID&&移動.スキーマ==スキーマ?移動.位置:null;

    private async Task<bool> 定義ソースを開くAsync(文書状態 文書,(string パス,int 位置,bool 下書きか,string 本文) 位置){
        var 世代=await this.ノード選択を始めるAsync();
        if(!this.ノード選択中か(世代)||this.選択DBID!=文書.DB.Id){return false;}
        var 元定義=位置.下書きか?文書.定義:文書.公開定義;
        if(元定義 is null){return false;}
        var 定義=元定義;
        if(!位置.下書きか&&文書.定義.Source.Files.Length==1){定義=Server.ExternalTransferService.PrepareImportedDefinition(定義);}
        if(定義.Source.Files.FirstOrDefault(ファイル=>ファイル.Path==位置.パス) is not{} 元||元.Text!=位置.本文){return false;}
        var RELか=SourceEditor.IsRelationalPath(位置.パス);
        string? スキーマ=null;
        if(!RELか){スキーマ=await Task.Run(()=>DatabaseDesigner.ReadSchemaAtSourcePosition(定義,元,位置.位置));}
        if(!this.ノード選択中か(世代)||!ReferenceEquals(元定義,位置.下書きか?文書.定義:文書.公開定義)){return false;}
        var ID=文書.DB.Id;
        this.文書を選ぶ(ID);
        if(スキーマ is not null){
            var 状態=this.DBツリー状態(ID);
            状態.展開中か=true;
            状態.分類を開閉("",ツリー展開状態.スキーマ分類,true);
            this.スキーマを選ぶ(スキーマ);
        }else{
            this.DB表示変更時(ID,RELか?DBタブ.REL定義:DBタブ.定義);
        }
        this.定義移動先=(ID,スキーマ??"",(位置.パス,位置.位置,位置.下書きか));
        await this.InvokeAsync(this.StateHasChanged);
        return true;
    }
    private bool ツリー列選択中か(string ID,CatalogObject 対象,string 名前,bool 引数か)=>
        this.選択DBID==ID&&this.宣言選択 is{} 宣言&&this.選択作業文書ID==宣言.ID&&宣言.位置 is not null&&
        宣言.対象.Id==対象.Id&&宣言.名前==名前&&宣言.引数か==引数か;
    private async Task ツリー列選択時Async(string ID,CatalogObject 対象,string 名前,bool 引数か){
        var 世代=await this.ノード選択を始めるAsync();
        if(!this.ノード選択中か(世代)||!this.文書一覧.TryGetValue(ID,out var 文書)||
            !this.権限があるか(文書.DB.Name,ManagementPermission.View|ManagementPermission.Edit)){return;}
        this.文書を選ぶ(ID);
        this.選択スキーマ名=対象.Schema;
        this.選択作業文書ID=$"column:{ID}:{対象.Id}:{引数か}:{名前}";
        try{
            var ソース=DatabaseDesigner.ReadColumnSource(文書.定義,対象,名前,引数か);
            this.宣言選択=new(this.選択作業文書ID,対象,名前,ソース.Text,(ソース.Start,ソース.Length),引数か:引数か,パス:ソース.Path);
        }catch(ManagementException 例外){
            this.宣言選択=new(this.選択作業文書ID,対象,名前,"",案内:例外.Message,引数か:引数か);
        }
    }
    private static (ObjectDefinitionPart[] 現在,ObjectDefinitionPart[] 下書き) 宣言の比較(文書状態 文書,宣言文書 宣言,string パス){
        var 下書き=new ObjectDefinitionPart(パス,"File",パス,0,宣言.ソース.Length,宣言.ソース);
        if(文書.公開定義 is not{} 公開||文書.公開時の項目(宣言.対象) is not{} 対象){return ([],[下書き]);}
        string? 公開ソース;
        if(宣言.ID.StartsWith("column:",StringComparison.Ordinal)){
            try{公開ソース=DatabaseDesigner.ReadColumnSource(公開,対象,宣言.名前,宣言.引数か).Text;}
            catch(ManagementException){公開ソース=null;}
        }else{
            公開ソース=公開.Source.Files.FirstOrDefault(ファイル=>ファイル.Path==(対象.SourceDeclaration?.Path??パス))?.Text;
        }
        return (公開ソース is null?[]:[new(パス,"File",パス,0,公開ソース.Length,公開ソース)],[下書き]);
    }
    private async Task ツリー項目選択時(string ID,CatalogObject 項目,bool 新規か=false,string? 表示=null){
        var 元=this.現在対象文書;
        var 世代=await this.ノード選択を始めるAsync();
        if(!this.ノード選択中か(世代)){return;}
        if(項目.Kind=="RegisteredFunction"&&!this.公開情報表示か(ID)){
            var 取得者=this.利用者?.Name;
            await this.処理Async(()=>this.ノード選択中か(世代)&&this.一覧の取得者が現行か(取得者)
                ?this.登録関数を開くAsync(ID,項目,表示??"実行計画",元):Task.CompletedTask,"登録関数の定義を読み込み中",時計対象:項目.Id);
            return;
        }
        this.ツリー文書を選ぶ(ID);
        if(this.公開情報表示か(ID)){this.公開対象を選ぶ(ID,項目,表示??元?.公開表示);return;}
        if(項目.SourceDeclaration is{} 宣言){
            if(SourceEditor.IsRelationalPath(宣言.Path)){
                this.対象を文書で開く(項目,表示??"実行計画");
                if(this.現在対象文書 is{} rel){await this.対象タブを開くAsync(rel,表示??"実行計画");}
                return;
            }
            var 定義=this.文書一覧[ID].定義;
            var ファイル=定義.Source.Files.Single(ファイル=>ファイル.Path==宣言.Path);
            this.定義の生成コードを閉じる時();
            this.選択作業文書ID=$"declaration:{ID}:{項目.Id}";
            this.宣言選択=new(this.選択作業文書ID,項目,項目.Name,ファイル.Text,(宣言.Start,宣言.Length),パス:ファイル.Path);
            return;
        }
        if(項目.Kind is "SystemView" or "SystemProperty"){this.対象を文書で開く(項目);return;}
        if(表示=="構造"&&項目.Kind is "Table" or "View" or "ScalarFunction" or "TableFunction" or "Property"){
            this.対象を文書で開く(項目,表示);
            return;
        }
        this.オブジェクトを選ぶ時(項目);
        if(項目.Kind is "Table" or "View" or "ScalarFunction" or "TableFunction" or "Property"&&
            this.現在対象文書 is{} 文書&&文書.DBID==ID&&文書.対象?.Id==項目.Id){
            var 初期表示=新規か&&文書.DB内の関数か?"C#":文書.計画と編集を統合か?"実行計画":文書.表示を引き継ぐ(元);
            await this.対象タブを開くAsync(文書,表示??初期表示);
        }
    }
    private async Task 診断対象を開くAsync(文書状態 文書,Definition 確認定義,CatalogObject 対象,string 部分ID,DiagnosticInfo[] 診断){
        if(!ReferenceEquals(文書.定義,確認定義)){return;}
        this.左の構造を開く(文書.DB.Id,対象);
        await this.ツリー項目選択時(文書.DB.Id,対象);
        if(this.現在対象文書 is not{} 開いた文書||開いた文書.対象?.Id!=対象.Id){return;}
        開いた文書.CSharp診断=(確認定義,部分ID,診断);
        await this.対象タブを開くAsync(開いた文書,"C#");
    }
    private Task ツリー追加要求時Async(string ID,対象操作要求 要求){this.ツリー文書を選ぶ(ID);return this.追加メニュー要求時Async(要求);}
    private Task ツリーメニュー要求時Async(string ID,対象操作要求 要求){this.ツリー文書を選ぶ(ID);return this.メニュー要求時Async(要求);}
    private string ツリー選択スキーマ(string ID){if(this.選択DBID==ID){return this.選択スキーマ名;}return "";}
    private CatalogObject? ツリー選択オブジェクト(string ID){
        if(this.選択DBID==ID&&this.宣言選択 is{} 宣言&&this.選択作業文書ID==宣言.ID){return 宣言.対象;}
        if(this.現在対象文書 is{} 対象&&対象.DBID==ID&&対象.対象 is not null){return 対象.対象;}
        if(this.ツリー所属選択中か||this.選択DBID!=ID||!this.文書一覧.TryGetValue(ID,out var 文書)){return null;}
        var 一覧=文書.オブジェクト;
        if(this.選択表名 is{} 表){return 一覧.FirstOrDefault(項目=>項目.Kind is "Table" or "Set"&&項目.Id==表);}
        if(this.実行問い合わせ is{} 問い合わせ){return 一覧.FirstOrDefault(項目=>項目.Kind==問い合わせ.Kind.ToString()&&項目.Id==問い合わせ.Path);}
        return null;
    }
}
