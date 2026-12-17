using Microsoft.JSInterop;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private Guid 表示状態インスタンスID;
    private IJSObjectReference? 表示状態モジュール,表示状態操作;
    private bool 表示状態情報読込済みか,表示状態初期化済みか,表示状態復元中か;
    private string? 表示状態診断;
    private (Guid インスタンスID,string 利用者名,string キー)? 表示状態保存先;
    private bool 表示状態再反映か;
    private sealed record 保存済み表示状態(bool SystemExpanded,string[] OpenDatabaseIds,string[] DatabaseOrder,ブラウザー保存文書[]? Documents,int? SelectedDocument);
    private 保存済み表示状態? 表示状態前値;
    private readonly HashSet<string> 表示状態復元待ちDB=new(StringComparer.Ordinal);
    private async Task ブラウザー表示状態を準備Async(){
        if(this.破棄済みか||!this.表示状態情報読込済みか||this.表示状態初期化済みか||!this.認証有効か){return;}
        this.表示状態初期化済みか=true;
        if(this.表示状態インスタンスID==Guid.Empty||this.利用者 is null||this.利用者.Disabled){
            this.表示状態診断="認証済み利用者とインスタンスIDを確認できないため、表示状態を保存・復元できません。";
            return;
        }
        this.表示状態復元中か=true;
        var 終了=this.寿命.Token;
        try{
            var キー=this.表示状態の保存先を設定();
            this.表示状態モジュール=await this.スクリプト.InvokeAsync<IJSObjectReference>("import",終了,"./_content/Seamless.Management.Components/browser-state.js");
            if(!await this.表示状態の保存先を確認Async()){return;}
            this.表示状態操作=await this.表示状態モジュール.InvokeAsync<IJSObjectReference>("initialize",終了,this.根,キー,this.参照);
            if(!await this.表示状態の保存先を確認Async()){return;}
            var 状態=await this.表示状態操作.InvokeAsync<ブラウザー表示状態?>("read",終了);
            if(終了.IsCancellationRequested||!await this.表示状態の保存先を確認Async()||状態 is null){return;}
            状態.検証();
            this.システム展開か=状態.SystemExpanded;
            this.表示状態復元待ちDB.UnionWith(状態.OpenDatabaseIds);
            if(状態.DatabaseOrder is{} 順序){this.DBの表示順.復元(順序);}
            this.文書復元を準備(状態);
        }catch(Exception 例外)when(例外 is JSException or InvalidOperationException){
            await this.表示状態の失敗を処理Async();
        }finally{this.表示状態復元中か=false;}
    }
    private async Task ブラウザー表示状態を反映Async(){
        if(this.破棄済みか||!this.表示状態情報読込済みか){return;}
        if(this.表示状態復元中か){this.表示状態再反映か=true;return;}
        this.表示状態復元中か=true;
        try{
            // JS 応答を待つ間の再描画は、直近の状態にまとめて反映する。
            do{
                this.表示状態再反映か=false;
                await this.表示状態を同期Async();
            }while(this.表示状態再反映か&&!this.破棄済みか);
        }finally{this.表示状態復元中か=false;}
    }
    private string 表示状態の保存先を設定(){
        var 利用者=this.利用者;
        var キー=ブラウザー表示状態.保存キー(this.表示状態インスタンスID,利用者);
        this.表示状態保存先=(this.表示状態インスタンスID,利用者!.Name,キー);
        return キー;
    }
    private bool 表示状態の保存先が同じか()=>this.表示状態保存先 is{} 保存先&&this.表示状態インスタンスID==保存先.インスタンスID&&this.一覧の取得者が現行か(保存先.利用者名);
    private ValueTask 表示状態を解放Async(){
        var 操作=this.表示状態操作;var モジュール=this.表示状態モジュール;
        this.表示状態操作=null;this.表示状態モジュール=null;
        // 保存失敗だけで同じ利用者の外部取り込み画面を作り直さない。
        if(!this.表示状態の保存先が同じか()){this.表示状態保存先=null;}
        return スクリプト参照.解放Async(操作,モジュール);
    }
    private async ValueTask<bool> 表示状態の保存先を確認Async(){
        if(this.表示状態の保存先が同じか()){return this.表示状態操作 is not null||this.表示状態モジュール is not null;}
        await this.表示状態を解放Async();
        if(!this.破棄済みか&&this.認証有効か){throw new InvalidOperationException("認証主体が変更されています。");}
        return false;
    }
    private bool 展開中のDBが同じか(string[] 前){
        // 前回保存した ID は重複しない。件数と各 ID の所属を照合し、並べ替えは保存時だけ行う。
        bool 展開か(string ID)=>this.DBツリー一覧.TryGetValue(ID,out var 状態)&&状態.展開中か;
        var 件数=0;
        foreach(var 状態 in this.DBツリー一覧.Values){if(状態.展開中か){件数++;}}
        foreach(var ID in this.表示状態復元待ちDB){if(!展開か(ID)){件数++;}}
        if(件数!=前.Length){return false;}
        foreach(var ID in 前){
            if(!展開か(ID)&&!this.表示状態復元待ちDB.Contains(ID)){return false;}
        }
        return true;
    }
    private async Task 表示状態を同期Async(){
        if(this.表示状態操作 is null){return;}
        try{
            if(!await this.表示状態の保存先を確認Async()){return;}
            var 復元したか=false;
            foreach(var DB in this.DB一覧){
                if(this.表示状態復元待ちDB.Count==0){break;}
                // 先の DB を待つ間に利用者が閉じた枝は開き直さない。
                if(DB.IsSystem||!this.表示状態復元待ちDB.Remove(DB.Id)){continue;}
                try{await this.DBツリーを開閉Async(DB.Id,true);}
                catch(Exception 例外)when(例外 is ManagementException||例外 is OperationCanceledException&&!this.寿命.IsCancellationRequested&&!this.復元元のDBが現行か(DB)){this.表示状態診断="一部のデータベースの表示状態を復元できませんでした。";}
                if(!await this.表示状態の保存先を確認Async()){return;}
                復元したか=true;
            }
            if(this.文書復元要求か){
                復元したか|=await this.保存文書を復元Async();
                if(!await this.表示状態の保存先を確認Async()){return;}
            }
            var 順序=this.DBの表示順.保存値;
            var 前の案内=this.文書保存診断;
            var 文書状態=this.保存文書を取得();
            var 前=this.表示状態前値;
            if(前 is null||前.SystemExpanded!=this.システム展開か||!this.展開中のDBが同じか(前.OpenDatabaseIds)||
                !順序.AsSpan().SequenceEqual(前.DatabaseOrder)||前.SelectedDocument!=文書状態?.選択||
                (前.Documents is null)!=(文書状態 is null)||!前.Documents.AsSpan().SequenceEqual(文書状態?.文書)){
                var 一覧=this.DBツリー一覧.Where(項目=>項目.Value.展開中か).Select(項目=>項目.Key).Concat(this.表示状態復元待ちDB).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var 状態=new ブラウザー表示状態(1,一覧,this.システム展開か,0);状態.検証();
                object? 文書参照=文書状態 is{} 保存?new{documents=保存.文書,selectedDocument=保存.選択}:null;
                await this.表示状態操作.InvokeVoidAsync("save",状態,順序,文書参照);
                if(!await this.表示状態の保存先を確認Async()){return;}
                this.表示状態前値=new(状態.SystemExpanded,一覧,順序,文書状態?.文書,文書状態?.選択);
            }
            if(!復元したか&&前の案内==this.文書保存診断){
                await this.表示状態操作.InvokeVoidAsync("restoreScroll");
                await this.表示状態の保存先を確認Async();
                return;
            }
        }catch(JSDisconnectedException){return;}
        catch(OperationCanceledException)when(this.寿命.IsCancellationRequested){return;}
        catch(Exception 例外)when(例外 is JSException or InvalidOperationException){await this.表示状態の失敗を処理Async();}
        // 描画中の例外をブラウザー保存の失敗として扱わない。
        if(!this.破棄済みか){await this.InvokeAsync(this.StateHasChanged);}
    }
    private ValueTask 表示状態の失敗を処理Async(){
        this.表示状態診断="このブラウザーの表示状態を保存・復元できません。";
        return this.表示状態を解放Async();
    }
    [JSInvokable]public async Task 表示状態保存失敗Async(){
        await this.表示状態の失敗を処理Async();
        if(!this.破棄済みか){await this.InvokeAsync(this.StateHasChanged);}
    }
}
