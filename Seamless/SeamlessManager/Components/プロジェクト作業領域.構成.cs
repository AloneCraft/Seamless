namespace Seamless.Management.Components;

public partial class プロジェクト作業領域{
    private bool 構成変更中か;
    private Task 構成変更時Async(ソース文書 文書,string 構成)=>this.構成を選ぶAsync(文書,構成,文書.情報.CompilerOptimization);
    private Task 最適化変更時Async(ソース文書 文書,string 最適化)=>this.構成を選ぶAsync(文書,文書.情報.Configuration,最適化);
    private Task 構成を選ぶAsync(ソース文書 文書,string 構成,string 最適化)=>this.実行Async(async()=>{
        if(構成==文書.情報.Configuration&&最適化==文書.情報.CompilerOptimization){return;}
        var 選択=new SourceProjectOpenRequest(文書.情報.ProjectPath,文書.情報.TargetFramework){Configuration=構成,CompilerOptimization=最適化};
        if(文書.情報.PreviewOnly){
            await this.プロジェクトを開くAsync(選択);
            return;
        }
        this.構成変更中か=true;
        try{
            await this.同期Async(文書);
            if(文書.未保存か){throw new ManagementException("Conflict","同期中の追加入力を保持しています。同期してから構成を変更してください。");}
            var 基準=文書.現在.Freeze();
            var 応答=await this.操作.OpenSourceProjectAsync(選択,this.寿命.Token);
            var 統合=SourceWorkspace.Merge(基準,文書.現在,応答.Source!);
            文書.情報=応答;文書.基準=応答.Source!;文書.現在=応答.Source! with{Files=統合.Files};
            文書.同期停止か=応答.HasConflict;文書.競合ありか=応答.HasConflict;文書.競合=null;
            文書.成果物=null;文書.成果物案内=null;文書.成果物エラーか=false;
            文書.構成差分=[];
            if(開発用か(文書)){文書.成果物パス="";}
            if(!文書.現在.Files.Any(ファイル=>ファイル.Path==文書.ファイル)){文書.ファイル=文書.現在.Files.First().Path;}
            var 表示=開発用か(文書)?応答.Configuration+" / C# "+応答.CompilerOptimization:応答.Configuration;
            this.案内=表示文言.取得("ビルド構成を {0} に変更しました。{1} ファイルを評価しました。下書きへ反映後、この構成でビルドしたDLLを検査してください。",表示,文書.現在.Files.Length);
        }finally{this.構成変更中か=false;}
    });
}
