using Microsoft.AspNetCore.Components;

namespace Seamless.Management.Components;

public partial class サーバー設定ビュー{
    [Parameter]public bool 表示中か{get;set;}
    [Parameter]public EventCallback<bool> 未保存変更時{get;set;}
    private ServerSettingsSnapshot? 情報;
    private string? 公開起点;
    private bool 読込中か,保存中か,エラーか;
    private string 案内="";
    private long 世代,編集世代,起点入力世代;
    private string? 保存音;
    private long 保存音番号;
    private readonly CancellationTokenSource 寿命=new();
    private bool 処理中か=>this.読込中か||this.保存中か;
    private bool 編集ありか=>this.情報 is{} 元&&this.公開起点!=元.Next.ExternalManagerOrigin;
    private bool 公開固定か=>this.情報 is{} 元&&元.CommandLineOverrides.Contains(nameof(ManagementServerSettings.ExternalManagerOrigin),StringComparer.Ordinal);
    protected override async Task OnParametersSetAsync(){if(this.表示中か&&this.情報 is null){await this.再取得Async();}}
    public async Task 再取得Async(){
        if(this.処理中か){return;}
        if(this.編集ありか){this.エラーか=true;this.案内=表示文言.取得("編集を保存するか取り消してから再取得してください。");return;}
        var 現在世代=++this.世代;this.読込中か=true;this.エラーか=false;this.案内="";
        try{var 結果=await this.管理操作.ServerSettingsAsync(this.寿命.Token);if(現在世代!=this.世代){return;}this.情報=結果;await this.入力復元Async();}
        catch(OperationCanceledException)when(this.寿命.IsCancellationRequested){}
        catch(Exception 例外){if(現在世代==this.世代){this.エラーか=true;this.案内=表示文言.取得("設定の取得に失敗しました。")+例外.Message;}}
        finally{if(現在世代==this.世代){this.読込中か=false;this.StateHasChanged();}}
    }
    private Task 値変更時Async(string? 値){this.公開起点=値;return this.変更通知Async();}
    private bool 編集操作できるか(long 編集元)=>編集元==this.編集世代&&!this.処理中か&&!this.公開固定か&&!this.寿命.IsCancellationRequested;
    private Task 外部変更時Async(ChangeEventArgs 引数){
        this.起点入力世代++;
        return this.値変更時Async(引数.Value is true?"":null);
    }
    private Task 変更通知Async()=>this.未保存変更時.InvokeAsync(this.編集ありか);
    private Task 入力復元Async(){
        this.編集世代++;
        return this.値変更時Async(this.情報?.Next.ExternalManagerOrigin);
    }
    private Task 取消時Async(){this.案内="";this.エラーか=false;return this.入力復元Async();}
    public async Task 保存Async(){
        if(this.処理中か||this.公開固定か||!this.編集ありか||this.情報 is null){return;}
        var 現在世代=this.世代;this.保存中か=true;this.案内="";this.エラーか=false;
        try{
            var 要求=new ServerSettingsEdit(this.情報.Version,new(){ExternalManagerOrigin=this.公開起点}){ExternalPublicationOnly=true};
            var 結果=await this.管理操作.SaveServerSettingsAsync(要求,this.寿命.Token);if(現在世代!=this.世代){return;}
            this.情報=結果;await this.入力復元Async();this.案内=表示文言.取得("設定を保存しました。");
            this.保存音="success";this.保存音番号++;
        }catch(OperationCanceledException)when(this.寿命.IsCancellationRequested){}
        catch(Exception 例外){if(現在世代==this.世代){this.エラーか=true;this.案内=表示文言.取得("保存に失敗しました。入力は保持しています。")+例外.Message;this.保存音="error";this.保存音番号++;}}
        finally{if(現在世代==this.世代){this.保存中か=false;this.StateHasChanged();}}
    }
    public void Dispose(){this.世代++;this.編集世代++;this.寿命.Cancel();this.寿命.Dispose();}
}
