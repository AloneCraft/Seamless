using System.Collections;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;
using Document=Seamless.Management.Components.文書状態;

namespace Management.Tests;

public sealed class MenuChangeReview{
    [Theory][InlineData("Published")][InlineData("Draft")][InlineData("Pending")]
    public async Task DatabaseDefinitionShowsOnlyActionsForItsCurrentState(string state){
        var definition=Designer.Empty("definition","ReviewDb");
        var published=definition with{Source=definition.Source with{Files=[..definition.Source.Files,new("Notes.cs","// second source file")]}};
        var draft=Designer.Apply(published,new("Items","",[new("Id","int",true)],[]));
        var db=new CatalogDatabase("db:first","ReviewDb",published.Id,1,new('A',64),false);
        var document=new Document(db,new(published,1,"owner",DateTimeOffset.UtcNow,db.ArtifactHash),
            state=="Draft"?new(draft,"owner",1,1,DateTimeOffset.UtcNow):null);
        if(state=="Pending"){document.未確定操作=new(published.Id,1,"preview",Guid.NewGuid());}
        var operations=DispatchProxy.Create<IManagementOperations,WorkspaceStartup.EmptyOperations>();
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>()
            .AddSingleton<IManagerBrowserSessions>(_=>new LocalBrowserSessions(Guid.NewGuid()))
            .AddSingleton(provider=>new ManagerStageReplaySession(new(null),provider.GetRequiredService<IManagerBrowserSessions>(),()=>Task.FromResult<string?>(null)))
            .BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var capture=(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value);
            var user=new UserInfo("owner",[new("*",ManagementPermission.All)],false);
            var result=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",capture},{"利用者",user}
            }));
            Field(workspace!,"操作受付中か",true);
            Field(workspace!,"DB一覧",new[]{db});
            Field(workspace!,"ソース操作できるか",true);
            Get<Dictionary<string,Document>>(workspace!,"文書一覧").Add(db.Id,document);
            Invoke(workspace!,"文書を選ぶ",db.Id);
            workspace!.Refresh();
            var html=System.Net.WebUtility.HtmlDecode(result.ToHtmlString());
            Assert.Contains("class=\"DB定義コード",html);
            Assert.DoesNotContain("<dt>ソースプロジェクト</dt>",html);
            Assert.Equal(state!="Published",html.Contains("class=\"変更操作欄\"",StringComparison.Ordinal));
            Assert.Equal(state=="Draft",html.Contains("class=\"適用操作\"",StringComparison.Ordinal));
            Assert.Equal(state=="Pending",html.Contains("class=\"適用結果照会\"",StringComparison.Ordinal));
            Assert.Contains("開発ソリューションを作成",html,StringComparison.Ordinal);
            Invoke(workspace!,"対象を文書で開く",new CatalogObject("Sample","Sample","","View","Row"){UsesRelation=true},"C#");
            workspace!.Refresh();
            Assert.DoesNotContain("開発ソリューションを作成",System.Net.WebUtility.HtmlDecode(result.ToHtmlString()),StringComparison.Ordinal);
        });
    }

    [Theory][InlineData("Success")][InlineData("OtherDocument")][InlineData("Failure")][InlineData("PhysicalView")]
    [InlineData("TableSource")][InlineData("TableData")][InlineData("SystemData")][InlineData("TableList")][InlineData("Schema")][InlineData("HistoricalPlan")][InlineData("Import")]
    [InlineData("ViewData")][InlineData("Relationship")][InlineData("QueryTab")][InlineData("EmptyQueryTab")][InlineData("QueuedNavigation")]
    public async Task AutomaticReviewKeepsTheSelectedDocumentAndReportsTheResult(string outcome){
        var published=Designer.Empty("definition","ReviewDb");
        var draft=Designer.Apply(published,new("Items","",[new("Id","int",true)],[]));
        var db=new CatalogDatabase("db:first","ReviewDb",published.Id,1,new('A',64),false);
        var document=new Document(db,new(published,1,"owner",DateTimeOffset.UtcNow,db.ArtifactHash),new(draft,"owner",1,1,DateTimeOffset.UtcNow));
        var operations=DispatchProxy.Create<IManagementOperations,ReviewOperations>();
        var fake=(ReviewOperations)(object)operations;
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var capture=(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value);
            var user=new UserInfo("owner",[new("*",ManagementPermission.All)],false);
            await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",capture},{"利用者",user}
            }));
            Assert.NotNull(workspace);
            Field(workspace,"DB一覧",new[]{db});
            Get<Dictionary<string,Document>>(workspace,"文書一覧").Add(db.Id,document);
            Invoke(workspace,"文書を選ぶ",db.Id);
            if(outcome=="ViewData"){Invoke(workspace,"対象を文書で開く",new CatalogObject("Lookup","Lookup","dbo","View","Row"),"データ");}
            else{Invoke(workspace,"対象を文書で開く",new CatalogObject("Calculation","Calculation","","ScalarFunction","int"),"C#");}
            var firstSelection=Get<string>(workspace,"選択作業文書ID");
            Assert.NotEqual(db.Id,firstSelection);

            if(outcome=="PhysicalView"){
                Field(workspace,"設定対応か",true);
                Field(workspace,"物理構成表示",true);
                Invoke(workspace,"表示中の下書きを検証");
                Assert.Empty(Get<IDictionary>(workspace,"自動検証一覧"));
                Assert.False(fake.Started.Task.IsCompleted);
                Field(workspace,"物理構成表示",false);
            }else if(outcome is "TableSource" or "TableData" or "SystemData" or "TableList" or "Schema" or "HistoricalPlan" or "Import" or "EmptyQueryTab"){
                switch(outcome){
                    case "TableSource":
                    case "TableData":
                        Invoke(workspace,"対象を文書で開く",new CatalogObject("Items","Items","","Table","Row"),outcome=="TableSource"?"C#":"データ");
                        break;
                    case "SystemData":
                        Invoke(workspace,"対象を文書で開く",new CatalogObject("Databases","Databases","system","SystemView",""),"データ");
                        break;
                    case "TableList":
                        Field(workspace,"選択作業文書ID","table-data:"+db.Id);
                        break;
                    case "Schema":
                        var schema=(対象文書状態)Invoke(workspace,"対象文書を取得",db.Id,null,"dbo",null)!;
                        Invoke(workspace,"作業文書を選ぶ",schema.ID);
                        break;
                    case "HistoricalPlan":
                        Invoke(workspace,"対象を文書で開く",new CatalogObject("Lookup","Lookup","dbo","View","Row"),"実行計画");
                        var view=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[Get<string>(workspace,"選択作業文書ID")];
                        view.履歴計画=new(draft.Id,"Lookup",1){HistoricalVersion=1};
                        break;
                    case "Import":
                        Field(workspace,"外部取り込み表示か",true);
                        break;
                    case "EmptyQueryTab":
                        Invoke(workspace,"文書を選ぶ",db.Id);
                        SelectCSharpTab(workspace,db.Id);
                        break;
                }
                Invoke(workspace,"表示中の下書きを検証");
                Assert.Empty(Get<IDictionary>(workspace,"自動検証一覧"));
                Assert.False(fake.Started.Task.IsCompleted);
                Field(workspace,"外部取り込み表示か",false);
                Invoke(workspace,"作業文書を選ぶ",firstSelection);
                Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[firstSelection].表示="C#";
            }else if(outcome is "Relationship" or "QueryTab"){
                var function=published with{Id="function",Kind=DefinitionKind.Query};
                var functionDraft=draft with{Id=function.Id,Kind=DefinitionKind.Query};
                var functionDocument=new Document(db,new(function,1,"owner",DateTimeOffset.UtcNow,db.ArtifactHash),new(functionDraft,"owner",1,1,DateTimeOffset.UtcNow));
                Get<Dictionary<string,Document>>(workspace,"関数定義文書").Add(function.Id,functionDocument);
                Invoke(workspace,"文書を選ぶ",db.Id);
                if(outcome=="Relationship"){Field(workspace,"選択作業文書ID","relationships:"+db.Id);}
                else{
                    Get<Dictionary<string,string>>(workspace,"CSharpクエリ本文")[db.Id]="1";
                    SelectCSharpTab(workspace,db.Id);
                }
                Invoke(workspace,"表示中の下書きを検証");
                var scheduled=Get<IDictionary>(workspace,"自動検証一覧");
                Assert.Same(document,Assert.Single(scheduled.Keys.Cast<Document>()));
                Invoke(workspace,"作業文書を選ぶ",firstSelection);
            }else if(outcome=="QueuedNavigation"){
                Invoke(workspace,"表示中の下書きを検証");
                var queued=Get<IDictionary>(workspace,"自動検証一覧")[document]!;
                var pending=(Task)queued.GetType().GetField("処理")!.GetValue(queued)!;
                Field(workspace,"外部取り込み表示か",true);
                await pending.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(fake.Started.Task.IsCompleted);
                Field(workspace,"外部取り込み表示か",false);
            }

            Invoke(workspace,"表示中の下書きを検証");
            var state=Get<IDictionary>(workspace,"自動検証一覧")[document]!;
            var review=(Task)state.GetType().GetField("処理")!.GetValue(state)!;
            await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(review.IsCompleted);
            var expected=firstSelection;
            if(outcome=="OtherDocument"){
                Invoke(workspace,"対象を文書で開く",new CatalogObject("Orders","Orders","","Table","Order"),"データ");
                expected=Get<string>(workspace,"選択作業文書ID");
                Assert.NotEqual(firstSelection,expected);
            }

            if(outcome=="Failure"){fake.Pending.SetException(new ManagementException("Validation","Expected rejection"));}
            else{fake.Pending.SetResult(new("preview",draft.Id,1,1,[],[],true,[]));}
            await review;
            Assert.Equal(expected,Get<string>(workspace,"選択作業文書ID"));
            var preview=Assert.IsType<ChangePreview>(document.プレビュー);
            Assert.Equal(outcome!="Failure",preview.CanApply);
            Invoke(workspace,"表示中の下書きを検証");
            Assert.Null(state.GetType().GetField("処理")!.GetValue(state));
            if(outcome=="Failure"){Assert.Contains(preview.Diagnostics,item=>item.Code=="Validation"&&item.Message=="Expected rejection");}
        });
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task ReopeningAnUnchangedQueryReusesPendingOrCompletedValidation(bool pending){
        var operations=DispatchProxy.Create<IManagementOperations,QueryValidationOperations>();
        var fake=(QueryValidationOperations)(object)operations;
        fake.HoldFirst=pending;
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>()
            .AddSingleton<IManagerBrowserSessions>(_=>new LocalBrowserSessions(Guid.NewGuid()))
            .AddSingleton(provider=>new ManagerStageReplaySession(new(null),provider.GetRequiredService<IManagerBrowserSessions>(),()=>Task.FromResult<string?>(null)))
            .BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var cache=new クエリ検証記録();
            var (component,initial)=Render();
            await fake.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if(pending){
                await component.ChangeViewAsync(false,1);
                var returning=component.ChangeViewAsync(true,1);
                await component.ChangeViewAsync(false,1);
                var (other,recreated)=Render();
                Assert.NotSame(component,other);
                fake.FirstResponse.SetResult(QueryValidationOperations.Diagnostic);
                await Task.WhenAll(initial.QuiescenceTask,returning,recreated.QuiescenceTask).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Contains("Probe diagnostic",recreated.ToHtmlString());
            }
            await initial.QuiescenceTask;
            Assert.Single(fake.Requests);
            await component.ChangeViewAsync(false,1);
            await component.ChangeViewAsync(true,1);
            Assert.Single(fake.Requests);
            await component.ChangeViewAsync(false,1);
            var (reopened,reopenedView)=Render();
            await reopenedView.QuiescenceTask;
            Assert.Contains("Probe diagnostic",reopenedView.ToHtmlString());
            Assert.NotSame(component,reopened);
            Assert.Single(fake.Requests);
            await reopened.ChangeViewAsync(true,2);
            await reopened.ChangeViewAsync(true,2,"2");
            Assert.Equal(new[]{(1L,"1"),(2L,"1"),(2L,"2")},fake.Requests.Select(request=>(request.ExpectedVersion,request.Code)));

            (QueryProbe Component,HtmlRootComponent View) Render(){
                QueryProbe? tab=null;
                RenderFragment child=builder=>{
                    builder.OpenComponent<QueryProbe>(0);
                    builder.AddComponentParameter(1,"Capture",(Action<QueryProbe>)(value=>tab=value));
                    builder.AddComponentParameter(2,"DB名","ReviewDb");
                    builder.AddComponentParameter(3,"公開版",1L);
                    builder.AddComponentParameter(4,"本文","1");
                    builder.AddComponentParameter(5,"表示中か",true);
                    builder.CloseComponent();
                };
                var result=renderer.BeginRenderingComponent<CascadingValue<クエリ検証記録>>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                    ["Value"]=cache,["IsFixed"]=true,["ChildContent"]=child
                }));
                return (Assert.IsType<QueryProbe>(tab),result);
            }
        });
    }

    public sealed class QueryProbe:CSharpクエリ{
        [Parameter]public Action<QueryProbe> Capture{get;set;}=default!;
        protected override void OnInitialized()=>this.Capture(this);
        public Task ChangeViewAsync(bool visible,long version,string? text=null){
            this.表示中か=visible;this.公開版=version;
            if(text is not null){this.本文=text;}
            return this.OnParametersSetAsync();
        }
    }

    public class QueryValidationOperations:WorkspaceStartup.EmptyOperations{
        public readonly List<AdHocQueryRequest> Requests=[];
        public readonly TaskCompletionSource FirstRequest=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<AdHocQueryResult> FirstResponse=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldFirst;
        internal static AdHocQueryResult Diagnostic=>new([new("Test","Probe diagnostic",Severity:"Warning")],null);
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name==nameof(IManagementOperations.ExecuteAdHocQueryAsync)){
                this.Requests.Add(Assert.IsType<AdHocQueryRequest>(args![0]));
                if(this.Requests.Count==1){
                    this.FirstRequest.SetResult();
                    if(this.HoldFirst){return this.FirstResponse.Task.WaitAsync((CancellationToken)args[1]!);}
                }
                return Task.FromResult(Diagnostic);
            }
            return base.Invoke(method,args);
        }
    }

    private const BindingFlags PrivateInstance=BindingFlags.Instance|BindingFlags.NonPublic;
    private static void SelectCSharpTab(管理ワークスペース workspace,string databaseId){
        var tab=typeof(管理ワークスペース).GetNestedType("DBタブ",BindingFlags.NonPublic)!;
        Invoke(workspace,"DB表示変更時",databaseId,Enum.Parse(tab,"CSharp"));
    }
    private static object? Invoke(object target,string name,params object?[] args)=>typeof(管理ワークスペース).GetMethod(name,PrivateInstance)!.Invoke(target,args);
    private static T Get<T>(object target,string name)=>(T)typeof(管理ワークスペース).GetField(name,PrivateInstance)!.GetValue(target)!;
    private static void Field(object target,string name,object value)=>typeof(管理ワークスペース).GetField(name,PrivateInstance)!.SetValue(target,value);

    [Fact]
    public async Task ImportedBuildWithUnchangedSourceOpensReviewFromTheQueryTab(){
        var operations=DispatchProxy.Create<IManagementOperations,ImportedReviewOperations>();
        var fake=(ImportedReviewOperations)(object)operations;
        var definition=fake.Published.Definition;
        var db=new CatalogDatabase("db:first","ReviewDb",definition.Id,1,fake.Published.ArtifactHash,false);
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>()
            .AddSingleton<IManagerBrowserSessions>(_=>new LocalBrowserSessions(Guid.NewGuid()))
            .AddSingleton(provider=>new ManagerStageReplaySession(new(null),provider.GetRequiredService<IManagerBrowserSessions>(),()=>Task.FromResult<string?>(null)))
            .BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var result=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value)},{"利用者",new UserInfo("owner",[new("*",ManagementPermission.All)],false)}
            }));
            Assert.NotNull(workspace);
            Field(workspace,"操作受付中か",true);
            Field(workspace,"スナップショット検証対応か",true);
            Field(workspace,"DB一覧",new[]{db});
            var documents=Get<Dictionary<string,Document>>(workspace,"文書一覧");
            documents.Add(db.Id,new(db,fake.Published,null));
            Invoke(workspace,"文書を選ぶ",db.Id);
            SelectCSharpTab(workspace,db.Id);
            var build=new SourceProjectBuild("project",definition.Id,3,1,definition.Hash(),definition.Source.Hash(),"db.dll","pe","pdb",Guid.NewGuid(),[]){BundleHash=new('B',64)};
            await (Task)Invoke(workspace,"ソース成果物取込後Async",new ImportedSourceBuild(build,DateTimeOffset.UtcNow))!;
            Invoke(workspace,"表示中の下書きを検証");
            var state=Get<IDictionary>(workspace,"自動検証一覧")[documents[db.Id]]!;
            var review=(Task)state.GetType().GetField("処理")!.GetValue(state)!;
            await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(build.BundleHash,fake.Request?.BundleHash);
            Assert.NotNull(fake.Request?.Snapshot);
            fake.Pending.SetResult(new("preview",definition.Id,3,1,[],[],true,[]){BundleHash=build.BundleHash});
            await review;
            workspace.Refresh();
            var html=System.Net.WebUtility.HtmlDecode(result.ToHtmlString());
            Assert.Contains(表示文言.取得("定義一致・成果物相違"),html);
            Assert.Contains(db.ArtifactHash,html);
            Assert.Contains(build.BundleHash,html);
            var apply=System.Text.RegularExpressions.Regex.Match(html,"<button[^>]*data-manager-clock-action=\"apply:definition\"[^>]*>");
            Assert.True(apply.Success);
            Assert.DoesNotContain("disabled",apply.Value);
        });
    }

    public class ImportedReviewOperations:ReviewOperations{
        internal readonly DefinitionVersion Published=new(Designer.Empty("definition","ReviewDb"),1,"owner",DateTimeOffset.UtcNow,new('A',64));
        internal DraftKey? Request;
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name==nameof(IManagementOperations.GetDraftAsync)){return Task.FromResult(new Draft(Published.Definition,"owner",3,1,DateTimeOffset.UtcNow));}
            if(method.Name==nameof(IManagementOperations.GetDefinitionAsync)){return Task.FromResult(Published);}
            if(method.Name==nameof(IManagementOperations.PreviewAsync)){this.Request=Assert.IsType<DraftKey>(args![0]);}
            return base.Invoke(method,args);
        }
    }

    public class ReviewOperations:WorkspaceStartup.EmptyOperations{
        public readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<ChangePreview> Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name==nameof(IManagementOperations.PreviewAsync)){
                Started.SetResult();
                return Pending.Task;
            }
            if(method.Name==nameof(IManagementOperations.CancelConfirmationAsync)){return Task.FromResult(true);}
            return base.Invoke(method,args);
        }
    }
}
