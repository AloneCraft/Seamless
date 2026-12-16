using Seamless.Management.Server;

namespace Seamless.Management.Components;

public partial class 管理ワークスペース{
    private bool 管理ソースを開けるか=>this.管理操作 is IManagedDatabaseSourceOperations{CanOpenManagedDatabaseSource:true};
    private Task? 管理ソース監視;
    private readonly HashSet<string> 開いた管理ソース=new(StringComparer.Ordinal);

    // 新規DBの初回保管前は定義が画面内にしかなく、サーバーに紐付いた開発先も存在しない。
    private Task<string?> 開発先を取得Async(IManagedDatabaseSourceOperations owner,文書状態 文書)=>
        文書.基準版==0&&文書.下書き版==0?Task.FromResult<string?>(null):owner.DevelopmentProjectAsync(文書.定義.Id,null,this.寿命.Token);
    private bool? 作成後に開くIDE;
    // DB行を選び直した直後は、前の文書のボタンがブラウザーに残っている場合がある。
    private bool DB定義操作の対象か(文書状態 文書,long 世代)=>
        this.DB行選択 is not{IsCompleted:false}&&this.ノード選択中か(世代)&&ReferenceEquals(this.現在文書,文書);
    private Task 管理ソースを開くAsync(文書状態 文書,bool? visualStudio){
        var 世代=this.対象選択世代;
        bool 対象が有効か()=>this.DB定義操作の対象か(文書,世代);
        if(!対象が有効か()){return Task.CompletedTask;}
        return this.処理Async(開くAsync,"開発ソリューションを開いています",時計対象:文書.DB.Name);
        async Task 開くAsync(){
            if(!対象が有効か()){return;}
            // Manager だけで開き直すときも、所有者と DB に結び付いた作業先を使う。
            // 未保存の文書を選び直す場合はファイルの再評価で編集内容を置き換えない。
            if(visualStudio is null&&(!this.管理ソースを開けるか||this.プロジェクト未保存か)){
                this.専用プロジェクトを開く(文書);
                return;
            }
            var owner=(IManagedDatabaseSourceOperations)this.管理操作;
            var path=await this.開発先を取得Async(owner,文書);
            if(!対象が有効か()){return;}
            if(path is null&&visualStudio is null){
                this.専用プロジェクトを開く(文書);
                return;
            }
            await this.管理ソース操作前に保管Async(文書);
            if(!対象が有効か()){return;}
            await this.管理ソースの下書きを読むAsync(文書);
            if(!対象が有効か()){return;}
            if(path is null){
                this.プロジェクト保存開始時(文書);
                this.作成後に開くIDE=visualStudio;
                return;
            }
            if(this.プロジェクト未保存か){throw new ManagementException("Conflict","プロジェクトの編集中の内容を保存してから開いてください。");}
            var request=new SourceProjectOpenRequest(path){
                DevelopmentPublication=文書.基準版>0?await this.管理操作.GetDefinitionAsync(文書.定義.Id,this.寿命.Token):null,
                DevelopmentDraft=await this.管理操作.FindDraftAsync(文書.定義.Id,this.寿命.Token)
            };
            if(!対象が有効か()){return;}
            if((request.DevelopmentDraft?.Revision??0)!=文書.下書き版||文書.未保管か){throw new ManagementException("Conflict","下書きが変わりました。再読み込みして差分を確認してください。");}
            var project=await ((IManagementSourceOperations)this.管理操作).OpenSourceProjectAsync(request,this.寿命.Token);
            if(!対象が有効か()){return;}
            this.作成済みプロジェクト=project;
            this.専用プロジェクトを開く(文書);
            if(this.作成済みプロジェクト.HasConflict){throw new ManagementException("Conflict","IDE と下書きの差分を確認してください。");}
            if(visualStudio is{} ide){await this.IDEを起動Async(文書.定義.Id,ide);}
        }
    }
    private async Task IDEを起動Async(string id,bool visualStudio){
        var path=await ((IManagedDatabaseSourceOperations)this.管理操作).OpenManagedDatabaseSourceAsync(id,visualStudio,this.寿命.Token);
        this.案内=(visualStudio?"Visual Studio":"VS Code")+" · "+path;
    }

    private void 管理ソース監視を開始(string ID){
        this.開いた管理ソース.Add(ID);
        this.管理ソース監視??=this.管理ソース監視Async(this.寿命.Token);
    }

    private async Task 管理ソース操作前に保管Async(文書状態 文書){
        this.ツリーの入力を確認(文書);
        await this.定義編集を同期Async(文書);
        if(文書.未保管か){await this.同期済み下書きを保管Async(文書);}
        if(文書.未保管か||文書.未確定操作 is not null){throw new ManagementException("Conflict","追加の編集または適用結果を確認してください。");}
    }

    private Task 管理ソース編集を終了Async(文書状態 文書)=>this.処理Async(async()=>{
        await this.管理ソース操作前に保管Async(文書);
        var 版=文書.下書き版;
        var 残ったか=await ((IManagedDatabaseSourceOperations)this.管理操作).EndManagedSourceEditingAsync(文書.定義.Id,this.寿命.Token);
        this.開いた管理ソース.Remove(文書.DB.Id);
        if(残ったか){
            await this.管理ソースの下書きを読むAsync(文書);
            this.案内=表示文言.取得("ソース編集を終了しました。未公開の変更は下書きに残っています。");
        }else{
            var version=await this.管理操作.GetDefinitionAsync(文書.定義.Id,this.寿命.Token);
            if(文書.下書き版!=版||文書.未確定操作 is not null){throw new ManagementException("Conflict","追加の編集または適用結果を確認してください。");}
            文書.管理ソース終了時の公開版を反映(version);
            this.案内=表示文言.取得("ソース編集を終了しました。公開版と同じ下書きを片付けました。");
        }
    },"DB の C# ソース編集を終了中",時計対象:文書.DB.Name);

    private async Task<bool> 管理ソースの下書きを読むAsync(文書状態 文書){
        if(文書.未保管か||文書.未確定操作 is not null||文書.DB変更 is{Delete:true}||
            this.対象文書一覧.Values.Any(対象=>対象.定義ID==文書.定義.Id&&対象.編集中か)){return false;}
        var 版=文書.下書き版;
        var 下書き=await this.管理操作.FindDraftAsync(文書.定義.Id,this.寿命.Token);
        if(下書き is null||下書き.Revision<=版||文書.下書き版!=版||文書.未保管か||文書.未確定操作 is not null||
            this.対象文書一覧.Values.Any(対象=>対象.定義ID==文書.定義.Id&&対象.編集中か)){return false;}
        文書.管理ソースの下書きを反映(下書き);
        this.未公開DB名を同期(文書);
        return true;
    }

    private async Task 管理ソース監視Async(CancellationToken 取消){
        using var 時計=new PeriodicTimer(TimeSpan.FromSeconds(2));
        try{
            while(await 時計.WaitForNextTickAsync(取消)){
                await this.InvokeAsync(async()=>{
                    if(this.操作中か||!this.認証有効か){return;}
                    foreach(var ID in this.開いた管理ソース.ToArray()){
                        if(!this.文書一覧.TryGetValue(ID,out var 文書)){continue;}
                        try{
                            if(await this.管理ソースの下書きを読むAsync(文書)){
                                this.案内="VS Codeで保存した変更を下書きに反映しました。";this.エラーか=false;this.StateHasChanged();
                            }
                        }catch(IOException){/* エディターが保存中のときは次の読み込みで取り込む。 */}
                        catch(ManagementException 例外){
                            this.案内=例外.Message;this.エラーか=true;
                            if(例外.Code=="Authentication"){this.認証有効か=false;}
                            this.StateHasChanged();
                        }
                    }
                });
            }
        }catch(OperationCanceledException) when(取消.IsCancellationRequested){}
    }
}
