using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Seamless.Management.Components;

/// <summary>部分宣言の入力を元ファイルへ差し戻して解析するための、版固定の範囲。</summary>
public sealed record コード補完範囲(SourceSnapshot ソース,string パス,int 開始,int 長さ){
    internal Definition? DB定義{get;init;}
}
public sealed record コード補完適用結果(int Position,string Text);

public partial class コードエディター{
    [Parameter]public コード補完範囲? 補完範囲{get;set;}
    private readonly CSharpCodeCompletion 補完器=new();
    private CodeCompletionResult? 補完結果;
    private コード補完範囲? 直前補完範囲;
    private string? 補完案内;
    private CancellationTokenSource? 補完取消;
    private CancellationTokenSource? 署名取消;
    private IJSObjectReference? 補完モジュール,補完操作;
    private DotNetObjectReference<コードエディター>? 補完参照;
    private long 補完世代,補完範囲版;
    private bool 補完中か;

    private void 補完の入力を照合(){
        if(this.直前補完範囲!=this.補完範囲){this.補完範囲版++;}
        // 親の本文は最新より遅れることがある。本文の違いでは取り消さず、ブラウザーが自分の入力と照合して古い結果を捨てる。
        if(this.直前補完範囲!=this.補完範囲||this.読み取り専用か){this.補完を取消();}
        this.直前補完範囲=this.補完範囲;
    }
    private void 補完を取消(bool 候補を保持か=false){
        this.補完世代++;this.補完取消?.Cancel();this.補完中か=false;this.補完案内=null;
        if(!候補を保持か){this.補完結果=null;}
    }
    private SourceSnapshot 補完入力を作る(string 入力値){
        var 範囲=this.補完範囲??throw new ManagementException("InvalidRequest","補完するソース範囲がありません。");
        return new SourceEditor().Apply(範囲.ソース,new(範囲.ソース.Hash(),範囲.パス,範囲.開始,範囲.長さ,入力値));
    }
    [JSInvokable]public Task 補完要求Async(int 位置,string 入力値)=>this.候補要求Async(位置,入力値,false);
    [JSInvokable]public Task 補完再要求Async(int 位置,string 入力値)=>this.候補要求Async(位置,入力値,true);
    private async Task 候補要求Async(int 位置,string 入力値,bool 候補を保持か){
        if(this.破棄済みか||this.読み取り専用か){return;}
        // 親が持つ補完の範囲(先頭に付ける文など)は本文から決まる。先に最新の本文へそろえてから範囲を読む。
        this.本文を受け取る(入力値);
        if(this.補完範囲 is not{} 範囲||位置<0||位置>入力値.Length){return;}
        this.補完を取消(候補を保持か);
        var 世代=this.補完世代;
        using var 取消=new CancellationTokenSource();this.補完取消=取消;
        this.補完中か=true;await this.InvokeAsync(this.StateHasChanged);
        try{
            var ソース=this.補完入力を作る(入力値);
            var 結果=await Task.Run(()=>{
                if(範囲.DB定義 is not null){return this.補完器.Complete(ソース,範囲.パス,範囲.開始+位置,new Server.RuntimeCompiler().CompileSchemaForEditing,取消.Token);}
                return this.補完器.Complete(ソース,範囲.パス,範囲.開始+位置,取消.Token);
            },取消.Token);
            if(世代!=this.補完世代||this.破棄済みか){return;}
            if(結果.Start<範囲.開始||結果.Start+結果.Length>範囲.開始+入力値.Length){this.補完結果=null;return;}
            this.補完結果=結果;
            if(結果.Items.Length==0){this.補完案内=表示文言.取得(結果.UnavailableReason??"この位置で解決できる補完候補がありません。");}
        }catch(OperationCanceledException)when(取消.IsCancellationRequested){}
        catch(ManagementException 例外){if(世代==this.補完世代){this.補完結果=null;this.補完案内=例外.Message;}}
        finally{
            if(ReferenceEquals(this.補完取消,取消)){this.補完取消=null;}
            if(世代==this.補完世代&&!this.破棄済みか){this.補完中か=false;await this.InvokeAsync(this.StateHasChanged);}
        }
    }
    [JSInvokable]public Task<コード補完適用結果?> 補完候補を選ぶAsync(string 名前,string 種類,string 入力値){
        var 番号=this.補完結果 is{} 結果?Array.FindIndex(結果.Items,候補=>候補.InsertText==名前&&候補.Kind==種類):-1;
        return 番号>=0?this.補完適用Async(番号,入力値):Task.FromResult<コード補完適用結果?>(null);
    }
    [JSInvokable]public async Task<コード補完適用結果?> 補完適用Async(int 番号,string 入力値){
        if(this.破棄済みか||this.読み取り専用か){return null;}
        this.本文を受け取る(入力値);
        if(this.補完結果 is not{} 結果||this.補完範囲 is not{} 範囲){return null;}
        try{
            var ソース=this.補完器.Apply(this.補完入力を作る(入力値),結果,番号);
            var ファイル=ソース.Files.Single(ファイル=>ファイル.Path==範囲.パス);
            var 差=結果.Items[番号].InsertText.Length-結果.Length;
            var 次の値=ファイル.Text.Substring(範囲.開始,入力値.Length+差);
            var 次の位置=結果.Start-範囲.開始+結果.Items[番号].InsertText.Length;
            // 値変更はブラウザーが最新の入力・キャレットを照合した後、通常のoninputで通知する。
            this.補完を取消();await this.InvokeAsync(this.StateHasChanged);
            return new(次の位置,次の値);
        }catch(ManagementException){
            this.補完を取消();this.補完案内=表示文言.取得("入力が変わったため補完を取り消しました。再取得してください。");await this.InvokeAsync(this.StateHasChanged);return null;
        }
    }
    [JSInvokable]public Task 補完取消Async(){this.補完を取消();return this.InvokeAsync(this.StateHasChanged);}
    [JSInvokable]public object? 文の続きを取得(int 位置,string 入力値){
        if(this.破棄済みか||this.読み取り専用か){return null;}
        this.本文を受け取る(入力値);
        if(this.補完範囲 is not{} 範囲||位置<0||位置>入力値.Length){return null;}
        var ソース=this.補完入力を作る(入力値);
        var 本文=ソース.Files.Single(項目=>項目.Path==範囲.パス).Text;
        var 続き=CSharpCodeCompletion.ClosingStatement(本文,範囲.開始+位置,ソース.Defines);
        return 続き is{} 変更&&変更.Existing<=入力値.Length-位置?new{text=変更.Text,existing=変更.Existing}:null;
    }
    [JSInvokable]public async Task<object?> 引数案内Async(int 位置,string 入力値){
        this.署名取消?.Cancel();
        if(this.破棄済みか||this.読み取り専用か){return null;}
        this.本文を受け取る(入力値);
        if(this.補完範囲 is not{} 範囲||位置<0||位置>入力値.Length){return null;}
        using var 取消=new CancellationTokenSource();this.署名取消=取消;
        try{
            var ソース=this.補完入力を作る(入力値);
            Func<SourceSnapshot,Microsoft.CodeAnalysis.CSharp.CSharpCompilation>? 解析=null;
            if(範囲.DB定義 is not null){解析=new Server.RuntimeCompiler().CompileSchemaForEditing;}
            return await Task.Run(()=>this.補完器.Constructors(ソース,範囲.パス,範囲.開始+位置,解析,取消.Token,includeMethods:true),取消.Token);
        }catch(OperationCanceledException)when(取消.IsCancellationRequested){return null;}
        catch(ManagementException){return null;}
        finally{if(ReferenceEquals(this.署名取消,取消)){this.署名取消=null;}}
    }
    private async Task 補完を初期化Async(){
        if(this.破棄済みか||this.補完範囲 is null||this.読み取り専用か){return;}
        if(this.補完操作 is null){
            this.補完モジュール??=await this.スクリプト.InvokeAsync<IJSObjectReference>("import","./_content/Seamless.Management.Components/code-completion.js");
            if(this.破棄済みか||this.補完範囲 is null||this.読み取り専用か){return;}
            this.補完参照??=DotNetObjectReference.Create(this);
            this.補完操作=await this.補完モジュール.InvokeAsync<IJSObjectReference?>("初期化",this.根,this.入力,this.補完参照,表示文言.取得("補完操作に失敗しました。入力は保持しています。"));
        }
        if(!this.破棄済みか&&this.補完操作 is{} 操作){await 操作.InvokeVoidAsync("update");}
    }
    private async Task 補完を破棄Async(){
        this.署名取消?.Cancel();
        await スクリプト参照.解放Async(this.補完操作,this.補完モジュール);
        this.補完参照?.Dispose();
    }
}
