using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class ViewPlanSourcePresentation{
    [Fact]
    public void UnifiedDiagramKeepsTheGeneratedStructure(){
        const string body="{ return PrivateCustomerNumber; }";
        var rangeStart=body.IndexOf("return",StringComparison.Ordinal);
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));
        var source=new ExecutionPlanNode("source","SourceOperator","PrivateCustomerNumber",[],null,"Private.cs",1,6,new()){Layer="Original"};
        var operation=source with{Id="logical",Layer="Selected",Kind="LibraryOperator"};
        var code=new GeneratedExecutionCode("Available","Query",hash,body,[new(0,"Block",true,"None",[new("operation","Return",rangeStart,6,null,null,false)],null)],[],[],[]){
            PlanRanges=[new("logical",rangeStart,6)]
        };
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),hash,[source,operation],JsonSerializer.SerializeToElement(new{})){
            GeneratedCode=code,Edges=[new("source","logical","SourceMapping")]
        };
        var combined=new 統合実行計画([plan],"Query");
        var diagram=計画グラフ配置.三段階(plan,combined,null,計画コード表示.生成コード(combined,false,true).検証済み);
        Assert.Equal(new[]{"Original","Selected","GeneratedControl"},diagram.Nodes.Select(node=>node.Layer));
        Assert.Contains(diagram.Edges,edge=>edge.From==diagram.Nodes[1].Id&&edge.To==diagram.Nodes[2].Id&&edge.Kind=="SourceMapping");
        Assert.Equal(3,計画グラフ配置.作成(diagram,計画表示層.すべて,true).領域.Count(region=>!region.記録なしか));
    }

    [Fact]
    public void SelectedViewKeepsItsClosingBraceAndOmitsAdjacentViews(){
        const string text="""
            class Views{
                int Before=>0;
                int Target(){
                    return OriginalCall();
                }
                int After=>0;
            }
            """;
        var source=new SourceSnapshot("1",[new("Query.cs",text)],[]);
        var node=new ExecutionPlanNode("target","SourceOperator","OriginalCall",[],null,"Query.cs",text.IndexOf("OriginalCall",StringComparison.Ordinal),14,new()){Layer="Original"};
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Target","test",new('A',64),new('B',64),[node],JsonSerializer.SerializeToElement(new{}));
        var result=Assert.Single(計画コード表示.元コード(plan,source));
        Assert.Equal(3,result.開始行);
        Assert.StartsWith("int Target(){",result.本文);
        Assert.EndsWith("\n}",result.本文);
        Assert.DoesNotContain("Before",result.本文);
        Assert.DoesNotContain("After",result.本文);
        var range=Assert.Single(result.範囲);
        Assert.Equal("OriginalCall()",result.本文.Substring(range.開始,range.長さ));
    }

    [Theory,InlineData("menu"),InlineData("click")]
    public async Task DelayedRangeCannotSelectAnotherPlan(string action){
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new PendingRender<TestComparison>(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            renderer.Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
            TestComparison comparison=null!;
            ExecutionPlanNode? chosen=null;
            Task Show(string name){
                var node=new ExecutionPlanNode(name,"SourceOperator",name,[],null,"Query.cs",0,name.Length+2,new()){Layer="Original"};
                var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),new('B',64),[node],JsonSerializer.SerializeToElement(new{}));
                return renderer.Render(new(){
                    {"計画",plan},{"確認済みソース",new SourceSnapshot("1",[new("Query.cs",name+"();")],[])},
                    {"Capture",(Action<TestComparison>)(value=>comparison=value)},
                    {"ノード選択時",EventCallback.Factory.Create<ExecutionPlanNode?>(this,value=>chosen=value)}
                });
            }
            try{
                await Show("First");
                var old=renderer.ChangeHandler();
                var document=renderer.Attribute("data-plan-document");
                await Show("Second");
                if(action=="menu"){await renderer.Change(old,"0");}
                else{await comparison.コード位置選択Async("original",document,1);}
                Assert.Null(chosen);
                if(action=="menu"){await renderer.Change(renderer.ChangeHandler(),"0");}
                else{await comparison.コード位置選択Async("original",renderer.Attribute("data-plan-document"),1);}
                Assert.Equal("Second",chosen?.Id);
            }finally{renderer.Pending.TrySetCanceled();}
        });
    }

    [Fact]
    public async Task DelayedRangeCompletionKeepsLatestOccurrence(){
        const string body="First(); Second();";
        var node=new ExecutionPlanNode("selected","LibraryOperator","Calls",[],null,null,0,0,new()){Layer="Selected"};
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),new('B',64),[node],JsonSerializer.SerializeToElement(new{})){
            GeneratedCode=new GeneratedExecutionCode("Unknown","Query",hash,body,[],[],[],[]){
                PlanRanges=[new("selected",0,7),new("selected",9,8)]
            }
        };
        var ranges=Assert.Single(計画コード表示.生成コード(new([plan],"Query"),false).整形).範囲;
        Assert.Equal(2,ranges.Length);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestComparison? comparison=null;
            var pending=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls=0;
            var rendered=await renderer.RenderComponentAsync<TestComparison>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",plan},{"生成元計画",new[]{plan}},{"Capture",(Action<TestComparison>)(value=>comparison=value)},
                {"ノード選択時",EventCallback.Factory.Create<ExecutionPlanNode?>(this,_=>++calls==1?pending.Task:Task.CompletedTask)}
            }));
            var html=rendered.ToHtmlString();
            var right=html[html.IndexOf("data-plan-code-side=\"selected\"",StringComparison.Ordinal)..];
            var document=System.Text.RegularExpressions.Regex.Match(right,"data-plan-document=\"([0-9]+)\"").Groups[1].Value;
            var first=comparison!.コード位置選択Async("selected",document,ranges[0].開始);
            try{
                Assert.False(first.IsCompleted);
                await comparison.コード位置選択Async("selected",document,ranges[1].開始);
                Assert.Contains($"data-plan-span-start=\"{ranges[1].開始}\"",rendered.ToHtmlString());
            }finally{pending.TrySetResult();}
            await first;
            Assert.Contains($"data-plan-span-start=\"{ranges[1].開始}\"",rendered.ToHtmlString());
        });
    }

    [Fact]
    public async Task BeforeAndAfterCodeUseTheirOwnRecordedRangesAndLiveSourceLines(){
        const string recordedCall="ActualCall ()";
        const string body="{\r\nvar value = "+recordedCall+";\r\n\r\n      return value;\r\n      }";
        const string originalText="// first\r\n// second\r\n// third\r\n// fourth\r\nOriginalCall();";
        var original=new ExecutionPlanNode("original","SourceOperator","OriginalCall",[],null,"Query.cs",originalText.IndexOf("OriginalCall",StringComparison.Ordinal),14,new()){Layer="Original"};
        var another=original with{Id="argument",Label="Argument",Start=original.Start+8,Length=4};
        var selected=new ExecutionPlanNode("selected","LibraryOperator","ActualCall",[],null,null,0,0,new()){Layer="Selected"};
        var source=new SourceSnapshot("1",[new("Query.cs",originalText)],[]);
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));
        var generated=new GeneratedExecutionCode("Unknown","Query",hash,body,[],[],[],[]){
            PlanRanges=[new("selected",body.IndexOf(recordedCall,StringComparison.Ordinal),recordedCall.Length)]
        };
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),new('B',64),[original,another,selected],JsonSerializer.SerializeToElement(new{})){
            GeneratedCode=generated,Edges=[new("original","selected","SourceMapping"),new("argument","selected","SourceMapping")]
        };
        var combined=new 統合実行計画([plan],"Query");
        var before=Assert.Single(計画コード表示.元コード(plan,source));
        var after=Assert.Single(計画コード表示.生成コード(combined,false).整形);
        Assert.Equal(2,before.開始行);
        Assert.Equal("OriginalCall()",before.本文.Substring(before.範囲[0].開始,before.範囲[0].長さ));
        Assert.Equal("ActualCall()",after.本文.Substring(after.範囲[0].開始,after.範囲[0].長さ));
        Assert.Equal("{\n    var value=ActualCall();\n    return value;\n}",after.本文);
        Assert.Empty(計画コード表示.生成コード(combined,true).整形);
        Assert.Empty(計画コード表示.生成コード(new([plan with{GeneratedCode=generated with{BodyHash=new('F',64)}}],"Query"),false).整形);

        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestComparison? comparison=null;
            var rendered=await renderer.RenderComponentAsync<TestComparison>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",plan},{"確認済みソース",source},{"生成元計画",new[]{plan}},{"Capture",(Action<TestComparison>)(value=>comparison=value)}
            }));
            var html=WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(rendered.ToHtmlString(),@"</?span\b[^>]*>",""));
            foreach(var (call,node) in new[]{("OriginalCall();","original"),("ActualCall();","selected")}){
                var code=html.IndexOf(call,StringComparison.Ordinal);
                Assert.True(code>=0,$"{call} が表示されていません。");
                Assert.True(code<html.IndexOf($"data-ノード-id=\"{node}\"",StringComparison.Ordinal));
            }
            Assert.Contains("aria-label=\"最適化前C#をコピー\"",html);
            Assert.Contains("生成原文を見る",html);
            Assert.Contains("aria-label=\"最終コードをコピー\"",html);
            var right=html[html.IndexOf("data-plan-code-side=\"selected\"",StringComparison.Ordinal)..];
            var document=System.Text.RegularExpressions.Regex.Match(right,"data-plan-document=\"([0-9]+)\"").Groups[1].Value;
            Assert.NotEmpty(document);
            await comparison!.コード位置選択Async("selected",document,after.範囲[0].開始);
            html=WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains("対応範囲 2件",html);
            if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_STAGE_RENDER")=="1"){
                ThreadMeasurement.Run("RangeSelection",()=>{for(var i=0;i<100;i++){comparison.Refresh();}});
            }
            Assert.Contains("data-plan-span-node=\"original\"",html);
            Assert.Contains("data-plan-span-node=\"selected\"",html);
            Assert.Contains("ActualCall・2行目",html);
            var culture=CultureInfo.CurrentUICulture;
            try{
                CultureInfo.CurrentUICulture=CultureInfo.GetCultureInfo("en-US");
                comparison.Refresh();
                var english=WebUtility.HtmlDecode(rendered.ToHtmlString());
                Assert.Contains("ActualCall · line 2",english);
                Assert.DoesNotContain("行目",english);
            }finally{CultureInfo.CurrentUICulture=culture;}
            comparison.Refresh();
            Assert.Contains("ActualCall・2行目",WebUtility.HtmlDecode(rendered.ToHtmlString()));
        });
    }

    [Fact]
    public async Task StageCodeTracksTheSelectedPlanAndMeasurement(){
        var statements=string.Concat(Enumerable.Range(0,40).Select(i=>$"int item{i} = {i};\n"));
        var node=new ExecutionPlanNode("original","SourceOperator","Call",[],null,null,0,0,new(){
            [Designer.DisplayFinalBody]="FinalOnly();\n"+statements
        }){Layer="Original"};
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),new('B',64),[node],JsonSerializer.SerializeToElement(new{})){
            StageCodeJson=JsonSerializer.Serialize(new{
                Stages=new{AfterLogicalOptimization="LogicalOnly();\n"+statements,AfterPipelineOptimization="PipelineOnly();"},
                MeasuredStages=new{AfterLogicalOptimization="MeasuredOnly();"}
            })
        };
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestComparison? comparison=null;
            var rendered=await renderer.RenderComponentAsync<TestComparison>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",plan},{"三段階か",true},{"Capture",(Action<TestComparison>)(value=>comparison=value)}
            }));
            string Code(){
                var html=WebUtility.HtmlDecode(rendered.ToHtmlString());
                return html[html.IndexOf("data-plan-code-side=\"selected\"",StringComparison.Ordinal)..];
            }
            async Task Select(QueryOptimizationStage stage,bool measured,global::Seamless.Management.ExecutionPlanDocument current){
                await comparison!.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{
                    {"選択段階",stage},{"計測コードか",measured},{"計画",current}
                }));
            }
            void Measure(string name){
                if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_STAGE_RENDER")=="1"){
                    ThreadMeasurement.Run(name,()=>{for(var i=0;i<20;i++){comparison!.Refresh();}});
                }
            }
            Assert.Contains("FinalOnly",Code());
            Measure("Final");
            await Select(QueryOptimizationStage.AfterLogicalOptimization,false,plan);
            Assert.Contains("LogicalOnly",Code());
            Assert.DoesNotContain("FinalOnly",Code());
            Measure("Logical");
            await Select(QueryOptimizationStage.AfterLogicalOptimization,true,plan);
            Assert.Contains("MeasuredOnly",Code());
            Assert.DoesNotContain("LogicalOnly",Code());
            await Select(QueryOptimizationStage.AfterPipelineOptimization,true,plan);
            Assert.DoesNotContain("MeasuredOnly",Code());
            Assert.Contains("この段階のコードの記録がありません",Code());
            await Select(QueryOptimizationStage.AfterPipelineOptimization,false,plan);
            Assert.Contains("PipelineOnly",Code());
            await Select(QueryOptimizationStage.AfterPipelineOptimization,false,plan with{StageCodeJson=null});
            Assert.DoesNotContain("PipelineOnly",Code());
            await Select(QueryOptimizationStage.Final,false,plan);
            Assert.Contains("FinalOnly",Code());
        });
    }

    public sealed class TestComparison:最適化比較{
        internal void Refresh()=>this.StateHasChanged();
        [Parameter]public Action<TestComparison> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
    }

    [Fact]
    public void FinalDisplayFollowsOnlyBoundGeneratedDeclarations(){
        var root=Plan("Root","root","ReadView();",[new("view","View","View()")]);
        var view=Plan("View()","view","ReadNested();",[new("nested","Nested","Nested()")]) with{StandaloneView=true};
        var nested=Plan("Nested()","nested","return ReadTable();",[]) with{StandaloneView=true};
        var unrelated=Plan("Nested(int)","unrelated","return DifferentOverload();",[]) with{StandaloneView=true};
        var selection=new QueryPlanSelection("Root",[],[root]){UnexpandedSourcePlan=root};

        var result=Designer.ExpandFinalQueryDisplay(selection,[root],[view,nested,unrelated]);
        var text=result.UnexpandedSourcePlan!.Nodes[0].Properties[Designer.DisplayFinalBody];
        Assert.Contains("ReadView();",text);
        Assert.Contains("ReadNested();",text);
        Assert.Contains("return ReadTable();",text);
        Assert.DoesNotContain("DifferentOverload",text);
        Assert.Equal("ReadView();",root.GeneratedCode!.BodyText);
        Assert.False(root.Nodes[0].Properties.ContainsKey(Designer.DisplayFinalBody));

        static global::Seamless.Management.ExecutionPlanDocument Plan(string method,string id,string body,GeneratedSourceCall[] calls)=>
            new(2,method,"test","","",[new("root","SourceOperator",method,[],null,null,0,0,new())],JsonSerializer.SerializeToElement(new{})){
                GeneratedCode=new("Unknown",method,null,body,[],[],[],[]){Expansion=new(id,[body],calls,true)}
            };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelationalPlanShowsExpandedFinalCodeWhenAvailable(bool hasExpansion){
        const string rel="Products = Items";
        var source=new SourceSnapshot("1",[new("Products.rel",rel)],[]);
        var input=new ExecutionPlanNode("rel:0","SourceInput","Items",[],null,"Products.rel",11,5,new(){
            [global::Seamless.Management.DatabaseDesigner.RelationalCSharpProperty]="extension(global::Sample.Db.IReader q){\n    public int Products=>q.Items.Count;\n}\n"
        }){Layer="Original"};
        if(hasExpansion){
            input.Properties[global::Seamless.Management.DatabaseDesigner.DisplayFinalBody]="public int Products => q.ExpandedItems.Count;";
        }
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Products","test",source.Hash(),new('B',64),[input],JsonSerializer.SerializeToElement(new{}));
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<最適化比較>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"計画",plan},{"確認済みソース",source},{"三段階か",true},{"展開記録なしか",true}
            }));
            var html=WebUtility.HtmlDecode(component.ToHtmlString());
            Assert.Contains("元の rel",html,StringComparison.Ordinal);
            Assert.Contains("data-plan-code ",html,StringComparison.Ordinal);
            Assert.Contains("aria-readonly=\"true\"",html,StringComparison.Ordinal);
            Assert.DoesNotContain("contenteditable=",html,StringComparison.Ordinal);
            Assert.DoesNotContain("RELから生成したC#",html,StringComparison.Ordinal);
            Assert.DoesNotContain("生成原文を見る",html,StringComparison.Ordinal);
            Assert.DoesNotContain("入力を見る",html,StringComparison.Ordinal);
            var right=html[html.IndexOf("data-plan-code-side=\"selected\"",StringComparison.Ordinal)..];
            Assert.Equal(hasExpansion,right.Contains("ExpandedItems",StringComparison.Ordinal));
            Assert.Equal(!hasExpansion,right.Contains("この段階のコードの記録がありません。",StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task IdenticalConstantIsDrawnOnceForBothStages(){
        var before=new ExecutionPlanNode("before","Constant","42",[],null,"Query.cs",7,2,new()){Layer="Original"};
        var after=before with{Id="after",Layer="Selected",Properties=new(before.Properties)};
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),new('B',64),[before,after],JsonSerializer.SerializeToElement(new{}));
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var component=await renderer.RenderComponentAsync<最適化比較>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"計画",plan}}));
            var html=WebUtility.HtmlDecode(component.ToHtmlString());
            Assert.Contains("aria-label=\"最適化前後\"",html);
            Assert.DoesNotContain("data-コードコピー=",html);
            Assert.Contains("data-ノード-id=\"before\"",html);
            Assert.DoesNotContain("data-ノード-id=\"after\"",html);
            Assert.DoesNotContain("aria-label=\"表示用Result\"",html);
            Assert.Contains("<h5>最適化前</h5>",html);
            Assert.Contains("<h5>最適化後</h5>",html);
            Assert.Contains("Constant · #before",html);
            Assert.Contains("Constant · #after",html);
        });
    }

    [Fact]
    public async Task MultipleCallSitesShareOneBeforeAndAfterComparison(){
        var source=new SourceSnapshot("1",[new("Query.cs","First(); Second();")],[]);
        var original=new ExecutionPlanNode("source","SourceOperator","From source",[],null,"Query.cs",0,7,new()){Layer="Original"};
        var selected=new ExecutionPlanNode("stage","PipelineStage","Where",[],null,"Query.cs",0,7,new()){Layer="Selected"};
        var first=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),new('B',64),[original,selected],JsonSerializer.SerializeToElement(new{})){
            CallSite=new("Query.cs",0,7,"Query"),Edges=[new("source","stage","SourceMapping")]
        };
        var second=first with{CallSite=new("Query.cs",9,8,"Query"),GeneratedBodyHash=new('D',64),Nodes=[original,selected with{Label="Select",Start=9}]};
        var combined=new 統合実行計画([first,second],"Query");
        Assert.Equal(3,combined.計画.Nodes.Length);
        Assert.Equal(2,combined.計画.Edges.Length);
        Assert.Equal(combined.表示ID(first,"source"),combined.表示ID(second,"source"));
        Assert.NotEqual(combined.表示ID(first,"stage"),combined.表示ID(second,"stage"));
        Assert.All(combined.計画.Edges,edge=>Assert.Equal(combined.表示ID(first,"source"),edge.From));
        var probe=new ObjectExecutionProfileTarget("Query",second.SourceHash,second.GeneratedBodyHash,new("Query.cs",9,8,"Query"),"stage");
        Assert.Equal(combined.表示ID(second,"stage"),combined.実測ID(probe,"stage"));
        Assert.Null(combined.実測ID(probe with{CallSite=new("Query.cs",0,7,"Query")},"stage"));

        var operations=DispatchProxy.Create<IManagementOperations,Reads>();
        ((Reads)(object)operations).Result=new("db",1,new('C',64),source.Hash(),false,new("Query",["Query"],[first,second]));
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var rendered=await renderer.RenderComponentAsync<実行計画ビュー>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"DB名","DB"},{"定義ID","db"},{"対象",new QueryPlanRequest("db","Query",1)},{"ソース",source}
            }));
            var html=WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.DoesNotContain("対象クエリ / メソッド",html);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(html,"class=\"最適化比較\""));
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(html,"class=\"計画グラフ詳細\""));
            foreach(var node in combined.計画.Nodes){
                Assert.Single(System.Text.RegularExpressions.Regex.Matches(html,$"data-ノード-id=\"{node.Id}\""));
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SdkPathsShowOnlyUnambiguousAuthorizedSource(bool ambiguous){
        const string snippet="UniqueSdkViewSource";
        SourceFile[] files=[new("Views/Shared.cs",snippet),new("Other/Shared.cs","DifferentSource")];
        if(ambiguous){files=[..files,new("Shared.cs","AmbiguousSource")];}
        var source=new SourceSnapshot("1",files,[]);
        var node=new ExecutionPlanNode("sdk","SourceOperator","Where",[],null,"F:/SDK/Views/Shared.cs",0,snippet.Length,new()){Layer="Original"};
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),new('B',64),[node],JsonSerializer.SerializeToElement(new{}));
        var result=new QueryPlanResult("db",1,new('C',64),source.Hash(),false,new("Shared",["Query"],[plan]));
        var operations=DispatchProxy.Create<IManagementOperations,Reads>();
        ((Reads)(object)operations).Result=result;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            Editor? editor=null;
            var rendered=await renderer.RenderComponentAsync<Editor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<Editor>)(value=>editor=value)},{"DB名","DB"},{"定義ID","db"},{"対象",new QueryPlanRequest("db","Shared",1)},{"ソース",source}
            }));
            await editor!.Select(node);
            editor.Refresh();
            var html=WebUtility.HtmlDecode(rendered.ToHtmlString());
            if(ambiguous){Assert.DoesNotContain(snippet,html);Assert.Contains("対応するソース範囲を取得できません",html);}
            else{Assert.Contains(snippet,html);Assert.DoesNotContain("DifferentSource",html);}
        });
    }

    [Fact]
    public void BlockBodyFormatsIndentationAndOmitsSafeGlobalPrefix(){
        const string raw="{\nvar items=global::System.Linq.Enumerable.Empty<int>();\nreturn items;\n    }";
        var formatted=計画コード表示.作成("Method",raw,1,[],表示用加工:true);
        Assert.Equal("{\n    var items=System.Linq.Enumerable.Empty<int>();\n    return items;\n}",formatted.本文);
        var preserved=計画コード表示.作成("Method","{\nvar System=1;\nreturn global::System.Linq.Enumerable.Empty<int>();\n}",1,[],表示用加工:true);
        Assert.Contains("global::System.Linq.Enumerable.Empty<int>()",preserved.本文);
    }

    [Fact]
    public void ExtensionBodyRewritesInsideExtensionBlock(){
        const string shell="public static partial class S {\n    extension(global::Db.IReader q) {\n        public int V => q.Items.Count;\n    }\n}";
        var single=計画コード表示.Extension内部を書き換える(shell,"return q.Filtered.Count;");
        Assert.Contains("public static partial class S",single);
        Assert.Contains("extension(global::Db.IReader q)",single);
        Assert.Contains("public int V => q.Filtered.Count;",single);
        var block=計画コード表示.Extension内部を書き換える(shell,"{\nvar c = q.Filtered.Count;\nreturn c;\n}");
        Assert.Contains("get",block);
        Assert.Contains("var c = q.Filtered.Count;",block);
    }

    [Fact]
    public async Task RightCodeHeaderHasStageSelectorAndNoTopStageRow(){
        var source=new SourceSnapshot("1",[new("Query.cs","int Query()=>1;")],[]);
        var node=new ExecutionPlanNode("n","SourceOperator","Where",[],null,"Query.cs",0,15,new()){Layer="Original"};
        var plan=new global::Seamless.Management.ExecutionPlanDocument(2,"Query","test",new('A',64),new('B',64),[node],JsonSerializer.SerializeToElement(new{}));
        var result=new QueryPlanResult("db",1,new('C',64),source.Hash(),false,new("Query",["Query"],[plan]));
        var operations=DispatchProxy.Create<IManagementOperations,Reads>();
        ((Reads)(object)operations).Result=result;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,Scripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var rendered=await renderer.RenderComponentAsync<実行計画ビュー>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"DB名","DB"},{"定義ID","db"},{"対象",new QueryPlanRequest("db","Query",1)},{"ソース",source}
            }));
            var html=WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.DoesNotContain("class=\"計画段階選択\"",html);
            var right=html[html.IndexOf("data-plan-code-side=\"selected\"",StringComparison.Ordinal)..];
            Assert.Contains("aria-label=\"表示する段階\"",right);
            Assert.Contains("計測あり",right);
        });
    }

    [Fact]
    public void LinqStageRewritesToExtensionMethodChainWithIndentedArgumentsAndNoRedundantCast(){
        const string shell="public static partial class スキーマ {\n    extension(global::Db.IReader q) {\n        public global::Seamless.Collections.ISet<global::Db.OutRow> 在庫切れ商品 => q.商品;\n    }\n}";
        const string stage="return global::System.Linq.Enumerable.Distinct<global::Db.OutRow>(global::System.Linq.Enumerable.Select<global::Db.Item,global::Db.OutRow>(global::System.Linq.Enumerable.Where<global::Db.Item>((global::System.Collections.Generic.IEnumerable<global::Db.Item>)reader.商品, 行 => (行.在庫数 == 0)), 行 => new global::Db.OutRow(行.商品ID, 行.名前, 行.在庫数)));";
        var combined=計画コード表示.Extension内部を書き換える(shell,stage);
        var formatted=計画コード表示.作成("Stage",combined,1,[],表示用加工:true);
        Assert.Contains("extension(Db.IReader q)",formatted.本文);
        Assert.Contains("=>",formatted.本文);
        Assert.DoesNotContain("return ",formatted.本文);
        Assert.DoesNotContain("IEnumerable<",formatted.本文);
        Assert.DoesNotContain("System.Linq.Enumerable.",formatted.本文);
        Assert.DoesNotContain("reader.",formatted.本文);
        Assert.Contains("q.商品",formatted.本文);
        Assert.Contains(".Where(",formatted.本文);
        Assert.Contains(".Select(",formatted.本文);
        Assert.Contains(".Distinct()",formatted.本文);
        Assert.Contains("\n                .Where(",formatted.本文);
        Assert.Contains("\n                .Select(",formatted.本文);
        Assert.Contains("\n                .Distinct()",formatted.本文);
        Assert.Contains("new Db.OutRow(",formatted.本文);
        Assert.Contains("行.商品ID,",formatted.本文);
    }
    public sealed class Editor:実行計画ビュー{
        [Parameter]public Action<Editor> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        public Task Select(ExecutionPlanNode node)=>(Task)typeof(実行計画ビュー).GetMethod("ノード選択時Async",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(this,[node])!;
        public void Refresh()=>this.StateHasChanged();
    }
    public class Reads:DispatchProxy{
        public QueryPlanResult Result=null!;
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name==nameof(IManagementOperations.QueryTraceAsync)){return Task.FromException<QueryTracePage>(new ManagementException("Unsupported","trace unavailable"));}
            Assert.Equal(nameof(IManagementOperations.QueryPlansAsync),method!.Name);
            return Task.FromResult(this.Result);
        }
    }
    public sealed class Scripts:IJSRuntime{
        public ValueTask<T> InvokeAsync<T>(string identifier,object?[]? args)=>throw new InvalidOperationException("Static rendering must not call scripts.");
        public ValueTask<T> InvokeAsync<T>(string identifier,CancellationToken cancellationToken,object?[]? args)=>this.InvokeAsync<T>(identifier,args);
    }
}
