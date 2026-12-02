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
            var 結果=await DatabaseBenchmarkReport.ReadAsync(入力);
            this.一覧.ItemsSource=結果.ToArray();
            this.一覧.IsVisible=true;
            this.一覧.SelectedIndex=0;
            this.状態.Text=$"{ファイル名}  {結果.Count}件";
        }catch(Exception 例外) when(例外 is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or ArgumentException){
            this.状態.Text="DB計測結果を読み込めませんでした。";
        }
    }

    private void 詳細を表示(){
        if(this.一覧.SelectedItem is not DatabaseBenchmarkResult 選択){
            this.詳細.Text=null;
            return;
        }
        var 倍率=選択.SeamlessToSql is{} 値?$"{値:N2}倍":"比較条件または測定の証拠が不足";
        var 行数=選択.Rows is{} 行?$"{行:N0}行":"件数未取得";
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
    private static string メモリ(double? バイト)=>バイト is{} 値?$"{値/(1024*1024):N2} MiB":"未取得";
}
