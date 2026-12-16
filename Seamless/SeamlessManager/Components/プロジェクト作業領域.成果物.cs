namespace Seamless.Management.Components;

public partial class プロジェクト作業領域{
    private Task 成果物検査時Async(ソース文書 文書)=>this.実行Async(()=>this.成果物検査Async(文書),文書,同期を止めるか:false);
    // DLL の場所を空にして検査を頼むと、サーバーが SDK でビルドしてから検査する(取り込みのときも同じくビルドし直して検査する)。
    [Microsoft.AspNetCore.Components.CascadingParameter]private 管理作業時計? 共通時計{get;set;}
    private async Task SDKビルド検査時Async(ソース文書 文書){
        using var 時計=this.共通時計?.開始("sdk-build",表示文言.取得("C# をビルド中"),Path.GetFileName(文書.情報.ProjectPath));
        if(this.共通時計 is not null&&時計 is null){return;}
        文書.成果物パス="";
        await this.実行Async(()=>this.成果物検査Async(文書),文書,同期を止めるか:false,完了音か:true);
    }
    private void 完了音を通知(string 結果){this.完了音=結果;this.完了音番号++;}
    private Task 成果物取込時Async(ソース文書 文書)=>this.実行Async(()=>this.成果物取込Async(文書),文書,同期を止めるか:false);
    // 1回の操作で、DB の下書きへの反映・SDK のビルドと検査・取り込みまで進める。
    // 移行の内容は DB 画面の差分に表示し、「この変更を適用」で公開する。
    private async Task 反映してビルドし取込時Async(ソース文書 文書){
        using var 時計=this.共通時計?.開始("sdk-import",表示文言.取得("下書きを反映してビルド中"),Path.GetFileName(文書.情報.ProjectPath));
        if(this.共通時計 is not null&&時計 is null){return;}
        await this.実行Async(async()=>{
            await this.DB下書きへ反映Async(文書);
            文書.成果物パス="";
            this.共通時計?.段階を変更("running",表示文言.取得("C# をビルド中"));
            await this.成果物検査Async(文書);
            this.共通時計?.段階を変更("running",表示文言.取得("ビルド成果物を取り込み中"));
            await this.成果物取込Async(文書);
        },文書,同期を止めるか:false,完了音か:true);
    }
    private async Task 成果物検査Async(ソース文書 文書){
        文書.成果物=null;文書.成果物案内=null;文書.成果物エラーか=false;
        文書.構成差分=[];
        try{
            await this.同期Async(文書);
            if(開発用か(文書)&&文書.情報.Configuration.StartsWith("Release-",StringComparison.Ordinal)){
                var 比較構成="Debug-"+文書.情報.Configuration["Release-".Length..];
                var 比較=await this.操作.OpenSourceProjectAsync(new(文書.情報.ProjectPath,文書.情報.TargetFramework){
                    Configuration=比較構成,CompilerOptimization=文書.情報.CompilerOptimization,PreviewOnly=true
                },this.寿命.Token);
                if(比較.Source is null){throw new ManagementException("Conflict","比較する Debug の入力を取得できません。");}
                文書.構成差分=DevelopmentSolution.CompareInputs(比較.Source,文書.基準);
            }
            var 結果=await this.操作.InspectSourceProjectBuildAsync(new(文書.情報.Id,文書.成果物パス.Trim(),文書.基準.Hash()),this.寿命.Token);
            文書.成果物=結果;
            文書.成果物案内=表示文言.取得(string.IsNullOrWhiteSpace(文書.成果物パス)?"SDKでビルドし、DLL・PDB・元ソース・依存DLLの検査に成功しました。":"DLL・PDB・元ソース・依存DLLの検査に成功しました。");
            if(this.成果物取込可能か&&公開構成か(文書)){文書.成果物案内+=表示文言.取得("取り込んだ後、DB画面の「この変更を適用」で公開できます。");}
        }catch(Exception 例外){
            文書.成果物エラーか=true;文書.成果物案内=例外.Message;
            throw;
        }
    }
    private static bool 開発用か(ソース文書 文書)=>DevelopmentSolution.RootFor(文書.情報.ProjectPath) is not null;
    private static bool 公開構成か(ソース文書 文書)=>!開発用か(文書)||文書.情報.Configuration.StartsWith("Release-",StringComparison.Ordinal);
    private async Task 成果物取込Async(ソース文書 文書){
        var 成果物=文書.成果物??throw new InvalidOperationException("ビルド成果物を検査してください。");
        文書.成果物エラーか=false;
        await this.下書き反映中変更時.InvokeAsync(true);
        try{
            await this.下書き反映前.InvokeAsync(成果物.DefinitionId);
            await this.同期Async(文書);
            if(成果物.SourceHash!=文書.基準.Hash()||成果物.SourceHash!=文書.現在.Hash()){throw new ManagementException("Conflict","検査後にソースが変更されています。再検査してください。");}
            var 結果=await this.操作.ImportSourceProjectBuildAsync(new(new(文書.情報.Id,文書.成果物パス.Trim(),成果物.SourceHash),成果物.BundleHash),this.寿命.Token);
            await this.成果物取込後.InvokeAsync(結果);
            文書.成果物案内=表示文言.取得("成果物を取り込みました。DB画面で検証結果を確認し、「この変更を適用」を選べます。");
        }catch(Exception 例外){文書.成果物エラーか=true;文書.成果物案内=例外.Message;throw;}
        finally{await this.下書き反映中変更時.InvokeAsync(false);}
    }
}
