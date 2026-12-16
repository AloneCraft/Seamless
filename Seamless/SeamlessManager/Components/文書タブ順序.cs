using System.Collections.ObjectModel;

namespace Seamless.Management.Components;

public sealed class 文書タブ順序{
    private readonly List<string> 一覧=[];
    public ReadOnlyCollection<string> 順序{get;}
    public 文書タブ順序(IEnumerable<string> ID一覧){
        this.順序=this.一覧.AsReadOnly();
        foreach(var ID in ID一覧){
            if(!this.追加(ID)){throw new ArgumentException("文書IDが重複しています。",nameof(ID一覧));}
        }
    }
    public bool 追加(string ID){
        ArgumentException.ThrowIfNullOrWhiteSpace(ID);
        if(this.一覧.Contains(ID)){return false;}
        this.一覧.Add(ID);return true;
    }
    public bool 削除(string ID)=>this.一覧.Remove(ID);
    internal void クリア()=>this.一覧.Clear();
}
