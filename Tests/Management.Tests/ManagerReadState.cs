using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management;
using Seamless.Management.Server;
using AuditView=Seamless.Management.Components.監査ビュー;
using PlanView=Seamless.Management.Components.実行計画ビュー;
using PlanDocument=Seamless.Management.ExecutionPlanDocument;

namespace Management.Tests;

public sealed class ManagerReadState{
    [Theory]
    [InlineData("イベント","Permission")][InlineData("イベント","Authentication")]
    [InlineData("参照集計","Permission")][InlineData("参照集計","Authentication")]
    [InlineData("転記状態","Permission")][InlineData("転記状態","Authentication")]
    [InlineData("イベント","Connection")]
    public async Task AuditRefreshProtectsPreviousResultsAfterAccessLoss(string mode,string code){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();var proxy=(ReadOperations)(object)operations;
        Exception? failure=null;proxy.InvokeRead=(name,args)=>{
            if(failure is{} error){return name switch{
                nameof(IManagementOperations.AuditEventsAsync)=>Task.FromException<AuditPage>(error),
                nameof(IManagementOperations.ReadSummariesAsync)=>Task.FromException<AuditReadPage>(error),
                nameof(IManagementOperations.AuditDeliveryStatusAsync)=>Task.FromException<AuditDeliveryPage>(error),
                _=>throw new InvalidOperationException(name)
            };}
            return AuditResponse(name);
        };
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestAudit? view=null;var rendered=await renderer.RenderComponentAsync<TestAudit>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",(Action<TestAudit>)(value=>view=value)}}));
            await Mode(view!,mode);Assert.Contains("SensitiveRecord",Html(rendered.ToHtmlString()));
            failure=new ManagementException(code,"access-check-"+code);await view!.検索Async();var html=Html(rendered.ToHtmlString());
            Assert.Contains("access-check-"+code,html);Assert.Contains("data-エラー=\"true\"",html);
            if(code=="Connection"){Assert.Contains("SensitiveRecord",html);}else{Assert.DoesNotContain("SensitiveRecord",html);Assert.DoesNotContain("続きを表示",html);}
            if(mode=="転記状態"){Assert.DoesNotContain("転記ワーカー",html);}
            failure=null;await view.検索Async();Assert.Contains("SensitiveRecord",Html(rendered.ToHtmlString()));
        });
    }

    [Theory][InlineData("Permission")][InlineData("Authentication")][InlineData("Connection")]
    public async Task PlanRefreshProtectsPreviousResultsAfterAccessLoss(string code){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();var proxy=(ReadOperations)(object)operations;
        Task<PlanDocument[]> response=Task.FromResult(Plans("SensitivePlan"));proxy.InvokeRead=(_,_)=>response;
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestPlan? view=null;var rendered=await renderer.RenderComponentAsync<TestPlan>(Parameters("DB","definition",value=>view=value));
            Assert.Contains("SensitivePlan",Html(rendered.ToHtmlString()));
            response=Task.FromException<PlanDocument[]>(new ManagementException(code,"access-check-"+code));await view!.再取得Async();var html=Html(rendered.ToHtmlString());
            Assert.Contains("access-check-"+code,html);
            if(code=="Connection"){Assert.Contains("SensitivePlan",html);}else{Assert.DoesNotContain("SensitivePlan",html);}
            response=Task.FromResult(Plans("RecoveredPlan"));await view.再取得Async();Assert.Contains("RecoveredPlan",Html(rendered.ToHtmlString()));
        });
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task PlanDatabaseSwitchCancelsAndIgnoresOldSuccessOrFailure(bool failOld){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();var proxy=(ReadOperations)(object)operations;
        var pending=new TaskCompletionSource<PlanDocument[]>(TaskCreationOptions.RunContinuationsAsynchronously);CancellationToken oldCancellation=default;
        Task<PlanDocument[]> response=Task.FromResult(Plans("InitialPlan"));proxy.InvokeRead=(_,args)=>{oldCancellation=(CancellationToken)args[1]!;return response;};
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestPlan? view=null;var rendered=await renderer.RenderComponentAsync<TestPlan>(Parameters("FirstDB","same-id",value=>view=value));
            response=pending.Task;var old=view!.再取得Async();var cancelled=oldCancellation;
            response=Task.FromResult(Plans("CurrentPlan"));await view.SetParametersAsync(Parameters("SecondDB","same-id",value=>view=value));Assert.True(cancelled.IsCancellationRequested);
            if(failOld){pending.SetException(new IOException("ObsoleteFailure"));}else{pending.SetResult(Plans("ObsoletePlan"));}
            await old;var html=Html(rendered.ToHtmlString());Assert.Contains("CurrentPlan",html);Assert.DoesNotContain("Obsolete",html);Assert.DoesNotContain("読み込んでいます",html);
        });
    }

    [Theory][InlineData(true,"アクセス履歴")][InlineData(false,"実行履歴")]
    public async Task ObjectHistoryCanFindRecordsBeyondAnEmptyPage(bool table,string heading){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        ((ReadOperations)(object)operations).InvokeRead=(name,args)=>{
            var query=Assert.IsType<AuditQuery>(args[0]);
            Assert.Equal("sales",query.Database);Assert.Equal("SensitiveRecord",query.ObjectId);
            if(query.Before==0){return Task.FromResult(new AuditPage([],1,4097,true,4096));}
            Assert.Equal((1L,4097L),(query.Before,query.Ceiling));
            return AuditResponse(name);
        };
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestHistory? view=null;
            var rendered=await renderer.RenderComponentAsync<TestHistory>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestHistory>)(value=>view=value)},{"DB名","sales"},{"対象ID","SensitiveRecord"},{"テーブルか",table}}));
            var first=Html(rendered.ToHtmlString());
            Assert.Contains(heading,first);Assert.Contains("このページに該当する記録はありません",first);
            Assert.Contains("続きを取得",first);
            Assert.True(first.IndexOf("続きを取得",StringComparison.Ordinal)<first.IndexOf("<table",StringComparison.Ordinal));
            await view!.Next();
            var next=Html(rendered.ToHtmlString());
            Assert.Contains("subject",next);Assert.DoesNotContain("このページに該当する記録はありません",next);
        });
    }
    public sealed class TestHistory:Seamless.Management.Components.オブジェクト履歴{
        [Parameter]public Action<TestHistory> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        internal Task Next()=>EventCallback.Factory.Create(this,()=>(Task)typeof(Seamless.Management.Components.オブジェクト履歴)
            .GetMethod("読込Async",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(this,[true])!).InvokeAsync();
    }

    [Fact]public async Task EmptyAuditScanCanStillFindMatchesOnTheNextPage(){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        ((ReadOperations)(object)operations).InvokeRead=(name,args)=>{
            var query=Assert.IsType<AuditQuery>(args[0]);
            if(query.Before==0){return Task.FromResult(new AuditPage([],1,4097,true,4096));}
            Assert.Equal((1L,4097L),(query.Before,query.Ceiling));
            return AuditResponse(name);
        };
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestAudit? view=null;var rendered=await renderer.RenderComponentAsync<TestAudit>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",(Action<TestAudit>)(value=>view=value)}}));
            var html=Html(rendered.ToHtmlString());
            Assert.Contains("続きを表示",html);Assert.Contains("このページに該当する記録はありません",html);
            await view!.続き取得Async();
            Assert.Contains("SensitiveRecord",Html(rendered.ToHtmlString()));
        });
    }

    [Fact]public async Task AuditModeChangeDiscardsPageMetadataAndStopsObsoleteSummaryReads(){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        var pending=new TaskCompletionSource<AuditReadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusCalls=0;var fail=false;
        ((ReadOperations)(object)operations).InvokeRead=(name,args)=>{
            if(name==nameof(IManagementOperations.ReadSummariesAsync)){return pending.Task;}
            if(name==nameof(IManagementOperations.ReadAuditStatusAsync)){statusCalls++;}
            if(fail&&name==nameof(IManagementOperations.AuditDeliveryStatusAsync)){return Task.FromException<AuditDeliveryPage>(new ManagementException("Connection","offline"));}
            return AuditResponse(name);
        };
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestAudit? view=null;var rendered=await renderer.RenderComponentAsync<TestAudit>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",(Action<TestAudit>)(value=>view=value)}}));
            string Page()=>Html(rendered.ToHtmlString());
            await Mode(view!,"転記状態");Assert.Contains("稼働中",Page());
            await Mode(view!,"イベント");Assert.Contains("1 件を検索",Page());
            var reading=Mode(view!,"参照集計");
            fail=true;await Mode(view!,"転記状態");
            pending.SetResult(new([],0,0,false,0));await reading;
            Assert.Contains("offline",Page());
            Assert.DoesNotContain("1 件を検索",Page());
            Assert.DoesNotContain("転記ワーカー",Page());
            Assert.Equal(0,statusCalls);
            fail=false;await view!.検索Async();Assert.Contains("稼働中",Page());
        });
    }

    [Fact]public async Task AuditModeSwitchAndDisposalCancelPendingReads(){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();var proxy=(ReadOperations)(object)operations;
        TaskCompletionSource<AuditPage>? pending=null;CancellationToken cancellation=default;
        proxy.InvokeRead=(name,args)=>{
            if(name==nameof(IManagementOperations.AuditEventsAsync)&&pending is not null){cancellation=(CancellationToken)args[1]!;return pending.Task;}
            return AuditResponse(name);
        };
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestAudit? view=null;var rendered=await renderer.RenderComponentAsync<TestAudit>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",(Action<TestAudit>)(value=>view=value)}}));
            pending=new(TaskCreationOptions.RunContinuationsAsynchronously);var old=view!.検索Async();var switched=cancellation;
            await Mode(view,"転記状態");Assert.True(switched.IsCancellationRequested);pending.SetException(new IOException("ObsoleteFailure"));await old;
            var html=Html(rendered.ToHtmlString());Assert.Contains("WAL転記",html);Assert.DoesNotContain("ObsoleteFailure",html);
            pending=new(TaskCreationOptions.RunContinuationsAsynchronously);var loading=Mode(view,"イベント");view.Dispose();Assert.True(cancellation.IsCancellationRequested);
            pending.SetException(new ManagementException("Permission","DisposedFailure"));await loading;Assert.DoesNotContain("DisposedFailure",Html(rendered.ToHtmlString()));
        });
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task PlanDisposalCancelsAndIgnoresPendingSuccessOrFailure(bool fail){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();var proxy=(ReadOperations)(object)operations;
        var pending=new TaskCompletionSource<PlanDocument[]>(TaskCreationOptions.RunContinuationsAsynchronously);CancellationToken cancellation=default;
        Task<PlanDocument[]> response=Task.FromResult(Plans("InitialPlan"));proxy.InvokeRead=(_,args)=>{cancellation=(CancellationToken)args[1]!;return response;};
        using var provider=Provider(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestPlan? view=null;var rendered=await renderer.RenderComponentAsync<TestPlan>(Parameters("DB","definition",value=>view=value));
            response=pending.Task;var loading=view!.再取得Async();view.Dispose();view.Dispose();Assert.True(cancellation.IsCancellationRequested);
            if(fail){pending.SetException(new IOException("DisposedFailure"));}else{pending.SetResult(Plans("DisposedPlan"));}
            await loading;Assert.DoesNotContain("Disposed",Html(rendered.ToHtmlString()));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverySwitchClearsOldInstructionsAndIgnoresLateClipboardResult(bool fail){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        var next=new TaskCompletionSource<RecoveryGuideDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initial=new RecoveryGuideDocument(RecoveryScenario.RestoreFromBackup,"OldTitle",[],"OldChat","OldAgent");
        ((ReadOperations)(object)operations).InvokeRead=(_,args)=>(RecoveryScenario)args[0]! == initial.Scenario?Task.FromResult(initial):next.Task;
        var clipboard=new DelayedClipboard();
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<Microsoft.JSInterop.IJSRuntime>(clipboard).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestRecovery? view=null;
            var output=await renderer.RenderComponentAsync<TestRecovery>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestRecovery>)(value=>view=value)}
            }));
            await view!.Run("選択時Async",initial.Scenario);
            Assert.Contains("OldAgent",output.ToHtmlString());
            var copying=view.Run("写すAsync",initial.ChatPrompt);
            Assert.False(copying.IsCompleted);
            var loading=view.Run("選択時Async",RecoveryScenario.PasswordLost);
            var during=Html(output.ToHtmlString());
            next.SetResult(new(RecoveryScenario.PasswordLost,"NewTitle",[],"NewChat","NewAgent"));
            await loading;
            var loaded=output.ToHtmlString();
            if(fail){clipboard.Done.SetException(new Microsoft.JSInterop.JSException("denied"));}
            else{clipboard.Done.SetResult();}
            await copying;
            Assert.Contains("NewAgent",loaded);
            Assert.DoesNotContain("Old",during);
            Assert.Contains("読み込み中",during);
            Assert.Equal(loaded,output.ToHtmlString());
            // 通信側だけのタイムアウトなら、画面には再試行できる失敗として表示する。
            clipboard.Done=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var retry=view.Run("写すAsync","NewAgent");
            clipboard.Done.SetCanceled();
            await retry;
            Assert.Contains("クリップボードへ写せませんでした",Html(output.ToHtmlString()));
            clipboard.Done=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var latest=view.Run("写すAsync","NewChat");
            Assert.DoesNotContain("クリップボードへ",Html(output.ToHtmlString()));
            clipboard.Done.SetResult();
            await latest;
            Assert.Contains("クリップボードへ写しました",Html(output.ToHtmlString()));
        });
    }
    public sealed class TestRecovery:Seamless.Management.Components.復元の手順ビュー{
        [Parameter]public Action<TestRecovery> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        internal Task Run(string name,object arg){
            var method=typeof(Seamless.Management.Components.復元の手順ビュー).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!;
            return EventCallback.Factory.Create(this,()=>(Task)method.Invoke(this,[arg])!).InvokeAsync();
        }
    }
    private sealed class DelayedClipboard:Microsoft.JSInterop.IJSRuntime{
        internal TaskCompletionSource Done{get;set;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<T> InvokeAsync<T>(string identifier,object?[]? args)=>this.InvokeAsync<T>(identifier,default,args);
        public async ValueTask<T> InvokeAsync<T>(string identifier,CancellationToken token,object?[]? args){
            await this.Done.Task.WaitAsync(token);
            return default!;
        }
    }

    [Theory,InlineData("read"),InlineData("readError"),InlineData("select"),InlineData("remove"),InlineData("edit"),InlineData("module"),InlineData("broken"),InlineData("overflow"),InlineData("late"),InlineData("lateRemoved")]
    public async Task ImportHistoryDoesNotReplaceANewerChoice(string change){
        var operations=DispatchProxy.Create<IManagementTransferOperations,ReadOperations>();
        ((ReadOperations)(object)operations).InvokeRead=(method,args)=>method switch{
            nameof(IManagementTransferOperations.ConnectExternalAsync)=>Task.FromResult(new ExternalConnectionInfo("SqlServer","NewServer",null,true,["ConnectedDB"],false)),
            _=>throw new InvalidOperationException(method)
        };
        var history=new ImportHistory{RemovePrevious=change is "remove" or "lateRemoved"};
        var previous=history.Previous=change switch{
            "broken"=>"Unexpected=1",
            "overflow"=>"Data Source=Example;Connect Timeout=9999999999999999",
            _=>"Data Source=OldServer;Integrated Security=True"
        };
        if(change!="module"){history.Import.SetResult();}
        if(change is not ("read" or "readError")){history.Read.SetResult([previous]);}
        await WithImport(operations,async(view,screen)=>{
            string Option(string label){
                var option=System.Text.RegularExpressions.Regex.Match(screen(),"""<option [^>]*value="([^"]+)"[^>]*>"""+label);
                Assert.True(option.Success,label);
                return option.Groups[1].Value;
            }
            var loading=view.LoadHistory();
            var original=change is "select" or "remove" or "late" or "lateRemoved"?Option("OldServer"):"";
            await view.ChangeServer("NewServer");
            var connecting=view.Run("接続Async");
            if(change=="module"){history.Import.SetResult();}
            if(change is "select" or "remove"){await view.ChooseHistory(original);}
            if(change=="edit"){await view.ChangeServer("EditedServer");}
            history.Write.SetResult();
            if(change is "read" or "readError"){await connecting.WaitAsync(TimeSpan.FromSeconds(5));}
            if(change=="readError"){history.Read.SetException(new Microsoft.JSInterop.JSException("Read failed"));}
            if(change=="read"){history.Read.SetResult([previous]);}
            await Task.WhenAll(loading,connecting);
            var current=Option("NewServer");
            if(change is "late" or "lateRemoved"){
                await view.ChooseHistory(original);
                Assert.DoesNotContain("Data Source=NewServer",screen());
                Assert.DoesNotContain("ConnectedDB",screen());
                if(change=="lateRemoved"){
                    Assert.Empty(view.SelectedHistory);
                    Assert.Contains("接続履歴を読めません。",screen());
                    return;
                }
            }
            if(change is "broken" or "overflow"){
                Assert.Contains("ConnectedDB",screen());
                await view.ChooseHistory(Option("接続履歴を読めません"));
                Assert.Empty(view.SelectedHistory);
                Assert.DoesNotContain("ConnectedDB",screen());
                Assert.DoesNotContain("Data Source=NewServer",screen());
                Assert.Contains("接続履歴を読めません。",screen());
                await view.ChooseHistory(current);
                Assert.Equal(current,view.SelectedHistory);
                Assert.Contains("Data Source=NewServer",screen());
                Assert.DoesNotContain("<p class=\"小案内\">接続履歴を読めません。",screen());
                return;
            }
            var html=screen();
            Assert.DoesNotContain("履歴を読めません",html);
            Assert.Contains(">NewServer · Windows 認証</option>",html);
            if(change is "select" or "remove" or "late"){
                Assert.Contains("Data Source=OldServer",html);
                Assert.DoesNotContain("ConnectedDB",html);
                Assert.Equal(change=="remove"?"":Option("OldServer"),view.SelectedHistory);
            }else if(change=="edit"){
                Assert.Contains("Data Source=EditedServer",html);
                Assert.Empty(view.SelectedHistory);
            }else{
                Assert.Equal(current,view.SelectedHistory);
                Assert.Contains("ConnectedDB",html);
            }
        },history:history);
        Assert.Equal(1,history.Writes);
    }
    private sealed class ImportHistory:Microsoft.JSInterop.IJSRuntime,Microsoft.JSInterop.IJSObjectReference{
        internal readonly TaskCompletionSource Import=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<string[]> Read=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Write=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Writes;
        public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>this.InvokeAsync<T>(name,default,args);
        public async ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args){
            if(name=="import"){await this.Import.Task.WaitAsync(token);return (T)(object)this;}
            if(name=="read"){return (T)(object)await this.Read.Task.WaitAsync(token);}
            Assert.Equal("remember",name);
            this.Writes++;
            await this.Write.Task.WaitAsync(token);
            var current=(string)args![1]!;
            string[] items=RemovePrevious?[current]:[current,Previous];
            return (T)(object)items;
        }
        internal string Previous="";
        internal bool RemovePrevious;
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("preview")]
    [InlineData("repeat")]
    [InlineData("publishing")]
    [InlineData("replace")]
    [InlineData("progress-blocked")]
    [InlineData("progress-network")]
    public async Task ImportRespectsQueuedInputAndOnlyPublishesOnce(string scenario){
        var operations=DispatchProxy.Create<IManagementTransferOperations,ReadOperations>();
        var polling=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress=new TaskCompletionSource<ExternalTransferStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ExternalTransferStatus> Poll(){
            polling.TrySetResult();
            if(scenario=="progress-network"){progress.TrySetException(new System.Net.Http.HttpRequestException("status offline"));}
            return progress.Task;
        }
        var connection=new TaskCompletionSource<ExternalConnectionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var preview=new TaskCompletionSource<ExternalImportPreview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts=new List<ExternalImportRequest>();
        var accepted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ExternalTransferStatus> Publish(ExternalImportRequest request){
            starts.Add(request);
            await accepted.Task;
            return new(request.OperationId,"Succeeded","Done",null,0,0,null,new("FirstDB","db",1,[],[],[],null,null));
        }
        ((ReadOperations)(object)operations).InvokeRead=(method,args)=>method switch{
            nameof(IManagementTransferOperations.ConnectExternalAsync)=>connection.Task,
            nameof(IManagementTransferOperations.ExternalTransferStatusAsync)=>Poll(),
            nameof(IManagementTransferOperations.PreviewExternalImportAsync)=>preview.Task,
            nameof(IManagementTransferOperations.StartExternalImportAsync)=>Publish((ExternalImportRequest)args[0]!),
            _=>throw new InvalidOperationException(method)
        };
        await WithImport(operations,async(view,Screen)=>{
            var connecting=view.Run("接続Async");
            if(scenario=="connect"){await view.ChangeServer("OtherServer");}
            connection.SetResult(new("SqlServer","OldServer",null,true,["FirstDB","SecondDB"],false));
            await connecting;
            if(scenario=="connect"){
                Assert.DoesNotContain("OldServer",Screen());
                Assert.DoesNotContain("FirstDB",Screen());
                return;
            }
            Assert.Contains("FirstDB",Screen());
            await view.Run("元DB変更時",new ChangeEventArgs{Value="FirstDB"});
            if(scenario=="preview"){accepted.SetResult();}
            var checking=view.Run("下見Async");
            if(scenario=="preview"){await view.Run("元DB変更時",new ChangeEventArgs{Value="SecondDB"});}
            if(scenario is "progress-blocked" or "progress-network"){await polling.Task.WaitAsync(TimeSpan.FromSeconds(10));}
            preview.SetResult(new("token","FirstDB","FirstDB",scenario=="replace",[],[],[],0,0));
            try{await checking.WaitAsync(TimeSpan.FromSeconds(3));}
            finally{progress.TrySetCanceled();}
            if(scenario=="preview"){
                Assert.DoesNotContain("3. 取り込み内容",Screen());
                await view.Run("取り込みAsync",true,false);
                Assert.Empty(starts);
                return;
            }
            Assert.Contains("3. 取り込み内容",Screen());
            var publishing=view.Run("取り込みAsync",true,false);
            if(scenario=="publishing"){await view.Run("元DB変更時",new ChangeEventArgs{Value="SecondDB"});}
            accepted.SetResult();
            await publishing;
            if(scenario=="replace"){Assert.Empty(starts);return;}
            Assert.Contains("取り込んだ DB を開く",Screen());
            await view.Run("取り込みAsync",true,false);
            Assert.Equal("FirstDB",Assert.Single(starts).Preview.TargetDatabase);
        });
    }
    [Theory]
    [InlineData("timeout")]
    [InlineData("wrong-id")]
    [InlineData("no-report")]
    [InlineData("other-db")]
    [InlineData("invalid-version")]
    [InlineData("wrong-poll")]
    [InlineData("last-phase")]
    [InlineData("draft")]
    [InlineData("missing")]
    [InlineData("cancelled")]
    public async Task ImportRechecksOriginalOperationUntilPublicationIsConfirmed(string scenario){
        var operations=DispatchProxy.Create<IManagementTransferOperations,ReadOperations>();
        var starts=new List<Guid>();
        var checks=new List<Guid>();
        ExternalTransferStatus Completed(Guid id)=>new(id,"Succeeded","Done",null,0,0,null,new("Target","db",1,[],[],[],null,null));
        Task<ExternalTransferStatus> Start(ExternalImportRequest request){
            starts.Add(request.OperationId);
            var done=Completed(request.OperationId);
            return scenario switch{
                "last-phase"=>Task.FromResult(done with{State="Running",Phase="Reading",Report=null}),
                "timeout"=>Task.FromCanceled<ExternalTransferStatus>(new CancellationToken(true)),
                "wrong-id"=>Task.FromResult(done with{OperationId=Guid.NewGuid()}),
                "no-report"=>Task.FromResult(done with{Report=null}),
                "other-db"=>Task.FromResult(done with{Report=done.Report! with{Database="AnotherDB"}}),
                "invalid-version"=>Task.FromResult(done with{Report=done.Report! with{Version=0}}),
                _=>Task.FromException<ExternalTransferStatus>(new IOException("lost reply"))
            };
        }
        Task<ExternalTransferStatus> Check(Guid id){
            checks.Add(id);
            if(scenario=="draft"){
                var done=Completed(id);
                return Task.FromResult(done with{Report=done.Report! with{Version=0,DraftRevision=2}});
            }
            if(scenario=="wrong-poll"&&checks.Count==1){return Task.FromResult(Completed(Guid.NewGuid()));}
            if(scenario=="last-phase"&&checks.Count==1){return Task.FromException<ExternalTransferStatus>(new IOException("lost progress"));}
            if(scenario=="missing"&&checks.Count==1){
                return Task.FromException<ExternalTransferStatus>(new ManagementException("NotFound","lost history"));
            }
            return Task.FromResult(Completed(id));
        }
        ((ReadOperations)(object)operations).InvokeRead=(method,args)=>method switch{
            nameof(IManagementTransferOperations.ConnectExternalAsync)=>Task.FromResult(new ExternalConnectionInfo("SqlServer","server",null,true,["Target"],false)),
            nameof(IManagementTransferOperations.PreviewExternalImportAsync)=>Task.FromResult(new ExternalImportPreview("token","Target","Target",false,[],[],[],0,0)),
            nameof(IManagementTransferOperations.StartExternalImportAsync)=>Start((ExternalImportRequest)args[0]!),
            nameof(IManagementTransferOperations.ExternalTransferStatusAsync)=>Check((Guid)args[0]!),
            nameof(IManagementTransferOperations.CancelExternalImportAsync)=>Task.FromResult(new ExternalTransferStatus((Guid)args[0]!,"Cancelled","Reading",null,0,0,null,null)),
            _=>throw new InvalidOperationException(method)
        };
        await WithImport(operations,async(view,Screen)=>{
            await view.Run("接続Async");
            await view.Run("元DB変更時",new ChangeEventArgs{Value="Target"});
            await view.Run("下見Async");
            await view.Run("取り込みAsync",true,scenario=="draft");
            var id=Assert.Single(starts);
            Assert.DoesNotContain("取り込んだ DB を開く",Screen());
            Assert.Contains("進捗を確認",Screen());
            if(scenario=="cancelled"){
                await view.Run("破棄Async");
                Assert.Contains("取り込みを中止しました",Screen());
                Assert.DoesNotContain("取り込み状況を確認できません",Screen());
                return;
            }
            if(scenario=="last-phase"){Assert.Contains("最後に確認した工程",Screen());}
            else{Assert.DoesNotContain("最後に確認した工程",Screen());}
            if(scenario is "missing" or "wrong-poll"){
                await view.Run("進捗を再確認Async");
                if(scenario=="missing"){Assert.Contains("DB の履歴",Screen());}
                Assert.DoesNotContain("取り込んだ DB を開く",Screen());
                Assert.DoesNotContain("取り込みに失敗しました",Screen());
                Assert.Contains("進捗を確認",Screen());
            }
            await view.Run("取り込みAsync",true,false);
            Assert.Single(starts);
            await view.Run("進捗を再確認Async");
            Assert.NotEmpty(checks);
            Assert.All(checks,value=>Assert.Equal(id,value));
            Assert.Contains(scenario=="draft"?"下書きを開く":"取り込んだ DB を開く",Screen());
        });
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("invalid")]
    [InlineData("next-phase")]
    [InlineData("retry")]
    public async Task ImportDecisionAppliesOnlyOnceToTheCurrentPhase(string scenario){
        var operations=DispatchProxy.Create<IManagementTransferOperations,ReadOperations>();
        ExternalTransferStatus paused=null!;
        ExternalTransferStatus? violations=null;
        var nextPhase=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decisions=new List<ImportDecision>();
        var accepted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Decide(ExternalImportDecision input){
            decisions.Add(input.Decision);
            if(scenario=="retry"&&decisions.Count==1){return Task.FromException(new IOException("retry choice"));}
            return scenario=="next-phase"&&decisions.Count>1?Task.CompletedTask:accepted.Task;
        }
        async Task<ExternalTransferStatus> Check(Guid id){
            if(scenario=="next-phase"){
                if(violations is null){return violations=paused with{Phase="ForeignKeyViolations"};}
                nextPhase.SetResult();
            }
            await finished.Task;
            return new(id,"Cancelled","Paused",null,0,0,null,null);
        }
        ((ReadOperations)(object)operations).InvokeRead=(method,args)=>method switch{
            nameof(IManagementTransferOperations.ConnectExternalAsync)=>Task.FromResult(new ExternalConnectionInfo("SqlServer","server",null,true,["Target"],false)),
            nameof(IManagementTransferOperations.PreviewExternalImportAsync)=>Task.FromResult(new ExternalImportPreview("token","Target","Target",false,[],[],[],0,0)),
            nameof(IManagementTransferOperations.StartExternalImportAsync)=>Task.FromResult(paused=new ExternalTransferStatus(((ExternalImportRequest)args[0]!).OperationId,"Running","Paused",null,0,0,null,null)),
            nameof(IManagementTransferOperations.ExternalTransferStatusAsync)=>Check((Guid)args[0]!),
            nameof(IManagementTransferOperations.DecideExternalImportAsync)=>Decide((ExternalImportDecision)args[0]!),
            _=>throw new InvalidOperationException(method)
        };
        await WithImport(operations,async(view,Screen)=>{
            await view.Run("接続Async");
            await view.Run("元DB変更時",new ChangeEventArgs{Value="Target"});
            await view.Run("下見Async");
            var running=view.Run("取り込みAsync",false,false);
            Assert.Contains(scenario=="next-phase"?"Import rows read so far":"ここまでのデータを取り込む",Screen());
            if(scenario=="retry"){
                await view.Run("判断Async",ImportDecision.KeepRows,paused);
                Assert.Contains("retry choice",Screen());
            }
            var first=view.Run("判断Async",scenario=="invalid"?ImportDecision.DisableViolations:ImportDecision.KeepRows,paused);
            if(scenario=="next-phase"){
                await nextPhase.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Contains("Import and disable only the listed foreign keys",Screen());
                accepted.SetException(new IOException("late error"));
                await first;
                Assert.DoesNotContain("late error",Screen());
                await view.Run("判断Async",ImportDecision.SchemaOnly,paused);
                await view.Run("判断Async",ImportDecision.DisableViolations,violations!);
                finished.SetResult();
                await running;
                Assert.Equal([ImportDecision.KeepRows,ImportDecision.DisableViolations],decisions);
                return;
            }
            var next=view.Run("判断Async",ImportDecision.SchemaOnly,paused);
            accepted.SetResult();
            await Task.WhenAll(first,next);
            await view.Run("判断Async",ImportDecision.SchemaOnly,paused);
            Assert.DoesNotContain("retry choice",Screen());
            finished.SetResult();
            await running;
            if(scenario=="retry"){Assert.Equal([ImportDecision.KeepRows,ImportDecision.KeepRows],decisions);}
            else{Assert.Equal(scenario=="invalid"?ImportDecision.SchemaOnly:ImportDecision.KeepRows,Assert.Single(decisions));}
        },scenario=="next-phase"?"en":"ja");
    }

    private static async Task WithImport(IManagementTransferOperations operations,Func<TestImport,Func<string>,Task> check,string language="ja",ImportHistory? history=null){
        System.Globalization.CultureInfo.CurrentUICulture=System.Globalization.CultureInfo.GetCultureInfo(language);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime>((Microsoft.JSInterop.IJSRuntime?)history??new StaticRenderScripts()).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestImport? view=null;
            var output=await renderer.RenderComponentAsync<TestImport>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestImport>)(value=>view=value)},{"操作",operations},{"履歴キー",history is null?null:"test"}
            }));
            await check(view!,()=>Html(output.ToHtmlString()));
        });
    }

    [Theory,InlineData("late"),InlineData("late-error"),InlineData("retry"),InlineData("cancel"),InlineData("completed"),InlineData("progress")]
    public async Task BackupHistoryFollowsTheLatestCompletedRead(string scenario){
        var operations=DispatchProxy.Create<IManagementOperations,ReadOperations>();
        var pending=new TaskCompletionSource<DatabaseBackupOverview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation=new TaskCompletionSource<DatabaseBackupStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress=new TaskCompletionSource<OperationProgress?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var polled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads=0;
        var now=DateTimeOffset.UtcNow;
        var latest=new DatabaseBackupStatus(Guid.NewGuid(),"Sample",OperationState.Succeeded,now,now,now,1,"current-folder",null);
        ((ReadOperations)(object)operations).InvokeRead=(method,args)=>{
            switch(method){
                case nameof(IManagementOperations.DatabaseBackupsAsync):
                    if(++reads==1){return pending.Task;}
                    var newest=scenario=="completed"?latest with{Id=Guid.NewGuid(),State=OperationState.Running}:latest;
                    return Task.FromResult(new DatabaseBackupOverview(newest,latest));
                case nameof(IManagementOperations.CreateDatabaseBackupAsync):
                    latest=latest with{Id=((CreateDatabaseBackupRequest)args[0]!).OperationId};
                    return creation.Task;
                case nameof(IManagementOperations.ReadOperationProgressAsync):
                    polled.TrySetResult();
                    return progress.Task;
                default:throw new InvalidOperationException(method);
            }
        };
        using var provider=new ServiceCollection().AddLogging().AddSingleton(operations)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestBackup? view=null;
            var output=await renderer.RenderComponentAsync<TestBackup>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestBackup>)(value=>view=value)},{"定義ID","db"},{"DB名","Sample"}
            }));
            string Screen()=>Html(output.ToHtmlString());
            var opening=view!.Run("表示切替時Async");
            if(scenario=="retry"){
                pending.SetException(new IOException("history offline"));
                await opening;
                Assert.Contains("history offline",Screen());
                await view.Run("読込Async");
            }else{
                var creating=view.Run("作成時Async");
                if(scenario is "cancel" or "completed"){
                    await view.Run("取消時");
                    if(scenario=="cancel"){latest=latest with{Id=Guid.NewGuid()};}
                    creation.SetCanceled();
                }else{
                    if(scenario=="progress"){await polled.Task.WaitAsync(TimeSpan.FromSeconds(10));}
                    creation.SetResult(latest);
                }
                try{await creating.WaitAsync(TimeSpan.FromSeconds(3));}
                finally{progress.TrySetCanceled();}
                if(scenario=="late-error"){pending.SetException(new IOException("history offline"));}
                else{pending.SetResult(new(null,null));}
                await opening;
                if(scenario=="cancel"){
                    Assert.Contains("結果を確認できません",Screen());
                    Assert.DoesNotContain("バックアップしています。",Screen());
                }else{
                    Assert.Contains("バックアップ完了",Screen());
                    Assert.DoesNotContain("結果を確認できません",Screen());
                }
            }
            Assert.DoesNotContain("history offline",Screen());
            Assert.Contains("current-folder",Screen());
        });
    }

    public sealed class TestBackup:Seamless.Management.Components.管理DBバックアップ{
        [Parameter]public Action<TestBackup> Capture{get;set;}=null!;
        private static readonly Type Backup=typeof(Seamless.Management.Components.管理DBバックアップ);
        protected override void OnInitialized(){
            Backup.GetProperty("共通時計",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(this,new Seamless.Management.Components.管理作業時計());
            this.Capture(this);
        }
        internal Task Run(string name){
            var method=Backup.GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!;
            return EventCallback.Factory.Create(this,()=>method.Invoke(this,null) as Task??Task.CompletedTask).InvokeAsync();
        }
    }

    internal interface SqlHistoryOperations:IManagementOperations,IGatewaySqlProcedureHistoryOperations{}
    [Theory]
    [InlineData("closed")]
    [InlineData("changed")]
    [InlineData("changed-error")]
    [InlineData("denied")]
    [InlineData("same")]
    public async Task SqlHistoryChangeStaysWithTheOriginalReader(string scenario){
        var operations=DispatchProxy.Create<SqlHistoryOperations,ReadOperations>();
        var pending=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads=0;
        CancellationToken token=default;
        ((ReadOperations)(object)operations).InvokeRead=(name,args)=>{
            switch(name){
                case nameof(IGatewaySqlProcedureHistoryOperations.ReadSqlProcedureHistoryAsync):
                    reads++;
                    return Task.FromResult(Array.Empty<SqlProcedureExecution>());
                case nameof(IGatewaySqlProcedureHistoryOperations.SetSqlHistoryReaderAsync):
                    token=(CancellationToken)args[1]!;
                    return pending.Task;
                default:throw new InvalidOperationException(name);
            }
        };
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IManagementOperations>(operations).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestSqlHistory view=null!;
            var output=await renderer.RenderComponentAsync<TestSqlHistory>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestSqlHistory>)(instance=>view=instance)},{"DBID","db"},{"閲覧権限を管理できるか",true}
            }));
            var type=typeof(Seamless.Management.Components.SQL実行履歴);
            const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
            type.GetField("認証元ID",flags)!.SetValue(view,Guid.NewGuid().ToString());
            var reader=type.GetField("利用者ID",flags)!;
            reader.SetValue(view,"first");
            var change=(Task)type.GetMethod("権限変更Async",flags)!.Invoke(view,[true])!;
            Assert.False(change.IsCompleted);
            if(scenario=="same"){
                await (Task)type.GetMethod("取得Async",flags)!.Invoke(view,null)!;
                Assert.Equal(1,reads);
            }
            if(scenario=="closed"){await renderer.DisposeAsync();Assert.True(token.IsCancellationRequested);}
            if(scenario.StartsWith("changed",StringComparison.Ordinal)){reader.SetValue(view,"second");}
            if(scenario is "changed-error" or "denied"){pending.SetException(new ManagementException("Permission","first denied"));}
            else{pending.SetResult(true);}
            await change;
            if(scenario=="closed"){Assert.Equal(1,reads);return;}
            await view.SetParametersAsync(ParameterView.Empty);
            var html=System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
            Assert.Equal(scenario=="denied",html.Contains("first denied",StringComparison.Ordinal));
            Assert.Equal(scenario=="same",html.Contains("閲覧権限を付与しました。",StringComparison.Ordinal));
            Assert.Equal(scenario is "changed-error" or "denied"?1:2,reads);
        });
    }
    public sealed class TestSqlHistory:Seamless.Management.Components.SQL実行履歴{
        [Parameter]public Action<TestSqlHistory> Capture{get;set;}=null!;
        protected override void OnInitialized(){base.OnInitialized();this.Capture(this);}
    }

    internal interface ExportOperations:IManagementOperations,IManagementExportOperations{}
    [Theory]
    [InlineData("changed")]
    [InlineData("omissions")]
    [InlineData("timeout")]
    [InlineData("closed")]
    [InlineData("registering")]
    [InlineData("register-change")]
    [InlineData("progress-blocked")]
    [InlineData("progress-network")]
    [InlineData("progress-disposed")]
    public async Task ExportKeepsPreviewAndDownloadWithTheirOwner(string scenario){
        var operations=DispatchProxy.Create<ExportOperations,ReadOperations>();
        var sessions=DispatchProxy.Create<IManagerBrowserSessions,ReadOperations>();
        ((ReadOperations)(object)sessions).InvokeRead=(name,_)=>name=="get_PathBase"?"/":null;
        using var downloads=new ManagerExportDownloads();
        using var script=new MemoryStream();
        var registering=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> Session(){
            registering.TrySetResult();
            return scenario is "registering" or "register-change"?session.Task:Task.FromResult<string?>("session");
        }
        var preview=new TaskCompletionSource<DatabaseExportPreview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result=new TaskCompletionSource<DatabaseExportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var polled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress=new TaskCompletionSource<OperationProgress?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls=new List<(string Token,bool Confirmed)>();
        ((ReadOperations)(object)operations).InvokeRead=(name,args)=>{
            switch(name){
                case nameof(IManagementExportOperations.PreviewExportAsync):return preview.Task;
                case nameof(IManagementExportOperations.ExportAsync):
                    calls.Add(((string)args[1]!, (bool)args[2]!));
                    return result.Task;
                case nameof(IManagementOperations.ReadOperationProgressAsync):
                    polled.TrySetResult();
                    if(scenario=="progress-blocked"){return progress.Task;}
                    if(scenario=="progress-disposed"){throw new ObjectDisposedException("progress");}
                    if(scenario=="progress-network"){return Task.FromException<OperationProgress?>(new System.Net.Http.HttpRequestException("status offline"));}
                    return Task.FromCanceled<OperationProgress?>(new CancellationToken(true));
                default:throw new InvalidOperationException(name);
            }
        };
        using var provider=new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>()
            .AddSingleton(new ManagerExportDownloadSession(downloads,sessions,Session)).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            TestExport? view=null;
            var output=await renderer.RenderComponentAsync<TestExport>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<TestExport>)(value=>view=value)},{"操作",operations},{"DB",new CatalogDatabase("db","Source","id",1,"hash",false)}
            }));
            view!.SelectFile();
            var checking=view.Run("下見時Async");
            if(scenario=="changed"){await view.Run("下見を消す");}
            DatabaseExportNotice[] notices=scenario=="omissions"?[new("OldView","not supported",true)]:[];
            preview.SetResult(new("token",["Orders"],notices,true));
            await checking;
            if(scenario=="changed"){
                Assert.DoesNotContain("Orders",output.ToHtmlString());
                return;
            }
            if(scenario=="omissions"){
                var old=view.Preview;
                TestExport.Confirm(old);
                preview=new(TaskCreationOptions.RunContinuationsAsynchronously);
                preview.SetResult(new("second",["Items"],[new("NewView","not supported",true)],true));
                await view.Run("下見時Async");
                var current=view.Preview;
                result.SetResult(new(new Dictionary<string,long>(),script));
                await view.Run("実行時Async",current);
                Assert.Empty(calls);
                TestExport.Confirm(current);
                await view.Run("実行時Async",old);
                Assert.Empty(calls);
                await view.Run("実行時Async",current);
                await view.Run("実行時Async",current);
                Assert.Equal(("second",true),Assert.Single(calls));
                Assert.Contains("/exports/",output.ToHtmlString());
                return;
            }
            var exporting=view.Run("実行時Async",view.Preview);
            if(scenario is "closed" or "registering" or "register-change"){
                if(scenario!="closed"){
                    result.SetResult(new(new Dictionary<string,long>(),script));
                    await registering.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                if(scenario=="register-change"){await view.Run("下見を消す");}
                else{await renderer.DisposeAsync();}
                using var newer=new MemoryStream();
                var ticket=downloads.Add("session","new.sql",newer);
                if(scenario!="closed"){session.SetResult("session");}
                else{result.SetResult(new(new Dictionary<string,long>(),script));}
                await exporting;
                if(scenario=="register-change"){Assert.DoesNotContain("/exports/",output.ToHtmlString());}
                Assert.False(script.CanRead);
                Assert.Same(newer,downloads.Take(ticket,"session")?.Stream);
                return;
            }
            await polled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(exporting.IsCompleted);
            result.SetResult(new(new Dictionary<string,long>{{"Orders",17}},script));
            try{await exporting.WaitAsync(TimeSpan.FromSeconds(3));}
            finally{progress.TrySetCanceled();}
            Assert.Equal(("token",false),Assert.Single(calls));
            Assert.Contains("/exports/",output.ToHtmlString());
            var url=view.DownloadUrl;
            await view.Run("取得を開始","/exports/obsolete");
            Assert.Contains(url,output.ToHtmlString());
            await view.Run("取得を開始",url);
            Assert.DoesNotContain("/exports/",output.ToHtmlString());
            Assert.Contains("再取得するには",System.Net.WebUtility.HtmlDecode(output.ToHtmlString()));
            Assert.Same(script,downloads.Take(Guid.Parse(url.Split('/')[^1]),"session")?.Stream);
        });
    }
    public sealed class TestExport:Seamless.Management.Components.DBエクスポート{
        [Parameter]public Action<TestExport> Capture{get;set;}=null!;
        protected override void OnInitialized(){base.OnInitialized();this.Capture(this);}
        private static readonly Type Export=typeof(Seamless.Management.Components.DBエクスポート);
        private const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
        internal void SelectFile(){
            var destination=Export.GetField("出力先",Private)!;
            destination.SetValue(this,Enum.Parse(destination.FieldType,"ファイル"));
        }
        internal string DownloadUrl=>(string)Export.GetField("ダウンロードURL",Private)!.GetValue(this)!;
        internal object Preview=>Export.GetField("下見",Private)!.GetValue(this)!;
        internal static void Confirm(object preview)=>preview.GetType().GetProperty("除外を確認したか",Private)!.SetValue(preview,true);
        internal Task Run(string name,params object[] args){
            var method=Export.GetMethod(name,Private)!;
            return EventCallback.Factory.Create(this,()=>method.Invoke(this,args) as Task??Task.CompletedTask).InvokeAsync();
        }
    }

    public sealed class TestImport:Seamless.Management.Components.外部DB取り込み{
        [Parameter]public Action<TestImport> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
        internal Task LoadHistory()=>base.OnAfterRenderAsync(true);
        private static readonly FieldInfo History=typeof(Seamless.Management.Components.外部DB取り込み).GetField("履歴選択",BindingFlags.Instance|BindingFlags.NonPublic)!;
        internal string SelectedHistory=>(string)History.GetValue(this)!;
        internal Task ChooseHistory(string index){History.SetValue(this,index);return this.Run("履歴を使う");}
        internal Task ChangeServer(string server){
            typeof(Seamless.Management.Components.外部DB取り込み).GetField("サーバー名",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(this,server);
            return this.Run("接続項目変更");
        }
        internal Task Run(string name,params object[] args){
            var method=typeof(Seamless.Management.Components.外部DB取り込み).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!;
            return EventCallback.Factory.Create(this,()=>method.Invoke(this,args) as Task??Task.CompletedTask).InvokeAsync();
        }
    }

    private static object AuditResponse(string name){
        var now=DateTimeOffset.UtcNow;
        return name switch{
            nameof(IManagementOperations.AuditEventsAsync)=>Task.FromResult(new AuditPage([new(Guid.NewGuid(),null,now,now,Guid.NewGuid(),"subject","DB","SensitiveRecord",AuditAction.Read,AuditOutcome.Succeeded,null,null,null,"OK")],1,2,true,1)),
            nameof(IManagementOperations.ReadSummariesAsync)=>Task.FromResult(new AuditReadPage([new(1,new(now,now,Guid.NewGuid(),"subject","DB","SensitiveRecord",null,null),1,now)],1,2,true,1)),
            nameof(IManagementOperations.ReadAuditStatusAsync)=>Task.FromResult(new AuditReadBufferStatus(Guid.NewGuid(),now,true,1,1,0,0,1,1,0,0,now,null,null,false,false)),
            nameof(IManagementOperations.AuditDeliveryStatusAsync)=>Task.FromResult(new AuditDeliveryPage([new(Guid.NewGuid(),"DB","SensitiveRecord","hash",false,false,1,0,now,null)],1,true,true,null)),
            _=>throw new InvalidOperationException(name)
        };
    }
    private static PlanDocument[] Plans(string method)=>[new(1,method,"1","source","body",[new("n","SourceOperator",method,[],null,"query.cs",0,1,[])],JsonSerializer.SerializeToElement(new{}))];
    private static ServiceProvider Provider(IManagementOperations operations)=>new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
    private static string Html(string value)=>System.Net.WebUtility.HtmlDecode(value);
    private static Task Mode(AuditView view,string mode){var type=typeof(AuditView).GetNestedType("監査種別",BindingFlags.NonPublic)!;return(Task)typeof(AuditView).GetMethod("表示変更時Async",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(view,[Enum.Parse(type,mode)])!;}
    private static ParameterView Parameters(string database,string definition,Action<TestPlan> capture)=>ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",capture},{"DB名",database},{"定義ID",definition}});
    public sealed class TestAudit:AuditView{
        [Parameter]public Action<TestAudit> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
    }
    public sealed class TestPlan:PlanView{
        [Parameter]public Action<TestPlan> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
    }
    public class ReadOperations:DispatchProxy{
        public Func<string,object?[],object?> InvokeRead=null!;
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>this.InvokeRead(method!.Name,args!);
    }
}
