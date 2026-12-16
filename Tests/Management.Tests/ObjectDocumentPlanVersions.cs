using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.RenderTree;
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
    [InlineData("View",false)]
    [InlineData("View",true)]
    [InlineData("ScalarFunction",false)]
    public async Task PublishedPlanLoadsWhileTheDraftIsPendingOrFailed(string kind,bool failed){
        var operations=DispatchProxy.Create<IManagementOperations,PublishedPlanOperations>();
        var calls=(PublishedPlanOperations)(object)operations;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var definition=Seamless.Management.DatabaseDesigner.Empty("db","Database");
        var target=new CatalogObject("View","View","",kind,"Row");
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
        Assert.Equal(new QueryPlanRequest("db","View",1){IncludeGeneratedCode=true},request);
        Assert.Contains("公開版 v1 の実行計画",html);
        if(failed){
            Assert.Contains("popover=\"auto\"",html);
            Assert.Contains("CS1002",html);
            Assert.Contains("Expected semicolon",html);
        }else{
            if(kind=="View"){
                Assert.Contains("編集中のC#を検証しています。",html);
            }else{
                Assert.DoesNotContain("編集中のC#を検証しています。",html);
                Assert.DoesNotContain("定義を編集",html);
            }
            Assert.DoesNotContain("popover=\"auto\"",html);
        }
    }
#pragma warning disable BL0006 // 描画されたボタンから実際のイベントを送る。
    [Theory]
    [InlineData("Original","Original")]
    [InlineData("Renamed","Original")]
    [InlineData("New",null)]
    public async Task ValidatedDraftPlanLoadsWithoutManualFetchButtons(string draftId,string? publishedId){
        var operations=DispatchProxy.Create<IManagementOperations,PublishedPlanOperations>();
        var calls=((PublishedPlanOperations)(object)operations).Requests;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new PlanRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var definition=Seamless.Management.DatabaseDesigner.Empty("db","Database");
        var target=new CatalogObject(draftId,draftId,"","View","Row");
        CatalogObject? published=null;
        if(publishedId is not null){published=target with{Id=publishedId,Name=publishedId};}
        var key=new DraftKey("db",7){Snapshot=new(definition,7,4),BundleHash="draft-artifact"};
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var view=await renderer.RenderPlanAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(対象文書ビュー.状態)]=new 対象文書状態("db:db","db",target){表示="実行計画",計画を開いたか=true},
                [nameof(対象文書ビュー.定義)]=definition,[nameof(対象文書ビュー.公開定義)]=definition,[nameof(対象文書ビュー.公開対象)]=published,
                [nameof(対象文書ビュー.DB名)]="Database",[nameof(対象文書ビュー.公開版)]=4L,[nameof(対象文書ビュー.計画の検証版)]=8L,
                [nameof(対象文書ビュー.編集中の計画に対応するか)]=true,[nameof(対象文書ビュー.計画の検証キー)]=key,
                [nameof(対象文書ビュー.下書きありか)]=true,[nameof(対象文書ビュー.表示中か)]=true
            }));
            var draft=new QueryPlanRequest("db",draftId,4,8,key.BundleHash){ValidatedSnapshot=key,IncludeGeneratedCode=true};
            Assert.Equal(draft,Assert.Single(calls));
            Assert.Null(renderer.FindButton(view,"公開済み計画を取得"));
            Assert.Null(renderer.FindButton(view,"下書きの計画を取得"));
        });
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task LeavingHistoryInvalidatesPendingPlanNavigation(bool switchDocument){
        var operations=DispatchProxy.Create<IManagementOperations,ManagerReadState.ReadOperations>();
        var pending=new TaskCompletionSource<QueryExecutionHistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observation=new QueryExecutionObservation(Guid.NewGuid(),"db","Value",1,new('A',64),true,DateTimeOffset.UnixEpoch,DateTimeOffset.UnixEpoch.AddMilliseconds(10),
            TimeSpan.FromMilliseconds(10),TimeSpan.FromMilliseconds(2),TimeSpan.FromMilliseconds(4),1,1,false,"Succeeded","Execution",null);
        var page=new QueryExecutionHistoryPage([new(Guid.NewGuid(),1,observation)],null,false,new(Guid.NewGuid(),1,1,0,0,0,0,null,false),0,0,false,false);
        CancellationToken detail=default;var lists=0;
        ((ManagerReadState.ReadOperations)(object)operations).InvokeRead=(name,args)=>{
            if(name==nameof(IManagementOperations.AuditEventsAsync)){return Task.FromResult(new AuditPage([],0,0,false,0));}
            if(name!=nameof(IManagementOperations.QueryExecutionHistoryAsync)){throw new InvalidOperationException(name);}
            if(Assert.IsType<QueryExecutionHistoryQuery>(args[0]).ExecutionId is null){lists++;return Task.FromResult(page);}
            detail=(CancellationToken)args[1]!;
            return pending.Task;
        };
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new PlanRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var state=new 対象文書状態("db:db","db",new("Value","Value","","View","Row")){表示="実行履歴"};
            var view=new 対象文書ビュー();
            var history=await renderer.RenderChildAsync<実績履歴>(view,ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"状態",state},{"定義",Seamless.Management.DatabaseDesigner.Empty("db","Database")},{"DB名","Database"},{"表示中か",true},{"下書きありか",true}}));
            var click=renderer.DispatchEventAsync(renderer.FindButton(history,"1970-01-01 00:00:00.000 UTC")!.Value,null,new MouseEventArgs());
            Assert.False(click.IsCompleted);
            if(!switchDocument){state.表示="データ";}
            await view.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"表示中か",!switchDocument}}));
            await view.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"表示中か",true}}));
            pending.SetResult(page);await click;
            Assert.Equal(switchDocument?"実行履歴":"データ",state.表示);
            Assert.Null(state.履歴計画);Assert.Null(state.実績);
            Assert.True(detail.IsCancellationRequested);
            Assert.Equal(1,lists);
        });
    }

    private sealed class PlanRenderer(IServiceProvider services,ILoggerFactory logger):Renderer(services,logger){
        public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();

        internal Task<int> RenderPlanAsync(ParameterView parameters)=>this.RenderChildAsync<実行計画ビュー>(this.InstantiateComponent(typeof(対象文書ビュー)),parameters);
        internal async Task<int> RenderChildAsync<T>(IComponent view,ParameterView parameters){
            var id=this.AssignRootComponentId(view);
            await this.RenderRootComponentAsync(id,parameters);
            var frames=this.GetCurrentRenderTreeFrames(id);
            return Assert.Single(frames.Array.Take(frames.Count),frame=>
                frame.FrameType==RenderTreeFrameType.Component&&frame.ComponentType==typeof(T)).ComponentId;
        }

        internal ulong? FindButton(int id,string label){
            var frames=this.GetCurrentRenderTreeFrames(id);
            for(var index=0;index<frames.Count;index++){
                var button=frames.Array[index];
                if(button.FrameType!=RenderTreeFrameType.Element||button.ElementName!="button"){continue;}
                var contents=frames.Array.Skip(index+1).Take(button.ElementSubtreeLength-1).ToArray();
                if(contents.Any(frame=>frame.FrameType==RenderTreeFrameType.Text&&frame.TextContent.Trim()==label)){
                    return Assert.Single(contents.TakeWhile(frame=>frame.FrameType==RenderTreeFrameType.Attribute),frame=>frame.AttributeName=="onclick").AttributeEventHandlerId;
                }
            }
            return null;
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)=>Task.CompletedTask;
        protected override void HandleException(Exception exception)=>throw new InvalidOperationException("実行計画の描画に失敗しました。",exception);
    }
#pragma warning restore BL0006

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
