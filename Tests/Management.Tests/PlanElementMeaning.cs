using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class PlanElementMeaning{
    [Fact]public async Task KnownOriginalOperatorsExplainTheirGeneralMeaningWithoutInterpretingTheCondition(){
        var where=new ExecutionPlanNode("source123_45","SourceOperator","Where",[],null,"query.cs",123,45,new(){{"Expression","source.Where(value => CustomCondition(value))"}});
        var html=await Render(where,"ja");
        Assert.Contains("この要素の意味",html);Assert.Contains("条件を満たす要素を選びます。",html);
        Assert.Contains("UTF16の開始位置と長さ",html);Assert.Contains("記録されたExpressionと対応コード",html);
        Assert.DoesNotContain("CustomCondition",html);
        var array=where with{Label="ToArray"};
        Assert.Contains("結果を配列として実体化します。",await Render(array,"ja"));
        Assert.Contains("Materializes the result as an array.",await Render(array,"en"));
    }
    [Fact]public async Task SelectedAndUnknownKindsUseRecordedMetadataWithoutGuessingFromTheirLabel(){
        var selected=new ExecutionPlanNode("fragment0","Fragment","Where",[],null,null,0,0,[]);
        var html=await Render(selected,"ja");
        Assert.Contains("FLinqが採用した処理の構成要素",html);Assert.DoesNotContain("条件を満たす要素を選びます。",html);
        var expression=selected with{Kind="Expression"};
        Assert.Contains("独立した実行タスクを意味しません",await Render(expression,"ja"));
        var unknown=selected with{Kind="FutureKind"};
        Assert.Contains("この種類の一般説明は未登録",await Render(unknown,"ja"));
        Assert.Contains("未収集の時間・CPU・I/Oをゼロとは扱いません",html);
    }
    [Fact]public async Task JoinCalibrationSeparatesPlanProofFromMissingComparisonEvidence(){
        var join=new ExecutionPlanNode("fragment1","Fragment","Join",[],null,null,0,0,new(){
            {"Calibration.JoinLookup.Requirement","None"},{"Calibration.JoinLookup.SelectionStage","Generation"},
            {"Calibration.JoinLookup.Route","Singleton"}
        });
        var html=await Render(join,"ja");
        Assert.Contains("キャリブレーションの判断",html);
        Assert.Contains("単一要素照合",html);
        Assert.Contains("右入力が 1 件と生成時に確定したため、校正不要です。",html);
        Assert.Contains("同条件の対照測定は未取得です。",html);
        Assert.Contains("Single-element lookup",await Render(join,"en"));
        var older=await Render(join with{Properties=new(){{"SelectedPlan.lookup","Singleton"}}},"ja");
        Assert.Contains("未取得",older);
        Assert.DoesNotContain("単一要素照合",older);
        Assert.DoesNotContain("校正不要です。",older);
    }
    [Theory]
    [InlineData("Join",null,"join")]
    [InlineData("Join","Hash","hash-join")]
    [InlineData("Join","PointOrHash","point-or-hash-join")]
    [InlineData("NestedLoopJoin",null,"nested-loop-join")]
    [InlineData("ToDictionary",null,"lookup")]
    [InlineData("ArrayRoot",null,"array-input")]
    [InlineData("PipelineEnumerable",null,"pipeline-enumerable")]
    [InlineData("PipelineTerminal",null,"pipeline-terminal")]
    public async Task PlanOperatorIconsUseDistinctLargeVectorShapes(string name,string? method,string icon){
        using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"演算名",name},{"結合方式",method}
            });
            var output=await renderer.RenderComponentAsync<計画演算アイコン>(parameters);
            return output.ToHtmlString();
        });
        Assert.Contains($"data-operator=\"{icon}\"",html);
        Assert.Contains("width=\"64\" height=\"64\" viewBox=\"0 0 32 32\"",html);
        Assert.Contains("aria-hidden=\"true\"",html);
        Assert.Contains("<path",html);
        Assert.DoesNotContain("<img",html);
    }
    [Theory]
    [InlineData("Hash")]
    [InlineData("PointOrHash")]
    [InlineData("NestedLoop")]
    [InlineData("Unknown")]
    public async Task JoinConnectionsDistinguishRowInputsFromALookupReference(string method){
        using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var output=await renderer.RenderComponentAsync<結合ポート図>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"方式",method},{"左入力","Orders"},{"右入力","Customers"}
            }));
            return output.ToHtmlString();
        });
        if(method=="Unknown"){
            Assert.Empty(html);return;
        }
        Assert.Contains("Orders",html);
        Assert.Contains("Customers",html);
        Assert.True(html.IndexOf("Orders",StringComparison.Ordinal)<html.IndexOf("Customers",StringComparison.Ordinal));
        Assert.Contains("data-port=\"output\" data-value-kind=\"rows\"",html);
        if(method=="NestedLoop"){
            Assert.Contains("data-port=\"outer\" data-value-kind=\"rows\"",html);
            Assert.Contains("data-port=\"inner\" data-value-kind=\"rows\"",html);
            Assert.DoesNotContain("data-value-kind=\"lookup\"",html);
        }else{
            Assert.Contains("data-port=\"probe\" data-value-kind=\"rows\"",html);
            Assert.Contains("data-port=\"build\" data-value-kind=\"rows\"",html);
            Assert.Contains("data-port=\"lookup\" data-value-kind=\"lookup\"",html);
            Assert.Contains("width=\"36\" height=\"36\" viewBox=\"0 0 32 32\"",html);
        }
    }
    private static async Task<string> Render(ExecutionPlanNode node,string culture){
        var previous=CultureInfo.CurrentUICulture;
        try{
            CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo(culture);
            using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
            await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async()=>{
                var output=await renderer.RenderComponentAsync<計画要素説明>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"ノード",node}}));
                return WebUtility.HtmlDecode(output.ToHtmlString());
            });
        }finally{CultureInfo.CurrentUICulture=previous;}
    }
}
