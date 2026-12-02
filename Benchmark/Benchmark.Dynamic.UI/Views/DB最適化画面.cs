using Benchmark.Dynamic.Core;

namespace Benchmark.Dynamic.UI;

internal sealed class DB最適化画面:ContentView{
    private readonly Picker 候補=new(){Title="最適化候補を選択",AutomationId="DB最適化.候補"};
    private readonly Label 説明=new(){LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.説明"};
    private readonly Label 採否=new(){LineBreakMode=LineBreakMode.WordWrap};
    private readonly Label 証跡=new(){LineBreakMode=LineBreakMode.WordWrap};
    private readonly Label 用語説明=new(){LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.用語説明"};

    public DB最適化画面(){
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
                戦略詳細.Text=$"実装と通常入口\n{項目.Implementation}\n\n計測条件と結果\n{項目.Measurements}\n\n採否と対応する候補\n{項目.Decision}";
            }
        };
        戦略.SelectedIndex=0;
        var 実測=new Button{Text="整数の存在判定を校正して比較",AutomationId="DB最適化.存在判定を比較"};
        var 比較結果=new Label{LineBreakMode=LineBreakMode.WordWrap,AutomationId="DB最適化.存在判定の比較結果"};
        実測.Clicked+=async (_,_)=>{
            実測.IsEnabled=false;
            try{
                var 結果=await Task.Run(MembershipCalibrationBenchmark.Run);
                var 行=new List<string>();
                foreach(var 条件 in 結果){
                    行.Add($"左{条件.OuterRows}行・右{条件.InnerRows}行　自動選択 {条件.Selected}　全{条件.OutputRows}行一致");
                    foreach(var 方式 in 条件.Samples.Where(s=>s.Phase=="検証").GroupBy(s=>s.Mode)){
                        var 順列=方式.Select(s=>s.Milliseconds).Order().ToArray();
                        行.Add($"{方式.Key}　中央値 {(順列[2]+順列[3])/2:G4} ms　範囲 {順列[0]:G4}–{順列[^1]:G4} ms（6回）");
                    }
                }
                比較結果.Text=string.Join(Environment.NewLine,行);
            }catch(Exception 例外){
                比較結果.Text="比較を完了できませんでした。"+例外.Message;
            }finally{実測.IsEnabled=true;}
        };
        this.Content=new ScrollView{
            Content=new VerticalStackLayout{
                Padding=new Thickness(16),
                Spacing=8,
                Children={
                    new DB計測結果ビュー(),
                    new Label{Text="キャリブレーションの実装と測定記録",FontAttributes=FontAttributes.Bold},戦略,戦略詳細,
                    new Label{Text="整数キーのセミジョイン（独立ベンチマーク）",FontAttributes=FontAttributes.Bold},
                    new Label{Text="outer.Where(x => inner.Contains(x)).ToArray()",FontFamily="monospace"},
                    new Label{Text="右の配列に同じ値がある左の行を返します。Linear は順に探索、Hash は照合表を構築、Auto は校正で速かった方式です。方式の指定はこの比較だけに適用します。"},実測,比較結果,
                    検索,this.候補, this.説明,
                    new Label{Text="採否と適用範囲",FontAttributes=FontAttributes.Bold},this.採否,
                    new Label{Text="専門用語集",FontAttributes=FontAttributes.Bold},用語,this.用語説明,
                    new Label{Text="判断根拠と証跡",FontAttributes=FontAttributes.Bold},this.証跡,
                },
            },
        };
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
    }
}
