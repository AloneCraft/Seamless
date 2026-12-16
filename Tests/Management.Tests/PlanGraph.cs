using System.Net;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;
using Xunit.Abstractions;
using Plan=Seamless.Management.ExecutionPlanDocument;

namespace Management.Tests;

public sealed class PlanGraph{
    private readonly ITestOutputHelper output;
    public PlanGraph(ITestOutputHelper output){this.output=output;}

    [Fact]public async Task GraphShowsOnlyVerifiedAndUnambiguousSourcePaths(){
        var node=Node("selected") with{SourcePath=@"F:\work\build-unique\Queries\Shared.cs"};
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestGraph? graph=null;
            var root=await renderer.RenderComponentAsync<TestGraph>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",Create(2,[node])},{"Capture",(Action<TestGraph>)(value=>graph=value)}
            }));
            await graph!.Search("selected");
            Assert.DoesNotContain("build-unique",root.ToHtmlString());
            var file=new SourceFile("Queries/Shared.cs","x");
            var source=new SourceSnapshot("plans",[file],[]);
            Task Change(SourceSnapshot value)=>graph.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"確認済みソース",value}}));
            await Change(source);
            await graph.Search("Queries/Shared.cs");
            Assert.Contains("<code>Queries/Shared.cs</code>",root.ToHtmlString());
            Assert.Contains("data-検索一致=\"match\"",root.ToHtmlString());
            Assert.DoesNotContain("build-unique",root.ToHtmlString());
            await Change(source with{Files=[file,new("Shared.cs","y")]});
            Assert.DoesNotContain("<code>Queries/Shared.cs</code>",root.ToHtmlString());
            Assert.DoesNotContain("data-検索一致=\"match\"",root.ToHtmlString());
            await Change(source with{Files=[file with{Text=""}]});
            Assert.DoesNotContain("<code>Queries/Shared.cs</code>",root.ToHtmlString());
        });
    }

    [Fact]public async Task SelectedUnionDetailsNameBothInputOperatorsAndTheirRoles(){
        var left=Node("left") with{Kind="LibraryOperator",Label="Left Select"};
        var right=Node("right") with{Kind="LibraryOperator",Label="Right Select"};
        var union=Node("union","left","right") with{Kind="LibraryOperator",Label="Union"};
        var plan=Create(2,[left,right,union]) with{Edges=[new("left","union","SelectedReference","first"),new("right","union","SelectedReference","second")]};
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestGraph? graph=null;
            var root=await renderer.RenderComponentAsync<TestGraph>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",plan},{"Capture",(Action<TestGraph>)(value=>graph=value)}
            }));
            await graph!.Search("Union");
            var html=WebUtility.HtmlDecode(root.ToHtmlString());
            var details=html[html.IndexOf("<aside",StringComparison.Ordinal)..html.IndexOf("</aside>",StringComparison.Ordinal)];
            Assert.Contains("first · Left Select",details);
            Assert.Contains("second · Right Select",details);
            Assert.Contains("<code>#left</code>",details);
            Assert.Contains("<code>#right</code>",details);
        });
    }

    [Fact]public async Task ChangedPlanDropsCodeEvenWhenAReusedGraphStillHasTheOldTooltipMap(){
        var plan=Create(2,[Node("node0")]) with{SourceHash=new('A',64),GeneratedBodyHash=new('B',64)};
        var masked=plan with{Nodes=plan.Nodes.Select(node=>node with{SourcePath=null,Length=0}).ToArray()};
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestGraph? graph=null;var root=await renderer.RenderComponentAsync<TestGraph>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",plan},{"対応コード一覧",new Dictionary<string,string>{{"node0","SECRET_SOURCE_TOOLTIP"}}},{"Capture",(Action<TestGraph>)(value=>graph=value)}
            }));
            Assert.Contains("SECRET_SOURCE_TOOLTIP",root.ToHtmlString());
            await graph!.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"計画",masked}}));
            Assert.DoesNotContain("SECRET_SOURCE_TOOLTIP",root.ToHtmlString());
        });
    }

    [Fact]public async Task ZoomSliderCanReturnFromWholeGraphAndTinyScaleToOneHundredPercent(){
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestGraph? graph=null;var root=await renderer.RenderComponentAsync<TestGraph>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"計画",Create(2,[Node("input")])},{"Capture",(Action<TestGraph>)(value=>graph=value)}}));
            Assert.True(graph!.Fit);
            graph!.SetZoom(100);Assert.Equal(100,graph.Scale);Assert.False(graph.Fit);
            graph.SetZoom(18);Assert.Equal(18,graph.Scale);
            graph.SetZoom(100);Assert.Equal(100,graph.Scale);Assert.False(graph.Fit);
            var html=WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("aria-orientation=\"vertical\"",html);
            Assert.Contains("aria-valuetext=\"100%\"",html);
            Assert.Contains("data-graph-zoom-fit",html);
        });
    }

    [Theory][InlineData("SharedDag")][InlineData("Chain")]
    public async Task MaximumNodeGraphsMeasureLayoutAndRealStaticRendering(string shape){
        var nodes=Enumerable.Range(0,Plan.MaximumNodes).Select(index=>Node("n"+index) with{Layer="Selected",QueryId=null,SourcePath=null,Start=0,Length=0}).ToArray();
        var edges=new List<ExecutionPlanEdge>();
        if(shape=="SharedDag"){
            const int width=64;
            for(var layer=1;layer<32;layer++){
                for(var column=0;column<width;column++){
                    for(var input=0;input<4;input++){edges.Add(new("n"+((layer-1)*width+(column+input)%width),"n"+(layer*width+column),"SelectedReference"));}
                }
            }
            for(var column=0;column<width;column++){
                for(var input=0;input<4;input++){edges.Add(new("n"+((column+input)%width),"n"+(31*width+column),"SelectedReference"));}
            }
            Assert.Equal(Plan.MaximumEdges,edges.Count);
        }else{
            for(var index=1;index<nodes.Length;index++){edges.Add(new("n"+(index-1),"n"+index,"SelectedReference"));}
            Assert.Equal(Plan.MaximumNodes-1,edges.Count);
        }
        var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("SyntheticScaleFixture:"+shape)));
        var plan=Create(2,nodes) with{MethodKey="SyntheticScaleFixture."+shape,GeneratorVersion="SyntheticScaleFixture",GeneratorBuild="NotExecuted",SourceHash=hash,GeneratedBodyHash=hash,Edges=edges.ToArray(),Diagnostics=["Synthetic scale fixture. This graph was not executed."]};
        Assert.Equal(Plan.MaximumNodes,plan.Nodes.Length);Assert.Equal(edges.Count,plan.Edges.Length);

        var layoutAllocation=GC.GetAllocatedBytesForCurrentThread();var layoutClock=Stopwatch.StartNew();
        var layout=計画グラフ配置.作成(plan,計画表示層.処理);
        layoutClock.Stop();layoutAllocation=GC.GetAllocatedBytesForCurrentThread()-layoutAllocation;
        Assert.False(layout.循環を含むか);Assert.False(layout.識別子重複か);Assert.Equal(0,layout.不明な入力数);
        Assert.Equal(Plan.MaximumNodes,layout.ノード.Length);Assert.Equal(edges.Count,layout.接続.Length);
        Assert.All(layout.接続,edge=>Assert.True(edge.入力.Y<edge.出力.Y));
        Assert.Equal(shape=="Chain"?1:64,layout.集約元.Length);

        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var rendered=await renderer.Dispatcher.InvokeAsync(async()=>{
            var allocation=GC.GetTotalAllocatedBytes(true);var clock=Stopwatch.StartNew();
            var root=await renderer.RenderComponentAsync<計画グラフ>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"計画",plan}}));
            var html=WebUtility.HtmlDecode(root.ToHtmlString());clock.Stop();
            return(Html:html,Milliseconds:clock.Elapsed.TotalMilliseconds,AllocatedBytes:GC.GetTotalAllocatedBytes(true)-allocation);
        });
        Assert.Equal(Plan.MaximumNodes,Count(rendered.Html,"data-ノード-id=\""));
        Assert.Contains("data-モデルノード数=\"2048\"",rendered.Html);
        Assert.Contains("data-モデル接続数=\""+edges.Count+"\"",rendered.Html);
        Assert.Contains("data-詳細ノード数=\"0\"",rendered.Html);
        Assert.Equal(1,Count(rendered.Html,"class=\"計画入力参照 計画合成接続\""));
        Assert.Equal(Plan.MaximumNodes,Count(rendered.Html,"class=\"計画簡略ノード\""));
        Assert.Equal(1,Count(rendered.Html,"class=\"計画グラフノード 計画表示結果\""));
        this.output.WriteLine(JsonSerializer.Serialize(new{Measurement="PlanGraphScale",Shape=shape,Nodes=nodes.Length,Edges=edges.Count,LayoutMilliseconds=layoutClock.Elapsed.TotalMilliseconds,LayoutThreadAllocatedBytes=layoutAllocation,RenderMilliseconds=rendered.Milliseconds,RenderProcessAllocatedBytes=rendered.AllocatedBytes,HtmlUtf8Bytes=Encoding.UTF8.GetByteCount(rendered.Html),LayoutWidth=layout.幅,LayoutHeight=layout.高さ,PerformanceThresholdApplied=false}));
    }

    [Fact]public async Task KeyboardNavigationDoesNotRecenterAfterAnotherSelection(){
        var selected=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view=new NodeView();
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestGraph? graph=null;
            await renderer.RenderComponentAsync<TestGraph>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",Create(2,[Node("first"),Node("second","first")])},
                {"Capture",(Action<TestGraph>)(value=>graph=value)},
                {"ノード選択時",EventCallback.Factory.Create<ExecutionPlanNode?>(view,async (ExecutionPlanNode? node)=>{
                    selected.SetResult();await resume.Task;
                })}
            }));
            typeof(計画グラフ).GetField("操作",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(graph,view);
            var navigation=graph!.キーボードノード移動Async(graph.Generation,1);
            await selected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await graph.対応ノードを表示Async("second");
            resume.SetResult();
            await navigation;
            Assert.Equal(new[]{"second"},view.Shown);
        });
    }
    private sealed class NodeView:IJSObjectReference{
        public List<string> Shown{get;}=[];
        public ValueTask<T> InvokeAsync<T>(string identifier,object?[]? args)=>this.InvokeAsync<T>(identifier,CancellationToken.None,args);
        public ValueTask<T> InvokeAsync<T>(string identifier,CancellationToken cancellationToken,object?[]? args){
            if(identifier=="ノードを表示"){this.Shown.Add((string)args![0]!);}
            return ValueTask.FromResult(default(T)!);
        }
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }

    [Fact]public async Task LargeGraphCullsDetailsButRetainsCrossingEdgesAndFullModelSearch(){
        var nodes=Enumerable.Range(0,512).Select(index=>Node("n"+index) with{Layer="Selected"}).ToArray();
        var plan=Create(2,nodes) with{Edges=Enumerable.Range(1,nodes.Length-1).Select(index=>new ExecutionPlanEdge("n"+(index-1),"n"+index,"SelectedReference")).Append(new("n0","n511","SelectedReference","Shared")).ToArray()};
        var selected=new List<string>();
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestGraph? graph=null;var root=await renderer.RenderComponentAsync<TestGraph>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",plan},{"Capture",(Action<TestGraph>)(value=>graph=value)},{"ノード選択時",EventCallback.Factory.Create<ExecutionPlanNode?>(selected,(ExecutionPlanNode? node)=>selected.Add(node!.Id))}
            }));
            Assert.Contains("data-簡略ノード数=\"512\"",root.ToHtmlString());graph!.SetZoom(100);
            var layout=計画グラフ配置.作成(plan,計画表示層.処理);var middle=layout.ノード[256];
            await graph.表示範囲変更Async(graph.Generation,1,middle.X,middle.Y,400,400,100);
            var html=root.ToHtmlString();Assert.InRange(graph.DetailedCount,1,256);Assert.DoesNotContain("data-ノード-id=\"n0\"",html);Assert.DoesNotContain("data-ノード-id=\"n511\"",html);
            // The long shared edge crosses the viewport even though both endpoints are outside.
            Assert.Contains("M "+layout.ノード[0].中心X+" "+layout.ノード[0].下端+" C "+layout.ノード[0].中心X+" ",html);
            var destination=layout.ノード[511];
            Assert.Contains($"M {destination.中心X-5} {destination.Y-8} L {destination.中心X} {destination.Y} L {destination.中心X+5} {destination.Y-8}",html);
            await graph.Search("n511");Assert.Equal("n511",Assert.Single(selected));Assert.Contains("data-ノード-id=\"n511\"",root.ToHtmlString());
            await graph.Search("n51");Assert.Equal("n51",selected[^1]);
            await graph.Search("n51");Assert.Equal("n510",selected[^1]);
            await graph.Search("missing");await graph.Search("  ");Assert.Equal(3,selected.Count);
            await graph.Search("n511");Assert.Equal("n511",selected[^1]);
            if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_PLAN_SEARCH")=="1"){MeasureSearch(graph);}
            var count=graph.DetailedCount;
            await graph.表示範囲変更Async(graph.Generation-1,2,0,0,100,100,100);
            await graph.表示範囲変更Async(graph.Generation,1,0,0,100,100,100);
            await graph.表示範囲変更Async(graph.Generation,2,double.NaN,0,100,100,100);
            Assert.Equal(count,graph.DetailedCount);
            await graph.キーボードノード移動Async(graph.Generation,-1);Assert.Equal("n510",selected[^1]);
            await graph.DisposeAsync();await graph.表示範囲変更Async(graph.Generation,99,0,0,100,100,100);Assert.Equal(count,graph.DetailedCount);
        });
    }

    [Fact]public async Task LowZoomAndPendingCameraNeverRenderAllDetailedCards(){
        var plan=Create(2,Enumerable.Range(0,512).Select(index=>Node("n"+index)).ToArray());
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestGraph? graph=null;await renderer.RenderComponentAsync<TestGraph>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"計画",plan},{"Capture",(Action<TestGraph>)(value=>graph=value)}}));
            await graph!.表示範囲変更Async(graph.Generation,1,0,0,100000,100000,10);Assert.Equal(0,graph.DetailedCount);
            graph.SetZoom(100);Assert.Equal(0,graph.DetailedCount);
            await graph.表示範囲変更Async(graph.Generation,2,0,0,100000,100000,100);Assert.Equal(256,graph.DetailedCount);
        });
    }

    [Fact]public void SharedInputHasOneNodeAndTerminatesAboveDisplayResult(){
        var plan=Create(1,[Node("input"),Node("left","input"),Node("right","input")]);
        var layout=計画グラフ配置.作成(plan,計画表示層.処理);
        Assert.Single(layout.ノード,node=>node.元.Id=="input");
        Assert.Equal(2,layout.接続.Length);
        var input=layout.ノード.Single(node=>node.元.Id=="input");
        Assert.All(layout.接続,edge=>{Assert.Same(input,edge.入力);Assert.True(edge.入力.Y<edge.出力.Y);Assert.Equal("Unknown",edge.種類);});
        Assert.Equal(new[]{"left","right"},layout.集約元.Select(node=>node.元.Id));
        Assert.All(layout.ノード,node=>Assert.True(node.下端<layout.結果Y));
    }

    [Fact]public void OriginalSelectedAndDecisionLayersStaySeparate(){
        var source=Node("source") with{Kind="SourceOperator"};
        var decision=Node("decision") with{Kind="LoweringDecision"};
        var layout=計画グラフ配置.作成(Create(1,[source,Node("input"),Node("output","input"),decision]),計画表示層.すべて);
        Assert.Equal(new[]{計画表示層.元のクエリ,計画表示層.処理,計画表示層.判断と条件},layout.領域.Select(group=>group.層));
        Assert.Equal("output",Assert.Single(layout.集約元).元.Id);
        var edge=Assert.Single(layout.接続);
        Assert.Equal("input",edge.入力.元.Id);Assert.Equal("output",edge.出力.元.Id);
    }

    [Fact]public void TypedExpressionEdgesDetermineLayoutWithoutLegacyInputs(){
        var nodes=new[]{"a","b","multiply","c","equal"}.Select(id=>Node(id) with{Kind="Expression",Layer="OriginalExpression"}).ToArray();
        var plan=Create(2,nodes) with{Edges=[
            new("a","multiply","ExpressionDependency","Left"),new("b","multiply","ExpressionDependency","Right"),
            new("multiply","equal","ExpressionDependency","Left"),new("c","equal","ExpressionDependency","Right")
        ]};
        var layout=計画グラフ配置.作成(plan,計画表示層.数式);
        Assert.Equal(5,layout.ノード.Length);Assert.Equal(4,layout.接続.Length);
        Assert.All(layout.接続,edge=>{Assert.Equal("ExpressionDependency",edge.種類);Assert.True(edge.入力.Y<edge.出力.Y);});
        Assert.Equal("equal",Assert.Single(layout.集約元).元.Id);
        Assert.Contains(layout.接続,edge=>edge.入力役割=="Left");
    }

    [Fact]public void SourceMappingDoesNotCreateExecutionStages(){
        var plan=Create(2,[
            Node("source0") with{Layer="Original"},Node("source1","source0") with{Layer="Original"},Node("selected") with{Layer="Selected"}
        ]) with{Edges=[new("source0","source1","SourceMapping",null),new("source1","selected","SourceMapping",null)]};
        var layout=計画グラフ配置.作成(plan,計画表示層.すべて);
        Assert.Equal(2,layout.接続.Length);
        Assert.All(layout.接続,edge=>Assert.Equal("SourceMapping",edge.種類));
        Assert.Equal(layout.ノード.Single(node=>node.元.Id=="source0").Y,layout.ノード.Single(node=>node.元.Id=="source1").Y);
        Assert.Equal("selected",Assert.Single(layout.集約元).元.Id);
    }

    [Fact]public void CyclesAndMissingInputsAreReported(){
        var layout=計画グラフ配置.作成(Create(1,[Node("a","b","missing"),Node("b","a")]),計画表示層.処理);
        Assert.True(layout.循環を含むか);Assert.Equal(1,layout.不明な入力数);
        Assert.Equal(2,layout.ノード.Length);Assert.Equal(2,layout.接続.Length);
        Assert.Empty(layout.集約元);
    }

    [Fact]public void DuplicateIdentifiersDoNotProduceAnAmbiguousGraph(){
        var layout=計画グラフ配置.作成(Create(1,[Node("same"),Node("same")]),計画表示層.すべて);
        Assert.True(layout.識別子重複か);Assert.Empty(layout.ノード);Assert.Empty(layout.接続);
    }

    [Fact]public async Task StaticRenderingUsesRecordedMetadataAndOneDisplayResult(){
        var plan=Create(2,[Node("source"),Node("recorded","source") with{Layer="Selected",OutputType="System.Int32",Nullability="NotNullable"}]) with{
            MetadataComplete=false,OmittedNodeCount=2,Diagnostics=["Recorded diagnostic"],Edges=[new("source","recorded","SelectedReference")]
        };
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<計画グラフ>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",plan},{"再生位置",5L},{"演算再生記録",new Dictionary<string,QueryExecutionOperatorFlow>{
                    ["recorded"]=new(new('A',64),"recorded",[2,4],[6],true){Incoming=[new("source",[4,6])]}
                }}
            }));
            var html=WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("href=\"./_content/Seamless.Management.Components/execution-plan.css\"",html);
            return html;
        });
        Assert.Contains("data-ノード-id=\"recorded\"",html);Assert.Contains("System.Int32",html);Assert.Contains("Recorded diagnostic",html);
        Assert.Equal(1,Count(html,"class=\"計画グラフノード 計画表示結果\""));
        Assert.DoesNotContain("0 ms",html);Assert.Contains("execution-plan.css",html);
        Assert.Contains("data-再生ノード-id=\"recorded\" data-入力=\"2\" data-出力=\"0\"",html);
        Assert.Contains("class=\"計画再生入力\"",html);
        Assert.DoesNotContain("class=\"計画再生出力\"",html);
        Assert.Contains("data-転送件数=\"1\"",html);
        Assert.Contains("再生中の青い線は、現在位置までに記録された受け取りを示します。",html);
    }

    private static ExecutionPlanNode Node(string id,params string[] inputs)=>new(id,"Fragment",id,inputs,"query","query.cs",0,1,[]);
    private static Plan Create(int version,ExecutionPlanNode[] nodes)=>new(version,"Query.Run()","test","source","body",nodes,JsonSerializer.SerializeToElement(new{}));
    private static void MeasureSearch(TestGraph graph){
        var change=typeof(計画グラフ).GetMethod("検索変更時",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Func<string,Task>>(graph);
        const int count=200;
        ThreadMeasurement.Run("Search",()=>{
            for(var i=0;i<count;i++){
                change("n").GetAwaiter().GetResult();
                change("n5").GetAwaiter().GetResult();
                change("missing").GetAwaiter().GetResult();
                change("").GetAwaiter().GetResult();
            }
        });
    }
    private static int Count(string text,string value)=>text.Split(value,StringSplitOptions.None).Length-1;
    public sealed class TestGraph:計画グラフ{
        [Parameter]public Action<TestGraph> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        public double Scale=>(double)typeof(計画グラフ).GetField("倍率",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(this)!;
        public bool Fit=>(bool)typeof(計画グラフ).GetField("全体表示か",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(this)!;
        public long Generation=>(long)typeof(計画グラフ).GetField("描画世代",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(this)!;
        public int DetailedCount=>((Array)typeof(計画グラフ).GetField("詳細ノード",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(this)!).Length;
        public async Task Search(string text){
            await(Task)typeof(計画グラフ).GetMethod("検索変更時",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(this,[text])!;
            await(Task)typeof(計画グラフ).GetMethod("次の一致時Async",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(this,null)!;this.StateHasChanged();
        }
        public void TinyZoom(){typeof(計画グラフ).GetField("倍率",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(this,0.18);}
        public void SetZoom(int value){
            typeof(計画グラフ).GetMethod("倍率変更時",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
                .Invoke(this,[new ChangeEventArgs{Value=value.ToString(System.Globalization.CultureInfo.InvariantCulture)}]);
            this.StateHasChanged();
        }
    }
}

internal sealed class StaticRenderScripts:IJSRuntime{
    public StaticRenderScripts(){}
    public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>throw new InvalidOperationException("Static rendering must not initialize browser scripts.");
    public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>this.InvokeAsync<TValue>(identifier,args);
}
