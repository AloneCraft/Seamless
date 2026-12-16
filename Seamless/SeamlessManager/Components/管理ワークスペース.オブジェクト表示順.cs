using System.Text.Json;
using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private IJSObjectReference? オブジェクト順モジュール,オブジェクト順操作;
    [JSInvokable]public Task オブジェクト表示順失敗Async(){this.案内=表示文言.取得("操作に失敗しました。編集内容は保持しています。");this.エラーか=true;return this.InvokeAsync(this.StateHasChanged);}
    private bool オブジェクト表示順を使えるか(CatalogDatabase? DB)=>this.操作受付中か&&DB is{IsSystem:false,PlacementError:null}&&this.権限があるか(DB.Name,ManagementPermission.View);
    [JSInvokable]public Task<bool> オブジェクト表示順ドロップAsync(string? グループ,string? ID,string? 対象ID,bool 前か){
        if(グループ is null||ID is null||対象ID is null||グループ.Length>16384||ID.Length>4096||対象ID.Length>4096){return Task.FromResult(false);}
        string[]? 範囲;try{範囲=JsonSerializer.Deserialize<string[]>(グループ);}catch(JsonException){return Task.FromResult(false);}
        if(範囲 is not{Length:4}||範囲.Any(値=>値 is null)||!this.オブジェクト表示順を使えるか(this.DB一覧.FirstOrDefault(DB=>DB.Id==範囲[0]))||!this.DBツリー画面.TryGetValue(範囲[0],out var 木)){return Task.FromResult(false);}
        var 先頭=オブジェクト表示順序.行接頭辞(範囲[2]);
        if(!ID.StartsWith(先頭,StringComparison.Ordinal)||!対象ID.StartsWith(先頭,StringComparison.Ordinal)){return Task.FromResult(false);}
        return 木.表示順をドロップAsync(範囲[1],範囲[2],範囲[3],ID[先頭.Length..],対象ID[先頭.Length..],前か);
    }
}
