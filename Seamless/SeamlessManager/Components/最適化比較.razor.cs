using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 最適化比較{
    [Parameter]public SourceSnapshot? 確認済みソース{get;set;}
    [Parameter]public ExecutionPlanDocument[] 生成元計画{get;set;}=[];
    [Parameter]public bool 計測コードか{get;set;}
    private 計画コード表示[] 元コード=[],採用コード=[];
    private ExecutionPlanDocument? 前計画;
    private ExecutionPlanDocument[]? 前生成元;
    private SourceSnapshot? 前ソース;
    private bool 前計測;
    private 計画グラフ? 元の図,採用図;
    private ElementReference 比較領域;
    private DotNetObjectReference<最適化比較>? 参照;
    private IJSObjectReference? スクリプト実体,対応線;
    private bool 破棄済み;
    private int 元文書,採用文書,元範囲,採用範囲,移動番号;
    private string? 選択ID;
    private string[] 元ID=[],採用ID=[];
    private bool 選択ありか=>this.選択ID is not null;

    protected override void OnParametersSet(){
        var 計画変更=!ReferenceEquals(this.計画,this.前計画);
        var 生成変更=!ReferenceEquals(this.生成元計画,this.前生成元)||this.計測コードか!=this.前計測;
        if(計画変更||!ReferenceEquals(this.確認済みソース,this.前ソース)){
            this.元コード=計画コード表示.元コード(this.計画,this.確認済みソース);this.元文書=0;
        }
        if(計画変更||生成変更){
            var 統合=this.生成元計画.Length>0?new 統合実行計画(this.生成元計画,this.計画.MethodKey):null;
            this.採用コード=計画コード表示.生成コード(統合,this.計測コードか);this.採用文書=0;
        }
        if(計画変更||生成変更){this.選択ID=null;this.元ID=[];this.採用ID=[];this.元範囲=0;this.採用範囲=0;}
        this.前計画=this.計画;this.前生成元=this.生成元計画;this.前ソース=this.確認済みソース;this.前計測=this.計測コードか;
    }

    private 計画コード表示[] 文書一覧(bool 元か)=>元か?this.元コード:this.採用コード;
    private int 文書番号(bool 元か)=>元か?this.元文書:this.採用文書;
    private int 対応番号(bool 元か)=>元か?this.元範囲:this.採用範囲;
    private 計画コード範囲[] 対応項目(bool 元か){
        var 一覧=元か?this.元ID:this.採用ID;
        return this.文書一覧(元か).ElementAtOrDefault(this.文書番号(元か))?.範囲.Where(範囲=>一覧.Contains(範囲.ID,StringComparer.Ordinal)).ToArray()??[];
    }
    private string? 対応ID(bool 元か)=>this.対応項目(元か).ElementAtOrDefault(this.対応番号(元か))?.ID;

    private (int 文書,計画コード範囲 範囲)[] 全対応候補(bool 元か){
        var ID一覧=元か?this.元ID:this.採用ID;
        if(ID一覧.Length==0){return [];}
        return this.文書一覧(元か).SelectMany((文書,番号)=>文書.範囲
            .Where(範囲=>ID一覧.Contains(範囲.ID,StringComparer.Ordinal)).Select(範囲=>(番号,範囲))).ToArray();
    }
    private string 範囲名(計画コード表示 文書,計画コード範囲 範囲){
        var 行=文書.表示行番号.ElementAt(文書.本文.AsSpan(0,範囲.開始).Count('\n'));
        return 表示文言.取得("{0}・{1}行目",this.計画.Nodes.FirstOrDefault(値=>値.Id==範囲.ID)?.Label??範囲.ID,行);
    }
    private void 文書変更(bool 元か,ChangeEventArgs 引数){
        if(!int.TryParse(引数.Value?.ToString(),out var 番号)||番号<0||番号>=this.文書一覧(元か).Length){return;}
        if(元か){this.元文書=番号;this.元範囲=0;}else{this.採用文書=番号;this.採用範囲=0;}
    }
    private async Task 対応変更Async(bool 元か,ChangeEventArgs 引数){
        var 候補=this.全対応候補(元か);
        if(!int.TryParse(引数.Value?.ToString(),out var 番号)||番号<0||番号>=候補.Length){return;}
        var 選択=候補[番号];
        if(元か){this.元文書=選択.文書;}else{this.採用文書=選択.文書;}
        var 範囲番号=Array.IndexOf(this.対応項目(元か),選択.範囲);
        if(元か){this.元範囲=範囲番号;}else{this.採用範囲=範囲番号;}
        await this.対応へ移動Async(元か);
    }
    private async Task 対応へ移動Async(bool 元か){
        this.移動番号++;
        var 図=元か?this.元の図:this.採用図;
        if(図 is not null&&this.対応ID(元か) is{} ID){await 図.対応ノードを表示Async(ID);}
    }
    private EventCallback 構築コードへの移動(ExecutionPlanNode ノード){
        if(!ノード.Properties.ContainsKey("PhysicalJoin.LookupLocal")){return default;}
        var 番号=適合文書(this.採用コード,[ノード.Id],this.採用文書);
        if(this.採用コード.ElementAtOrDefault(番号)?.範囲.FirstOrDefault(範囲=>範囲.ID==ノード.Id) is {} 対応){
            return EventCallback.Factory.Create(this,()=>this.範囲を選ぶAsync(false,対応));
        }
        return default;
    }
    private Task 範囲選択時Async(bool 元か,ChangeEventArgs 引数){
        var 候補=this.文書一覧(元か).ElementAtOrDefault(this.文書番号(元か))?.範囲;
        if(候補 is not null&&int.TryParse(引数.Value?.ToString(),out var 番号)&&番号>=0&&番号<候補.Length){return this.範囲を選ぶAsync(元か,候補[番号]);}
        return Task.CompletedTask;
    }
    [JSInvokable]public async Task コード位置選択Async(string 段階,int 位置){
        if(this.破棄済み||段階 is not ("original" or "selected")){return;}
        var 元か=段階=="original";
        var 文書=this.文書一覧(元か).ElementAtOrDefault(this.文書番号(元か));
        var 範囲=文書?.範囲.Where(値=>値.開始<=位置&&位置<値.開始+値.長さ).MinBy(値=>値.長さ);
        if(範囲 is not null){await this.範囲を選ぶAsync(元か,範囲);this.StateHasChanged();}
    }
    private async Task 範囲を選ぶAsync(bool 元か,計画コード範囲 範囲){
        await this.ノードを選ぶ時Async(this.計画.Nodes.FirstOrDefault(値=>値.Id==範囲.ID));
        var 番号=Array.IndexOf(this.対応項目(元か),範囲);
        if(番号>=0){
            if(元か){this.元範囲=番号;}else{this.採用範囲=番号;}
        }
        await this.対応へ移動Async(元か);
    }
    private async Task ノードを選ぶ時Async(ExecutionPlanNode? ノード){
        this.選択ID=ノード?.Id;this.元範囲=0;this.採用範囲=0;this.移動番号++;
        this.元ID=[];this.採用ID=[];
        if(ノード is not null){
            var 元か=計画グラフ配置.層を取得(ノード)==計画表示層.元のクエリ;
            if(元か){
                this.元ID=[ノード.Id];
                this.採用ID=this.計画.Edges.Where(辺=>辺.Kind=="SourceMapping"&&辺.From==ノード.Id).Select(辺=>辺.To).Distinct().ToArray();
            }else{
                this.採用ID=[ノード.Id];
                this.元ID=this.計画.Edges.Where(辺=>辺.Kind=="SourceMapping"&&辺.To==ノード.Id).Select(辺=>辺.From).Distinct().ToArray();
            }
            this.元文書=適合文書(this.元コード,this.元ID,this.元文書);
            this.採用文書=適合文書(this.採用コード,this.採用ID,this.採用文書);
            var 元ID=this.対応ID(true);
            var 採用ID=this.対応ID(false);
            if(!元か&&元ID is not null&&this.元の図 is not null){await this.元の図.対応ノードを表示Async(元ID);}
            if(元か&&採用ID is not null&&this.採用図 is not null){await this.採用図.対応ノードを表示Async(採用ID);}
        }
        await this.ノード選択時.InvokeAsync(ノード);
    }
    private static int 適合文書(計画コード表示[] 文書,string[] ID,int 現在){
        if(文書.ElementAtOrDefault(現在)?.範囲.Any(範囲=>ID.Contains(範囲.ID,StringComparer.Ordinal))==true){return 現在;}
        var 一致=Array.FindIndex(文書,ファイル=>ファイル.範囲.Any(範囲=>ID.Contains(範囲.ID,StringComparer.Ordinal)));
        return 一致>=0?一致:現在;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender){
        if(!firstRender||this.破棄済み){return;}
        try{
            this.スクリプト実体=await this.スクリプト.InvokeAsync<IJSObjectReference>("import","./_content/Seamless.Management.Components/plan-code-link.js");
            if(this.破棄済み){await this.スクリプト実体.DisposeAsync();return;}
            this.参照=DotNetObjectReference.Create(this);
            this.対応線=await this.スクリプト実体.InvokeAsync<IJSObjectReference>("attach",this.比較領域,this.参照);
        }catch(JSDisconnectedException){}
    }
    public async ValueTask DisposeAsync(){
        this.破棄済み=true;
        try{
            if(this.対応線 is not null){await this.対応線.InvokeVoidAsync("dispose");await this.対応線.DisposeAsync();}
            if(this.スクリプト実体 is not null){await this.スクリプト実体.DisposeAsync();}
        }catch(JSDisconnectedException){}finally{this.参照?.Dispose();}
    }
}
