using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 最適化比較{
    [Parameter]public SourceSnapshot? 確認済みソース{get;set;}
    [Parameter]public ExecutionPlanDocument[] 生成元計画{get;set;}=[];
    [Parameter]public bool 計測コードか{get;set;}
    [Parameter]public bool 三段階か{get;set;}
    [Parameter]public ExecutionPlanDocument? 元rel計画{get;set;}
    private bool 生成コード不正あり;
    private 計画コード表示[] 元コード=[],採用コード=[],採用原文=[];
    private 計画コード表示? 入力原文,REL生成原文,REL変換前CSharp,REL展開,段階の本文,段階の原文,展開の本文;
    private string? 展開元テキスト;
    private ExecutionPlanDocument? 前計画;
    private ExecutionPlanDocument? 前rel計画;
    private ExecutionPlanDocument[]? 前生成元;
    private SourceSnapshot? 前ソース;
    private bool 前計測,前三段階;
    private QueryOptimizationStage 前段階;
    private System.Text.Json.JsonElement? 段階記録;
    private 計画グラフ? 元の図,採用図,共通図;
    private ExecutionPlanDocument 三段階の計画=default!;
    private ElementReference 比較領域;
    private DotNetObjectReference<最適化比較>? 参照;
    private IJSObjectReference? スクリプト実体,対応線;
    private bool 破棄済み;
    private int 元文書,採用文書,移動番号;
    private 計画コード範囲? 元範囲,採用範囲;
    private (計画コード表示[] 文書,string[] ID,(int 文書,計画コード範囲 範囲)[] 候補) 元候補,採用候補;
    private string? 選択ID;
    private string[] 元ID=[],採用ID=[];
    private bool 選択ありか=>this.選択ID is not null;

    protected override void OnParametersSet(){
        var 計画変更=!ReferenceEquals(this.計画,this.前計画)||!ReferenceEquals(this.元rel計画,this.前rel計画);
        var 生成変更=this.三段階か!=this.前三段階||!ReferenceEquals(this.生成元計画,this.前生成元)||this.計測コードか!=this.前計測;
        if(計画変更||!ReferenceEquals(this.確認済みソース,this.前ソース)){
            this.元範囲=null;this.元候補=default;
            this.入力原文=null;this.REL生成原文=null;this.REL変換前CSharp=null;this.REL展開=null;
            this.元コード=計画コード表示.元コード(this.元rel計画??this.計画,this.確認済みソース);
            var 元の先頭=this.元コード.FirstOrDefault();
            var 展開=this.元rel計画??this.計画;
            if(this.確認済みソース is not null&&展開.Nodes.FirstOrDefault()?.Properties is{} 情報&&
                情報.GetValueOrDefault(DatabaseDesigner.DisplayBody) is{} 本文){
                var 先頭=計画コード表示.展開コード(展開,本文);
                if(情報.GetValueOrDefault(DatabaseDesigner.DisplayInput) is{} 入力){
                    this.入力原文=new(表示文言.取得("入力したC#"),入力,1,[]);
                }
                this.元コード=[先頭,..this.元コード];
            }else if(this.確認済みソース is not null&&展開.Nodes.FirstOrDefault()?.Properties is{} rel&&
                rel.GetValueOrDefault(DatabaseDesigner.RelationalCSharpProperty) is{Length:>0} 変換前){
                this.REL変換前CSharp=new(表示文言.取得("RELから生成したC#"),変換前,1,[]);
                if(rel.GetValueOrDefault(DatabaseDesigner.RelationalOptimizedCSharpProperty) is{Length:>0} 生成本文){
                    this.REL生成原文=new(表示文言.取得("RELの最適化を経てコンパイルに渡したC#"),生成本文,1,[]);
                    if(rel.GetValueOrDefault(DatabaseDesigner.RelationalOptimizedExpansionProperty) is{Length:>0} 展開本文){
                        this.REL展開=計画コード表示.作成(表示文言.取得("RELの最適化後C#（呼び出し先を展開）"),展開本文,1,[]);
                    }
                    // REL 上の位置は生成 C# の位置と一致しない。ノード選択には元の宣言の範囲を使う。
                    this.元コード=[計画コード表示.作成(表示文言.取得("RELから生成したC#"),変換前,1,[]),..this.元コード];
                }
            }else if(this.元rel計画 is{} 元&&元.Nodes.All(node=>node.SourcePath is null||!SourceEditor.IsRelationalPath(node.SourcePath))){
                this.元コード=[..this.元コード,..計画コード表示.元コード(this.計画,this.確認済みソース)];
            }
            this.入力原文??=this.元コード.FirstOrDefault(文書=>SourceEditor.IsRelationalPath(文書.名前))
                ??元の先頭;
            this.元文書=0;
        }
        if(計画変更||生成変更){
            var 統合=this.生成元計画.Length>0?new 統合実行計画(this.生成元計画,this.計画.MethodKey):null;
            var 生成=計画コード表示.生成コード(統合,this.計測コードか,this.三段階か);
            this.三段階の計画=計画グラフ配置.三段階(this.計画,this.三段階か?統合:null,this.元rel計画,生成.検証済み);
            var 外枠=this.外枠コード();
            this.採用コード=外枠 is not null
                ?生成.原文.Select(項目=>{
                    var 構成=計画コード表示.Extension内部を書き換える(外枠,項目.本文);
                    return 構成==項目.本文
                        ?計画コード表示.作成(項目.名前,項目.本文,項目.開始行,項目.範囲,表示用加工:true)
                        :計画コード表示.作成(項目.名前,構成,項目.開始行,[],表示用加工:true);
                }).ToArray()
                :生成.整形;
            this.採用原文=生成.原文;this.採用文書=0;
            this.生成コード不正あり=生成.不正あり;
        }
        if(計画変更){this.段階記録=段階記録を読む(this.計画.StageCodeJson);this.入力原文か=false;this.生成原文か=false;}
        if(計画変更||生成変更||this.選択段階!=this.前段階){
            this.段階の本文=null;this.段階の原文=null;
            var 外枠=this.外枠コード();
            if(this.選択段階==QueryOptimizationStage.Original){
                var 原文コード=!this.計測コードか?(this.REL変換前CSharp??this.REL生成原文):null;
                if(原文コード is not null){
                    this.段階の原文=計画コード表示.作成(原文コード.名前,原文コード.本文,1,[],表示用加工:false);
                    this.段階の本文=計画コード表示.作成(原文コード.名前,原文コード.本文,1,[],表示用加工:true);
                }else if(this.段階記録 is{} 記録&&OptimizationStageGraphView.ReadCode(記録,this.選択段階,this.計測コードか) is{} コード){
                    var 構成=外枠 is not null?計画コード表示.Extension内部を書き換える(外枠,コード):コード;
                    this.段階の原文=計画コード表示.作成(表示文言.取得(実行計画ビュー.段階名(this.選択段階)),構成,1,[],表示用加工:false);
                    this.段階の本文=計画コード表示.作成(表示文言.取得(実行計画ビュー.段階名(this.選択段階)),構成,1,[],表示用加工:true);
                }else if(!this.計測コードか&&外枠 is not null){
                    this.段階の原文=計画コード表示.作成(表示文言.取得("元の LINQ"),外枠,1,[],表示用加工:false);
                    this.段階の本文=計画コード表示.作成(表示文言.取得("元の LINQ"),外枠,1,[],表示用加工:true);
                }
            }else if(this.選択段階!=QueryOptimizationStage.Final&&this.段階記録 is{} 記録&&
                OptimizationStageGraphView.ReadCode(記録,this.選択段階,this.計測コードか) is{} コード){
                var 構成=外枠 is not null?計画コード表示.Extension内部を書き換える(外枠,コード):コード;
                this.段階の原文=計画コード表示.作成(表示文言.取得(実行計画ビュー.段階名(this.選択段階)),構成,1,[],表示用加工:false);
                this.段階の本文=計画コード表示.作成(表示文言.取得(実行計画ビュー.段階名(this.選択段階)),構成,1,[],表示用加工:true);
            }
        }
        if(!this.入力切替可能か){this.入力原文か=false;}
        if(!this.生成原文切替可能か){this.生成原文か=false;}
        var 選択解除=計画変更||生成変更||this.選択段階!=this.前段階;
        if(選択解除||!ReferenceEquals(this.確認済みソース,this.前ソース)){this.移動番号++;this.範囲名一覧=null;}
        if(選択解除){this.元候補=default;this.採用候補=default;this.選択ID=null;this.元ID=[];this.採用ID=[];this.元範囲=null;this.採用範囲=null;}
        this.前三段階=this.三段階か;this.前計画=this.計画;this.前rel計画=this.元rel計画;this.前生成元=this.生成元計画;this.前ソース=this.確認済みソース;this.前計測=this.計測コードか;this.前段階=this.選択段階;
    }

    private 計画コード表示[] 文書一覧(bool 元か)=>元か?this.元コード:this.生成原文か?this.採用原文:this.採用コード;
    private int 文書番号(bool 元か)=>元か?this.元文書:this.採用文書;
    private 計画コード範囲? 対応範囲(bool 元か){
        var 文書=this.文書番号(元か);
        var 選択=元か?this.元範囲:this.採用範囲;
        計画コード範囲? 先頭=null;
        foreach(var 候補 in this.全対応候補(元か)){
            if(候補.文書!=文書){continue;}
            if(選択 is null||ReferenceEquals(候補.範囲,選択)){return 候補.範囲;}
            先頭??=候補.範囲;
        }
        return 先頭;
    }
    private string? 対応ID(bool 元か)=>this.対応範囲(元か)?.ID;

    private (int 文書,計画コード範囲 範囲)[] 全対応候補(bool 元か){
        var ID一覧=元か?this.元ID:this.採用ID;
        var 文書=this.文書一覧(元か);
        ref var 前回=ref (元か?ref this.元候補:ref this.採用候補);
        if(ReferenceEquals(前回.文書,文書)&&ReferenceEquals(前回.ID,ID一覧)){return 前回.候補;}
        List<(int,計画コード範囲)>? 候補=null;
        if(ID一覧.Length>0){
            for(var i=0;i<文書.Length;i++){
                foreach(var 範囲 in 文書[i].範囲){
                    if(Array.IndexOf(ID一覧,範囲.ID)>=0){(候補??=[]).Add((i,範囲));}
                }
            }
        }
        前回=(文書,ID一覧,候補?.ToArray()??[]);
        return 前回.候補;
    }
    private ExecutionPlanNode? 対応ノード(string ID){
        foreach(var 値 in (this.三段階か?this.三段階の計画:this.計画).Nodes){
            if(値.Id==ID){return 値;}
        }
        return null;
    }
    private Dictionary<(string 文書,計画コード範囲 範囲),string>? 範囲名一覧;
    private (CultureInfo? 言語,CultureInfo? 書式) 範囲名の文化;
    private string 範囲名(計画コード表示 文書,計画コード範囲 範囲){
        if(this.範囲名一覧 is null||!ReferenceEquals(this.範囲名の文化.言語,CultureInfo.CurrentUICulture)
            ||!ReferenceEquals(this.範囲名の文化.書式,CultureInfo.CurrentCulture)){
            this.範囲名一覧=[];
            this.範囲名の文化=(CultureInfo.CurrentUICulture,CultureInfo.CurrentCulture);
        }
        var キー=(文書.表示ID,範囲);
        if(this.範囲名一覧.TryGetValue(キー,out var 名前)){return 名前;}
        var 行=文書.開始行+文書.本文.AsSpan(0,範囲.開始).Count('\n');
        return this.範囲名一覧[キー]=表示文言.取得("{0}・{1}行目",this.対応ノード(範囲.ID)?.Label??範囲.ID,行);
    }
    [Parameter]public QueryOptimizationStage 選択段階{get;set;}=QueryOptimizationStage.Final;
    [Parameter]public EventCallback<QueryOptimizationStage> 選択段階変更時{get;set;}
    [Parameter]public EventCallback<bool> 計測コード変更時{get;set;}
    [Parameter]public bool 段階変更禁止か{get;set;}
    private async Task 右段階変更時Async(ChangeEventArgs 引数){
        if(Enum.TryParse<QueryOptimizationStage>(引数.Value?.ToString(),out var 段階)){
            this.選択段階=段階;
            await this.選択段階変更時.InvokeAsync(段階);
        }
    }
    private async Task 右計測変更時Async(ChangeEventArgs 引数){
        var 計測=引数.Value is bool b&&b;
        await this.計測コード変更時.InvokeAsync(計測);
    }
    private string? 外枠コード(){
        if(this.REL生成原文 is not null){return this.REL生成原文.本文;}
        if(this.REL変換前CSharp is not null){return this.REL変換前CSharp.本文;}
        var 拡張=this.元コード.FirstOrDefault(文書=>!SourceEditor.IsRelationalPath(文書.名前)&&文書.本文.Contains("extension(",StringComparison.Ordinal));
        if(拡張 is not null){return 拡張.本文;}
        return this.元コード.FirstOrDefault(文書=>!SourceEditor.IsRelationalPath(文書.名前))?.本文;
    }
    private bool 入力原文か,生成原文か;
    private bool 入力切替可能か=>this.入力原文 is not null&&!ReferenceEquals(this.入力原文,this.元コード.ElementAtOrDefault(this.元文書));
    private 計画コード表示? 生成原文=>this.選択段階==QueryOptimizationStage.Final
        ?(!this.計測コードか&&this.REL生成原文 is not null?this.REL生成原文:this.採用原文.ElementAtOrDefault(this.採用文書))
        :this.段階の原文;
    private bool 生成原文切替可能か=>this.生成原文 is not null&&this.表示本文(false) is not null&&this.生成原文.本文!=this.表示本文(false)?.本文;
    private bool 原文表示中(bool 元か)=>元か?this.入力原文か:this.生成原文か;
    private void 原文を切り替える(bool 元か){
        this.移動番号++;
        if(元か){this.入力原文か=!this.入力原文か;this.元範囲=null;}
        else{this.生成原文か=!this.生成原文か;this.採用範囲=null;}
    }
    private 計画コード表示? 表示本文(bool 元か){
        if(元か){return this.入力原文か?this.入力原文:this.元コード.ElementAtOrDefault(this.元文書);}
        if(this.選択段階!=QueryOptimizationStage.Final){return this.生成原文か?this.段階の原文:this.段階の本文;}
        if(this.生成原文か){return this.生成原文;}
        if(this.計測コードか){return this.採用コード.ElementAtOrDefault(this.採用文書);}
        if(this.REL生成原文 is not null){return this.REL展開;}
        var 情報=(this.元rel計画??this.計画).Nodes.FirstOrDefault()?.Properties;
        if(情報?.GetValueOrDefault(DatabaseDesigner.DisplayFinalBody) is{Length:>0} 展開){
            if(this.展開元テキスト!=展開||this.展開の本文 is null){
                this.展開元テキスト=展開;
                var 外枠=this.外枠コード();
                var 本文=外枠 is not null?計画コード表示.Extension内部を書き換える(外枠,展開):展開;
                this.展開の本文=計画コード表示.作成(表示文言.取得("呼び出し先を展開（表示用）"),本文,1,[],表示用加工:true);
            }
            return this.展開の本文;
        }
        return 情報?.ContainsKey(DatabaseDesigner.DisplayBody)==true?null:this.採用コード.ElementAtOrDefault(this.採用文書);
    }
    private static System.Text.Json.JsonElement? 段階記録を読む(string? json){
        if(json is null){return null;}
        try{
            using var 文書=System.Text.Json.JsonDocument.Parse(json);
            return 文書.RootElement.Clone();
        }catch(System.Text.Json.JsonException){
            return null;
        }
    }
    private async Task 対応変更Async(bool 元か,(int 文書,計画コード範囲 範囲)[] 候補,ChangeEventArgs 引数){
        if(this.破棄済み||!ReferenceEquals(候補,this.全対応候補(元か))){return;}
        if(!int.TryParse(引数.Value?.ToString(),out var 番号)||番号<0||番号>=候補.Length){return;}
        var 選択=候補[番号];
        if(元か){this.入力原文か=false;this.元文書=選択.文書;}else{this.採用文書=選択.文書;}
        if(元か){this.元範囲=選択.範囲;}else{this.採用範囲=選択.範囲;}
        await this.対応へ移動Async(元か);
    }
    private async Task 対応へ移動Async(bool 元か){
        this.移動番号++;
        var 図=this.三段階か?this.共通図:元か?this.元の図:this.採用図;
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
    private Task 範囲選択時Async(bool 元か,計画コード表示 文書,ChangeEventArgs 引数){
        if(this.破棄済み||!ReferenceEquals(文書,this.表示本文(元か))){return Task.CompletedTask;}
        var 候補=文書.範囲;
        if(int.TryParse(引数.Value?.ToString(),out var 番号)&&番号>=0&&番号<候補.Length){return this.範囲を選ぶAsync(元か,候補[番号]);}
        return Task.CompletedTask;
    }
    [JSInvokable]public async Task コード位置選択Async(string 段階,string 表示ID,int 位置){
        if(this.破棄済み||段階 is not ("original" or "selected")){return;}
        var 元か=段階=="original";
        var 文書=this.表示本文(元か);
        if(文書 is null||文書.表示ID!=表示ID){return;}
        計画コード範囲? 範囲=null;
        foreach(var 値 in 文書.範囲){
            if(値.開始<=位置&&位置<値.開始+値.長さ&&(範囲 is null||値.長さ<範囲.長さ)){範囲=値;}
        }
        if(範囲 is not null){await this.範囲を選ぶAsync(元か,範囲);this.StateHasChanged();}
    }
    private Task 範囲を選ぶAsync(bool 元か,計画コード範囲 範囲)=>
        this.選択Async(this.対応ノード(範囲.ID),元か?範囲:null,元か?null:範囲);
    private Task ノードを選ぶ時Async(ExecutionPlanNode? ノード)=>this.選択Async(ノード,null,null);
    private async Task 選択Async(ExecutionPlanNode? ノード,計画コード範囲? 元範囲,計画コード範囲? 採用範囲){
        if(this.破棄済み){return;}
        var 番号=++this.移動番号;
        this.選択ID=ノード?.Id;this.元範囲=元範囲;this.採用範囲=採用範囲;
        this.元ID=[];this.採用ID=[];
        if(ノード is not null){
            var 計画=this.三段階か?this.三段階の計画:this.計画;
            var 層=計画グラフ配置.層を取得(ノード);
            var 元か=層==計画表示層.元のクエリ;
            if(元か){
                this.元ID=[ノード.Id];
                this.採用ID=計画.Edges.Where(辺=>辺.Kind=="SourceMapping"&&辺.From==ノード.Id).Select(辺=>辺.To).Distinct().ToArray();
            }else{
                this.採用ID=[ノード.Id];
                var 直接元=計画.Edges.Where(辺=>辺.Kind=="SourceMapping"&&辺.To==ノード.Id).Select(辺=>辺.From).Distinct().ToArray();
                this.元ID=層==計画表示層.生成コード
                    ?直接元.Concat(計画.Edges.Where(辺=>辺.Kind=="SourceMapping"&&直接元.Contains(辺.To,StringComparer.Ordinal)).Select(辺=>辺.From)).Distinct().ToArray()
                    :直接元;
            }
            this.元文書=適合文書(this.元コード,this.元ID,this.元文書);
            this.採用文書=適合文書(this.採用コード,this.採用ID,this.採用文書);
            var 元ID=this.対応ID(true);
            if(元ID is not null){this.入力原文か=false;}
            var 採用ID=this.対応ID(false);
            if(!元か&&元ID is not null&&this.元の図 is not null){await this.元の図.対応ノードを表示Async(元ID);}
            if(元か&&採用ID is not null&&this.採用図 is not null){await this.採用図.対応ノードを表示Async(採用ID);}
        }
        if(this.破棄済み||番号!=this.移動番号){return;}
        await this.ノード選択時.InvokeAsync(ノード);
        if(!this.破棄済み&&番号==this.移動番号&&(元範囲 is not null||採用範囲 is not null)){
            await this.対応へ移動Async(元範囲 is not null);
        }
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
