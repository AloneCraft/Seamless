namespace Seamless.Management.Components;

public sealed class 対象文書状態{
    public string ID{get;}
    public string DBID{get;}
    public string 定義ID{get;}
    public CatalogObject? 対象{get;set;}
    public string? スキーマ{get;}
    public FunctionSummary? 関数{get;set;}
    public string 表示{get;set;}="データ";
    internal string 公開表示{get;set;}="データ";
    public bool 編集中か{get;set;}
    internal (Definition 定義,string 部分ID,DiagnosticInfo[] 診断)? CSharp診断{get;set;}
    public bool データ編集中か{get;set;}
    public bool 編集部品を開いたか{get;set;}
    public bool データを開いたか{get;set;}
    public bool 計画を開いたか{get;set;}
    public bool 履歴を開いたか{get;set;}
    public ObjectExecutionStatistics? 実測{get;set;}
    public QueryExecutionObservation? 実績{get;set;}
    public Guid? トレース実行ID{get;set;}
    public QueryPlanRequest? 履歴計画{get;set;}
    public ResourceHeatTrace? 資源記録{get;set;}
    public ObjectExecutionProfile? ノード実測{get;set;}
    public bool DBか=>this.対象 is null&&this.スキーマ is null;
    public bool スキーマか=>this.対象 is null&&this.スキーマ is not null;
    public bool 登録関数か=>this.関数?.Target.Origin==FunctionOrigin.RegisteredEntry;
    internal string[] 表示項目=>this.対象?.Kind switch{
        "Table"=>["C#","データ","アクセス履歴"],
        "View"=>["実行計画","最適化","データ","実行履歴"],
        "ScalarFunction" or "TableFunction"=>["実行計画","最適化","データ","実行履歴"],
        "RegisteredFunction"=>["実行計画","データ","実行履歴","構造"],
        "Set" or "SystemView" or "SystemProperty"=>["データ"],
        "Property"=>["データ","C#","実行計画","実行履歴"],
        _=>["データ","構造","C#","実行計画","実行履歴"]
    };
    internal bool DB内の関数か=>this.対象?.Kind is "ScalarFunction" or "TableFunction";
    internal bool relか=>this.対象?.SourceDeclaration is{} 元&&SourceEditor.IsRelationalPath(元.Path);
    internal bool 計画と編集を統合か=>this.対象?.Kind is "View" or "RegisteredFunction" or "ScalarFunction" or "TableFunction";
    internal string 統合タブ名=>this.relか?"rel・実行計画":"C#・実行計画";
    internal string 表示を引き継ぐ(対象文書状態? 元){
        if(元?.対象 is not null){
            var 表示=元.表示;
            if(表示=="C#"&&this.計画と編集を統合か&&!元.計画と編集を統合か){return "実行計画";}
            if(表示=="実行計画"&&this.対象?.Kind=="Table"){return "C#";}
            if(表示=="C#"&&this.計画と編集を統合か){return 表示;}
            return 表示タブ列.選択を解決(this.表示項目,表示)!;
        }
        return this.表示項目[0];
    }
    public string 名前{get{if(this.登録関数か){return this.関数!.Name;}return this.対象?.Id??this.スキーマ??"";}}
    public string アイコン{get{if(this.DBか){return "DB";}if(this.スキーマか){return "スキーマ";}if(this.対象?.Kind is "Table" or "Set"){return "テーブル";}if(this.対象?.Kind is "View" or "SystemView"){return "ビュー";}if(this.対象?.Kind is "Property" or "SystemProperty"){return "プロパティ";}return "関数";}}
    public 対象文書状態(string DBID,string 定義ID,CatalogObject? 対象=null,string? スキーマ=null,string? ID=null){
        this.ID=ID??Guid.NewGuid().ToString("N");this.DBID=DBID;this.定義ID=定義ID;this.対象=対象;this.スキーマ=スキーマ;
    }
    public bool 一致するか(string DBID,string 定義ID,CatalogObject? 対象,string? スキーマ)=>
        this.DBID==DBID&&this.定義ID==定義ID&&this.対象?.Id==対象?.Id&&this.対象?.Kind==対象?.Kind&&this.スキーマ==スキーマ;
}
