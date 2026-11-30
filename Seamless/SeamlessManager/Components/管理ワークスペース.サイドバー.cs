using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private readonly string サイドバーID="manager-sidebar-"+Guid.NewGuid().ToString("N");
    private IJSObjectReference? サイドバーモジュール,サイドバー操作;
    private string? ツリーに表示する関係DB;
    private async Task 選んだ関係をツリーに表示Async(){
        var ID=this.ツリーに表示する関係DB;
        this.ツリーに表示する関係DB=null;
        if(ID is not null&&this.リレーションシップ選択中か(ID)&&this.サイドバー操作 is{} 操作){
            await 操作.InvokeVoidAsync("revealSelectedRelationship",this.寿命.Token,ID);
        }
    }
    private async Task サイドバーを初期化Async(){
        try{
            this.サイドバーモジュール=await this.スクリプト.InvokeAsync<IJSObjectReference>("import","./_content/Seamless.Management.Components/sidebar-layout.js");
            this.サイドバー操作=await this.サイドバーモジュール.InvokeAsync<IJSObjectReference>("initialize",this.根);
        }catch(JSDisconnectedException){}
        catch(JSException){this.表示状態診断="サイドバーの操作を初期化できません。";await this.InvokeAsync(this.StateHasChanged);}
    }
}
