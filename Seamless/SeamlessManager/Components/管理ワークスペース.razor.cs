using Seamless.Management.Server;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    [Parameter]public UserInfo? 利用者{get;set;}
    /// <summary>サーバーの起動設定にある環境名。ブラウザーのタブ名に出す。</summary>
    private string? 環境名;
    private TestDatabaseInfo? テストDB;
    private bool 題名反映済みか;
    private bool デバッガー状態を取得できるか;
    private bool デバッガー接続中か;
    private Task? デバッガー監視;
    [Parameter]public string? ビルド作業先{get;set;}
    [Parameter]public string? ビルド作業パス{get;set;}
    [Parameter]public string? ログアウト先{get;set;}
    [Parameter]public string? 起動ソリューション{get;set;}
    [Parameter]public SourceProjectOpenRequest? 起動プロジェクト{get;set;}
    private void ソリューションを開く時(){
        this.管理ペインを選ぶ(管理ペイン.プロジェクト);
        this.プロジェクト対象定義ID=null;
        this.ソリューション参照か=true;
    }
    private ElementReference 根,新保存先入力,メニュー起点,文書操作起点,表名入力;
    private Guid? 表名フォーカス待ち;
    private IJSObjectReference? モジュール,相互操作;
    private DotNetObjectReference<管理ワークスペース>? 参照;
    private readonly CancellationTokenSource 寿命=new();
    private bool 破棄済みか;
    private bool Gateway公開カタログか;
    private bool 開発校正比較対応か;
    private Task? 公開カタログ監視;
    private CatalogDatabase[] DB一覧=[];
    private readonly Dictionary<string,文書状態> 文書一覧=new(StringComparer.Ordinal);
    private readonly 文書タブ順序 タブ順序=new([]);
    private string? 選択DBID;
    private long 次カーソル;
    private string カタログ版="";
    private bool 次ページがあるか,認証有効か=true;
    private bool 監査対応か,監査表示か,オンラインバックアップ対応か;
    private bool 監査を利用できるか=>this.監査対応か&&this.権限があるか("*",ManagementPermission.Manage);
    private void 監査を開く(){if(this.監査を利用できるか){this.管理ペインを選ぶ(管理ペイン.監査);}}
    private bool 利用者管理対応か,利用者管理表示か,管理未保存か;
    private bool 設定対応か,設定表示か,設定未保存か;
    private bool ロール対応か,ロール表示か,ロール未保存か;
    private bool ロールを利用できるか=>this.ロール対応か&&this.権限があるか("*",ManagementPermission.Manage);
    private void ロールを開く(){if(this.ロールを利用できるか){this.管理ペインを選ぶ(管理ペイン.ロール);}}
    private bool 設定を利用できるか=>this.設定対応か&&this.権限があるか("*",ManagementPermission.Manage);
    private void 設定を開く(){if(this.設定を利用できるか){this.管理ペインを選ぶ(管理ペイン.設定);}}
    private bool 利用者管理を利用できるか=>this.利用者管理対応か&&this.権限があるか("*",ManagementPermission.Manage);
    private void 利用者管理を開く(){if(this.利用者管理を利用できるか){this.管理ペインを選ぶ(管理ペイン.利用者);}}
    private enum 管理ペイン{監査,ロール,設定,利用者,プロジェクト}
    private void 管理ペインを選ぶ(管理ペイン ペイン){
        this.対象選択世代++;
        this.物理構成表示=false;
        this.監査表示か=ペイン==管理ペイン.監査;
        this.ロール表示か=ペイン==管理ペイン.ロール;
        this.設定表示か=ペイン==管理ペイン.設定;
        this.利用者管理表示か=ペイン==管理ペイン.利用者;
        this.プロジェクト表示か=ペイン==管理ペイン.プロジェクト;
    }
    private const string 保存先ビュー名="StorageStatus";
    private string? システムビュー表示;
    private bool 物理構成表示;
    private bool 作業画面を選択中か=>this.選択DBID is not null||this.選択作業文書ID is not null||this.DB変更一覧表示か||
        this.ロール表示か||this.設定表示か||this.利用者管理表示か||this.監査表示か||this.プロジェクト表示か;
    private bool 物理構成を表示するか=>this.設定を利用できるか&&(this.物理構成表示||!this.作業画面を選択中か);
    private string 作業場所{get{if(this.物理構成を表示するか){return "物理構成";}if(this.ロール表示か){return "ロールと権限";}if(this.設定表示か){return "サーバー設定";}if(this.利用者管理表示か){return "利用者";}if(this.監査表示か){return "監査";}return "データベース";}}
    private sealed record 実行操作(long 番号,string 案内,string? 対象,long 開始時刻,bool 専用の時計か,OperationProgress? 進捗=null);
    private readonly List<実行操作> 実行中の操作=[];
    private long 操作受付番号;
    private int 処理中数=>this.実行中の操作.Count;
    private string 案内=表示文言.取得("接続しています…");
    private bool 外部取り込みできるか,外部取り込み表示か;
    private bool エラーか,表入力中か,DB名編集中か,DB保存先指定中か,保存先フォーカス待ちか,プロジェクト生成中か;
    private string? 選択表名;
    private string 新プロジェクト保存先="",表名="NewTable",スキーマ名="";
    private string 表入力方式="Table";
    private Definition? 作成完了定義;
    private string? 作成完了DB名;
    private SourceProjectDocument? 作成済みプロジェクト;
    private string? プロジェクト対象定義ID;
    private readonly List<列入力> 入力列=[];
    private (string? 定義ID,string[] 型) プロジェクト型候補=(null,[]);
    private static readonly string[] 共通型候補=CSharpTypeCompletion.CommonTypes.ToArray();
    private string[] 型候補=>this.現在文書?.型候補(this.プロジェクト型候補)??共通型候補;
    private TableDesign? 編集前の表;
    private コマンド登録<管理対象>? コマンド;
    private 管理対象? メニュー対象;
    private string? メニューID;
    private string メニュー見出し="操作";
    private long メニュー世代;
    private double メニューX,メニューY;
    private bool パレットか;
    private readonly 管理作業時計 作業時計=new();
    private bool 操作中か=>this.コマンド?.実行中か==true||this.処理中数>0||this.ソース下書き処理中か||this.作業時計.実行中か;
    private void 作業時計変更時(){if(!this.破棄済みか){_=this.InvokeAsync(this.StateHasChanged);}}
    private static string 適用時計の案内(文書状態 文書)=>表示文言.取得(文書.DB変更 is{Delete:true}?"データベースを削除中":"スキーマ変更を適用中");
    private 実行操作? 表示中の操作=>this.作業時計.実行中か?null:
        this.実行中の操作.FindLast(操作=>!操作.専用の時計か)??this.ソース下書き操作;
    private 実行操作? ソース下書き操作;
    private void ソース下書き処理変更時(bool 処理中){
        this.ソース下書き処理中か=処理中;
        if(!処理中){this.ソース反映基準=null;}
        this.ソース下書き操作=処理中?new(++this.操作受付番号,表示文言.取得("C# ソースを下書きに反映中"),null,Environment.TickCount64,false):null;
    }
    private bool DB作成できるか=>this.未公開DB一覧使用可能か&&!this.作業時計.実行中か&&this.認証有効か&&this.利用者 is{Disabled:false} 利用者&&利用者.Grants.Any(許可=>(許可.Permissions&ManagementPermission.Edit)!=0);
    private 文書状態? 現在文書{get{if(this.選択DBID is not null&&!this.公開情報表示か(this.選択DBID)&&this.文書一覧.TryGetValue(this.選択DBID,out var 文書)){return 文書;}return null;}}
    private bool スナップショット検証対応か;
    private bool スナップショット計画対応か;
    private bool DB確認時ビルド対応か;
    private bool ソリューション取り込み可能か,ソリューション参照か,プロジェクト表示か,プロジェクト未保存か,ソース操作できるか,ソース参照できるか,ソース下書きできるか,ソース成果物できるか,ソースSDKビルドできるか,ソース成果物取込できるか,ソース下書き処理中か,ソース競合できるか,ソース構成できるか;
    private bool 未保管の作業があるか=>this.DB名編集中か||this.DB名前変更ID is not null||this.DBツリー画面.Values.Any(木=>木.未保存か)||this.ロール未保存か||this.設定未保存か||this.管理未保存か||this.プロジェクト未保存か||this.文書一覧.Values.Any(文書=>文書.未保管か)||this.関数定義文書.Values.Any(文書=>文書.未保管か)||this.対象文書一覧.Values.Any(文書=>文書.編集中か||文書.データ編集中か);

    protected override void OnInitialized(){
        this.作業時計.終了=this.寿命.Token;
        this.作業時計.変更時+=this.作業時計変更時;
        this.コマンド=new(new 操作コマンド<管理対象>[]{
            new("登録関数データ","データ",対象=>対象.種類=="登録関数",_=>true,対象=>this.登録関数表示時Async(対象,"データ"),["data","function"],アイコン:"データ"),
            new("登録関数編集","構造",対象=>対象.種類=="登録関数",対象=>this.対象文書(対象) is{} 文書&&this.権限があるか(文書.DB.Name,ManagementPermission.Edit),対象=>this.登録関数表示時Async(対象,"構造"),["edit","function"],アイコン:"編集"),
            new("登録関数CSharp","C#",対象=>対象.種類=="登録関数",_=>true,対象=>this.登録関数表示時Async(対象,"C#"),["source","function"],アイコン:"ソース"),
            new("登録関数計画","実行計画",対象=>対象.種類=="登録関数",_=>true,対象=>this.登録関数表示時Async(対象,"実行計画"),["plan","function"],アイコン:"計画"),
            new("表の列追加","列を追加",対象=>対象.種類 is "表追加" or "表",対象=>this.作成できるか(対象),対象=>this.表追加編集Async(対象,true),["column","追加"],アイコン:"列を追加"),
            new("表の主キー","主キーを編集",対象=>対象.種類 is "表追加" or "表",対象=>this.作成できるか(対象),対象=>this.表追加編集Async(対象,false),["key","primary"],アイコン:"編集"),
            new("表の外部キー","外部キーをC#で追加",対象=>対象.種類 is "表追加" or "表",対象=>this.作成できるか(対象),対象=>this.対象表示を開くAsync(対象.ID,対象.表!,"C#"),["foreign","relation","参照"],アイコン:"ソース"),
            new("スキーマ作成","スキーマ",対象=>追加項目か(対象,"Schema")&&対象.スキーマ.Length==0,対象=>this.作成できるか(対象),対象=>{this.スキーマ作成開始時(対象);return Task.CompletedTask;},["schema","作成"],アイコン:"スキーマ"),
            new("テーブル作成","テーブル",対象=>追加項目か(対象,"Table"),対象=>this.作成できるか(対象),対象=>{this.表作成開始時(this.文書一覧[対象.ID],対象.スキーマ);return Task.CompletedTask;},["table","作成"],アイコン:"テーブル"),
            new("リレーション作成","リレーション",対象=>追加項目か(対象,"Relation"),対象=>this.作成できるか(対象),対象=>{this.表作成開始時(this.文書一覧[対象.ID],対象.スキーマ,リレーションか:true);return Task.CompletedTask;},["relation","作成"],アイコン:"テーブル"),
            new("ビュー作成","ビュー",対象=>追加項目か(対象,"View"),対象=>this.作成できるか(対象),対象=>{this.問い合わせ作成開始時(対象,DatabaseQueryKind.View);return Task.CompletedTask;},["view","作成"],アイコン:"ビュー"),
            new("関数作成","関数",対象=>追加項目か(対象,"Function"),対象=>this.作成できるか(対象),対象=>{this.問い合わせ作成開始時(対象,DatabaseQueryKind.ScalarFunction);return Task.CompletedTask;},["function","値","行","作成"],アイコン:"関数"),
            new("その他の定義","C#でその他の定義を追加",対象=>追加項目か(対象,"Other"),対象=>this.作成できるか(対象),対象=>{this.文書を選ぶ(対象.ID);this.プロジェクト対象定義ID=null;this.ソリューション参照か=false;this.プロジェクト表示か=true;return Task.CompletedTask;},["stored","procedure","作業辞書","定義"],グループ:"その他",アイコン:"ソース"),
            new("問い合わせ編集","問い合わせを編集",対象=>対象.種類=="問い合わせ",対象=>this.対象文書(対象) is{} 文書&&this.権限があるか(文書.DB.Name,ManagementPermission.Edit),対象=>this.対象表示を開くAsync(対象.ID,対象.表!,"構造"),["view","function","編集"],アイコン:"編集"),
            new("設定","サーバー設定を表示",対象=>対象.種類 is not ("作成" or "表追加")&&this.設定を利用できるか,_=>this.設定を利用できるか,_=>{this.設定を開く();return Task.CompletedTask;},["settings","server","接続","通信予算","参照監査"],グループ:"表示",アイコン:"設定"),
            new("利用者","利用者を管理",対象=>対象.種類 is not ("作成" or "表追加")&&this.利用者管理を利用できるか,_=>this.利用者管理を利用できるか,_=>{this.利用者管理を開く();return Task.CompletedTask;},["users","account","アカウント","権限"],グループ:"表示",アイコン:"利用者"),
            new("監査","監査を表示",対象=>対象.種類 is not ("作成" or "表追加")&&this.監査を利用できるか,_=>this.監査を利用できるか,_=>{this.監査を開く();return Task.CompletedTask;},["audit","履歴","ログ","集計","転記"],グループ:"表示",アイコン:"監査"),
            new("表データ","行データを参照・編集",対象=>対象.種類=="表",_=>true,対象=>this.対象表示を開くAsync(対象.ID,対象.表!,"データ"),["data","rows","行","レコード","table"],アイコン:"データ"),
            new("表を編集","テーブルを編集",対象=>対象.種類=="表",対象=>this.対象文書(対象) is{} 文書&&this.権限があるか(文書.DB.Name,ManagementPermission.Edit),対象=>this.対象表示を開くAsync(対象.ID,対象.表!,"構造"),["列","設計","edit"],アイコン:"編集"),
            new("表ソース","C#の定義を開く",対象=>対象.種類=="表",_=>true,対象=>this.対象表示を開くAsync(対象.ID,対象.表!,"C#"),["source","コード"],アイコン:"ソース"),
            new("全ソース","全ソースを表示",対象=>!this.DB確認時ビルド対応か&&対象.種類 is "DB" or "分類",_=>this.認証有効か,対象=>this.生成コードを開くAsync(対象,true),["source","generated","生成","全ソース"],アイコン:"ソース"),
            new("生成コード","C#",対象=>!this.DB確認時ビルド対応か&&対象.種類 is "表" or "問い合わせ" or "スキーマ" or "オブジェクト分類",_=>this.認証有効か,this.対象CSharpを開くAsync,["generated","生成","コード"],アイコン:"ソース"),
            new("DB表示上","上へ移動",対象=>対象.種類=="DB"&&this.対象DB(対象) is{IsSystem:false},対象=>this.DB表示順を変更できるか(対象,-1),対象=>this.DB表示順を変更Async(対象,-1),["order","up","表示順"],グループ:"表示順（このブラウザー）",アイコン:"上"),
            new("DB表示下","下へ移動",対象=>対象.種類=="DB"&&this.対象DB(対象) is{IsSystem:false},対象=>this.DB表示順を変更できるか(対象,1),対象=>this.DB表示順を変更Async(対象,1),["order","down","表示順"],グループ:"表示順（このブラウザー）",アイコン:"下"),
            new("DB表示既定","既定の表示順に戻す",対象=>対象.種類=="DB"&&this.対象DB(対象) is{IsSystem:false},対象=>this.表示状態操作 is not null&&this.表示状態診断 is null&&this.DBの表示順.保存値.Length>0&&this.対象DB(対象) is{} DB&&this.権限があるか(DB.Name,ManagementPermission.View),_=>this.DB表示順を戻すAsync(),["order","reset","表示順"],グループ:"表示順（このブラウザー）",アイコン:"戻す"),
            new("開く","開く",対象=>対象.種類=="DB",_=>this.認証有効か,対象=>this.DBを開く時Async(対象.ID),["open","表示"],アイコン:"開く"),
            new("関係代数変換","関係代数に変換",対象=>対象.種類=="DB"&&this.関係代数変換を開けるか(this.対象DB(対象)),
                _=>true,対象=>this.関係代数変換を開くAsync(this.対象DB(対象)!),["rel","関係代数","変換"],アイコン:"DB"),
            new("DB設定","DB 設定",対象=>対象.種類=="DB"&&this.対象DB(対象) is{CanManageCalibrationSettings:true},
                _=>true,対象=>this.DB管理画面を開く(対象.ID,true),["settings","校正"],アイコン:"設定"),
            new("DB削除","データベースの削除・取消",対象=>対象.種類=="DB"&&this.DB一括適用対応か,
                対象=>this.対象DB(対象) is{} DB&&this.DB削除を下書きにできるか(DB),対象=>this.DB削除を切り替えるAsync(this.対象DB(対象)!),["削除","delete"],アイコン:"削除"),
            new("新しいDB","新しいデータベース",対象=>対象.種類=="分類"&&this.DB一括適用対応か,_=>this.DB作成できるか,_=>{this.新規DB開始時();return Task.CompletedTask;},["作成","database","new"],アイコン:"DB"),
            new("外部DB取り込み","外部DBからインポート",対象=>対象.種類=="分類",_=>this.外部取り込みを開始できるか,_=>this.外部取り込み開始時Async(),["取り込み","import","sqlserver"],アイコン:"DB"),
            new("更新","一覧を更新",対象=>対象.種類 is not ("作成" or "表追加"),_=>this.認証有効か,_=>this.更新Async(),["再取得","refresh"],グループ:"表示",アイコン:"更新"),
            new("計画","実行計画を表示",対象=>対象.種類=="問い合わせ",対象=>this.対象文書(対象) is not null,対象=>this.対象表示を開くAsync(対象.ID,対象.表!,"実行計画"),["plan","flinq","最適化"],グループ:"表示",アイコン:"計画"),
            new("問い合わせ最適化","最適化を見る",対象=>対象.種類=="問い合わせ"&&
                this.対象文書(対象)?.オブジェクト.Any(項目=>項目.Id==対象.表&&項目.Kind is "View" or "ScalarFunction" or "TableFunction")==true,
                _=>this.認証有効か,対象=>this.対象表示を開くAsync(対象.ID,対象.表!,"最適化"),["flinq","optimization","段階"],グループ:"表示",アイコン:"計画"),
            new("保管","下書きを保管",対象=>対象.種類 is not ("作成" or "表追加")&&this.対象文書(対象) is{DB変更:not{Delete:true}},対象=>this.対象文書(対象) is{} 文書&&this.権限があるか(文書.DB.Name,ManagementPermission.Edit),対象=>this.下書きを保管Async(this.対象文書(対象)!),["保存","save","draft"],ショートカット:"",アイコン:"保存"),
            new("閉じる","この表示を閉じる",対象=>対象.種類=="文書",_=>true,対象=>{this.作業文書を閉じる(対象.文書ID??対象.ID);return Task.CompletedTask;},["close","文書"],グループ:"表示",アイコン:"閉じる"),
            new("対象コピー","コピー",対象=>対象.種類 is "表" or "問い合わせ",対象=>this.作成できるか(対象),対象=>this.ツリー操作をメニューから実行Async(対象,(_,項目)=>this.ツリーコピーAsync(対象.ID,項目,メニューから:true)),["copy","複製"],アイコン:"コピー"),
            new("スキーマ削除","削除",対象=>対象.種類=="スキーマ",対象=>this.作成できるか(対象),対象=>this.スキーマ削除をメニューから実行Async(対象),["delete","remove","schema"],アイコン:"削除"),
            new("対象削除","削除",対象=>対象.種類 is "表" or "問い合わせ",対象=>this.作成できるか(対象),対象=>this.ツリー操作をメニューから実行Async(対象,(_,項目)=>this.ツリー削除Async(対象.ID,項目,メニューから:true)),["delete","remove"],アイコン:"削除"),
        }.Select(操作=>操作 with{表示するか=対象=>操作.表示するか(対象)&&this.公開メニュー操作か(対象,操作.ID)&&this.ツリーメニュー操作か(対象,操作.ID)&&
            (!this.パレットか||操作.ID is not ("設定" or "利用者" or "監査" or "保管" or "新しいDB" or "プロジェクト"))}));
    }
    private async Task 初期カタログを読むAsync(){
        var 終了=this.寿命.Token;
        var 情報取得=this.管理操作.InfoAsync(終了);
        var 一覧取得=this.管理操作.DatabasesAsync(cancellationToken:終了);
        await Task.WhenAll(情報取得,一覧取得);
        if(終了.IsCancellationRequested){return;}
        var 情報=await 情報取得;
        this.表示状態インスタンスID=情報.InstanceId;
        this.環境名=情報.EnvironmentName;
        this.デバッガー状態を取得できるか=情報.Capabilities.Contains(ManagementService.DebuggerStatusCapability,StringComparer.Ordinal);
        this.テストDB=情報.TestDatabase;
        this.Gateway下書き対応か=情報.Capabilities.Contains("GatewaySchemaDraftV1",StringComparer.Ordinal);
        this.Gateway公開カタログか=情報.Capabilities.Contains("PublishedDatabaseCatalogV1",StringComparer.Ordinal);
        this.開発校正比較対応か=情報.Capabilities.Contains(Server.ManagementService.DevelopmentCalibrationComparisonCapability,StringComparer.Ordinal);
        this.GatewaySQL実行履歴対応か=情報.Capabilities.Contains("GatewaySqlProcedureHistoryV1",StringComparer.Ordinal);
        this.資源計測対応か=情報.Capabilities.Contains("ResourceHeatV1",StringComparer.Ordinal);
        this.ロール対応か=情報.Capabilities.Contains("DatabaseAuthorizationV1",StringComparer.Ordinal);
        this.設定対応か=情報.Capabilities.Contains("ServerSettingsV1",StringComparer.Ordinal);
        this.利用者管理対応か=情報.Capabilities.Contains("UserProfilesV1",StringComparer.Ordinal);
        this.監査対応か=情報.Capabilities.Contains("AuditSearchV1",StringComparer.Ordinal);
        this.オンラインバックアップ対応か=情報.Capabilities.Contains("OnlineDatabaseBackupV1",StringComparer.Ordinal);
        this.スナップショット検証対応か=情報.Capabilities.Contains("DatabaseSnapshotPreviewV1",StringComparer.Ordinal);
        this.スナップショット計画対応か=情報.Capabilities.Contains("DatabaseSnapshotPlansV1",StringComparer.Ordinal);
        this.DB確認時ビルド対応か=情報.Capabilities.Contains("DatabaseSdkConfirmationV1",StringComparer.Ordinal);
        this.DB一括適用対応か=情報.Capabilities.Contains("DatabaseDraftV1",StringComparer.Ordinal);
        this.ソリューション取り込み可能か=情報.Capabilities.Contains("OwnerSolutionDraftsV1",StringComparer.Ordinal);
        this.ソース構成できるか=情報.Capabilities.Contains("OwnerSourceConfigurationsV1",StringComparer.Ordinal);
        this.ソース競合できるか=情報.Capabilities.Contains("OwnerSourceConflictsV1",StringComparer.Ordinal);
        this.ソース操作できるか=情報.Capabilities.Contains("OwnerSourceProjectsV1",StringComparer.Ordinal);
        this.DBエクスポート対応か=情報.Capabilities.Contains("OwnerExternalExportV1",StringComparer.Ordinal)&&this.管理操作 is IManagementExportOperations;
        this.外部取り込みできるか=情報.Capabilities.Contains("OwnerExternalTransferV1",StringComparer.Ordinal)&&this.管理操作 is IManagementTransferOperations;
        this.ソース参照できるか=情報.Capabilities.Contains("OwnerSourceDirectoryV1",StringComparer.Ordinal);
        this.ソース下書きできるか=情報.Capabilities.Contains("OwnerSourceDraftsV1",StringComparer.Ordinal);
        this.ソース成果物できるか=情報.Capabilities.Contains("OwnerSourceBuildsV1",StringComparer.Ordinal);
        this.ソースSDKビルドできるか=情報.Capabilities.Contains("OwnerSourceSdkBuildV1",StringComparer.Ordinal);
        this.ソース成果物取込できるか=情報.Capabilities.Contains("OwnerSourceBuildImportsV1",StringComparer.Ordinal)&&情報.Capabilities.Contains("OwnerSourceBuildPublicationV1",StringComparer.Ordinal);
        this.一覧を反映(await 一覧取得);
        this.案内=表示文言.取得("接続済み");
        this.表示状態情報読込済みか=true;
    }
    private async Task 画面イベントを初期化Async(){
        this.参照=DotNetObjectReference.Create(this);
        this.モジュール=await this.スクリプト.InvokeAsync<IJSObjectReference>("import","./_content/Seamless.Management.Components/interaction.js");
        this.相互操作=await this.モジュール.InvokeAsync<IJSObjectReference>("初期化",this.根,this.参照);
        this.オブジェクト順モジュール=await this.スクリプト.InvokeAsync<IJSObjectReference>("import","./_content/Seamless.Management.Components/object-order.js");
        this.オブジェクト順操作=await this.オブジェクト順モジュール.InvokeAsync<IJSObjectReference>("initialize",this.根,this.参照);
        await this.サイドバーを初期化Async();
        if(this.サイドバー操作 is null){throw new InvalidOperationException("Sidebar initialization did not complete.");}
    }
    protected override async Task OnAfterRenderAsync(bool firstRender){
        try{
            if(firstRender){
                var 終了=this.寿命.Token;
                await Task.WhenAll(this.初期カタログを読むAsync(),this.画面イベントを初期化Async());
                if(終了.IsCancellationRequested||this.破棄済みか){return;}
                // 最初のクリックを、以前の開閉状態で上書きしない。
                await this.ブラウザー表示状態を準備Async();
                if(終了.IsCancellationRequested||this.破棄済みか){return;}
                if(this.ソース操作できるか&&this.起動ソリューション is not null){this.ソリューションを開く時();}
                this.操作受付中か=true;
                if(this.デバッガー状態を取得できるか){this.デバッガー監視=this.デバッガーを監視Async(終了);}
                await this.InvokeAsync(this.StateHasChanged);
                return;
            }
            if(!this.操作受付中か||this.破棄済みか){return;}
            if(this.表示状態情報読込済みか&&!this.題名反映済みか){this.題名反映済みか=true;await this.モジュール!.InvokeVoidAsync("題名に環境名を出す",this.環境名);}
            if(this.Gateway公開カタログか&&this.表示状態情報読込済みか){this.公開カタログ監視??=this.公開カタログ監視Async(this.寿命.Token);}
            if(this.保存先フォーカス待ちか&&this.操作受付中か&&this.現在文書?.定義.Id==this.作成完了定義?.Id&&this.現在対象文書 is{対象:null,スキーマか:false}){this.保存先フォーカス待ちか=false;await this.新保存先入力.FocusAsync();}
            if(this.表名フォーカス待ち is{} 入力ID){
                this.表名フォーカス待ち=null;
                if(this.新規作成入力?.ID==入力ID&&this.作成入力表示中か&&this.表入力中か&&this.モジュール is{} モジュール){
                    await モジュール.InvokeVoidAsync("作成名を入力する",this.表名入力);
                }
            }
            var 初回読込=this.初回未公開DB読込 is null&&this.DB一括適用対応か;
            this.初回未公開DB読込??=this.初回未公開DBを読むAsync();
            await this.システム追加を反映Async();
            await this.初回未公開DB読込;
            if(this.破棄済みか){return;}
            if(初回読込){await this.InvokeAsync(this.StateHasChanged);}
            await this.ブラウザー表示状態を反映Async();
            await this.選んだ関係をツリーに表示Async();
            this.表示中の下書きを検証();
            await this.対象の生成コードを更新Async();
        }catch(JSDisconnectedException){}
        catch(OperationCanceledException)when(this.寿命.IsCancellationRequested){}
        catch(Exception 例外)when(!this.操作受付中か&&(例外 is JSException or InvalidOperationException or ManagementException or IOException or System.Net.Sockets.SocketException or OperationCanceledException)){
            this.画面初期化失敗か=true;
            this.エラーか=true;this.案内=例外.Message;
            if(!this.破棄済みか){await this.InvokeAsync(this.StateHasChanged);}
        }
    }
    private async Task デバッガーを監視Async(CancellationToken 取消){
        try{
            while(!取消.IsCancellationRequested){
                bool 接続中;
                try{
                    接続中=await this.管理操作.IsDebuggerAttachedAsync(取消);
                }catch(Exception 例外)when(例外 is IOException or ManagementException or TimeoutException or System.Net.Sockets.SocketException or System.Net.Http.HttpRequestException or OperationCanceledException){
                    接続中=false;
                }
                取消.ThrowIfCancellationRequested();
                if(this.デバッガー接続中か!=接続中){
                    this.デバッガー接続中か=接続中;
                    this.StateHasChanged();
                }
                await Task.Delay(TimeSpan.FromSeconds(5),取消);
            }
        }catch(OperationCanceledException)when(取消.IsCancellationRequested){}
    }
    private bool 権限があるか(string DB,ManagementPermission 権限)=>this.認証有効か&&this.利用者 is{Disabled:false} 利用者&&利用者.Grants.Any(許可=>(許可.Database=="*"||許可.Database==DB)&&(許可.Permissions&権限)==権限);
    private CatalogDatabase? 対象DB(管理対象 対象)=>this.DB一覧.FirstOrDefault(DB=>DB.Id==対象.ID);
    private 文書状態? 対象文書(管理対象 対象){if(this.公開情報表示か(対象.ID)){return null;}if(対象.文書ID is{} ID&&this.対象文書一覧.TryGetValue(ID,out var 作業文書)){return this.対象の定義文書(作業文書);}this.文書一覧.TryGetValue(対象.ID,out var 文書);return 文書;}
    private string? 操作完了音;
    private long 操作完了音番号;
    private void 操作音を通知(string 音){this.操作完了音=音;this.操作完了音番号++;}
    private async Task 処理Async(Func<Task> 処理,string 待機案内,string? 時計キー=null,string? 時計対象=null,OperationProgress? 進捗=null){
        using var 時計=時計キー is null?null:this.作業時計.開始(時計キー,表示文言.取得(待機案内),時計対象);
        if(時計キー is not null&&時計 is null){return;}
        this.エラーか=false;
        var 番号=++this.操作受付番号;
        this.実行中の操作.Add(new(番号,表示文言.取得(待機案内),時計対象,Environment.TickCount64,時計キー is not null,進捗));
        try{
            if(this.操作受付中か){this.StateHasChanged();await Task.Yield();}
            await 処理();
        }
        catch(Exception 例外){this.エラーか=true;this.案内=例外.Message;this.操作音を通知(例外 is OperationCanceledException?"cancel":"error");if(例外 is ManagementException{Code:"Authentication"}){this.認証有効か=false;}}
        finally{
            this.実行中の操作.RemoveAll(操作=>操作.番号==番号);
            if(this.操作受付中か&&!this.破棄済みか){this.StateHasChanged();}
        }
    }
    private void 一覧を反映(CatalogPage<CatalogDatabase> ページ){
        this.DB一覧=ページ.Items;
        this.カタログ版=ページ.VersionToken;
        this.次カーソル=ページ.NextCursor;
        this.次ページがあるか=ページ.HasMore;
    }
    private long 一覧要求番号,反映済み一覧番号,一覧置換番号;
    private bool 一覧の取得者が現行か(string? 取得者)=>!this.破棄済みか&&this.認証有効か&&this.利用者 is{Disabled:false} 現在&&現在.Name==取得者;
    // 同じ利用者の認証・権限エラーは、一覧の更新順序にかかわらず通知する。
    private bool 旧一覧の取得失敗か(Exception 例外,string? 取得者,bool 置換済みか){
        if(取得者!=this.利用者?.Name){return 例外 is ManagementException||一覧通信エラーか(例外);}
        return 置換済みか&&(例外 is ManagementException{Code:"CatalogChanged"}||一覧通信エラーか(例外));
    }
    // 同じ版を照合しただけの要求では、進行中の項目取得を無効にしない。
    private bool 一覧が現行か(long 番号)=>番号==this.一覧置換番号&&this.認証有効か&&!this.破棄済みか;
    private async Task<long?> 公開一覧を更新Async(bool 強制か){
        var 取得者=this.利用者?.Name;
        var 番号=++this.一覧要求番号;
        var 終了=this.寿命.Token;
        CatalogPage<CatalogDatabase> ページ;
        List<CatalogDatabase>? 全件=null;
        try{
            ページ=await this.管理操作.DatabasesAsync(cancellationToken:終了);
            if(番号<this.反映済み一覧番号||!this.一覧の取得者が現行か(取得者)){return null;}
            if(!強制か&&ページ.VersionToken==this.カタログ版){
                // 現在の版を確認した後は、それ以前の要求で届く別の版を採用しない。
                this.反映済み一覧番号=番号;
                return null;
            }
            while(ページ.HasMore){
                全件??=new(ページ.Items);
                ページ=await this.管理操作.DatabasesAsync(ページ.NextCursor,ページ.VersionToken,終了);
                if(番号<this.反映済み一覧番号||!this.一覧の取得者が現行か(取得者)){return null;}
                全件.AddRange(ページ.Items);
            }
        }catch(Exception 例外)when(this.旧一覧の取得失敗か(例外,取得者,番号<this.反映済み一覧番号)){
            旧一覧の取得失敗を記録(例外);
            return null;
        }
        終了.ThrowIfCancellationRequested();
        IEnumerable<CatalogDatabase> 取得済み=全件 is null?ページ.Items:全件;
        var 公開=取得済み.ToDictionary(DB=>DB.Id,StringComparer.Ordinal);
        foreach(var 旧 in this.DB一覧){
            if(公開.TryGetValue(旧.Id,out var 現在)){
                if(旧.DefinitionId!=現在.DefinitionId){this.DB文書を外す(旧);}
            }else if(未公開DBか(旧)){
                全件??=new(ページ.Items);全件.Add(旧);
            }else{this.DB文書を外す(旧);}
        }
        this.反映済み一覧番号=番号;
        this.次ページ読込中=null;
        this.一覧を反映(全件 is null?ページ:ページ with{Items=全件.ToArray()});
        this.一覧置換番号=番号;
        return 番号;
    }
    private async Task 更新Async(){
        var 取得者=this.利用者?.Name;
        if(await this.公開一覧を更新Async(強制か:true) is not{} 番号){return;}
        try{
            if(this.DB一括適用対応か){
                await (this.初回未公開DB読込??Task.CompletedTask);
                if(!this.一覧が現行か(番号)||!this.一覧の取得者が現行か(取得者)){return;}
                await this.未公開DBを読むAsync();
            }
            foreach(var DB in this.DB一覧){
                if(!this.一覧が現行か(番号)||!this.一覧の取得者が現行か(取得者)){return;}
                if(DB.Version<=0){continue;}
                if(this.公開情報表示か(DB.Id)){await this.公開DBを読むAsync(DB,一覧番号:番号);}
                else if(this.文書一覧.TryGetValue(DB.Id,out var 文書)){
                    文書.DB情報を更新(DB);
                    await this.登録関数を読むAsync(DB,一覧番号:番号);
                }
            }
            if(this.一覧が現行か(番号)&&this.一覧の取得者が現行か(取得者)){this.案内=表示文言.取得("接続済み");}
        }catch(Exception 例外)when(this.旧一覧の取得失敗か(例外,取得者,!this.一覧が現行か(番号))){
            旧一覧の取得失敗を記録(例外);
        }
    }
    private Task 次ページ時Async()=>this.処理Async(this.DBの次ページを読むAsync,"DB 一覧の続きを読み込み中");
    private Task? 次ページ読込中;
    private async Task DBの次ページを読むAsync(){
        if(!this.次ページがあるか){return;}
        if(this.次ページ読込中 is{} 読込中){await 読込中;return;}
        var 処理=this.DBの次ページを追加Async();
        this.次ページ読込中=処理;
        try{await 処理;}
        finally{if(this.次ページ読込中==処理){this.次ページ読込中=null;}}
    }
    private static bool 一覧通信エラーか(Exception 例外)=>例外 is IOException or System.Net.Sockets.SocketException or System.Net.Http.HttpRequestException{StatusCode:null} or TimeoutException;
    private static void 旧一覧の取得失敗を記録(Exception 例外)=>System.Diagnostics.Trace.TraceInformation("更新前のDB一覧の取得が失敗しました。{0}",例外.GetType().Name);
    private async Task DBの次ページを追加Async(){
        var 取得者=this.利用者?.Name;var 版=this.カタログ版;var 次=this.次カーソル;
        bool 続きを追加できるか()=>this.次ページがあるか&&版==this.カタログ版&&次==this.次カーソル;
        CatalogPage<CatalogDatabase> ページ;
        try{ページ=await this.管理操作.DatabasesAsync(次,版,this.寿命.Token);}
        catch(Exception 例外)when(this.旧一覧の取得失敗か(例外,取得者,!続きを追加できるか())){
            旧一覧の取得失敗を記録(例外);
            return;
        }
        if(!this.認証有効か||this.破棄済みか){this.次ページがあるか=false;return;}
        if(!this.一覧の取得者が現行か(取得者)||!続きを追加できるか()){return;}
        this.DB一覧=[..this.DB一覧,..ページ.Items];
        this.次カーソル=ページ.NextCursor;this.次ページがあるか=ページ.HasMore;
    }
    private Task DBを開く時Async(string ID)=>this.DBまたはシステムビューを開く時Async(ID,"Databases");
    private Task DB変更確認を開くAsync(string ID){
        this.DB表示変更時(ID,DBタブ.定義);
        return this.DBを開く時Async(ID);
    }
    private Task DBまたはシステムビューを開く時Async(string ID,string システムビュー名)=>this.ノード選択処理Async(async 世代=>{
        var 取得者=this.利用者?.Name;
        try{
            if(!this.ノード選択中か(世代)||!await this.DB選択を照合Async(ID,削除予定を開くか:true,選択世代:世代)||!this.ノード選択中か(世代)){return;}
            await this.DBまたはシステムビューを開くAsync(ID,システムビュー名);
        }catch(Exception 例外)when(this.旧一覧の取得失敗か(例外,取得者,!this.ノード選択中か(世代))){
            旧一覧の取得失敗を記録(例外);
        }
    },"DB の内容を読み込み中",時計対象:this.DB一覧.FirstOrDefault(DB=>DB.Id==ID)?.Name);
    // 専用DBスレッドを共有する画面だけで調停する。手動の検証や適用は中断しない。
    private global::Seamless.Database.Gateway.Hosting.前景クエリの活動? 文書読込と自動検証=>this.管理操作 switch{
        BrowserManagementOperations ブラウザー=>ブラウザー.文書読込と自動検証,
        InProcessManagementHost 組込=>組込.文書読込と自動検証,
        _=>null
    };
    private async ValueTask<global::Seamless.Database.Gateway.Hosting.前景クエリの活動.校正リース?> 自動検証の順番を待つAsync(){
        if(this.文書読込と自動検証 is not{} 活動){return null;}
        while(true){
            this.寿命.Token.ThrowIfCancellationRequested();
            if(活動.校正を開始できるか() is{} 検証){return 検証;}
            await 活動.前景処理が終わるまで待つ(this.寿命.Token);
        }
    }
    private async Task<bool> DB選択を照合Async(string ID,bool 削除予定を開くか=false,long? 選択世代=null){
        var DB=this.DB一覧.FirstOrDefault(項目=>項目.Id==ID);
        if(DB is not null&&DB.Version>0&&!DB.IsSystem&&this.カタログ版.Length>0){
            var 定義ID=DB.DefinitionId;var 取得者=this.利用者?.Name;
            using var 照合=this.文書読込と自動検証?.前景クエリを始める();
            if(this.文書一覧.TryGetValue(ID,out var 文書)){this.自動検証を中断(文書);}
            await this.公開一覧を更新Async(強制か:false);
            if(!this.一覧の取得者が現行か(取得者)||選択世代 is{} 世代&&!this.ノード選択中か(世代)){return false;}
            DB=this.DB一覧.FirstOrDefault(項目=>項目.Id==ID&&項目.DefinitionId==定義ID);
        }
        if(DB is null){
            this.エラーか=true;this.案内="公開データベースの一覧が変わりました。更新された一覧から選び直してください。";
            return false;
        }
        return (削除予定を開くか&&this.DLL不一致のDB削除を開けるか(DB))||this.DB定義を開けるか(DB);
    }
    private bool DB定義を開けるか(CatalogDatabase DB){
        if(DB.HostCompatibilityError is{} DLLエラー){
            this.エラーか=true;this.案内=DLLエラー;return false;
        }
        if(DB.IsSystem||!string.IsNullOrWhiteSpace(DB.DefinitionId)){return true;}
        this.エラーか=true;this.案内=DB.PlacementError??"この保存先には登録済みのDB定義がありません。";
        return false;
    }
    private Task DBを開くAsync(string ID)=>this.DBまたはシステムビューを開くAsync(ID,"Databases");
    private async Task DBまたはシステムビューを開くAsync(string ID,string システムビュー名){
        var 開始世代=this.対象選択世代;
        var DB=this.DB一覧.Single(項目=>項目.Id==ID);
        if(this.DLL不一致のDB削除を開けるか(DB)){
            await this.DB文書を読み込むAsync(DB);
            if(!this.ノード選択中か(開始世代)){return;}
            if(this.文書一覧[ID].DB変更 is not{Delete:true}){
                this.DB定義を開けるか(DB);
                return;
            }
            this.システムビュー表示=null;
            this.文書を選ぶ(ID);
            this.タブ順序.追加(this.対象文書を取得(ID).ID);
            this.案内=表示文言.取得("このDBは削除予定です。");
            this.エラーか=false;
            return;
        }
        if(!this.DB定義を開けるか(DB)){return;}
        var 同期済みか=!this.文書一覧.TryGetValue(ID,out var 編集文書)||await this.定義編集を同期Async(編集文書,DBへ移動か:true);
        if(!this.ノード選択中か(開始世代)){return;}
        if(DB.IsSystem){this.文書を選ぶ(ID);this.システムビュー表示=システムビュー名;return;}
        // 定義と登録クエリを取得できるまで、元の作業文書と表の選択を保つ。
        await this.DB文書を読み込むAsync(DB);
        if(!this.ノード選択中か(開始世代)){return;}
        if(!this.文書一覧.ContainsKey(ID)&&!this.公開情報表示か(ID)){throw new ManagementException("NotFound",表示文言.取得("データベースがありません。"));}
        this.システムビュー表示=null;
        this.文書を選ぶ(ID);
        this.タブ順序.追加(ID);
        this.案内=同期済みか?"":表示文言.取得("反映できないC#入力を元のタブに保持しています。");
    }
    private readonly Dictionary<string,(Task 処理,CancellationTokenSource 取消)> DB文書読込中=new(StringComparer.Ordinal);
    private async Task DB文書を読み込むAsync(CatalogDatabase DB){
        if(this.DB文書読込中.TryGetValue(DB.Id,out var 読込中)){await 読込中.処理;return;}
        using var 取消=CancellationTokenSource.CreateLinkedTokenSource(this.寿命.Token);
        var 処理=this.DB文書読込本体Async(DB,取消.Token);
        if(処理.IsCompletedSuccessfully){return;}
        this.DB文書読込中.Add(DB.Id,(処理,取消));
        try{await 処理;}
        finally{
            if(this.DB文書読込中.TryGetValue(DB.Id,out var 現在)&&現在.取消==取消){this.DB文書読込中.Remove(DB.Id);}
        }
    }
    private async Task DB文書読込本体Async(CatalogDatabase DB,CancellationToken 取消){
        var ID=DB.Id;
        if(!this.権限があるか(DB.Name,ManagementPermission.Edit)){await this.公開DBを読むAsync(DB,取消);return;}
        if(!this.文書一覧.ContainsKey(ID)){
            using var 読込=this.文書読込と自動検証?.前景クエリを始める();
            var 取得者=this.利用者?.Name;
            void 編集権限を確認(){
                if(取得者!=this.利用者?.Name||!this.権限があるか(DB.Name,ManagementPermission.Edit)){throw new ManagementException("Permission",表示文言.取得("権限がありません。"));}
            }
            var 取得開始=Environment.TickCount64;
            var 公開取得=DB.Version>0?this.管理操作.GetDefinitionAsync(DB.DefinitionId,取消):null;
            var 下書き取得=this.管理操作.FindDraftAsync(DB.DefinitionId,取消);
            if(公開取得 is not null){await Task.WhenAll(公開取得,下書き取得);}
            var 公開=公開取得 is null?null:await 公開取得;
            var 下書き=await 下書き取得;
            DB読込時間("公開定義と下書き",取得開始);
            取消.ThrowIfCancellationRequested();
            編集権限を確認();
            if(公開 is null&&下書き is null){throw new ManagementException("NotFound","未公開DBの下書きがありません。");}
            var 文書=new 文書状態(DB,公開,下書き,this.寿命.Token);
            if(下書き is not null&&下書き.DatabaseChange is not{Delete:true}){
                try{文書.定義=Server.ExternalTransferService.PrepareImportedDefinition(文書.定義);}
                catch(ManagementException 例外){this.案内=例外.Message;this.エラーか=true;}
            }
            if(this.ソース成果物取込できるか&&文書.下書き版>0&&this.管理操作 is IManagementSourceOperations ソース操作){
                var 成果物=await ソース操作.FindImportedSourceBuildAsync(文書.検証キー,取消);
                編集権限を確認();
                if(成果物 is not null){文書.成果物を選択(成果物);}
            }
            取消.ThrowIfCancellationRequested();
            this.文書一覧.TryAdd(ID,文書);
            if(this.管理操作 is IManagedDatabaseSourceOperations{CanOpenManagedDatabaseSource:true} ソース編集&&
                await ソース編集.IsManagedSourceEditingAsync(DB.DefinitionId,取消)){
                取消.ThrowIfCancellationRequested();
                this.管理ソース監視を開始(ID);
            }
        }
        else if(this.開いた管理ソース.Contains(ID)){await this.管理ソースの下書きを読むAsync(this.文書一覧[ID]);}
        取消.ThrowIfCancellationRequested();
        if(DB.HostCompatibilityError is null&&DB.Version>0&&!this.登録関数一覧.ContainsKey(ID)){
            var 取得開始=Environment.TickCount64;
            await this.登録関数を読むAsync(DB,取消);
            DB読込時間("登録関数一覧",取得開始);
        }
    }
    private bool DB変更一覧表示か;
    private IEnumerable<文書状態> DB変更一覧=>this.DB一覧.Select(DB=>this.文書一覧.GetValueOrDefault(DB.Id))
        .OfType<文書状態>().Where(文書=>文書.未適用か||文書.未確定操作 is not null||
            this.対象文書一覧.Values.Any(対象=>対象.定義ID==文書.定義.Id&&対象.編集中か));
    private Task DB変更一覧を開くAsync()=>this.処理Async(async()=>{
        this.文書を選ぶ(null);
        var 操作印=this.現在の文書操作印();
        await (this.初回未公開DB読込??=this.初回未公開DBを読むAsync());
        if(this.破棄済みか||操作印!=this.現在の文書操作印()){return;}
        this.DB変更一覧表示か=true;
        while(this.次ページがあるか){
            await this.DBの次ページを読むAsync();
        }
        foreach(var DB in this.DB一覧.Where(DB=>!DB.IsSystem&&this.権限があるか(DB.Name,ManagementPermission.Edit)).ToArray()){
            if(!this.DB変更一覧表示か){break;}
            if(!this.文書一覧.ContainsKey(DB.Id)&&await this.管理操作.FindDraftAsync(DB.DefinitionId,this.寿命.Token) is not null){
                await this.DB文書を読み込むAsync(DB);
            }
        }
    },"DB の下書きと変更一覧を読み込み中");
    private void 文書を選ぶ(string? ID){
        this.物理構成表示=false;
        this.対象選択世代++;
        this.DB変更一覧表示か=false;
        this.ツリー所属選択中か=true;
        if(this.選択DBID!=ID){this.実行問い合わせ=null;this.選択表名=null;}
        this.ロール表示か=false;this.設定表示か=false;this.利用者管理表示か=false;this.監査表示か=false;this.プロジェクト表示か=false;this.選択DBID=ID;this.選択スキーマ名="";this.作成入力を閉じる();
        this.選択作業文書ID=null;if(ID is not null&&(this.文書一覧.ContainsKey(ID)||this.公開情報表示か(ID))){this.選択作業文書ID=this.対象文書を取得(ID).ID;}
    }
    private Task 下書きを保管Async(文書状態 文書)=>this.比較編集後の処理Async(文書,async()=>{
        this.ツリーの入力を確認(文書);
        await this.定義編集を同期Async(文書);
        if(!文書.未保管か&&!文書.定義が未適用か){
            this.案内=表示文言.取得("公開版からの変更はありません。");
            return;
        }
        var 結果=await this.同期済み下書きを保管Async(文書);
        this.案内=表示文言.取得("下書きを保管しました · r")+結果.Revision;
        this.操作音を通知("success");
    },"DB の下書きを保管中",時計対象:文書.DB.Name);
    private async Task<Draft> 下書き保管本体Async(文書状態 文書){
        if(文書.競合した下書き is not null){throw new ManagementException("Conflict",表示文言.取得("差分を確認して使用する下書きを選んでください。"));}
        this.ツリーの入力を確認(文書);
        await this.定義編集を同期Async(文書);
        return await this.同期済み下書きを保管Async(文書);
    }
    private async Task<Draft> 同期済み下書きを保管Async(文書状態 文書){
        if(文書.競合した下書き is not null){throw new ManagementException("Conflict",表示文言.取得("差分を確認して使用する下書きを選んでください。"));}
        this.ツリーの入力を確認(文書);
        this.自動検証を中断(文書);
        var 保存定義=文書.定義;
        Draft 結果;
        try{結果=await this.管理操作.SaveDraftAsync(this.保管要求(文書),this.寿命.Token);}
        catch(ManagementException 例外)when(例外.Code=="Conflict"){
            if(await this.最新下書きと照合Async(文書)&&文書.競合した下書き is not null){
                throw new ManagementException("Conflict",表示文言.取得("保管済みの下書きが更新されました。差分を確認してください。"));
            }
            throw;
        }
        if(未公開DBか(文書.DB)){this.未公開DB取得番号++;}
        文書.保管完了(保存定義,結果);return 結果;
    }
    private SaveDraftRequest 保管要求(文書状態 文書)=>new(文書.定義,文書.下書き版,文書.基準版,文書.基準版){
        ExpectedDraft=文書.下書き版>0?文書.保存済み:null,
        DatabaseChange=文書.DB変更,ClearDatabaseChange=this.DB変更を解除するか(文書),
        QueryRenames=文書.保管する問い合わせ改名
    };

    private bool DB変更を解除するか(文書状態 文書)=>this.DB一括適用対応か&&文書.定義.Kind==DefinitionKind.Database&&文書.DB変更 is null;
    // 定義本体は文書のハッシュで照合し、配列の要素を差し替えられる改名だけ予約時に複製する。
    private sealed class 検証内容(文書状態 元,bool 解除){
        private readonly long 下書き版=元.下書き版,基準版=元.基準版;
        private readonly string 定義=元.定義ハッシュ;
        private readonly string? 成果物=元.選択成果物?.BundleHash;
        private readonly DatabaseDraftChange? 変更=元.DB変更;
        private readonly QueryDraftRename[] 改名=元.保管する問い合わせ改名?.ToArray()??[];
        private readonly DraftContent? 保存済み=元.下書き版>0?元.保存済み with{QueryRenames=元.保存済み.QueryRenames.ToArray()}:null;
        public bool 一致(文書状態 文書,bool 解除するか)=>
            this.下書き版==文書.下書き版&&this.基準版==文書.基準版&&this.変更==文書.DB変更&&解除==解除するか&&
            this.定義==文書.定義ハッシュ&&this.成果物==文書.選択成果物?.BundleHash&&
            this.改名.AsSpan().SequenceEqual(文書.保管する問い合わせ改名)&&
            (this.保存済み is null||this.保存済み.DefinitionHash==文書.保存済み.DefinitionHash&&
                this.保存済み.DatabaseChange==文書.保存済み.DatabaseChange&&
                this.保存済み.QueryRenames.AsSpan().SequenceEqual(文書.保存済み.QueryRenames));
    }

    private sealed class 自動検証状態{
        public 検証内容? 入力;
        public 検証内容? 予約入力;
        public DateTimeOffset 検証開始時刻;
        public long 計時開始;
        public long 受付番号;
        public DraftKey? 検証キー;
        public CancellationTokenSource? 検証取消;
        public Task? 処理;
    }
    private readonly Dictionary<文書状態,自動検証状態> 自動検証一覧=[];
    private void 自動検証を中断(文書状態 文書){
        if(this.自動検証一覧.TryGetValue(文書,out var 検証)){検証.検証取消?.Cancel();}
    }
    private long 検証時計番号;
    private 自動検証状態? 表示中の検証時計=>!this.作業時計.実行中か&&this.現在文書 is{} 文書&&this.自動検証一覧.TryGetValue(文書,out var 検証)&&検証.計時開始!=0?検証:null;
    private 検証内容 検証入力(文書状態 文書)=>new(文書,this.DB変更を解除するか(文書));
    private bool 検証入力が一致(文書状態 文書,検証内容? 入力)=>入力 is not null&&入力.一致(文書,this.DB変更を解除するか(文書));
    private ChangePreview? 現在の検証(文書状態 文書)=>
        文書.競合した下書き is null&&this.自動検証一覧.TryGetValue(文書,out var 検証)&&this.検証入力が一致(文書,検証.入力)?文書.プレビュー:null;
    private bool 未保管の下書きを検証できるか(文書状態 文書)=>this.スナップショット検証対応か&&文書.定義.Kind==DefinitionKind.Database;
    private string? 適用不可理由(文書状態 文書,ChangePreview? 確認){
        if(文書.未確定操作 is not null){return 表示文言.取得("適用結果が未確定");}
        if(!文書.未適用か){return 表示文言.取得("適用する変更がありません。");}
        if(文書.競合した下書き is not null){return 表示文言.取得("DB画面で下書きの競合を解消してください。");}
        if(!this.権限があるか(文書.DB.Name,ManagementPermission.Apply)){return 表示文言.取得("適用する権限がありません。");}
        if(文書.DB変更 is{Delete:true}&&!this.権限があるか(文書.DB.Name,ManagementPermission.Manage)){return 表示文言.取得("適用する権限がありません。");}
        if(this.操作中か){return 表示文言.取得("処理中…");}
        if(!this.未保管の下書きを検証できるか(文書)&&(文書.未保管か||文書.下書き版==0)){
            return 表示文言.取得("この接続では保管後に自動検証できます。");
        }
        if(確認 is not null){return 確認.CanApply?null:表示文言.取得("下書きの検証に失敗しました。");}
        var 実行中=this.自動検証一覧.TryGetValue(文書,out var 検証)&&検証.処理 is{IsCompleted:false}&&
            検証.入力 is not null&&検証.入力==検証.予約入力;
        return 表示文言.取得(実行中?"下書きを検証中…":"下書きの検証を待っています。");
    }
    private DraftKey? 計画の検証キー(文書状態 文書)=>
        this.現在の検証(文書) is{CanApply:true,BundleHash:not null}&&
        this.自動検証一覧.GetValueOrDefault(文書)?.検証キー is{Snapshot:not null,BundleHash:not null} キー?キー:null;
    private enum DBタブ{定義,REL定義,CSharp,RELクエリ,SQL}
    private readonly Dictionary<string,DBタブ> 選択DBタブ=new(StringComparer.Ordinal);
    private readonly Dictionary<string,DBクエリ入力> クエリ入力一覧=new(StringComparer.Ordinal);
    private DBクエリ入力 クエリ入力を取得(string ID){
        if(!this.クエリ入力一覧.TryGetValue(ID,out var 入力)){this.クエリ入力一覧[ID]=入力=new();}
        return 入力;
    }
    private (string DBID,bool 設定か)? DB管理画面;
    private bool DBエクスポート対応か;
    private bool DBエクスポート可能か(CatalogDatabase DB)=>DB.Version>0&&!DB.IsSystem&&this.DBエクスポート対応か&&
        this.権限があるか(DB.Name,ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Manage);
    private CatalogDatabase? 校正比較DB(文書状態 文書){
        if(!this.開発校正比較対応か||文書.基準版<=0||文書.DB.IsSystem||文書.DB変更 is{Delete:true}||
            !this.権限があるか(文書.DB.Name,ManagementPermission.View|ManagementPermission.Execute|ManagementPermission.ReadRows|ManagementPermission.Edit)){
            return null;
        }
        return 文書.DB;
    }
    private Task DB管理画面を開く(string DBID,bool 設定か){
        this.DB管理画面=(DBID,設定か);
        return Task.CompletedTask;
    }
    private void DB管理画面を閉じる()=>this.DB管理画面=null;
    private bool CSharpクエリ可能か(文書状態 文書)=>文書.DB変更 is not{Delete:true}&&
        this.権限があるか(文書.DB.Name,ManagementPermission.View|ManagementPermission.ReadRows|ManagementPermission.Execute|ManagementPermission.Apply);
    private bool DB定義入力中か=>this.作成入力表示中か&&(this.問い合わせ入力 is not null||this.表入力中か);
    private DBタブ[] 表示できるDBタブ(文書状態 文書){
        var 一覧=new List<DBタブ>{DBタブ.定義};
        if(this.現在対象文書 is{スキーマか:true}){
            return 一覧.ToArray();
        }
        一覧.Add(DBタブ.REL定義);
        if(this.CSharpクエリ可能か(文書)){
            一覧.Add(DBタブ.CSharp);
            一覧.Add(DBタブ.RELクエリ);
        }
        if(this.現在対象文書 is not{対象:null,スキーマか:false}||文書.DB変更 is{Delete:true}){
            return 一覧.ToArray();
        }
        var 公開か=文書.基準版>0&&!文書.DB.IsSystem;
        if(公開か&&this.権限があるか(文書.DB.Name,ManagementPermission.Execute|ManagementPermission.ReadRows|ManagementPermission.Edit)){
            一覧.Add(DBタブ.SQL);
        }
        return 一覧.ToArray();
    }
    private DBタブ 現在のDBタブ(文書状態 文書,DBタブ[]? 一覧=null){
        var タブ=this.選択DBタブ.GetValueOrDefault(文書.DB.Id);
        return this.DB定義入力中か?DBタブ.定義:表示タブ列.選択を解決(一覧??this.表示できるDBタブ(文書),タブ);
    }
    private static string DBタブ名(DBタブ タブ)=>タブ switch{
        DBタブ.定義=>"C#定義",
        DBタブ.CSharp=>"C#クエリ",
        DBタブ.SQL=>"SQLクエリ",
        _=>タブ.ToString()
    };
    private void DB表示変更時(string ID,DBタブ タブ)=>this.選択DBタブ[ID]=タブ;
    private string 下書きデータ案内(文書状態 文書){
        if(文書.競合した下書き is not null){return "DB画面で下書きの競合を解消してください。";}
        if(this.現在の検証(文書) is{CanApply:false}){return "下書きの検証エラーをDB画面で確認してください。";}
        if(!this.スナップショット計画対応か){return "この接続では下書きを試行実行できません。";}
        return "下書きを検証しています。";
    }
    private IEnumerable<文書状態> 表示中の検証対象(){
        if(this.物理構成を表示するか||this.ロール表示か||this.設定表示か||this.利用者管理表示か||
           this.監査表示か||this.プロジェクト表示か||this.外部取り込み表示か){return [];}
        if(this.DB変更一覧表示か){return this.DB変更一覧;}
        if(this.現在文書 is not{DB.IsSystem:false} 文書||this.テーブル一覧表示か){return [];}
        if(this.現在対象文書 is{スキーマか:true}){return [];}
        if(this.現在対象文書 is{対象.Kind:var 種類} 対象){
            if(対象.表示=="C#"&&種類!="Table"||対象.表示=="実行計画"&&対象.履歴計画 is null){return [this.対象の定義文書(対象)];}
            if(対象.表示=="データ"&&種類 is "View" or "ScalarFunction" or "TableFunction"&&this.CSharpクエリ可能か(文書)){return [文書];}
            return [];
        }
        if(this.リレーションシップ選択中か(文書.DB.Id)){return [文書];}
        var タブ=this.現在のDBタブ(文書);
        if(タブ is DBタブ.CSharp or DBタブ.RELクエリ){
            var 入力=this.クエリ入力一覧.GetValueOrDefault(文書.DB.Id);
            return string.IsNullOrWhiteSpace(タブ==DBタブ.RELクエリ?入力?.REL:入力?.CSharp)?[]:[文書];
        }
        if(タブ==DBタブ.REL定義){return [文書];}
        if(タブ!=DBタブ.定義){
            return [];
        }
        return new[]{文書}.Concat(this.関数定義文書.Values.Where(項目=>項目.DB.Id==文書.DB.Id));
    }

    private bool 検証する下書きか(文書状態 文書)=>文書.未適用か&&文書.未確定操作 is null&&
        文書.競合した下書き is null&&this.権限があるか(文書.DB.Name,ManagementPermission.Apply);

    private void 表示中の下書きを検証(){
        if(this.操作中か){return;}
        foreach(var (文書,状態) in this.自動検証一覧.Where(項目=>!項目.Key.未適用か||
            項目.Key.定義.Kind==DefinitionKind.Database&&!ReferenceEquals(this.文書一覧.GetValueOrDefault(項目.Key.DB.Id),項目.Key)).ToArray()){
            this.自動検証一覧.Remove(文書);
            状態.検証取消?.Cancel();
            if(状態.検証キー is{} キー){_=this.検証成果物を解放Async(キー);}
        }
        foreach(var 文書 in this.表示中の検証対象().Where(this.検証する下書きか)){
            if(!this.自動検証一覧.TryGetValue(文書,out var 状態)){this.自動検証一覧[文書]=状態=new();}
            if(!this.検証入力が一致(文書,状態.予約入力)){
                状態.検証開始時刻=状態.予約入力 is null?DateTimeOffset.UtcNow:DateTimeOffset.UtcNow.AddSeconds(1);
                状態.予約入力=this.検証入力が一致(文書,状態.入力)?状態.入力:this.検証入力(文書);
                if(状態.入力!=状態.予約入力){状態.検証取消?.Cancel();}
            }
            if(状態.処理 is{IsCompleted:false}||状態.入力==状態.予約入力){continue;}
            状態.処理=this.下書きを自動検証Async(文書,状態);
        }
    }
    private async Task 下書きを自動検証Async(文書状態 文書,自動検証状態 状態){
        await Task.Yield();
        検証内容? 入力=null;
        CancellationToken 検証取消=default;
        // A→B→A と編集しても最初の A の遅延応答を採用しない。
        bool 結果を反映できるか()=>!検証取消.IsCancellationRequested&&this.検証が有効か(文書,状態)&&this.検証入力が一致(文書,入力);
        DraftKey? 保留キー=null;
        try{
            while(状態.検証開始時刻-DateTimeOffset.UtcNow is{Ticks:>0} 残り){
                await Task.Delay(残り,this.寿命.Token);
            }
            入力=状態.予約入力;
            if(!this.検証を始められるか(文書,状態,入力)){return;}
            if(状態.検証キー is{} 以前){
                状態.検証キー=null;状態.入力=null;文書.プレビュー=null;
                await this.管理操作.CancelConfirmationAsync(以前,this.寿命.Token);
                if(!this.検証を始められるか(文書,状態,入力)){return;}
            }
            await using var 検証=await this.自動検証の順番を待つAsync();
            if(!this.検証を始められるか(文書,状態,入力)){return;}
            状態.入力=入力;文書.プレビュー=null;
            var キー=文書.検証キー;
            if(this.未保管の下書きを検証できるか(文書)){
                キー=キー with{Snapshot=this.保管要求(文書) with{SnapshotId=Guid.NewGuid()}};
                保留キー=キー;
            }else if(文書.未保管か||文書.下書き版==0){
                文書.プレビュー=new("",キー.Id,キー.Revision,文書.基準版,[],[],false,[new("Unavailable",表示文言.取得("この接続では保管後に自動検証できます。"))]);
                return;
            }
            状態.受付番号=++this.検証時計番号;
            状態.計時開始=Environment.TickCount64;
            this.StateHasChanged();
            using var 取消=CancellationTokenSource.CreateLinkedTokenSource(this.寿命.Token,検証?.中断トークン??default);
            状態.検証取消=取消;
            検証取消=取消.Token;
            ChangePreview 確認;
            try{確認=await this.管理操作.PreviewAsync(キー,検証取消);}
            finally{
                状態.検証取消=null;
                if(検証取消.IsCancellationRequested){状態.入力=null;}
            }
            var 解除=キー with{BundleHash=確認.BundleHash};
            if(結果を反映できるか()){
                文書.プレビュー=確認;状態.検証キー=解除;
                保留キー=null;
            }else if(保留キー is null&&確認.CanApply){await this.検証成果物を解放Async(解除);}
        }catch(OperationCanceledException)when(検証取消.IsCancellationRequested||this.寿命.IsCancellationRequested){}
        catch(Exception 例外)when(例外 is ManagementException or IOException or InvalidOperationException){
            if(結果を反映できるか()){
                if(例外 is ManagementException{Code:"Conflict"}&&await this.最新下書きと照合Async(文書)){文書.プレビュー=null;}
                else if(結果を反映できるか()){文書.プレビュー=new("",文書.定義.Id,文書.下書き版,文書.基準版,[],[],false,[new((例外 as ManagementException)?.Code??"Validation",例外.Message)]);}
            }
        }finally{
            if(保留キー is{} キー){await this.検証成果物を解放Async(キー);}
            状態.処理=null;
            状態.計時開始=0;
            if(!this.破棄済みか){await this.InvokeAsync(this.StateHasChanged);}
        }
    }
    private bool 検証を始められるか(文書状態 文書,自動検証状態 状態,検証内容? 入力)=>
        !this.操作中か&&this.検証が有効か(文書,状態)&&this.検証する下書きか(文書)&&this.表示中の検証対象().Contains(文書)&&
        入力==状態.予約入力&&this.検証入力が一致(文書,入力);
    private bool 検証が有効か(文書状態 文書,自動検証状態 状態)=>!this.破棄済みか&&文書.未適用か&&
        ReferenceEquals(this.自動検証一覧.GetValueOrDefault(文書),状態);

    private async Task<bool> 最新下書きと照合Async(文書状態 文書){
        if(文書.定義.Kind!=DefinitionKind.Database){return false;}
        try{
            var 基準=文書.保存済み;
            var 版=文書.下書き版;
            var 競合=文書.競合した下書き;
            var 保存=await this.管理操作.FindDraftAsync(文書.定義.Id,this.寿命.Token);
            if(保存 is null||!ReferenceEquals(基準,文書.保存済み)||版!=文書.下書き版||!ReferenceEquals(競合,文書.競合した下書き)||!文書.下書き版を照合(保存)){return false;}
            this.未公開DB名を同期(文書);
            return true;
        }catch(Exception 例外)when(例外 is ManagementException or IOException){return false;}
    }

    private Task 下書き競合を解消Async(文書状態 文書,bool 保管済みを使う)=>this.処理Async(async()=>{
        if(文書.競合した下書き is not{} 表示中){return;}
        var 最新=await this.管理操作.FindDraftAsync(文書.定義.Id,this.寿命.Token);
        if(!ReferenceEquals(表示中,文書.競合した下書き)||最新 is null||最新.BaseVersion!=文書.基準版){
            throw new ManagementException("Conflict",表示文言.取得("比較中に下書きまたは公開版が変わりました。"));
        }
        if(最新.Revision!=表示中.Revision||最新.Definition.Hash()!=表示中.Definition.Hash()||最新.DatabaseChange!=表示中.DatabaseChange||
            !(最新.QueryRenames??[]).SequenceEqual(表示中.QueryRenames??[])){
            文書.競合した下書き=最新;
            throw new ManagementException("Conflict",表示文言.取得("保管済みの下書きが更新されました。差分を確認してください。"));
        }
        if(保管済みを使う){文書.管理ソースの下書きを反映(最新);this.未公開DB名を同期(文書);}
        else{文書.競合した下書きの版を採用(最新);}
        if(this.自動検証一覧.TryGetValue(文書,out var 状態)){状態.入力=null;}
        文書.プレビュー=null;
        this.案内=表示文言.取得(保管済みを使う?"保管済みの下書きを選択しました。":"編集中の下書きを選択しました。");
    },"DB の下書きの競合を解消中",時計対象:文書.DB.Name);
    private async Task 検証成果物を解放Async(DraftKey キー){
        try{await this.管理操作.CancelConfirmationAsync(キー,CancellationToken.None);}
        catch(Exception 例外)when(例外 is ManagementException or IOException or ObjectDisposedException){}
    }
    private bool 比較本文を反映(文書状態 文書,(Definition 元,Definition 更新) 値){
        if(this.操作中か||文書.未確定操作 is not null||!ReferenceEquals(文書.定義,値.元)||!this.権限があるか(文書.DB.Name,ManagementPermission.Edit)){return false;}
        文書.下書き定義を変更(値.更新);this.StateHasChanged();
        return true;
    }
    private Task 下書き履歴を移動Async(文書状態 文書,bool 取り消すか)=>this.比較編集後の処理Async(文書,async()=>{
        if(文書.未確定操作 is not null||文書.競合した下書き is not null||文書.DB変更 is{Delete:true}||
            !this.権限があるか(文書.DB.Name,ManagementPermission.Edit)){return;}
        this.ツリーの入力を確認(文書);
        await this.定義編集を同期Async(文書);
        if(!文書.下書き履歴を移動(取り消すか)){return;}
        foreach(var 対象 in this.対象文書一覧.Values.Where(項目=>項目.DBID==文書.DB.Id).ToArray()){
            if(対象.対象 is{} 旧対象&&旧対象.Kind is "Table" or "View" or "ScalarFunction" or "TableFunction" or "Property"){
                var 更新=文書.オブジェクト.FirstOrDefault(項目=>項目.Id==旧対象.Id&&
                    (項目.Kind==旧対象.Kind||項目.Kind is "ScalarFunction" or "TableFunction"&&旧対象.Kind is "ScalarFunction" or "TableFunction"));
                if(更新 is null){this.作業文書を閉じる(対象.ID);}
                else{対象.対象=更新;}
            }
        }
        this.操作音を通知(取り消すか?"cancel":"confirm");
    },取り消すか?"下書きの変更を元に戻しています":"下書きの変更をやり直しています",時計対象:文書.DB.Name);

    private Task 変更を適用Async(文書状態 文書)=>this.比較編集後の処理Async(文書,async()=>{
        this.ツリーの入力を確認(文書);
        await this.定義編集を同期Async(文書);
        if(文書.未確定操作 is not null||this.現在の検証(文書) is not{CanApply:true} 確認){throw new InvalidOperationException("最新の下書きの検証が完了していません。");}
        var 検証=this.自動検証一覧[文書];
        var DB削除か=文書.DB変更 is{Delete:true};
        var バックアップを省くか=false;
        if(確認.RequiresBackup){
            var 対象=DB削除か
                ?表示文言.取得("データベース「{0}」の定義と保存済みの行を削除します。",文書.DB.Name)
                :表示文言.取得("データベース「{0}」に、データの削除を含む変更を適用します。",文書.DB.Name);
            this.作業時計.段階を変更("paused",表示文言.取得("確認待ち"));
            var 選択=await this.モジュール!.InvokeAsync<string>("バックアップ適用確認",this.寿命.Token,this.根,対象,DB削除か);
            バックアップを省くか=DB削除か&&選択=="apply-without-backup";
            if(選択!="apply"&&!バックアップを省くか){this.操作音を通知("cancel");return;}
            if(!ReferenceEquals(確認,this.現在の検証(文書))){
                throw new InvalidOperationException(表示文言.取得("最新の下書きの検証が完了していません。"));
            }
        }
        this.作業時計.段階を変更("running",適用時計の案内(文書));
        var 要求=new ApplyRequest(文書.定義.Id,確認.DraftRevision,確認.Token,Guid.NewGuid(),確認.RequiresBackup){
            BundleHash=確認.BundleHash,Snapshot=検証.検証キー?.Snapshot,SkipDatabaseBackup=バックアップを省くか
        };
        文書.未確定操作=要求;
        using var 進捗取消=CancellationTokenSource.CreateLinkedTokenSource(this.寿命.Token);
        _=this.適用の進捗を追うAsync(要求.OperationId,進捗取消.Token);
        var 適用成功=false;
        try{
            var 結果=await this.管理操作.ApplyAsync(要求,this.寿命.Token);
            if(結果.State!=OperationState.Succeeded){
                this.作業時計.終了時(結果.State,結果.Error);
                if(結果.State==OperationState.Cancelled){this.操作音を通知("cancel");}
                if(結果.State is OperationState.Failed or OperationState.Cancelled){
                    文書.未確定操作=null;
                    検証.入力=null;文書.プレビュー=null;
                    if(await this.最新下書きと照合Async(文書)){
                        if(結果.State==OperationState.Failed){this.操作音を通知("error");}
                        this.案内=文書.競合した下書き is null?表示文言.取得("最新の下書きを再検証します。"):"";
                        return;
                    }
                }
                throw new InvalidOperationException(結果.State+" · "+結果.Error);
            }
            適用成功=true;
            await this.DB適用完了時Async(文書,結果);
            this.作業時計.終了時(結果.State,this.案内);
            this.操作音を通知("success");
        }catch(ManagementException 例外)when(!適用成功&&例外.Code=="Conflict"){
            文書.未確定操作=null;
            検証.入力=null;文書.プレビュー=null;
            if(!await this.最新下書きと照合Async(文書)){throw;}
            this.案内=文書.競合した下書き is null?表示文言.取得("最新の下書きを再検証します。"):"";
            this.操作音を通知("error");
        }finally{
            進捗取消.Cancel();
        }
    },"下書きを確認中","apply:"+文書.定義.Id,文書.DB.Name);

    // 適用の最中は適用の呼び出しが返らないので、進み具合だけ別の呼び出しで 0.5 秒ごとに読む。
    // 読めなくても(未対応の接続など)適用そのものには影響させない。
    private async Task 適用の進捗を追うAsync(Guid 操作ID,CancellationToken 取消){
        using var 周期=new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try{
            do{
                try{
                    var 値=await this.管理操作.ReadOperationProgressAsync(操作ID,取消);
                    if(!取消.IsCancellationRequested&&値?.OperationId==操作ID){this.作業時計.進捗を設定(値);}
                }
                catch(Exception 例外)when(例外 is not OperationCanceledException){}
            }while(await 周期.WaitForNextTickAsync(取消));
        }catch(OperationCanceledException){}
    }
    private Guid? コピーした操作ID;
    private readonly コピー通知 操作IDコピー=new();

    private static bool ビルドソースノードか(管理対象 対象)=>対象.種類 is "DB" or "文書" or "表" or "問い合わせ" or "スキーマ" or "オブジェクト分類";
    private bool ビルドソースをコピーできるか(管理対象 対象)=>
        this.対象文書(対象) is{定義:{Kind:DefinitionKind.Database,Source.Files:[var ファイル]},DB変更:not{Delete:true},未確定操作:null} 文書&&
        this.権限があるか(文書.DB.Name,ManagementPermission.View|ManagementPermission.Edit)&&SourceEditor.IsCSharp(ファイル);

    private Task ビルドソースをコピーAsync(管理対象 対象)=>this.処理Async(async()=>{
        if(!this.ビルドソースをコピーできるか(対象)||this.対象文書(対象) is not{} 文書||!await this.定義編集を同期Async(文書)||
            !this.権限があるか(文書.DB.Name,ManagementPermission.View|ManagementPermission.Edit)){return;}
        if(文書.定義.Source.Files is not [var ファイル]||!SourceEditor.IsCSharp(ファイル)){
            throw new ManagementException("Unsupported","複数のソースは専用 C# プロジェクトとして保存してください。");
        }
        var 本文=DatabaseDesigner.FormatCompactSource(ファイル.Text);
        await this.スクリプト.InvokeVoidAsync("navigator.clipboard.writeText",this.寿命.Token,本文);
        this.案内=文書.公開定義 is null||文書.未適用か||文書.未保管か||文書.競合した下書き is not null
            ?表示文言.取得("下書きの DB 全体の C# をコピーしました。")
            :表示文言.取得("現在 v{0} の DB 全体の C# をコピーしました。",文書.基準版);
    },"ビルド用の DB ソースをコピー中",時計対象:this.対象DB(対象)?.Name);

    private async Task 操作IDをコピーAsync(Guid ID){
        this.コピーした操作ID=ID;
        if(await this.操作IDコピー.写すAsync(this.スクリプト,ID.ToString(),this.寿命.Token)){this.操作音を通知("confirm");}
    }

    private Task 操作結果照会Async(文書状態 文書)=>this.処理Async(async()=>{
        var 要求=文書.未確定操作??throw new InvalidOperationException("照会対象の操作がありません。");
        var 結果=await this.管理操作.GetOperationAsync(要求.OperationId,this.寿命.Token);
        this.案内=表示文言.取得("操作状態 · ")+結果.State;
        if(結果.State==OperationState.Succeeded){
            await this.DB適用完了時Async(文書,結果);
            this.操作音を通知("success");
        }else if(結果.State is OperationState.Failed or OperationState.Cancelled){
            文書.未確定操作=null;
            文書.プレビュー=null;
            if(this.自動検証一覧.TryGetValue(文書,out var 検証)){検証.入力=null;}
            this.案内+=" · "+結果.Error;
            this.エラーか=結果.State==OperationState.Failed;
            this.操作音を通知(this.エラーか?"error":"cancel");
        }
    },"DB の適用結果を照会中",時計対象:文書.DB.Name);
    private void 新規DB開始時(){
        if(!this.DB一括適用対応か||!this.DB作成できるか){return;}
        if(this.新規作成入力 is not null||this.DB名前変更ID is not null){
            this.案内=表示文言.取得("入力中の定義を下書きへ反映してから、別の追加操作を開始してください。");this.エラーか=true;return;
        }
        if(this.処理中数>0||this.ソース下書き処理中か){return;}
        this.作成入力を閉じる();this.DB名編集中か=true;
    }
    private Task DB名確定時Async(string 名前){
        if(!this.DB名編集中か||!this.DB一括適用対応か||!this.DB作成できるか||this.操作中か){return Task.CompletedTask;}
        return this.処理Async(()=>this.新規DBを下書きに追加Async(名前),"新しい DB の下書きを作成中",時計対象:名前);
    }
    private async Task 保存先入力時Async(KeyboardEventArgs 引数){
        if(引数.Key=="Escape"){this.プロジェクト生成スキップ();return;}
        if(引数.Key=="Enter"&&!this.プロジェクト生成中か&&!string.IsNullOrWhiteSpace(this.新プロジェクト保存先)){await this.プロジェクト生成実行Async();}
    }
    private Task プロジェクト生成実行Async(){
        var 世代=this.対象選択世代;
        return this.処理Async(()=>this.プロジェクトを生成Async(世代),"プロジェクトを生成中","project-create",this.作成完了DB名);
    }
    private async Task プロジェクトを生成Async(long 世代){
        if(this.現在対象文書 is not{対象:null,スキーマか:false}||this.現在文書 is not{} 文書||!this.DB定義操作の対象か(文書,世代)||文書.定義.Id!=this.作成完了定義?.Id||
            string.IsNullOrWhiteSpace(this.作成完了DB名)||string.IsNullOrWhiteSpace(this.新プロジェクト保存先)){return;}
        this.プロジェクト生成中か=true;
        try{
            if(this.管理操作 is not IManagementSourceOperations sourceOps){throw new InvalidOperationException("この接続ではプロジェクトを生成できません。");}
            var owner=this.管理操作 as IManagedDatabaseSourceOperations;
            if(owner is{CanOpenManagedDatabaseSource:true}&&await this.開発先を取得Async(owner,文書) is{} path){
                throw new ManagementException("Conflict","既に作成済みです。Visual Studio または VS Code で開いてください: "+path);
            }
            if(this.表入力中か||this.スキーマ入力中か||this.問い合わせ入力 is not null){throw new ManagementException("Busy","入力中の定義を下書きへ反映してからプロジェクトを保存してください。");}
            if(文書.未確定操作 is not null){throw new ManagementException("Busy","適用操作の結果を確認してからプロジェクトを保存してください。");}
            if(!this.DB定義操作の対象か(文書,世代)){return;}
            await this.下書き保管本体Async(文書);
            if(!this.DB定義操作の対象か(文書,世代)){return;}
            if(文書.未保管か){throw new ManagementException("Conflict","保管中の追加入力を確認してからプロジェクトを保存してください。");}
            var 書出し=new DefinitionExport(文書.定義,文書.基準版,文書.下書き版);
            var request=new SourceProjectCreateRequest(this.新プロジェクト保存先,this.作成完了DB名,書出し){CreateDevelopmentSolution=true};
            this.作成済みプロジェクト=await sourceOps.CreateSourceProjectAsync(request,this.寿命.Token);
            if(owner is{CanOpenManagedDatabaseSource:true}){
                await owner.DevelopmentProjectAsync(書出し.Definition.Id,this.作成済みプロジェクト.ProjectPath,this.寿命.Token);
            }
            // 作成済みの開発先は登録する。操作元を離れた場合は画面やIDEを切り替えない。
            if(!this.DB定義操作の対象か(文書,世代)){
                if(this.作成完了定義?.Id==書出し.Definition.Id){this.プロジェクト生成スキップ();}
                return;
            }
            this.プロジェクト対象定義ID=書出し.Definition.Id;
            this.ソリューション参照か=false;
            this.プロジェクト表示か=true;
            this.DB保存先指定中か=false;
            this.案内=表示文言.取得("データベース「{0}」の開発ソリューションを作成しました。",this.作成完了DB名);
            if(this.作成後に開くIDE is{} visualStudio){
                this.作成後に開くIDE=null;
                await this.IDEを起動Async(書出し.Definition.Id,visualStudio);
            }
        }finally{this.プロジェクト生成中か=false;}
    }
    private void プロジェクト生成スキップ(){this.作成後に開くIDE=null;this.DB保存先指定中か=false;this.新プロジェクト保存先="";this.作成完了定義=null;this.作成完了DB名=null;}
    private void 専用プロジェクトを開く(文書状態 文書){
        this.文書を選ぶ(文書.DB.Id);
        this.プロジェクト対象定義ID=文書.定義.Id;
        this.ソリューション参照か=false;
        this.プロジェクト表示か=true;
    }
    private void プロジェクト保存開始時(文書状態 文書){
        if(!this.DB定義操作の対象か(文書,this.対象選択世代)){return;}
        this.作成後に開くIDE=null;
        if(this.表入力中か||this.スキーマ入力中か||this.問い合わせ入力 is not null){this.案内=表示文言.取得("入力中の定義を下書きへ反映してからプロジェクトを保存してください。");this.エラーか=true;return;}
        this.文書を選ぶ(文書.DB.Id);
        this.作成完了定義=文書.定義;this.作成完了DB名=文書.DB.Name;this.新プロジェクト保存先="";
        this.DB保存先指定中か=true;this.保存先フォーカス待ちか=true;this.プロジェクト表示か=false;
    }
    private void 表データ表示時(string 表){if(this.選択DBID is{} ID&&this.公開情報表示か(ID)){var 公開項目=this.公開DB一覧[ID].オブジェクト.FirstOrDefault(項目=>項目.Kind is "Table" or "Set"&&項目.Id==表);if(公開項目 is not null){this.公開対象を開く(ID,公開項目);}return;}this.ツリー所属選択中か=false;this.選択表名=表;this.実行問い合わせ=null;if(this.現在文書?.オブジェクト.FirstOrDefault(項目=>項目.Id==表&&項目.Kind is "Table" or "Set") is{} 項目){this.対象を文書で開く(項目);}}
    // 「テーブルを追加」は Table だけを、「リレーションを追加」は Relation だけを作る。作成画面では書き込み方式を選ばない(作った後の切り替えは構造のツリーで行う)。
    private void 表作成開始時(文書状態 文書,string? 所属=null,bool リレーションか=false){
        var 方式=リレーションか?"Relation":"Table";
        var スキーマ=所属??this.選択スキーマ名;
        this.作成入力を閉じる();
        var 初回=this.作成場所を開く(文書.DB.Id,スキーマ,方式);
        this.表名フォーカス待ち=this.新規作成入力?.ID;
        if(!初回){return;}
        this.編集前の表=null;
        this.表入力方式=方式;
        this.表名=リレーションか?"NewRelation":"NewTable";
        this.スキーマ名=スキーマ;
        this.選択スキーマ名=スキーマ;
        this.入力列.Clear();
        this.入力列.Add(new(){名前="Id",主キーか=true});
        this.入力列.Add(new(){名前="Name",型="string"});
        this.表入力中か=true;
    }
    private void 表編集開始時(文書状態 文書,string 表){
        if(!this.権限があるか(文書.DB.Name,ManagementPermission.Edit)||文書.未確定操作 is not null){this.案内=表示文言.取得("現在このテーブルを編集できません。");return;}
        try{
            var 設計=DatabaseDesigner.Read(文書.定義,表);
            this.作成入力を閉じる();this.編集前の表=設計;this.表入力方式=設計.UsesRelation?"Relation":"Table";this.表名=設計.Name;this.スキーマ名=設計.Schema;this.選択スキーマ名=設計.Schema;this.入力列.Clear();
            this.入力列.AddRange(設計.Columns.Select(列=>new 列入力{名前=列.Name,型=列.Type,主キーか=列.PrimaryKey,元の名前=列.OriginalName,式=列.Expression}));
            this.表入力中か=true;
            if(文書.オブジェクト.FirstOrDefault(項目=>項目.Id==表&&項目.Kind=="Table") is{} 項目){this.対象を文書で開く(項目,"構造");this.表入力中か=false;}
        }catch(ManagementException 例外){this.エラーか=true;this.案内=例外.Message;}
    }
    private Task 表を下書きに追加時Async(文書状態 文書){
        if(this.操作中か){return Task.CompletedTask;}
        if(!this.作成先が一致するか(文書)||文書.未確定操作 is not null||!this.権限があるか(文書.DB.Name,ManagementPermission.Edit)){this.案内=表示文言.取得("現在このテーブルを編集できません。");return Task.CompletedTask;}
        if(this.表入力方式=="Relation"&&this.入力列.FirstOrDefault(列=>!リレーション列の型.使えるか(列.型)) is{} 使えない列){
            this.エラーか=true;this.案内=リレーション列の型.使えない案内(使えない列.名前,使えない列.型);return Task.CompletedTask;
        }
        return this.処理Async(async()=>{
            var 設計=new TableDesign(this.表名,this.スキーマ名,this.入力列.Select(列=>new ColumnDesign(列.名前,列.型,列.主キーか,列.元の名前,列.式)).ToArray(),this.編集前の表?.ForeignKeys??[],this.編集前の表?.OriginalPath){UsesRelation=this.表入力方式=="Relation"};
            var 結果=await this.下書きを更新Async(文書,定義=>DatabaseDesigner.Apply(定義,設計),名前を検査:設計.OriginalPath is null);
            if(結果.キャンセルか){return;}
            if(結果.案内 is{} 案内){this.エラーか=true;this.案内=案内;return;}
            this.新規作成入力=null;this.表入力中か=false;this.案内=表示文言.取得("テーブルを下書きへ反映しました。稼働DBへ未適用です。");
            var 項目=文書.オブジェクト.Single(項目=>項目.Kind=="Table"&&項目.Id==設計.Path);
            var 木=this.DBツリー状態(文書.DB.Id);木.分類を開閉(設計.Schema,オブジェクト表示順序.分類(項目),true);木.テーブルを開閉(項目.Id,true);
            this.対象を文書で開く(項目,"構造");
        },"テーブル定義を下書きに反映中",時計対象:文書.DB.Name);
    }
    private async Task メニュー要求時Async(対象操作要求 要求){
        this.メニューID=要求.ID;var ID=要求.ID;var 種類="DB";string? 表=null;var 所属="";string? 追加種類=null;
        string? タブID=null;if(ID=="databases"){種類="分類";}else if(ID.StartsWith("tab:",StringComparison.Ordinal)){種類="文書";タブID=ID[4..];ID=タブID;if(this.対象文書一覧.TryGetValue(タブID,out var 作業文書)){ID=作業文書.DBID;}}
        else if(ID.StartsWith("table:",StringComparison.Ordinal)){種類="表";表=ID[6..];ID=this.選択DBID!;}
        else if(ID.StartsWith("query:",StringComparison.Ordinal)){種類="問い合わせ";表=ID[6..];if(表.StartsWith("registered:",StringComparison.Ordinal)){種類="登録関数";}ID=this.選択DBID!;}
        else if(ID.StartsWith("schema:",StringComparison.Ordinal)){種類="スキーマ";所属=ID[7..];ID=this.選択DBID!;}
        else if(ID.StartsWith("group:",StringComparison.Ordinal)){var 部分=ID.Split(':',3);種類="オブジェクト分類";追加種類=部分[1];所属=部分[2];ID=this.選択DBID!;}
        this.メニュー対象=new(種類,ID,表,所属,追加種類){文書ID=タブID};this.メニュー見出し=表示文言.取得("操作");var DB=this.対象DB(this.メニュー対象);
        if(DB is not null){
            this.メニュー見出し=DB.Name;
            if(!this.文書一覧.ContainsKey(ID)&&!DB.IsSystem&&this.権限があるか(DB.Name,ManagementPermission.Edit)){
                await this.処理Async(()=>this.DB文書を読み込むAsync(DB),"DB の定義を読み込み中",時計対象:DB.Name);
            }
        }
        if(所属.Length>0){this.メニュー見出し+=" / "+所属;}if(表 is not null){this.メニュー見出し=表;}
        this.メニュー起点=要求.起点;this.メニューX=要求.X;this.メニューY=要求.Y;this.パレットか=false;this.メニュー世代++;
    }
    private void メニューを閉じる時(){this.メニュー対象=null;this.メニューID=null;}
    private async Task コマンド選択時Async(string ID){
        var 対象=this.メニュー対象;
        this.メニューを閉じる時();
        if(対象 is null||this.コマンド is null){return;}
        var コマンド名=this.コマンド.検索(対象,"").FirstOrDefault(操作=>操作.ID==ID)?.表示名;
        var 待機案内=ID is "対象削除" or "スキーマ削除"?"オブジェクトを下書きから削除しています…":コマンド名??"選択されたコマンドを確認中";
        await this.処理Async(()=>this.コマンド.実行Async(ID,対象),待機案内,時計対象:this.対象DB(対象)?.Name);
    }
    private Task 文書のメニュー時Async()=>this.メニュー要求時Async(new("tab:"+this.選択DBID,this.文書操作起点,0,0));
    [JSInvokable]public Task パレットを開くAsync(){this.メニュー対象=new("分類","databases");if(this.現在文書 is not null){this.メニュー対象=new("文書",this.選択DBID!){文書ID=this.選択作業文書ID};}this.メニュー見出し=表示文言.取得("コマンド");this.メニュー起点=this.根;this.パレットか=true;this.メニュー世代++;return this.InvokeAsync(this.StateHasChanged);}
    public async ValueTask DisposeAsync(){
        this.作業時計.変更時-=this.作業時計変更時;
        if(this.破棄済みか){return;}
        this.破棄済みか=true;
        try{this.寿命.Cancel();
            foreach(var 状態 in this.自動検証一覧.Values){
                if(状態.検証キー is{} キー){await this.検証成果物を解放Async(キー);}
            }
            try{await スクリプト参照.解放Async(this.オブジェクト順操作,this.オブジェクト順モジュール);}finally{try{await スクリプト参照.解放Async(this.サイドバー操作,this.サイドバーモジュール);}finally{try{await this.表示状態を解放Async();}finally{await スクリプト参照.解放Async(this.相互操作,this.モジュール);}}}}
        finally{try{await Task.WhenAll(this.公開カタログ監視??Task.CompletedTask,this.デバッガー監視??Task.CompletedTask);}finally{this.参照?.Dispose();this.寿命.Dispose();}}
    }
    private sealed record 管理対象(string 種類,string ID,string? 表=null,string スキーマ="",string? 追加種類=null){public string? 文書ID{get;init;}}
    private sealed class 列入力{public string 名前{get;set;}="Column";public string 型{get;set;}="int";public bool 主キーか{get;set;}public string? 元の名前{get;set;}public string? 式{get;set;}}
}
