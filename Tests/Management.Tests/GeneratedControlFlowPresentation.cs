using System.Net;
using System.Reflection;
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
using PlanView=Seamless.Management.Components.実行計画ビュー;
using PlanDocument=Seamless.Management.ExecutionPlanDocument;

namespace Management.Tests;

public sealed class GeneratedControlFlowPresentation{
    private static 統合実行計画 Combined(GeneratedExecutionCode code){
        var plan=new PlanDocument(2,"Query.Run()","test",new('A',64),new('B',64),[],JsonSerializer.SerializeToElement(new{})){GeneratedCode=code};
        return new([plan],plan.MethodKey);
    }

    [Fact]public void GeneratedViewsShareOnlyVerifiedBlockLocations(){
        var combined=Combined(Code());
        var count=Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_GENERATED")=="1"?500:1;
        void Run(){
            var total=0;
            for(var i=0;i<count;i++){
                var views=計画コード表示.生成コード(combined,false,true);
                var graph=計画グラフ配置.三段階(combined.計画,combined,null,views.検証済み);
                var formatted=views.整形;var original=views.原文;
                if(formatted[0].範囲[0].ID==original[0].範囲[0].ID&&original[0].範囲[0].ID==graph.Nodes[1].Id){total++;}
            }
            Assert.Equal(count,total);
        }
        if(count==1){Run();}
        else{ThreadMeasurement.Run("Generated",Run);}
    }

    [Fact]public void ControlLayoutRetainsLoopsSelfEdgesAndActualBlockNumbers(){
        var code=Code();var combined=Combined(code);
        var views=計画コード表示.生成コード(combined,false,true);
        var graph=計画グラフ配置.三段階(combined.計画,combined,null,views.検証済み);
        var layout=計画グラフ配置.作成(graph,計画表示層.すべて,true);
        Assert.False(layout.識別子重複か);
        Assert.Equal(new[]{"generated:0:0","generated:0:1","generated:0:2"},layout.ノード.Select(block=>block.元.Id));
        Assert.Equal(code.Edges.Length,layout.接続.Length);
        var self=Assert.Single(layout.接続,edge=>edge.入力==edge.出力);
        var right=self.入力.X+計画配置ノード.幅;
        var path=計画グラフ.入力線(self).Split(' ');
        Assert.Equal(right,int.Parse(path[1]));
        Assert.True(int.Parse(path[4])>right);
        Assert.NotEqual(path[2],path[^1]);
        Assert.False(layout.循環を含むか,"A valid generated loop must not trigger the unresolved layout warning.");
        Assert.Equal(2,layout.接続.Count(edge=>edge.出力.Y<=edge.入力.Y));
        Assert.True(layout.ノード[0].Y<layout.ノード[1].Y&&layout.ノード[1].Y<layout.ノード[2].Y);
    }

    [Theory][InlineData(true)][InlineData(false)]
    public void GeneratedSnippetRequiresItsOwnFinalBodyHash(bool matching){
        var code=Code();if(!matching){code=code with{BodyHash=new('0',64)};}
        var combined=Combined(code);
        var views=計画コード表示.生成コード(combined,false,true);
        var graph=計画グラフ配置.三段階(combined.計画,combined,null,views.検証済み);
        var documents=views.整形;
        Assert.Equal(!matching,views.不正あり);
        if(!matching){Assert.Empty(documents);Assert.Empty(views.原文);Assert.Empty(graph.Nodes);return;}
        var document=Assert.Single(documents);var span=Assert.Single(document.範囲);
        Assert.Equal("return seed;",document.本文.Substring(span.開始,span.長さ));
        Assert.Contains(graph.Nodes,node=>node.Id==span.ID&&node.Label.StartsWith("B1 ",StringComparison.Ordinal));
    }

    [Fact]public void SyntheticOperationsHaveNoFalseSourceZeroRange(){
        var code=Code();var synthetic=new GeneratedOperation("synthetic","FlowCapture",-1,0,"int",null,true);
        code=code with{Blocks=[new(0,"Entry",true,"None",[],null),new(1,"Block",true,"None",[synthetic],null),new(2,"Exit",true,"None",[],null)]};
        var combined=Combined(code);
        var views=計画コード表示.生成コード(combined,false,true);
        var graph=計画グラフ配置.三段階(combined.計画,combined,null,views.検証済み);
        Assert.Equal(3,graph.Nodes.Length);
        Assert.All(graph.Nodes,node=>Assert.Equal(0,node.Length));
        Assert.Empty(Assert.Single(views.整形).範囲);
    }

    [Theory][InlineData("Available")][InlineData("InvalidHash")][InlineData("VersionMismatch")][InlineData("Permission")]
    public async Task GeneratedCodeForComparisonAndStructureMustMatchThePlanVersion(string response){
        var plan=new PlanDocument(2,"Query.Run()","test",new('A',64),new('B',64),[
            new("operator","SourceOperator","Where",[],null,null,0,0,[]){Layer="Original"},new("selected","Fragment","Loop",[],null,null,0,0,[]){Layer="Selected"},
            new("expression","Expression","Multiply",[],null,null,0,0,[]){Layer="OriginalExpression"}
        ],JsonSerializer.SerializeToElement(new{}));
        var result=new QueryPlanResult("db",1,new('C',64),new('D',64),false,new("Items",[plan.MethodKey],[plan]));
        var requests=new List<QueryPlanRequest>();
        var operations=DispatchProxy.Create<IManagementOperations,ManagerReadState.ReadOperations>();
        ((ManagerReadState.ReadOperations)(object)operations).InvokeRead=(name,args)=>{
            if(name==nameof(IManagementOperations.QueryTraceAsync)){return Task.FromException<QueryTracePage>(new ManagementException("Unsupported","trace unavailable"));}
            Assert.Equal(nameof(IManagementOperations.QueryPlansAsync),name);var request=(QueryPlanRequest)args[0]!;requests.Add(request);
            if(!request.IncludeGeneratedCode){return Task.FromResult(result);}
            if(response=="Permission"){return Task.FromException<QueryPlanResult>(new ManagementException("Permission","generated denied"));}
            var generated=result with{Selection=result.Selection with{Plans=[plan with{GeneratedCode=response=="InvalidHash"?Code() with{BodyHash=new('0',64)}:Code()}]}};
            if(response=="VersionMismatch"){generated=generated with{Version=2};}
            return Task.FromResult(generated);
        };
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<PlanView>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"DB名","DB"},{"定義ID","db"},{"対象",new QueryPlanRequest("db","Items",1)}}));
            Assert.Equal(new QueryPlanRequest("db","Items",1){IncludeGeneratedCode=true},Assert.Single(requests));
            var html=WebUtility.HtmlDecode(root.ToHtmlString());
            var text=System.Text.RegularExpressions.Regex.Replace(html,"</?span[^>]*>","");
            if(response=="Available"){Assert.Matches(@"\{\s*int seed\s*=\s*0;\s*return seed;\s*\}",text);}
            else{Assert.DoesNotContain("return seed;",text);Assert.DoesNotContain("Interceptor.Run()",html);}
            if(response=="VersionMismatch"){Assert.Contains("取得した実行計画の対象または版が要求と一致しません",html);}
            if(response=="InvalidHash"){Assert.Contains("検証に失敗した生成コード",html);}
            if(response=="Permission"){Assert.Contains("generated denied",html);}
            Assert.DoesNotContain("seamless-plan.",html);
            Assert.DoesNotContain("保存済み計画を開く",html);
        });
    }

    private static ServiceProvider Provider(IManagementOperations? operations=null){
        var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,StaticRenderScripts>();if(operations is not null){services.AddSingleton(operations);}return services.BuildServiceProvider();
    }
    private static GeneratedExecutionCode Code(){
        const string body="{ int seed=0; return seed; }";var operation=new GeneratedOperation("return","Return",body.IndexOf("return",StringComparison.Ordinal),"return seed;".Length,"int","seed",false);
        return new("Available","Interceptor.Run()",Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))),body,[new(0,"Entry",true,"None",[],null),new(1,"Block",true,"WhenTrue",[operation],null),new(2,"Exit",true,"None",[],null)],
            [new(0,1,"FallThrough","Regular",[],[],[]),new(1,1,"Conditional","Regular",[],[],[]),new(1,0,"Conditional","Regular",[],[],[]),new(1,2,"FallThrough","Return",[],[],[])],[],[]);
    }
}
