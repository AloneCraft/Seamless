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
using FlowView=Seamless.Management.Components.生成コードフロー;
using PlanView=Seamless.Management.Components.実行計画ビュー;
using PlanDocument=Seamless.Management.ExecutionPlanDocument;

namespace Management.Tests;

public sealed class GeneratedControlFlowPresentation{
    [Fact]public void ControlLayoutRetainsLoopsSelfEdgesAndActualBlockNumbers(){
        var code=Code();var layout=生成コード配置.作成(code);
        Assert.False(layout.不正な識別子か);Assert.Equal(new[]{0,1,2},layout.ブロック.Select(block=>block.元.Id));
        Assert.Equal(code.Edges.Length,layout.接続.Length);Assert.Equal(2,layout.接続.Count(edge=>edge.戻りか));
        Assert.All(layout.接続,edge=>Assert.Contains("C ",edge.経路));
        Assert.True(layout.ブロック[0].Y<layout.ブロック[1].Y);
    }

    [Theory][InlineData(true)][InlineData(false)]
    public async Task GeneratedSnippetRequiresItsOwnFinalBodyHash(bool matching){
        var code=Code();if(!matching){code=code with{BodyHash=new('0',64)};}
        using var provider=Provider();await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<FlowView>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"コード",code}}));return WebUtility.HtmlDecode(root.ToHtmlString());
        });
        Assert.Contains("生成C#の制御フロー",html);Assert.Contains("data-戻り辺=\"true\"",html);Assert.Contains("B1",html);Assert.DoesNotContain("B@",html);
        if(matching){Assert.Contains("return seed;",html);Assert.Contains("本文UTF16範囲",html);}
        else{Assert.DoesNotContain("return seed;",html);Assert.Contains("生成本文のハッシュが一致しない",html);}
        Assert.DoesNotContain("最終生成C#本文\"",html);Assert.DoesNotContain("0 ms",html);
    }

    [Fact]public async Task SyntheticOperationsHaveNoFalseSourceZeroRange(){
        var code=Code();var synthetic=new GeneratedOperation("synthetic","FlowCapture",-1,0,"int",null,true);
        code=code with{Blocks=[new(0,"Entry",true,"None",[],null),new(1,"Block",true,"None",[synthetic],null),new(2,"Exit",true,"None",[],null)]};
        using var provider=Provider();await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<FlowView>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"コード",code}}));return WebUtility.HtmlDecode(root.ToHtmlString());
        });
        Assert.Contains("この操作の本文範囲は記録されていません。",html);Assert.DoesNotContain("本文UTF16範囲 0",html);Assert.DoesNotContain("return seed;",html);
    }

    [Theory][InlineData("Available")][InlineData("VersionMismatch")][InlineData("Permission")]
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
            var generated=result with{Selection=result.Selection with{Plans=[plan with{GeneratedCode=Code()}]}};
            if(response=="VersionMismatch"){generated=generated with{Version=2};}
            return Task.FromResult(generated);
        };
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<PlanView>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"DB名","DB"},{"定義ID","db"},{"対象",new QueryPlanRequest("db","Items",1)}}));
            Assert.Equal(new QueryPlanRequest("db","Items",1){IncludeGeneratedCode=true},Assert.Single(requests));
            var html=WebUtility.HtmlDecode(root.ToHtmlString());
            if(response=="Available"){Assert.Contains("Interceptor.Run()",html);}
            else{Assert.DoesNotContain("Interceptor.Run()",html);}
            if(response=="VersionMismatch"){Assert.Contains("取得した実行計画の対象または版が要求と一致しません",html);}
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
