using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private readonly DB表示順序 DBの表示順=new();
    private bool DB表示順を保存できるか(CatalogDatabase[] 表示){
        return this.認証有効か&&this.利用者 is{Disabled:false}&&this.表示状態操作 is not null&&this.表示状態診断 is null&&this.DBの表示順.保存範囲内か(表示);
    }
    private bool 表示DBを移動できるか(CatalogDatabase DB)=>DB.Id.StartsWith("db:",StringComparison.Ordinal)&&this.権限があるか(DB.Name,ManagementPermission.View);
    private bool DB表示順を変更できるか(管理対象 対象,int 差){
        var 一覧=this.DBの表示順.適用(this.DB一覧);
        var 位置=Array.FindIndex(一覧,項目=>項目.Id==対象.ID);
        return 位置>=0&&位置+差>=0&&位置+差<一覧.Length&&this.DB表示順を保存できるか(一覧)&&this.表示DBを移動できるか(一覧[位置]);
    }
    private Task DB表示順を変更Async(管理対象 対象,int 差){
        if(!this.DB表示順を変更できるか(対象,差)){throw new ManagementException("Unsupported",表示文言.取得("このブラウザーでは表示順を保存できません。"));}
        this.DBの表示順.移動(this.DB一覧,対象.ID,差);return Task.CompletedTask;
    }
    private Task DB表示順を戻すAsync(){this.DBの表示順.既定順に戻す();return Task.CompletedTask;}
    [JSInvokable]public async Task<bool> DB表示順ドロップAsync(string ID,string 対象ID,bool 前か){
        if(!this.操作受付中か){return false;}
        var 一覧=this.DBの表示順.適用(this.DB一覧);
        if(!this.DB表示順を保存できるか(一覧)||!一覧.Any(DB=>DB.Id==ID&&this.表示DBを移動できるか(DB))||
            !一覧.Any(DB=>DB.Id==対象ID&&this.表示DBを移動できるか(DB))){return false;}
        if(!this.DBの表示順.対象位置へ移動(一覧,ID,対象ID,前か)){return false;}
        await this.InvokeAsync(this.StateHasChanged);
        return true;
    }
}
