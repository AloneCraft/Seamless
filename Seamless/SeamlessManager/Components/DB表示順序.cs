namespace Seamless.Management.Components;

public sealed class DB表示順序{
    private readonly List<string> 一覧=[];
    public string[] 保存値=>this.一覧.ToArray();
    public void 復元(string[] ID一覧){new ブラウザー表示状態(1,ID一覧,false,0).検証();this.一覧.Clear();this.一覧.AddRange(ID一覧);}
    public CatalogDatabase[] 適用(IEnumerable<CatalogDatabase> DB一覧){
        var 表示=DB一覧.Where(static DB=>!DB.IsSystem&&DB.PlacementError is null);
        if(this.一覧.Count==0){return 表示.ToArray();}
        var 位置=new Dictionary<string,int>(this.一覧.Count,StringComparer.Ordinal);
        for(var i=0;i<this.一覧.Count;i++){位置.Add(this.一覧[i],i);}
        return 表示.OrderBy(DB=>位置.GetValueOrDefault(DB.Id,int.MaxValue)).ToArray();
    }
    internal bool 保存範囲内か(CatalogDatabase[] 表示){
        if(this.一覧.Count+表示.Length<=256){return true;}
        var ID一覧=new HashSet<string>(this.一覧,StringComparer.Ordinal);
        foreach(var DB in 表示){if(ID一覧.Add(DB.Id)&&ID一覧.Count>256){return false;}}
        return true;
    }
    public bool 移動(IEnumerable<CatalogDatabase> DB一覧,string ID,int 差){
        if(差 is not(-1 or 1)){throw new ArgumentOutOfRangeException(nameof(差));}
        var 表示=Array.ConvertAll(this.適用(DB一覧),static DB=>DB.Id);var 元=Array.IndexOf(表示,ID);var 次=元+差;
        if(元<0||次<0||次>=表示.Length){return false;}
        (表示[元],表示[次])=(表示[次],表示[元]);
        this.表示順を保存(表示);return true;
    }
    public bool 対象位置へ移動(IEnumerable<CatalogDatabase> DB一覧,string ID,string 対象ID,bool 前か){
        var 表示=Array.ConvertAll(this.適用(DB一覧),static DB=>DB.Id);
        if(!表示順移動.挿入(表示,ID,対象ID,前か)){return false;}
        this.表示順を保存(表示);return true;
    }
    private void 表示順を保存(string[] 表示){
        var 表示中=new HashSet<string>(表示,StringComparer.Ordinal);
        var 新順序=new List<string>(Math.Max(this.一覧.Count,表示.Length));
        var 次=0;
        foreach(var 保存ID in this.一覧){新順序.Add(表示中.Contains(保存ID)?表示[次++]:保存ID);}
        while(次<表示.Length){新順序.Add(表示[次++]);}
        this.復元(新順序.ToArray());
    }
    public void 既定順に戻す()=>this.一覧.Clear();
}

internal static class 表示順移動{
    internal static bool 挿入(string[] 一覧,string ID,string 対象ID,bool 前か){
        if(ID==対象ID){return false;}
        var 元=Array.IndexOf(一覧,ID);
        var 先=Array.IndexOf(一覧,対象ID);
        if(元<0||先<0){return false;}
        if(元<先){先--;}
        if(!前か){先++;}
        if(元==先){return false;}
        if(元<先){Array.Copy(一覧,元+1,一覧,元,先-元);}
        else{Array.Copy(一覧,先,一覧,先+1,元-先);}
        一覧[先]=ID;
        return true;
    }
}
