using Benchmark.Dynamic.Core;
using System.Text.Json;

namespace Benchmark.Dynamic.UI;

internal sealed class DB計測結果ビュー:VerticalStackLayout{
    private readonly Entry ファイルパス=new(){Placeholder="DB計測結果JSONのパス",AutomationId="DB最適化.計測ファイルパス"};
    private readonly Picker 一覧=new(){Title="クエリを選択",AutomationId="DB最適化.計測結果"};
    private readonly Label 詳細=new(){LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.計測詳細"};
    private readonly Label 状態=new(){LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.読込状態"};

    public DB計測結果ビュー(){
        this.Spacing=8;
        var 開く=new Button{Text="DB計測結果のJSONを開く",AutomationId="DB最適化.結果を開く"};
        開く.Clicked+=async (_,_)=>{
            開く.IsEnabled=false;
            try{await this.読込Async();}
            finally{開く.IsEnabled=true;}
        };
        this.一覧.ItemDisplayBinding=new Binding(nameof(DatabaseBenchmarkResult.DisplayName));
        this.一覧.SelectedIndexChanged+=(_,_)=>this.詳細を表示();
        this.一覧.IsVisible=false;
        this.Children.Add(new Label{Text="DBの全行取得ベンチマーク",FontAttributes=FontAttributes.Bold});
        this.Children.Add(this.ファイルパス);
        this.Children.Add(開く);
        this.Children.Add(this.状態);
        this.Children.Add(this.一覧);
        this.Children.Add(this.詳細);
    }

    internal void 校正を表示(string パス,IReadOnlyList<CalibrationBenchmarkResult> 校正){
        this.ファイルパス.Text=パス;
        this.比較を表示(Path.GetFileName(パス),校正.ToArray());
    }

    private async Task 読込Async(){
        try{
            var パス=this.ファイルパス.Text?.Trim();
            string ファイル名;
            Stream ストリーム;
            if(string.IsNullOrEmpty(パス)){
                var ファイル=await FilePicker.Default.PickAsync(new PickOptions{PickerTitle="DB計測結果のJSONを選択"});
                if(ファイル is null){return;}
                ファイル名=ファイル.FileName;
                ストリーム=await ファイル.OpenReadAsync();
            }else{
                ファイル名=Path.GetFileName(パス);
                ストリーム=File.OpenRead(パス);
            }
            await using var 入力=ストリーム;
            var (クエリ,校正)=await DatabaseBenchmarkReport.ReadComparisonsAsync(入力);
            object[] 結果=校正.Count>0?校正.ToArray():クエリ.ToArray();
            this.比較を表示(ファイル名,結果);
        }catch(Exception 例外) when(例外 is IOException or JsonException or InvalidDataException or InvalidOperationException or FormatException or UnauthorizedAccessException or ArgumentException){
            this.一覧.ItemsSource=null;
            this.一覧.IsVisible=false;
            this.詳細.Text=null;
            this.状態.Text="DB計測結果を読み込めませんでした。"+例外.Message;
        }
    }

    private void 比較を表示(string ファイル名,object[] 結果){
        this.一覧.ItemsSource=結果;
        this.一覧.IsVisible=true;
        this.一覧.SelectedIndex=0;
        this.状態.Text=$"{ファイル名}  {結果.Length}件";
    }

    private void 詳細を表示(){
        if(this.一覧.SelectedItem is CalibrationBenchmarkResult 校正){
            var 判定=校正.Failed switch{true=>"性能不合格",false=>"両シードで遅い条件には該当せず",null=>"性能判定は未取得"};
            var 行=new List<string>{$"候補 {校正.CandidateId}  {校正.Strategy}  {校正.InputKind}  {校正.OuterRows} × {校正.InnerRows}",
                $"左の入力 {校正.OuterRows:N0} 行    右の照合値 {校正.InnerRows:N0} 個（Hashの構築対象）",
                $"校正が選んだ方式  {校正.SelectedRoute}    {判定}"};
            foreach(var 試行 in 校正.Trials){
                行.Add($"シード {試行.Seed}    入口 {試行.Entry??"未取得"}    実行方式 {試行.ActualRoute??"未取得"}");
                if(校正.InputKind=="SqlWhereLiteralList"){
                    行.Add("計時範囲  "+(試行.TimingBoundary switch{"PreparedExecuteToAllRows"=>"準備済みクエリのExecute開始から全行取得まで",null=>"記録上は未取得",var 記録=>記録}));
                }
                行.Add($"全結果取得の中央値    自動 {ミリ秒(試行.AutoMilliseconds)}    {校正.SelectedRoute}固定 {ミリ秒(試行.SelectedMilliseconds)}    {試行.AlternativeRoute}固定 {ミリ秒(試行.AlternativeMilliseconds)}");
                行.Add($"組内差の中央値    自動 − 選択方式固定 {ミリ秒(試行.AutoMinusSelectedMilliseconds)}    自動 − 未選択方式固定 {ミリ秒(試行.AutoMinusAlternativeMilliseconds)}");
                行.Add($"固定方式の組内差    {校正.SelectedRoute} − {試行.AlternativeRoute}  {ミリ秒(試行.SelectedMinusAlternativeMilliseconds)}");
                if(校正.InputKind=="SqlWhereLiteralList"){
                    行.Add($"従来のSQL述語固定  {ミリ秒(試行.SqlPredicateMilliseconds)}    自動 − SQL述語固定の組内差  {ミリ秒(試行.AutoMinusSqlPredicateMilliseconds)}");
                }
                if(試行.OutputRows is{} 件数){行.Add($"取得行数  {件数:N0}");}
            }
            if(校正.Diagnostics.Count==0){行.Add("実行診断  未取得");}
            foreach(var 診断 in 校正.Diagnostics){
                行.Add($"実行診断  シード {診断.Seed}  試行方式 {診断.Route}  述語位置 {診断.PredicateOffset?.ToString()??"未取得"}");
                行.Add($"選択方式 {診断.SelectedRoute??"未取得"}  実行方式 {診断.ActualRoute??"未取得"}  理由 {診断.Reason??"未取得"}");
                行.Add($"クエリ実行ID {診断.ExecutionId?.ToString()??"未取得"}  校正ID {診断.CalibrationId??"未取得"}");
                行.Add($"シード別比較ID {診断.ComparisonId??"未取得"}");
            }
            if(校正.ReplayOf is{} 元実行){行.Add($"再現元の実行ID  {元実行}");}
            行.Add($"実行ID  {校正.RunId??"未取得"}\n校正元比較ID  {校正.ComparisonId}\n生ログ  {校正.SourceLog??"未取得"}\nSHA-256  {校正.SourceSha256??"未取得"}");
            this.詳細.Text=string.Join("\n",行);
            return;
        }
        if(this.一覧.SelectedItem is not DatabaseBenchmarkResult 選択){
            this.詳細.Text=null;
            return;
        }
        var 倍率=選択.SeamlessToSql is{} 値?$"{値:N2}倍":"比較条件または測定の証拠が不足";
        var 行数=選択.Rows is{} 取得件数?$"{取得件数:N0}行":"件数未取得";
        var 照合=選択.Exact?$"全行一致  {行数}":$"全行一致の記録なし  {行数}";
        var 経路=選択.Route is "unavailable"?"FLinq生成フックなし":選択.Route??"未取得";
        this.詳細.Text=$"""
            {選択.Kind}  {経路}  {照合}
            比較の終了状態  {選択.Outcome}
            初回全行取得  SQL Server {数値(選択.SqlFirstMilliseconds,"ms")}  Seamless {数値(選択.SeamlessFirstMilliseconds,"ms")}
            SQL Server定常  {時間(選択.SqlElapsed)}
            Seamless定常  {時間(選択.SeamlessElapsed)}
            Seamless / SQL Server  {倍率}
            CPU  SQL Server {数値(選択.SqlCpuMilliseconds,"ms")}  Seamless {数値(選択.SeamlessCpuMilliseconds,"ms")}
            Seamlessの割り当て  {メモリ(選択.SeamlessAllocatedBytes)}
            DB比較プロセスのピーク  SQL Server {メモリ(選択.SqlPeakBytes)}  Seamless {メモリ(選択.SeamlessPeakBytes)}
            実行ID  {選択.RunId??"未取得"}
            生ログ  {選択.Log??"未取得"}
            SQL Server実行計画  {選択.SqlPlan??"未取得"}
            FLinq生成コード  {選択.GeneratedSource??"未取得"}
            """;
    }

    private static string 時間(DatabaseBenchmarkStatistics? 計測)=>
        計測 is{} 統計?$"中央値 {統計.Median:N3} ms  範囲 {統計.Minimum:N3}–{統計.Maximum:N3} ms  {統計.Count}回":"未取得";
    private static string 数値(double? 値,string 単位)=>値 is{} 記録?$"{記録:N3} {単位}":"未取得";
    private static string ミリ秒(double? 値)=>値 is{} 記録?$"{記録:G6} ms":"未取得";
    private static string メモリ(double? バイト)=>バイト is{} 値?$"{値/(1024*1024):N2} MiB":"未取得";
}
