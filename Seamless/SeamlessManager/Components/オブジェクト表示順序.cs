namespace Seamless.Management.Components;

/// <summary>一つのDB画面内だけで使う表示順。宣言や保存データの順序には適用しない。</summary>
public sealed class オブジェクト表示順序{
    private readonly Dictionary<(string 所属,string 分類),string[]> 順序=[];
    public bool 変更ありか=>this.順序.Count>0;
    public static string 分類(string 種類)=>種類 switch{
        "ScalarFunction" or "TableFunction" or "RegisteredFunction"=>"Function",
        "SystemProperty"=>"SystemView",
        _=>種類
    };
    /// <summary>
    /// Relation は「リレーション」、.rel の定義は「クエリ」に分類する。
    /// </summary>
    public static string 分類(CatalogObject 項目){
        var 種類=分類(項目.Kind);
        if(!項目.UsesRelation){return 種類;}
        return 種類 switch{"Table"=>"Relation","View" or "Function" or "Property"=>"RelationQuery",_=>種類};
    }
    internal static string 行接頭辞(string 分類名)=>分類名 switch{
        "Table" or "Relation"=>"table:",
        "Set"=>"set:",
        _=>"query:"
    };
    public CatalogObject[] 適用(IEnumerable<CatalogObject> 項目,string 所属,string 種類){
        var 一覧=項目.Where(項目=>項目.Schema==所属&&分類(項目)==種類);
        if(!this.順序.TryGetValue((所属,種類),out var 順序)){return 一覧.ToArray();}
        var 位置=順序.Select((ID,番号)=>(ID,番号)).ToDictionary(項目=>項目.ID,項目=>項目.番号,StringComparer.Ordinal);
        return 一覧.OrderBy(項目=>位置.GetValueOrDefault(項目.Id,int.MaxValue)).ToArray();
    }
    private (CatalogObject[] 一覧,int 位置)? 移動元(IEnumerable<CatalogObject> 項目,string ID,int 差){
        if(差 is not(-1 or 1)){return null;}
        var 配列=項目 as CatalogObject[]??項目.ToArray();
        var 対象=配列.SingleOrDefault(項目=>項目.Id==ID);
        if(対象 is null){return null;}
        var 一覧=this.適用(配列,対象.Schema,分類(対象));
        var 位置=Array.FindIndex(一覧,項目=>項目.Id==ID);
        if(位置<0||位置+差<0||位置+差>=一覧.Length){return null;}
        return (一覧,位置);
    }
    public bool 移動できるか(IEnumerable<CatalogObject> 項目,string ID,int 差)=>this.移動元(項目,ID,差) is not null;
    public bool 移動(IEnumerable<CatalogObject> 項目,string ID,int 差){
        if(this.移動元(項目,ID,差) is not{} 元){return false;}
        var (一覧,位置)=元;
        var 対象=一覧[位置];
        (一覧[位置],一覧[位置+差])=(一覧[位置+差],一覧[位置]);
        this.順序[(対象.Schema,分類(対象))]=Array.ConvertAll(一覧,static 項目=>項目.Id);
        return true;
    }
    public bool 対象位置へ移動(IEnumerable<CatalogObject> 項目,string 所属,string 種類,string ID,string 対象ID,bool 前か){
        var 一覧=Array.ConvertAll(this.適用(項目,所属,種類),static 項目=>項目.Id);
        if(!表示順移動.挿入(一覧,ID,対象ID,前か)){return false;}
        this.順序[(所属,種類)]=一覧;
        return true;
    }
    public void 既定順に戻す()=>this.順序.Clear();
    public void 既定順に戻す(IEnumerable<CatalogObject> 項目,string ID){var 対象=項目.SingleOrDefault(項目=>項目.Id==ID);if(対象 is not null){this.順序.Remove((対象.Schema,分類(対象)));}}
}
