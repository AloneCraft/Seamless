using Microsoft.JSInterop;

namespace Seamless.Management.Components;

// 表示対象の切り替えと連続コピーのどちらでも、前の完了を現在の通知に反映しない。
internal sealed class コピー通知{
    private long 世代;
    private bool? 成功;
    internal bool 失敗か=>this.成功==false;
    internal string? 案内=>this.成功 switch{
        true=>表示文言.取得("クリップボードへ写しました。"),
        false=>表示文言.取得("クリップボードへ写せませんでした。文を選んで写してください。"),
        null=>null
    };
    internal void 消去(){
        this.世代++;
        this.成功=null;
    }
    internal async Task<bool> 写すAsync(IJSRuntime スクリプト,string 文,CancellationToken 取消=default){
        this.消去();
        var 開始世代=this.世代;
        bool 結果;
        try{
            await スクリプト.InvokeVoidAsync("navigator.clipboard.writeText",取消,文);
            結果=true;
        }catch(Exception 例外)when(例外 is JSException or OperationCanceledException){
            // 通信側だけのタイムアウトは失敗として表示し、画面の終了は下で除外する。
            結果=false;
        }
        if(開始世代!=this.世代||取消.IsCancellationRequested){return false;}
        this.成功=結果;
        return 結果;
    }
}
