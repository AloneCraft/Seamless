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
    private static IServiceCollection RenderServices(IManagementOperations operations)=>
        new ServiceCollection().AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>()
            .AddSingleton<IManagerBrowserSessions>(_=>new LocalBrowserSessions(Guid.NewGuid()))
            .AddSingleton(provider=>new ManagerStageReplaySession(new(null),provider.GetRequiredService<IManagerBrowserSessions>(),()=>Task.FromResult<string?>(null)));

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
        using var services=RenderServices(operations).BuildServiceProvider();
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

    private sealed class Editors:IComponentActivator{
        private readonly List<コードエディター> editors=[];
        public IComponent CreateInstance(Type componentType){
            var component=(IComponent)Activator.CreateInstance(componentType,true)!;
            if(component is コードエディター editor){this.editors.Add(editor);}
            return component;
        }
        internal コードエディター Sql=>this.editors.Last(editor=>editor.ラベル=="SQL クエリ");
    }
    [Fact]public async Task SwitchingDatabasesPreservesEachSqlInputWithoutSharingIt(){
        var operations=DispatchProxy.Create<IManagementOperations,WorkspaceStartup.EmptyOperations>();
        var editors=new Editors();
        using var services=RenderServices(operations).AddSingleton<IComponentActivator>(editors).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? captured=null;
            await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<WorkspaceStartup.TestWorkspace>)(value=>captured=value)},
                {"利用者",new UserInfo("owner",[new("*",ManagementPermission.All)],false)}
            }));
            var workspace=captured!;
            Field(workspace,"操作受付中か",true);
            var databases=new[]{new CatalogDatabase("db:a","Alpha","a",1,new('A',64),false),new("db:b","Beta","b",1,new('B',64),false)};
            Field(workspace,"DB一覧",databases);
            foreach(var db in databases){
                Get<Dictionary<string,Document>>(workspace,"文書一覧").Add(db.Id,new(db,new(Designer.Empty(db.DefinitionId,db.Name),1,"owner",DateTimeOffset.UtcNow,db.ArtifactHash),null));
            }
            コードエディター Open(int index){
                var id=databases[index].Id;
                Invoke(workspace,"文書を選ぶ",id);
                var tab=typeof(管理ワークスペース).GetNestedType("DBタブ",BindingFlags.NonPublic)!;
                Invoke(workspace,"DB表示変更時",id,Enum.Parse(tab,"SQL"));
                workspace.Refresh();
                return editors.Sql;
            }
            const string first="SELECT N'日本語' AS [名前]\n-- 編集中";
            await Open(0).値変更時.InvokeAsync(first);
            var second=Open(1);
            Assert.Equal("",second.値);
            await second.値変更時.InvokeAsync("SELECT 2");
            Assert.Equal(first,Open(0).値);
            Assert.Equal("SELECT 2",Open(1).値);
            var previous=editors.Sql;
            var replacement=databases[1] with{DefinitionId="new-definition"};
            Invoke(workspace,"DB文書を外す",databases[1]);
            databases[1]=replacement;
            Get<Dictionary<string,Document>>(workspace,"文書一覧").Add(replacement.Id,new(replacement,new(Designer.Empty(replacement.DefinitionId,replacement.Name),1,"owner",DateTimeOffset.UtcNow,replacement.ArtifactHash),null));
            Assert.Equal("",Open(1).値);
            await previous.値変更時.InvokeAsync("SELECT 3");
            Assert.Equal("",Open(1).値);
            Assert.Equal(first,Open(0).値);
        });
    }
    private sealed class GeneratedFiles:I生成ソース取得{
        public Task<GeneratedSourceFile[]> 取得Async(SourceSnapshot source,CancellationToken cancellationToken)=>
            Task.FromResult<GeneratedSourceFile[]>([new("Generator","GeneratedOnly.g.cs","// generated")]);
    }

    [Fact]
    public async Task GeneratedFilesDisappearWhenTheOpenDraftChanges(){
        var definition=Designer.EmptyManagedDatabase("definition","ReviewDb");
        var db=new CatalogDatabase("db:first","ReviewDb",definition.Id,1,new('A',64),false);
        var document=new Document(db,new(definition,1,"owner",DateTimeOffset.UtcNow,db.ArtifactHash),null);
        var operations=DispatchProxy.Create<IManagementOperations,WorkspaceStartup.EmptyOperations>();
        using var services=RenderServices(operations).AddSingleton<I生成ソース取得,GeneratedFiles>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var capture=(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value);
            var user=new UserInfo("owner",[new("*",ManagementPermission.All)],false);
            var result=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",capture},{"利用者",user}
            }));
            Assert.NotNull(workspace);
            Field(workspace,"操作受付中か",true);
            Field(workspace,"DB一覧",new[]{db});
            Get<Dictionary<string,Document>>(workspace,"文書一覧").Add(db.Id,document);
            Invoke(workspace,"文書を選ぶ",db.Id);
            workspace.Refresh();
            Assert.Contains("生成コードを表示",System.Net.WebUtility.HtmlDecode(result.ToHtmlString()));
            var switching=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Field(workspace,"DB行選択",switching.Task);
            await (Task)Invoke(workspace,"定義の生成コード表示時Async",db.Id)!;
            Assert.DoesNotContain("GeneratedOnly.g.cs",result.ToHtmlString());
            switching.SetResult();
            await (Task)Invoke(workspace,"定義の生成コード表示時Async",db.Id)!;
            Assert.Contains("GeneratedOnly.g.cs",result.ToHtmlString());
            document.定義=Designer.AddSchema(definition,"Latest");
            workspace.Refresh();
            var html=System.Net.WebUtility.HtmlDecode(result.ToHtmlString());
            Assert.DoesNotContain("GeneratedOnly.g.cs",html);
            Assert.Contains("生成コードを開き直してください",html);
        });
    }

    [Theory][InlineData("Success")][InlineData("OtherDocument")][InlineData("Failure")][InlineData("PhysicalView")]
    [InlineData("TableSource")][InlineData("TableData")][InlineData("SystemData")][InlineData("TableList")][InlineData("Schema")][InlineData("HistoricalPlan")][InlineData("Import")]
    [InlineData("ViewData")][InlineData("Relationship")][InlineData("QueryTab")][InlineData("EmptyQueryTab")][InlineData("QueuedNavigation")][InlineData("Save")][InlineData("Reedit")][InlineData("Revert")][InlineData("EditBack")][InlineData("Rename")][InlineData("Expand")]
    public async Task AutomaticReviewKeepsTheSelectedDocumentAndReportsTheResult(string outcome){
        var published=Designer.Empty("definition","ReviewDb");
        var draft=Designer.Apply(published,new("Items","",[new("Id","int",true)],[]));
        var db=new CatalogDatabase("db:first","ReviewDb",published.Id,1,new('A',64),false);
        var document=new Document(db,new(published,1,"owner",DateTimeOffset.UtcNow,db.ArtifactHash),new(draft,"owner",1,1,DateTimeOffset.UtcNow));
        if(outcome=="Rename"){
            document.管理ソースの下書きを反映(new(draft,"owner",1,1,DateTimeOffset.UtcNow){
                QueryRenames=[new("Lookup","Lookup","Renamed",QueryDraftRenamePart.Query)]
            });
        }
        var operations=DispatchProxy.Create<IManagementOperations,ReviewOperations>();
        var fake=(ReviewOperations)(object)operations;
        fake.SimulateLateFailure=outcome=="EditBack";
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
                    ((DBクエリ入力)Invoke(workspace,"クエリ入力を取得",db.Id)!).CSharp="1";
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
            if(outcome is "Reedit" or "Revert" or "EditBack" or "Rename"){
                Invoke(workspace,"表示中の下書きを検証");
                Assert.False(fake.PreviewCancelled);
                if(outcome=="Rename"){
                    var names=document.保管する問い合わせ改名!;
                    names[0]=names[0] with{After="Latest"};
                }else{document.定義=outcome=="Revert"?published:Designer.AddSchema(draft,"Latest");}
                Invoke(workspace,"表示中の下書きを検証");
                Assert.True(fake.PreviewCancelled);
                if(outcome=="EditBack"){
                    document.定義=draft;
                    Invoke(workspace,"表示中の下書きを検証");
                    fake.Pending.SetException(new IOException("obsolete"));
                }
                await review;
                Assert.Null(document.プレビュー);
                Assert.Equal(firstSelection,Get<string>(workspace,"選択作業文書ID"));
                return;
            }
            if(outcome=="Expand"){
                Field(workspace,"カタログ版","v1");
                await (Task)Invoke(workspace,"DBツリー開閉時Async",db.Id,true)!;
                Assert.True(fake.CancelledBeforeCatalog);
                await review;
                Assert.Null(document.プレビュー);
                Assert.Equal(firstSelection,Get<string>(workspace,"選択作業文書ID"));
                return;
            }
            if(outcome=="Save"){
                await (Task)Invoke(workspace,"下書きを保管Async",document)!;
                Assert.True(fake.CancelledBeforeSave);
                await review;
                Assert.Equal(2,document.下書き版);
                Assert.Null(document.プレビュー);
                Assert.Equal(firstSelection,Get<string>(workspace,"選択作業文書ID"));
                return;
            }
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
        using var services=RenderServices(operations).BuildServiceProvider();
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

    [Fact]
    public void EditorOffsetsFollowNormalizedTextAtEveryUtf16Boundary(){
        const string text="あ\r\n\r\n😀\rX\n\u0085\u2028\u2029";
        for(var i=0;i<=text.Length;i++){
            Assert.Equal(text[..i].ReplaceLineEndings("\n").Length,コードエディター.表示長(text.AsSpan(0,i)));
        }
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task QueryDiagnosticsOnlyShowLinesInTheCurrentSource(bool relational){
        var operations=DispatchProxy.Create<IManagementOperations,QueryValidationOperations>();
        var fake=(QueryValidationOperations)(object)operations;
        fake.HoldFirst=true;
        var code=new string(' ',32768)+(relational?"顧客":"1")+"\r\n";
        var path=relational?"Query.rel":"Query.cs";
        fake.FirstResponse.SetResult(new([
            new("Local","End of input",path,code.Length),
            new("Other","Definition diagnostic","Schema.cs",code.Length),
            new("Outside","Invalid offset",path,code.Length+1),
            new("Unknown","No location")
        ],null));
        using var services=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            QueryProbe? tab=null;
            var view=await renderer.RenderComponentAsync<QueryProbe>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["Capture"]=(Action<QueryProbe>)(value=>tab=value),["DB名"]="ReviewDb",["公開版"]=1L,
                ["本文"]=code,["表示中か"]=true,["RELか"]=relational
            }));
            if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_DIAGNOSTICS")=="1"){
                for(var round=0;round<6;round++){
                    var gen0=GC.CollectionCount(0);var gen1=GC.CollectionCount(1);var gen2=GC.CollectionCount(2);
                    var pause=GC.GetTotalPauseDuration();
                    var start=System.Diagnostics.Stopwatch.GetTimestamp();
                    var bytes=GC.GetTotalAllocatedBytes(true);
                    for(var index=0;index<100;index++){await tab!.SetParametersAsync(ParameterView.Empty);}
                    bytes=GC.GetTotalAllocatedBytes(true)-bytes;
                    Console.WriteLine($"Diagnostics {path} {round} {bytes} {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} {GC.CollectionCount(0)-gen0}/{GC.CollectionCount(1)-gen1}/{GC.CollectionCount(2)-gen2} {(GC.GetTotalPauseDuration()-pause).TotalMilliseconds:F3}");
                }
            }
            Assert.Single(fake.Requests);
            var html=System.Net.WebUtility.HtmlDecode(view.ToHtmlString());
            Assert.Contains("Schema.cs",html);
            Assert.Contains("Invalid offset",html);
            Assert.Contains("No location",html);
            Assert.Contains($"data-diagnostic-start=\"{code.Length-1}\"",html);
            var line=表示文言.取得("{0} 行目",2);
            Assert.Equal(2,html.Split(line).Length-1);
            Assert.DoesNotContain(表示文言.取得("{0} 行目",1),html);
        });
    }

    [Fact]
    public async Task MemberFixIsOfferedOnlyForTheEditorsOwnDiagnostic(){
        var operations=DispatchProxy.Create<IManagementOperations,QueryValidationOperations>();
        var fake=(QueryValidationOperations)(object)operations;
        fake.HoldFirst=true;
        fake.FirstResponse.SetResult(new([
            new("CS1061","Query member","Query.cs",2,3),
            new("CS1061","Definition member","Schema.cs",2,3)
        ],null));
        using var services=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var view=await renderer.RenderComponentAsync<CSharpクエリ>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["DB名"]="ReviewDb",["公開版"]=1L,["定義"]=Designer.Empty("definition","ReviewDb"),["本文"]="q.Bad",["表示中か"]=true
            }));
            var html=System.Net.WebUtility.HtmlDecode(view.ToHtmlString());
            Assert.Contains("Definition member",html);
            Assert.Contains("Query member",html);
            Assert.Equal(1,html.Split(表示文言.取得("修正候補を確認")).Length-1);
        });
    }

    [Theory]
    [InlineData("\"#region sample\"",true,false)]
    [InlineData("1 // #pragma warning disable",true,false)]
    [InlineData("123l",true,false)]
    [InlineData("123l;",false,true)]
    [InlineData("return 123l;",false,false)]
    [InlineData("1 + 2 // comment",true,false)]
    [InlineData("1 + 2; // comment",false,true)]
    public void QuerySyntaxClassifiesValidInputEvenWithWarnings(string code,bool expression,bool statement){
        var parsed=NativeRuntime.ParseAdHocSyntax(code);
        Assert.Empty(parsed.Diagnostics);
        Assert.Equal((expression,statement),(parsed.ExpressionOnly,parsed.ExpressionStatement));
    }

    [Theory]
    [InlineData("#if true\n1\n#endif")]
    [InlineData("return 1;\n#pragma warning disable")]
    [InlineData("1\n#region sample\n#endregion")]
    public void QuerySyntaxRejectsDirectivesInEitherForm(string code){
        Assert.Equal("QuerySyntax",Assert.Single(NativeRuntime.ParseAdHocSyntax(code).Diagnostics).Code);
    }

    [Fact]
    public async Task QueryEditingReplacesSyntaxErrorsAsTheInputChanges(){
        var operations=DispatchProxy.Create<IManagementOperations,QueryValidationOperations>();
        using var services=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            QueryProbe? tab=null;
            var view=await renderer.RenderComponentAsync<QueryProbe>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["Capture"]=(Action<QueryProbe>)(value=>tab=value),["DB名"]="ReviewDb",["公開版"]=1L,
                ["定義"]=Designer.Empty("definition","ReviewDb"),["下書きありか"]=true,["本文"]="1+",["表示中か"]=true
            }));
            Assert.Contains("data-diagnostic-start",view.ToHtmlString());
            async Task Edit(string text)=>await tab!.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"本文",text}}));
            await Edit("1+2");
            Assert.DoesNotContain("data-diagnostic-start",view.ToHtmlString());
            await Edit("return 1+;");
            Assert.Contains("data-diagnostic-start",view.ToHtmlString());
            await Edit("return 1+2;");
            Assert.DoesNotContain("data-diagnostic-start",view.ToHtmlString());
            if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_QUERY_EDIT")=="1"){
                var prefix="new[]{"+string.Join(",",Enumerable.Range(0,256))+"}.Where(x=>x>";
                var inputs=Enumerable.Range(0,100).Select(i=>prefix+i+").ToArray()").ToArray();
                using var process=System.Diagnostics.Process.GetCurrentProcess();
                for(var round=0;round<6;round++){
                    var gen0=GC.CollectionCount(0);var gen1=GC.CollectionCount(1);var gen2=GC.CollectionCount(2);
                    var pause=GC.GetTotalPauseDuration();
                    var cpu=process.TotalProcessorTime;
                    var start=System.Diagnostics.Stopwatch.GetTimestamp();
                    var bytes=GC.GetTotalAllocatedBytes(true);
                    foreach(var input in inputs){await Edit(input);}
                    bytes=GC.GetTotalAllocatedBytes(true)-bytes;
                    var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(start);
                    process.Refresh();
                    Console.WriteLine($"Edit {round} {bytes} {elapsed.TotalMilliseconds:F3} {(process.TotalProcessorTime-cpu).TotalMilliseconds:F3} {GC.CollectionCount(0)-gen0}/{GC.CollectionCount(1)-gen1}/{GC.CollectionCount(2)-gen2} {(GC.GetTotalPauseDuration()-pause).TotalMilliseconds:F3} {process.PeakWorkingSet64}");
                }
            }
            Assert.Empty(((QueryValidationOperations)(object)operations).Requests);
        });
    }

    [Fact]
    public async Task SwitchingQueryLanguagesSharesOnlyTheSameInputsPendingAndCompletedValidation(){
        var operations=DispatchProxy.Create<IManagementOperations,QueryValidationOperations>();
        var fake=(QueryValidationOperations)(object)operations;
        fake.HoldFirst=true;
        var cache=new クエリ検証記録();
        var code=new AdHocQueryRequest("ReviewDb",1,"1",true);
        var rel=code with{IsRelational=true};
        var pending=cache.検証Async(code,operations);
        var completed=cache.検証Async(rel,operations);
        await completed;
        var returning=cache.検証Async(code,operations);
        fake.FirstResponse.SetResult(QueryValidationOperations.Diagnostic);
        await Task.WhenAll(pending,returning);
        Assert.Same(pending,returning);
        Assert.Same(completed,cache.検証Async(rel,operations));
        Assert.Equal(2,fake.Requests.Count);
        await cache.検証Async(rel with{ExpectedVersion=2},operations);
        Assert.Null(cache.送信済み(code));
    }

    [Fact]
    public async Task ReplayTargetFollowsQueryTextVersionAndDefinition(){
        var operations=DispatchProxy.Create<IManagementOperations,QueryValidationOperations>();
        using var services=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            QueryProbe? tab=null;
            await renderer.RenderComponentAsync<QueryProbe>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["Capture"]=(Action<QueryProbe>)(value=>tab=value),["DB名"]="ReviewDb",["公開版"]=1L,
                ["定義"]=Designer.Empty("first","ReviewDb"),["本文"]="1+",["表示中か"]=true
            }));
            var target=typeof(CSharpクエリ).GetProperty("再生の保存対象",BindingFlags.NonPublic|BindingFlags.Instance)!;
            StageReplayTarget Read()=>Assert.IsType<StageReplayTarget>(target.GetValue(tab));
            var first=Read();
            await tab!.ChangeViewAsync(false,1);
            Assert.Null(target.GetValue(tab));
            await tab.ChangeViewAsync(true,1);
            Assert.Equal(first,Read());
            await tab.ChangeViewAsync(true,1,"2+");
            Assert.Equal(first with{SourceHash=StageReplayTarget.HashSource("2+")},Read());
            await tab.ChangeViewAsync(true,2);
            Assert.Equal(2,Read().PublishedVersion);
            await tab.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"定義",Designer.Empty("second","ReviewDb")}}));
            Assert.Equal("second",Read().DefinitionId);
        });
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task LeavingQueryBeforeAutomaticValidationDefersTheRequestUntilReturn(bool relational){
        var operations=DispatchProxy.Create<IManagementOperations,QueryValidationOperations>();
        var fake=(QueryValidationOperations)(object)operations;
        using var services=PublishedMetadataDocuments.RenderServices(operations);
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            QueryProbe? tab=null;
            var view=renderer.BeginRenderingComponent<QueryProbe>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["Capture"]=(Action<QueryProbe>)(value=>tab=value),["DB名"]="ReviewDb",["公開版"]=1L,
                ["本文"]=relational?"顧客":"1",["表示中か"]=true,["RELか"]=relational
            }));
            await tab!.ChangeViewAsync(false,1);
            await view.QuiescenceTask;
            Assert.Empty(fake.Requests);
            await tab.ChangeViewAsync(true,1);
            Assert.Equal(relational,Assert.Single(fake.Requests).IsRelational);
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
        using var services=RenderServices(operations).BuildServiceProvider();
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
        private CancellationToken preview;
        internal bool SimulateLateFailure;
        internal bool PreviewCancelled=>this.preview.IsCancellationRequested;
        internal bool CancelledBeforeCatalog;
        internal bool CancelledBeforeSave;
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            if(method!.Name==nameof(IManagementOperations.PreviewAsync)){
                this.preview=(CancellationToken)args![1]!;
                Started.SetResult();
                return this.SimulateLateFailure?Pending.Task:Pending.Task.WaitAsync(this.preview);
            }
            if(method.Name==nameof(IManagementOperations.DatabasesAsync)){
                this.CancelledBeforeCatalog=this.preview.IsCancellationRequested;
                return Task.FromResult(new CatalogPage<CatalogDatabase>([],0,false,"v1"));
            }
            if(method.Name==nameof(IManagementOperations.SaveDraftAsync)){
                this.CancelledBeforeSave=this.preview.IsCancellationRequested;
                var request=Assert.IsType<SaveDraftRequest>(args![0]);
                return Task.FromResult(new Draft(request.Definition,"owner",request.ExpectedRevision+1,request.BaseVersion,DateTimeOffset.UtcNow));
            }
            if(method.Name==nameof(IManagementOperations.CancelConfirmationAsync)){return Task.FromResult(true);}
            return base.Invoke(method,args);
        }
    }
}
