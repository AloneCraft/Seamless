namespace Seamless.Management.Components;

public sealed class ツリー展開状態{
    public bool 展開中か{get;set;}
    internal bool スキーマ初期表示済みか{get;set;}
    public オブジェクト表示順序 表示順序{get;}=new();
    private readonly HashSet<string> 開いたスキーマ=new(StringComparer.Ordinal);
    private readonly HashSet<(string 所属,string 種類)> 開いた分類=[];
    private readonly HashSet<string> 開いたテーブル=new(StringComparer.Ordinal);

    public bool テーブル展開中か(string ID)=>this.開いたテーブル.Contains(ID);
    public void テーブルを開閉(string ID,bool 展開か){if(展開か){this.開いたテーブル.Add(ID);}else{this.開いたテーブル.Remove(ID);}}

    /// <summary>DB 直下の固定の見出し「スキーマ」の分類の名前。スキーマはこの見出しの下に並ぶ。</summary>
    public const string スキーマ分類="Schema";
    internal const string 関係分類="Relationship";
    public bool スキーマ展開中か(string 名前)=>this.開いたスキーマ.Contains(名前);
    public void スキーマを開閉(string 名前,bool 展開か){
        // スキーマを開くときは、親の見出し「スキーマ」も開いて見えるようにする。
        if(展開か){this.開いたスキーマ.Add(名前);this.開いた分類.Add(("",スキーマ分類));}else{this.開いたスキーマ.Remove(名前);}
    }
    public bool 分類展開中か(string 所属,string 種類)=>this.開いた分類.Contains((所属,種類));
    /// <summary>上の段(言語)の見出しの分類の名前。開閉は分類と同じ表で持つ。</summary>
    public static string 言語の見出し(string 言語)=>"Language:"+言語;
    public void 分類を開閉(string 所属,string 種類,bool 展開か){
        if(!展開か){this.開いた分類.Remove((所属,種類));return;}
        this.開いた分類.Add((所属,種類));
        // 分類を開くときは、親の言語の見出しも開いて見えるようにする。
        if(オブジェクト表示順序.言語(種類) is{} 言語){this.開いた分類.Add((所属,言語の見出し(言語)));}
    }
}
