using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

[Collection("AuditStorage")]
public sealed class QueryExecutionMeasurements{
    [Fact]public void DefaultContractsRetainTheirLegacyWireShape(){
        var request=new ObjectExecutionRequest("DB","Query",[]);
        var result=new ObjectExecutionResult(1,true,null,[],[],false);
        Assert.Equal(ObjectExecutionMeasurementMode.None,request.MeasurementMode);
        Assert.Null(result.Statistics);
        Assert.DoesNotContain("measurementMode",JsonSerializer.Serialize(request,ManagementJson.Options));
        Assert.DoesNotContain("traceOptions",JsonSerializer.Serialize(request,ManagementJson.Options));
        Assert.DoesNotContain("statistics",JsonSerializer.Serialize(result,ManagementJson.Options));
        Assert.DoesNotContain("traceExecutionId",JsonSerializer.Serialize(result,ManagementJson.Options));
        var measured=request with{MeasurementMode=ObjectExecutionMeasurementMode.Summary};
        Assert.Equal(ObjectExecutionMeasurementMode.Summary,measured.Freeze().MeasurementMode);
        Assert.Equal(ObjectExecutionMeasurementMode.Summary,JsonSerializer.Deserialize<ObjectExecutionRequest>(JsonSerializer.Serialize(measured,ManagementJson.Options),ManagementJson.Options)!.MeasurementMode);
    }

    [Fact]public async Task SummaryMeasuresActualScalarViewAndFunctionWithoutChangingTheirOutput(){
        using var fixture=new PublishedQueries();
        var identities=new HashSet<Guid>();
        foreach(var (name,args) in new (string,JsonElement[])[]{("Amount",[]),("ItemList",[]),("Find",[JsonSerializer.SerializeToElement(0m)])}){
            var request=new ObjectExecutionRequest("Measurements",name,args,ExpectedVersion:1);
            var plain=await fixture.Execute(request);
            var result=await fixture.Execute(request with{MeasurementMode=ObjectExecutionMeasurementMode.Summary});
            Assert.Null(plain.Statistics);
            Assert.Equal(plain.IsSequence,result.IsSequence);
            Assert.Equal(plain.Value?.GetRawText(),result.Value?.GetRawText());
            Assert.Equal(plain.Rows.Select(row=>row.GetRawText()).Order(),result.Rows.Select(row=>row.GetRawText()).Order());
            var statistics=Assert.IsType<ObjectExecutionStatistics>(result.Statistics);
            Assert.True(identities.Add(statistics.ExecutionId));
            Assert.Equal("measurements",statistics.DefinitionId);Assert.Equal(name,statistics.ObjectId);
            Assert.Equal(1,statistics.Version);Assert.Equal(fixture.Service.GetDefinition(fixture.Owner,"measurements").ArtifactHash,statistics.ArtifactHash);
            Assert.Equal(TimeSpan.Zero,statistics.StartedAtUtc.Offset);Assert.Equal(TimeSpan.Zero,statistics.CompletedAtUtc.Offset);
            Assert.True(statistics.Elapsed>=statistics.DatabaseGateWait);
            Assert.NotNull(statistics.TimeToFirstOutput);Assert.InRange(statistics.TimeToFirstOutput!.Value,statistics.DatabaseGateWait,statistics.Elapsed);
            Assert.Equal(result.IsSequence?2L:1L,statistics.ReturnedOutputCount);
            Assert.Equal(statistics.ReturnedOutputCount,statistics.ObservedOutputCount);Assert.False(statistics.IsPartial);
        }
    }

    [Fact]public async Task EmptyAndLimitedSequencesReportObservedAndReturnedCountsSeparately(){
        using var fixture=new PublishedQueries();
        var empty=await fixture.Execute(new("Measurements","Find",[JsonSerializer.SerializeToElement(100m)]){MeasurementMode=ObjectExecutionMeasurementMode.Summary});
        var emptyStatistics=Assert.IsType<ObjectExecutionStatistics>(empty.Statistics);
        Assert.Empty(empty.Rows);Assert.Null(emptyStatistics.TimeToFirstOutput);Assert.Equal(0,emptyStatistics.ObservedOutputCount);Assert.Equal(0,emptyStatistics.ReturnedOutputCount);Assert.False(emptyStatistics.IsPartial);
        var limited=await fixture.Execute(new("Measurements","ItemList",[],Limit:1){MeasurementMode=ObjectExecutionMeasurementMode.Summary});
        var statistics=Assert.IsType<ObjectExecutionStatistics>(limited.Statistics);
        Assert.Single(limited.Rows);Assert.True(limited.HasMore);Assert.True(statistics.IsPartial);Assert.Equal(2,statistics.ObservedOutputCount);Assert.Equal(1,statistics.ReturnedOutputCount);
    }

    [Fact]public async Task GateWaitingAndCancellationLeaveTheDatabaseUsable(){
        using var fixture=new PublishedQueries();
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        var holding=Task.Run(()=>fixture.HoldGate(()=>{entered.Set();release.Wait();}));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        try{
            using var cancellation=new CancellationTokenSource();
            var cancelled=fixture.Execute(new("Measurements","ItemList",[]){MeasurementMode=ObjectExecutionMeasurementMode.Summary},cancellation.Token);
            Assert.False(cancelled.IsCompleted);cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>cancelled);
            var waiting=fixture.Execute(new("Measurements","ItemList",[]){MeasurementMode=ObjectExecutionMeasurementMode.Summary});
            Assert.False(waiting.IsCompleted);release.Set();await holding;
            var result=await waiting;Assert.Equal(2,result.Rows.Length);Assert.True(result.Statistics!.DatabaseGateWait>TimeSpan.Zero);
        }finally{release.Set();await holding;}
        Assert.Equal(2,(await fixture.Execute(new("Measurements","ItemList",[]))).Rows.Length);
    }

    [Fact]public async Task ScalarAndIteratorDisposalFailuresKeepTheirExceptionsAndReleaseTheGate(){
        using var fixture=new PublishedQueries();
        foreach(var (name,message) in new[]{("Fail","measurement failure"),("DisposeFailure","iterator disposed")}){
            var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>fixture.Execute(new("Measurements",name,[],Limit:1){MeasurementMode=ObjectExecutionMeasurementMode.Summary}));
            Assert.Equal(message,error.Message);
            Assert.Equal(2,(await fixture.Execute(new("Measurements","ItemList",[]))).Rows.Length);
        }
        var invalid=await Assert.ThrowsAsync<ManagementException>(()=>fixture.Execute(new("Measurements","ItemList",[]){MeasurementMode=(ObjectExecutionMeasurementMode)99}));
        Assert.Equal("InvalidRequest",invalid.Code);
    }

    [Fact]public async Task MeasurementAndVisibilityChangesDoNotExecuteAndOnlyMeasuredRunsPublishStatistics(){
        var calls=0;var measurements=new List<ObjectExecutionStatistics>();
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        ((ReadOperations)(object)operations).Read=(_,args)=>{
            calls++;var request=(ObjectExecutionRequest)args[0]!;
            Assert.Equal(calls==1?ObjectExecutionMeasurementMode.None:ObjectExecutionMeasurementMode.Summary,request.MeasurementMode);
            var result=Result();
            return Task.FromResult(calls==1?result with{Statistics=null}:result);
        };
        using var provider=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            DataView? view=null;
            var rendered=await renderer.RenderComponentAsync<DataView>(Parameters(value=>view=value,measurements.Add));
            view!.SetMeasurement(ObjectExecutionMeasurementMode.None);
            Assert.Equal(0,calls);await view.Execute();Assert.Equal(1,calls);Assert.Empty(measurements);
            view.SetMeasurement(ObjectExecutionMeasurementMode.Summary);
            await view.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"表示中か",false}}));
            await view.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"表示中か",true}}));
            Assert.Equal(1,calls);
            await view.Execute(measured:true);view.Refresh();
            Assert.Equal(2,calls);Assert.Single(measurements);
            Assert.Contains("データ実行統計",System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString()));
            Assert.Contains("<strong>v1</strong>",rendered.ToHtmlString());
        });
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task TargetChangesAndDisposalCancelAndIgnoreLateMeasurements(bool dispose){
        var callbacks=0;CancellationToken token=default;
        var completion=new TaskCompletionSource<ObjectExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        ((ReadOperations)(object)operations).Read=(_,args)=>{token=(CancellationToken)args[1]!;return completion.Task;};
        using var provider=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            DataView? view=null;
            var rendered=await renderer.RenderComponentAsync<DataView>(Parameters(value=>view=value,_=>callbacks++));
            var executing=view!.Execute(measured:true);
            if(dispose){view.Dispose();view.Dispose();}else{await view.SetParametersAsync(Parameters(value=>view=value,_=>callbacks++,"AnotherDB"));}
            Assert.True(token.IsCancellationRequested);completion.SetResult(Result());await executing;view.Refresh();
            Assert.Equal(0,callbacks);Assert.DoesNotContain("データ実行統計",System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString()));
        });
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task ExplicitCancellationDiscardsLateResponse(bool failed){
        var callbacks=0;
        var traces=new List<Guid?>();
        CancellationToken token=default;
        var completion=new TaskCompletionSource<ObjectExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        ((ReadOperations)(object)operations).Read=(_,args)=>{token=(CancellationToken)args[1]!;return completion.Task;};
        using var provider=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            DataView? view=null;
            var rendered=await renderer.RenderComponentAsync<DataView>(Parameters(value=>view=value,_=>callbacks++,traced:traces.Add));
            var executing=view!.Execute(measured:true);
            view.Cancel();
            Assert.True(token.IsCancellationRequested);
            if(failed){
                completion.SetException(new ManagementException("OperationFailed","late-query-error"));
            }else{
                completion.SetResult(Result() with{TraceExecutionId=Guid.NewGuid()});
            }
            await executing;
            view.Refresh();
            var html=System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains("実行を取り消しました。",html);
            Assert.DoesNotContain("late-query-error",html);
            Assert.DoesNotContain("データ実行統計",html);
            Assert.Equal(0,callbacks);
            Assert.Empty(traces);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FunctionRequiresLoadedParametersBeforeExecution(bool repeatWhileLoading){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        var target=new FunctionTarget(FunctionOrigin.RegisteredEntry,"db:db","calculate","calculate");
        var pending=new TaskCompletionSource<FunctionDetails>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads=0;
        ((ReadOperations)(object)operations).Read=(name,_)=>{
            Assert.Equal(nameof(IManagementOperations.GetFunctionDetailsAsync),name);
            reads++;
            return !pending.Task.IsCompleted?pending.Task:Task.FromResult(new FunctionDetails(
                new(target,"calculate","",1,new('A',64),false),[new("amount","int")],"int",false,[],new("calculate",1,new('A',64),null,0,0,false)));
        };
        using var provider=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            Seamless.Management.Components.関数データ? view=null;
            RenderFragment child=builder=>{
                builder.OpenComponent<Seamless.Management.Components.関数データ>(0);
                builder.AddAttribute(1,"DB名","db");
                builder.AddAttribute(2,"対象",new CatalogObject("calculate","calculate","","ScalarFunction","int"));
                builder.AddAttribute(3,"関数",target);
                builder.AddAttribute(4,"表示中か",false);
                builder.AddAttribute(5,"公開版",1L);
                builder.AddComponentReferenceCapture(6,value=>view=(Seamless.Management.Components.関数データ)value);
                builder.CloseComponent();
            };
            var rendered=await renderer.RenderComponentAsync<CascadingValue<bool>>(ParameterView.FromDictionary(
                new Dictionary<string,object?>{{"Value",true},{"ChildContent",child}}));
            Task Visible(bool visible)=>view!.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"表示中か",visible}}));
            string Html()=>System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            var first=Visible(true);
            var again=repeatWhileLoading?Visible(true):Task.CompletedTask;
            pending.SetException(new ManagementException("OperationFailed","metadata-failed"));
            await Task.WhenAll(first,again);
            Assert.Equal(1,reads);
            Assert.Contains("metadata-failed",Html());
            Assert.Matches("data-query-run[^>]*disabled",Html());
            Assert.Contains("再読込",Html());
            await Visible(true);
            Assert.Equal(1,reads);
            await Visible(false);
            await Visible(true);
            Assert.Equal(2,reads);
            Assert.Contains("amount",Html());
            Assert.DoesNotContain("metadata-failed",Html());
            Assert.DoesNotMatch("data-query-run[^>]*disabled",Html());
            await view!.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"公開版",2L}}));
            Assert.DoesNotContain("amount",Html());
            Assert.Contains("公開情報が変わりました",Html());
            Assert.Matches("data-query-run[^>]*disabled",Html());
        });
    }

    [Fact]public async Task HiddenExecutionDoesNotPublishItsTraceAfterTheNextRun(){
        var oldTrace=Guid.NewGuid();
        var newTrace=Guid.NewGuid();
        var reads=0;
        var stats=0;
        var resourceNotifications=0;
        var traces=new List<Guid?>();
        var waiting=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        ((ReadOperations)(object)operations).Read=(name,_)=>{
            Assert.Equal(nameof(IManagementOperations.ExecuteObjectAsync),name);
            return Task.FromResult(Result() with{TraceExecutionId=++reads==1?oldTrace:newTrace});
        };
        using var provider=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            関数データ? view=null;
            RenderFragment child=builder=>{
                builder.OpenComponent<関数データ>(0);
                builder.AddAttribute(1,"DB名","Measurements");
                builder.AddAttribute(2,"公開版",1L);
                builder.AddAttribute(3,"対象",new CatalogObject("Items","Items","","View","Item"));
                builder.AddAttribute(4,"表示中か",false);
                builder.AddAttribute(5,"実測完了時",EventCallback.Factory.Create<ObjectExecutionStatistics?>(traces,async _=>{
                    if(++stats!=1){return;}
                    waiting.SetResult();
                    await release.Task;
                }));
                builder.AddAttribute(6,"資源記録時",EventCallback.Factory.Create<ResourceHeatTrace?>(traces,_=>{resourceNotifications++;}));
                builder.AddAttribute(7,"トレース実行時",EventCallback.Factory.Create<Guid?>(traces,traces.Add));
                builder.AddComponentReferenceCapture(8,value=>view=(関数データ)value);
                builder.CloseComponent();
            };
            await renderer.RenderComponentAsync<CascadingValue<bool>>(ParameterView.FromDictionary(
                new Dictionary<string,object?>{{"Value",true},{"ChildContent",child}}));
            Task Visible(bool visible)=>view!.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"表示中か",visible}}));
            var first=Visible(true);
            try{
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Visible(false);
                await Visible(true);
                Assert.Equal(2,reads);
            }finally{release.TrySetResult();}
            await first;
            Assert.Equal(new Guid?[]{newTrace},traces.Where(trace=>trace.HasValue));
            Assert.Equal(1,resourceNotifications);
        });
    }

    [Fact]public async Task ViewRefreshClearsOldRowsAndStatisticsEvenWhenReadFails(){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        var next=new TaskCompletionSource<ObjectExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads=0;
        ((ReadOperations)(object)operations).Read=(name,_)=>{
            Assert.Equal(nameof(IManagementOperations.ExecuteObjectAsync),name);
            return (++reads) switch{
                1=>Task.FromResult(Result()),
                2=>next.Task,
                _=>Task.FromResult(Result() with{Rows=[JsonSerializer.SerializeToElement(new{Id=2345})]})
            };
        };
        using var provider=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            Seamless.Management.Components.関数データ? view=null;
            RenderFragment child=builder=>{
                builder.OpenComponent<Seamless.Management.Components.関数データ>(0);
                builder.AddAttribute(1,"DB名","Measurements");
                builder.AddAttribute(2,"公開版",1L);
                builder.AddAttribute(3,"対象",new CatalogObject("Items","Items","","View","Item"));
                builder.AddComponentReferenceCapture(4,value=>view=(Seamless.Management.Components.関数データ)value);
                builder.CloseComponent();
            };
            var rendered=await renderer.RenderComponentAsync<CascadingValue<bool>>(ParameterView.FromDictionary(
                new Dictionary<string,object?>{{"Value",true},{"ChildContent",child}}));
            Task Visible(bool visible)=>view!.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"表示中か",visible}}));
            Assert.Contains("データ実行統計",System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString()));
            await Visible(false);
            var refresh=Visible(true);
            var pending=System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            next.SetException(new ManagementException("OperationFailed","read-failed"));
            await refresh;
            var failed=System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains("read-failed",failed);
            foreach(var html in new[]{pending,failed}){
                Assert.DoesNotContain("データ実行統計",html);
                Assert.DoesNotContain("データ表",html);
            }
            await Visible(false);
            await Visible(true);
            var recovered=System.Net.WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains("2345",recovered);
            Assert.DoesNotContain("read-failed",recovered);
            Assert.Equal(3,reads);
        });
    }

    private static ObjectExecutionResult Result()=>new(1,true,null,[JsonSerializer.SerializeToElement(new{Id=1})],[new("Id","int")],true){Statistics=new(Guid.NewGuid(),"measurements","ItemList",1,new('A',64),DateTimeOffset.UnixEpoch,DateTimeOffset.UnixEpoch.AddMilliseconds(12),TimeSpan.FromMilliseconds(12),TimeSpan.FromMilliseconds(3),TimeSpan.FromMilliseconds(5),2,1,true)};
    internal static ParameterView Parameters(Action<DataView> capture,Action<ObjectExecutionStatistics>? measured=null,string database="Measurements",Action<Guid?>? traced=null)=>ParameterView.FromDictionary(new Dictionary<string,object?>{
        {"Capture",capture},{"DB名",database},{"公開版",1L},{"対象",new CatalogObject("Amount","Amount","","ScalarFunction","int")},
        {"実測完了時",measured is null?default(EventCallback<ObjectExecutionStatistics?>):EventCallback.Factory.Create<ObjectExecutionStatistics?>(measured,value=>{if(value is not null){measured(value);}})},
        {"トレース実行時",traced is null?default(EventCallback<Guid?>):EventCallback.Factory.Create(traced,traced)}
    });
    public sealed class DataView:関数データ{
        [Parameter]public Action<DataView> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        public Task Execute(bool measured=false)=>(Task)typeof(関数データ).GetMethod("実行時Async",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(this,[measured,true,null])!;
        public void Cancel()=>typeof(関数データ).GetMethod("利用者取消時",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(this,null);
        public void SetMeasurement(ObjectExecutionMeasurementMode value)=>typeof(関数データ).GetField("計測",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(this,value);
        public void SetTrace(QueryTraceOptions? value)=>typeof(関数データ).GetField("記録設定",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(this,value);
        public void Refresh()=>this.StateHasChanged();
    }
    public class ReadOperations:DispatchProxy{
        public Func<string,object?[],object?> Read=null!;
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>this.Read(method!.Name,args!);
    }
    private sealed class PublishedQueries:IDisposable{
        private readonly ManagementStore store;
        public global::Seamless.Management.Server.ManagementService Service{get;private set;}=null!;
        public UserAccount Owner{get;}=new("admin","",[new("*",ManagementPermission.All)]);
        public PublishedQueries(){
            var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"measurements-"+Guid.NewGuid().ToString("N"));
            this.store=ManagementStore.Initialize(root,"admin","TestPassword-123");
            try{
                this.Service=new(this.store,null,startAuditWorker:false);
                var definition=Designer.Apply(Designer.Empty("measurements","Measurements"),new("Items","",[new("Id","int",true),new("Value","decimal",false)],[]));
                definition=Designer.ApplyQuery(definition,new("ItemList","",DatabaseQueryKind.View,[new("Id","int",false),new("Value","decimal",false)],[],"","return q.Items.Select(row=>new ItemList(row.Id,row.Value));"));
                definition=Designer.ApplyQuery(definition,new("Amount","",DatabaseQueryKind.ScalarFunction,[],[],"decimal","return q.Items.Sum(row=>row.Value);"));
                definition=Designer.ApplyQuery(definition,new("Find","",DatabaseQueryKind.TableFunction,[new("Id","int",false)],[new("minimum","decimal")],"ISet<FindResult>","return q.Items.Where(row=>row.Value>=minimum).Select(row=>new FindResult(row.Id));"));
                definition=Designer.ApplyQuery(definition,new("Fail","",DatabaseQueryKind.ScalarFunction,[],[],"int","throw new System.InvalidOperationException(\"measurement failure\");"));
                definition=Designer.ApplyQuery(definition,new("DisposeFailure","",DatabaseQueryKind.TableFunction,[new("Id","int",false)],[],"ISet<DisposeFailureResult>","return q.Items.Select(row=>row.Id==2?throw new System.InvalidOperationException(\"iterator disposed\"):new DisposeFailureResult(row.Id));"));
                NativeWorkflow.Publish(this.Service,this.Owner,definition);
                this.Service.CommitRowsAsync(this.Owner,new("Measurements",1,Guid.NewGuid(),[new("Items",TableRowChangeKind.Insert,Values:JsonSerializer.SerializeToElement(new{Id=1,Value=10m})),new("Items",TableRowChangeKind.Insert,Values:JsonSerializer.SerializeToElement(new{Id=2,Value=20m}))])).GetAwaiter().GetResult();
            }catch{this.Service?.Dispose();this.store.Dispose();throw;}
        }
        public Task<ObjectExecutionResult> Execute(ObjectExecutionRequest request,CancellationToken cancellation=default)=>this.Service.ExecuteObjectAsync(this.Owner,request,cancellation);
        public void HoldGate(Action action){
            var runtime=typeof(global::Seamless.Management.Server.ManagementService).GetField("runtime",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(this.Service)!;
            var method=runtime.GetType().GetMethod("WithDatabaseIdentity",BindingFlags.Instance|BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
            method.Invoke(runtime,["measurements",CancellationToken.None,(Func<int>)(()=>{action();return 0;})]);
        }
        public void Dispose(){this.Service.Dispose();this.store.Dispose();}
    }
}
