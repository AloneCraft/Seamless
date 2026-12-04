using Benchmark.Dynamic.Core;
using Benchmark.Dynamic.Infrastructure;
using Benchmark.Infrastructure;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Benchmark.Dynamic.UI;

internal sealed class DB最適化画面:ContentView{
    private readonly 回帰ケース画面 FLinq証明=new(true){IsVisible=false};
    internal void 終了する()=>this.FLinq証明.終了する();
    internal Task 終了Async()=>this.FLinq証明.終了Async();
    private readonly Picker 候補=new(){Title="最適化候補を選択",AutomationId="DB最適化.候補"};
    private readonly Label 説明=new(){LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.説明"};
    private readonly Label 採否=new(){LineBreakMode=LineBreakMode.WordWrap};
    private readonly Label 工程と再開地点=new(){LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.到達工程"};
    private readonly Label 証跡=new(){LineBreakMode=LineBreakMode.WordWrap};
    private readonly Label 用語説明=new(){LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.用語説明"};

    public DB最適化画面(アプリ操作排他 実行排他){
        var 検索=new SearchBar{Placeholder="候補IDまたは名前で検索",AutomationId="DB最適化.検索"};
        検索.TextChanged+=(_,変更)=>this.候補を更新(変更.NewTextValue);
        this.候補.ItemDisplayBinding=new Binding(nameof(DatabaseOptimizationCandidate.DisplayName));
        this.候補.SelectedIndexChanged+=(_,_)=>this.選択を表示();
        this.候補を更新(null);

        var 用語=new Picker{Title="専門用語を選択",AutomationId="DB最適化.専門用語"};
        用語.ItemDisplayBinding=new Binding(nameof(DatabaseOptimizationTerm.Name));
        用語.ItemsSource=DatabaseOptimizationCatalog.Terms.ToArray();
        用語.SelectedIndexChanged+=(_,_)=>this.用語説明.Text=(用語.SelectedItem as DatabaseOptimizationTerm)?.Description;
        用語.SelectedIndex=0;
        var 戦略=new Picker{Title="キャリブレーション戦略を選択",AutomationId="DB最適化.戦略",
            ItemDisplayBinding=new Binding(nameof(DatabaseCalibrationStrategy.DisplayName)),ItemsSource=DatabaseOptimizationCatalog.CalibrationStrategies.ToArray()};
        var 戦略詳細=new Label{LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.戦略詳細"};
        戦略.SelectedIndexChanged+=(_,_)=>{
            if(戦略.SelectedItem is DatabaseCalibrationStrategy 項目){
                戦略詳細.Text=$"英語語幹  {項目.EnglishStem??"未割当・未取得"}\n実装と通常入口\n{項目.Implementation}\n\n計測条件と結果\n{項目.Measurements}\n\n採否と対応する候補\n{項目.Decision}";
            }
        };
        戦略.SelectedIndex=0;
        var 計測ビュー=new DB計測結果ビュー();
        this.FLinq証明.実行排他=実行排他;
        const string 配列校正="候補11　整数の存在判定（配列）";
        const string SQL校正="候補11　整数の存在判定（保存した実表SQL）";
        const string 件数展開="FLinq　TryGetNonEnumeratedCount の展開";
        const string 二件展開="FLinq　件数取得と射影の組み合わせ";
        const string 二件計測="FLinq　件数取得と射影の性能比較";
        var 証明ケース=new Picker{Title="証明ケース",AutomationId="DB最適化.単独ケース",
            ItemsSource=new[]{配列校正,SQL校正,件数展開,二件展開,二件計測},SelectedIndex=0};
        var 実測=new Button{Text="選んだケースを実行",AutomationId="DB最適化.存在判定を比較"};
        var 再現元=new Entry{Placeholder="不合格時に保存したJSON",AutomationId="DB最適化.再現元"};
        var 再実行=new Button{Text="保存した不合格ケースを再実行",AutomationId="DB最適化.再実行"};
        var 比較結果=new Label{LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.存在判定の比較結果"};
        const string 配列の説明="左の入力行を、右の値のリストと照合します。同じ入力で自動、線形探索固定、ハッシュ探索固定の全行取得時間を比較します。";
        var 説明=new Label{Text=配列の説明};
        証明ケース.SelectedIndexChanged+=(_,_)=>{
            var flinq=証明ケース.SelectedItem is 件数展開 or 二件展開 or 二件計測;
            var sql=Equals(証明ケース.SelectedItem,SQL校正);
            this.FLinq証明.IsVisible=flinq;
            説明.IsVisible=比較結果.IsVisible=再現元.IsVisible=!flinq;
            再実行.IsVisible=!flinq&&!sql;
            比較結果.Text=null;
            説明.Text=sql?"元のSQL比較の再生ファイルを指定します。同じ右の値でハッシュ表を構築し、同じ左の入力行で各固定方式と自動を測ります。"
                :配列の説明;
        };
        実測.Clicked+=async (_,_)=>{
            var flinqケース=証明ケース.SelectedItem switch{
                件数展開=>"Test.System.Linq.Intercept.Chain1.TryGetNonEnumeratedCount.count",
                二件展開=>"Test.System.Linq.Intercept.Optimization.IndependentExpansionPair.CountAndProjectionHaveIndependentExecutionEvidence[0]",
                二件計測=>"Test.System.Linq.Intercept.Optimization.IndependentExpansionPair.CompareCountAndProjectionPerformance[0]",
                _=>null
            };
            if(flinqケース is not null){
                証明ケース.IsEnabled=実測.IsEnabled=false;
                try{await this.FLinq証明.単独ケースを実行Async(flinqケース);}
                finally{証明ケース.IsEnabled=実測.IsEnabled=true;}
                return;
            }
            if(Equals(証明ケース.SelectedItem,SQL校正)){await 保存ケースを再実行Async(true);return;}
            using var 予約=実行排他.予約する();
            if(予約 is null){
                比較結果.Text="別の計測が終了してから実行してください。";
                return;
            }
            証明ケース.IsEnabled=実測.IsEnabled=再実行.IsEnabled=false;
            try{
                var 結果=await Task.Run(MembershipCalibrationBenchmark.Run);
                var 行=new List<string>();
                foreach(var 条件 in 結果){
                    var 比較方式=条件.Selected==MembershipCalibrationBenchmark.Route.Linear?"Hash":"Linear";
                    行.Add($"左{条件.OuterRows}行・右{条件.InnerRows}行　校正が選んだ方式 {条件.Selected}　全行一致・実経路一致");
                    foreach(var 組 in 条件.Samples.Where(s=>s.Phase is "検証" or "再検証").GroupBy(s=>(s.Phase,s.Mode,s.Executed))){
                        var 順列=組.Select(s=>s.Milliseconds).Order().ToArray();
                        var 指定=組.Key.Mode=="Auto"?"校正による選択":"固定";
                        行.Add($"{組.Key.Phase}　{指定} {組.Key.Executed}　中央値 {(順列[2]+順列[3])/2:G4} ms　範囲 {順列[0]:G4}–{順列[^1]:G4} ms（6回）");
                    }
                    if(条件.Performance is{} 判定){
                        行.Add($"性能試験{(判定.Failed?"不合格":"合格")}　校正選択 − {比較方式}固定の組内差中央値　シード{判定.ValidationSeed} {判定.ValidationMedianDifferenceMilliseconds:G4} ms、シード{判定.RecheckSeed} {判定.RecheckMedianDifferenceMilliseconds:G4} ms");
                    }
                }
                比較結果.Text=string.Join(Environment.NewLine,行);
                if(結果.Any(条件=>条件.Performance?.Failed==true)){
                    try{
                        var ファイル=await 記録を保存(Guid.NewGuid(),null,結果);
                        再現元.Text=ファイル;
                        比較結果.Text+=Environment.NewLine+"再現記録　"+ファイル;
                    }catch(Exception 例外) when(例外 is IOException or UnauthorizedAccessException){
                        比較結果.Text+=Environment.NewLine+"再現記録の保存に失敗　"+例外.Message;
                    }
                }
            }catch(Exception 例外){
                比較結果.Text="比較を完了できませんでした。"+例外.Message;
            }finally{証明ケース.IsEnabled=実測.IsEnabled=再実行.IsEnabled=true;}
        };
        再実行.Clicked+=async (_,_)=>await 保存ケースを再実行Async(false);
        async Task 保存ケースを再実行Async(bool SQLのみ){
            using var 予約=実行排他.予約する();
            if(予約 is null){比較結果.Text="別の計測が終了してから実行してください。";return;}
            証明ケース.IsEnabled=実測.IsEnabled=再実行.IsEnabled=false;
            try{
                var パス=再現元.Text?.Trim();
                if(string.IsNullOrEmpty(パス)){
                    var 選択=await FilePicker.Default.PickAsync(new PickOptions{PickerTitle="整数の存在判定の不合格記録を選択"});
                    if(選択 is null){return;}
                    パス=選択.FullPath;
                    再現元.Text=パス;
                }
                using var 入力=File.OpenRead(パス);
                if(入力.Length>8*1024*1024){throw new InvalidDataException("再現記録は8 MiB以下にしてください。");}
                using var 文書=await JsonDocument.ParseAsync(入力);
                var 内容=文書.RootElement;
                if(内容.GetProperty("schemaVersion").GetInt32()!=1||内容.GetProperty("candidateId").GetString()!="11"){
                    throw new InvalidDataException("候補11の配列またはSQL比較の記録を指定してください。");
                }
                var SQL記録=内容.TryGetProperty("kind",out var 種別)&&種別.GetString()=="SqlMembershipReplay";
                if(SQLのみ&&!SQL記録){throw new InvalidDataException("このケースには実表SQLの再生ファイルを指定してください。");}
                if(SQL記録){
                    var 元実行=内容.GetProperty("sourceRunId").GetGuid();
                    比較結果.Text=$"保存済みの実表SQLを再実行中　元の実行ID {元実行}";
                    var 結果ファイル=await SQLを再実行Async(パス!);
                    await using var 結果入力=File.OpenRead(結果ファイル);
                    var (_,結果一覧)=await DatabaseBenchmarkReport.ReadComparisonsAsync(結果入力);
                    var SQL結果=結果一覧.Single();
                    計測ビュー.校正を表示(結果ファイル,結果一覧);
                    比較結果.Text=$"SQL再実行ID {SQL結果.RunId}　元の実行ID {元実行}\n元の性能試験は不合格　今回の性能試験は"+
                        (SQL結果.Failed switch{true=>"不合格",false=>"両シードで遅い条件には該当せず",null=>"判定未取得"})+"\n再実行記録　"+結果ファイル;
                    return;
                }
                var 設定=new JsonSerializerOptions();
                設定.Converters.Add(new JsonStringEnumConverter());
                var 保存結果=内容.GetProperty("results").Deserialize<MembershipCalibrationBenchmark.Result[]>(設定);
                var 不合格=保存結果?.Where(条件=>条件.Performance?.Failed==true).ToArray();
                if(不合格 is not {Length:>0}){throw new InvalidDataException("保存した不合格ケースがありません。");}
                var 元ID=内容.GetProperty("executionId").GetGuid();
                var 元版=内容.TryGetProperty("moduleVersionId",out var モジュール)?モジュール.GetGuid().ToString():
                    "Core SHA-256 "+内容.GetProperty("codeVersion").GetProperty("Benchmark.Dynamic.Core.dll").GetString();
                var 新ID=Guid.NewGuid();
                var 今回=new List<MembershipCalibrationBenchmark.Result>();
                var 行=new List<string>{$"元の実行 {元ID}　再実行 {新ID}",
                    $"元のコード版 {元版}　再実行のコード版 {typeof(MembershipCalibrationBenchmark).Module.ModuleVersionId}"};
                foreach(var 条件 in 不合格){
                    var 結果=await Task.Run(()=>MembershipCalibrationBenchmark.Replay(条件));
                    今回.Add(結果);
                    var 判定=結果.Performance!;
                    行.Add($"左{結果.OuterRows}行・右{結果.InnerRows}行　保存した校正値で{結果.Selected}を選択　全行一致・実経路一致");
                    行.Add($"元の性能試験は不合格　今回の性能試験は{(判定.Failed?"不合格":"合格")}　自動 − 未選択固定　シード{判定.ValidationSeed} {判定.ValidationMedianDifferenceMilliseconds:G4} ms、シード{判定.RecheckSeed} {判定.RecheckMedianDifferenceMilliseconds:G4} ms");
                }
                比較結果.Text=string.Join(Environment.NewLine,行);
                比較結果.Text+=Environment.NewLine+"再実行記録　"+await 記録を保存(新ID,元ID,今回);
            }catch(Exception 例外){
                比較結果.Text="再実行できませんでした。"+例外.Message;
            }finally{証明ケース.IsEnabled=実測.IsEnabled=再実行.IsEnabled=true;}
        }
        this.Content=new ScrollView{
            Content=new VerticalStackLayout{
                Padding=new Thickness(16),
                Spacing=8,
                Children={
                    計測ビュー,
                    new Label{Text="キャリブレーションの実装と測定記録",FontAttributes=FontAttributes.Bold},戦略,戦略詳細,
                    new Label{Text="最適化の証明と比較",FontAttributes=FontAttributes.Bold},証明ケース,説明,再現元,実測,再実行,比較結果,this.FLinq証明,
                    検索,this.候補, this.説明,
                    new Label{Text="採否と適用範囲",FontAttributes=FontAttributes.Bold},this.採否,
                    this.工程と再開地点,
                    new Label{Text="専門用語集",FontAttributes=FontAttributes.Bold},用語,this.用語説明,
                    new Label{Text="判断根拠と証跡",FontAttributes=FontAttributes.Bold},this.証跡,
                },
            },
        };
    }

    private static async Task<string> SQLを再実行Async(string パス){
        var ルート=new DirectoryInfo(AppContext.BaseDirectory);
        while(ルート is not null&&!File.Exists(Path.Combine(ルート.FullName,"Seamless.slnx"))){ルート=ルート.Parent;}
        if(ルート is null){throw new DirectoryNotFoundException("SQL再生にはSeamlessの作業ツリーでビルドした比較環境が必要です。");}
        var 先=Path.Combine(Path.GetDirectoryName(DynamicDatabasePathResolver.Resolve())!,"CalibrationRuns",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(先)!);
        var 起動=new System.Diagnostics.ProcessStartInfo("pwsh"){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=ルート.FullName,RedirectStandardError=true,
        };
        foreach(var 引数 in new[]{"-NoProfile","-File",Path.Combine(ルート.FullName,"tools","testing","Invoke-IntegerMembershipCalibration.ps1"),
            "-SqlTrials","-ReplayFile",Path.GetFullPath(パス),"-ArtifactDirectory",先}){起動.ArgumentList.Add(引数);}
        if(Environment.GetEnvironmentVariable("SEAMLESS_CALIBRATION_SQL_BINARY_DIRECTORY") is{Length:>0} 版){
            起動.ArgumentList.Add("-SqlBinaryDirectory");起動.ArgumentList.Add(版);
        }
        using var 実行=System.Diagnostics.Process.Start(起動)??throw new InvalidOperationException("SQL比較器を起動できません。");
        var 診断=実行.StandardError.ReadToEndAsync();
        await 実行.WaitForExitAsync();
        var 終了詳細=await 診断;
        if(実行.ExitCode!=0){throw new InvalidOperationException($"SQL比較器の終了値 {実行.ExitCode}。{終了詳細}");}
        return Path.Combine(先,"comparison-report.json");
    }

    private static async Task<string> 記録を保存(Guid 実行ID,Guid? 再現元,IReadOnlyList<MembershipCalibrationBenchmark.Result> 結果){
        var 保存先=Path.Combine(Path.GetDirectoryName(DynamicDatabasePathResolver.Resolve())!,"CalibrationRuns");
        var ファイル=Path.Combine(保存先,実行ID.ToString("N")+".json");
        var 設定=new JsonSerializerOptions{WriteIndented=true};
        設定.Converters.Add(new JsonStringEnumConverter());
        var 記録=new{schemaVersion=1,candidateId="11",executionId=実行ID,replayOf=再現元,
            moduleVersionId=typeof(MembershipCalibrationBenchmark).Module.ModuleVersionId,
            runtime=System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,trainingSeed=123,results=結果};
        Directory.CreateDirectory(保存先);
        await File.WriteAllTextAsync(ファイル+".tmp",JsonSerializer.Serialize(記録,設定));
        File.Move(ファイル+".tmp",ファイル);
        return ファイル;
    }

    private void 候補を更新(string? 検索){
        var 選択ID=(this.候補.SelectedItem as DatabaseOptimizationCandidate)?.Id;
        var 文言=検索?.Trim()??string.Empty;
        var 一覧=DatabaseOptimizationCatalog.All.Where(項目=>項目.DisplayName.Contains(文言,StringComparison.OrdinalIgnoreCase)).ToArray();
        this.候補.ItemsSource=一覧;
        this.候補.SelectedItem=一覧.FirstOrDefault(項目=>項目.Id==選択ID)??一覧.FirstOrDefault();
        this.選択を表示();
    }

    private void 選択を表示(){
        var 選択=this.候補.SelectedItem as DatabaseOptimizationCandidate;
        this.説明.Text=選択 is null?"該当する候補がありません。":選択.Description??"この候補の平易な説明は未登録です。";
        this.採否.Text=選択?.Decision;
        this.証跡.Text=選択?.Evidence;
        this.工程と再開地点.IsVisible=選択 is not null;
        if(選択 is null){
            this.工程と再開地点.Text=null;
        }else if(選択.Progress.Count==0){
            this.工程と再開地点.Text="到達工程と再開地点　未取得";
        }else{
            this.工程と再開地点.Text=string.Join("\n\n",選択.Progress.Select(工程を整形));
        }
    }

    private static string 工程を整形(KeyValuePair<string,DatabaseCalibrationProgress> 工程){
        (string ID,string 表示名)[] 表示順=[("definition","定義"),("comparator","比較器"),("measurement","計測"),
            ("profile","校正データ生成"),("product","製品接続"),("runtime","実経路確認"),("regression","回帰")];
        var 状態一覧=表示順.Select(項目=>項目.表示名+"　"+(工程.Value.Stages[項目.ID].Status switch{
            DatabaseCalibrationStageStatus.Verified=>"確認",
            DatabaseCalibrationStageStatus.Partial=>"一部",
            DatabaseCalibrationStageStatus.Incomplete=>"未完了",
            DatabaseCalibrationStageStatus.NotApplicable=>"適用外",
            _=>throw new InvalidDataException("到達工程の状態が不明です。"),
        }));
        return $"到達工程　{工程.Key}\n{string.Join("　",状態一覧)}\n\n最後に確認した事実\n{工程.Value.LastObservation}\n"+
            $"\n次の一手\n{工程.Value.NextAction}\n\n必要な入力または待ち条件\n{工程.Value.Prerequisite}";
    }
}
