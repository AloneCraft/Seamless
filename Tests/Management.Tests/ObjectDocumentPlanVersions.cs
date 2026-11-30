using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class ObjectDocumentPlanVersions{
    [Fact]public async Task UnsavedSourceNeverLoadsAPlanFromThePreviousDraftRevision(){
        var operations=DispatchProxy.Create<IManagementOperations,UnexpectedOperations>();
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var definition=Seamless.Management.DatabaseDesigner.Empty("db","Database");
        var state=new 対象文書状態("db:db","db",new("View","View","","View","Row")){表示="実行計画",計画を開いたか=true};
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<対象文書ビュー>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(対象文書ビュー.状態)]=state,[nameof(対象文書ビュー.定義)]=definition,[nameof(対象文書ビュー.DB名)]="Database",
                [nameof(対象文書ビュー.公開版)]=1L,[nameof(対象文書ビュー.下書き版)]=2L,[nameof(対象文書ビュー.未保管か)]=true,
                [nameof(対象文書ビュー.公開済みか)]=true,[nameof(対象文書ビュー.表示中か)]=true
            }));
            return WebUtility.HtmlDecode(root.ToHtmlString());
        });
        Assert.Contains("この接続では、下書きを保管すると実行計画を表示できます。",html);
        Assert.Contains("C#・実行計画",html);
        Assert.Equal(0,((UnexpectedOperations)(object)operations).Calls);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedViewPlanLoadsWhileTheDraftIsPendingOrFailed(bool failed){
        var operations=DispatchProxy.Create<IManagementOperations,PublishedPlanOperations>();
        var calls=(PublishedPlanOperations)(object)operations;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var definition=Seamless.Management.DatabaseDesigner.Empty("db","Database");
        var target=new CatalogObject("View","View","","View","Row");
        var state=new 対象文書状態("db:db","db",target){表示="実行計画",計画を開いたか=true};
        var html=await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<対象文書ビュー>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(対象文書ビュー.状態)]=state,[nameof(対象文書ビュー.定義)]=definition,
                [nameof(対象文書ビュー.公開定義)]=definition,[nameof(対象文書ビュー.公開対象)]=target,
                [nameof(対象文書ビュー.DB名)]="Database",[nameof(対象文書ビュー.公開版)]=1L,[nameof(対象文書ビュー.下書き版)]=2L,
                [nameof(対象文書ビュー.編集中の計画に対応するか)]=true,[nameof(対象文書ビュー.下書きありか)]=true,
                [nameof(対象文書ビュー.表示中か)]=true,[nameof(対象文書ビュー.検証診断)]=failed?new[]{new DiagnosticInfo("CS1002","Expected semicolon","Views.cs")}:Array.Empty<DiagnosticInfo>()
            }));
            return WebUtility.HtmlDecode(root.ToHtmlString());
        });
        var request=Assert.Single(calls.Requests);
        Assert.Equal(new QueryPlanRequest("db","View",1),request);
        Assert.Contains("公開版 v1 の実行計画",html);
        if(failed){
            Assert.Contains("popover=\"auto\"",html);
            Assert.Contains("CS1002",html);
            Assert.Contains("Expected semicolon",html);
        }else{
            Assert.Contains("編集中のC#を検証しています。",html);
            Assert.DoesNotContain("popover=\"auto\"",html);
        }
    }
    public class PublishedPlanOperations:DispatchProxy{
        public List<QueryPlanRequest> Requests{get;}=[];
        protected override object? Invoke(MethodInfo? method,object?[]? arguments){
            if(method?.Name==nameof(IManagementOperations.QueryPlansAsync)&&arguments?[0] is QueryPlanRequest request){
                this.Requests.Add(request);
                return Task.FromResult(new QueryPlanResult(request.DefinitionId,1,"","",false,new(request.ObjectId,[],[])));
            }
            throw new InvalidOperationException("Unexpected management call: "+method?.Name);
        }
    }
    public class UnexpectedOperations:DispatchProxy{
        public int Calls;
        protected override object? Invoke(MethodInfo? method,object?[]? arguments){this.Calls++;throw new InvalidOperationException("Unexpected management call: "+method?.Name);}
    }
}
