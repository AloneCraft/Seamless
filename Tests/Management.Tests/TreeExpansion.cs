using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management;
using Seamless.Management.Components;
using Document=Seamless.Management.Components.文書状態;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class TreeExpansion{
    [Fact]public async Task RootClassificationsKeepTheirScopeAndASchemaUsesTheSharedCSharpPanel(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        var database=new CatalogDatabase("first","first","first",1,"",false);
        var definition=Designer.AddSchema(Designer.Empty(database.DefinitionId,database.Name),"Sales");
        definition=Designer.Apply(definition,new("Invoices","Sales",[new("Id","int",true)],[]));
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var output=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["Capture"]=(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value),
                ["利用者"]=new UserInfo("owner",[new("*",ManagementPermission.All)],false)
            }));
            Assert.NotNull(workspace);
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var type=typeof(管理ワークスペース);
            type.GetField("操作受付中か",flags)!.SetValue(workspace,true);
            type.GetField("DB一覧",flags)!.SetValue(workspace,new[]{database});
            var documents=(Dictionary<string,Document>)type.GetField("文書一覧",flags)!.GetValue(workspace)!;
            documents.Add(database.Id,new(database,Version(database.Id) with{Definition=definition},null));
            var select=(Task)type.GetMethod("ツリー分類選択時Async",flags)!
                .Invoke(workspace,[database.Id,"","Table"])!;
            await select;
            workspace.Refresh();
            Assert.Contains("DB 直下にテーブルはありません。",System.Net.WebUtility.HtmlDecode(output.ToHtmlString()));
            await (Task)type.GetMethod("ツリースキーマ選択時",flags)!
                .Invoke(workspace,[database.Id,"Sales"])!;
            workspace.Refresh();
            var html=System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
            Assert.Contains("aria-selected=\"true\" aria-controls=\"schema-source\"",html);
            Assert.Contains("id=\"schema-source\" role=\"tabpanel\" aria-label=\"C#\"",html);
            Assert.Contains("class=\"比較エディター\"",html);
            Assert.Contains("Schemas/Sales.cs",html);
        });
    }

    [Theory][InlineData(true,false)][InlineData(false,false)][InlineData(true,true)]
    public async Task SchemaGroupDisplaysDraftCodeOnlyWithSourcePermission(bool canReadSource,bool empty){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        var database=new CatalogDatabase("first","first","first",1,"",false);
        var published=Designer.Empty(database.DefinitionId,database.Name);
        if(!empty){published=Designer.AddSchema(published,"Sales");}
        var draft=empty?published:Designer.AddSchema(published,"DraftOnly");
        var user=new UserInfo("owner",[new("*",canReadSource?ManagementPermission.All:ManagementPermission.View)],false);
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var output=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value)},{"利用者",user}
            }));
            Assert.NotNull(workspace);
            var workspaceType=typeof(管理ワークスペース);
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            workspaceType.GetField("操作受付中か",flags)!.SetValue(workspace,true);
            workspaceType.GetField("DB一覧",flags)!.SetValue(workspace,new[]{database});
            var document=new Document(database,Version(database.Id) with{Definition=published},null);
            document.下書き定義を変更(draft);
            var documents=(Dictionary<string,Document>)workspaceType.GetField("文書一覧",flags)!.GetValue(workspace)!;
            documents.Add(database.Id,document);
            await (Task)workspaceType.GetMethod("ツリー分類選択時Async",flags)!.Invoke(workspace,[database.Id,"",ツリー展開状態.スキーマ分類])!;
            workspace.Refresh();
            var html=System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
            if(empty){
                Assert.Contains("スキーマがありません。",html);
                Assert.DoesNotContain("<textarea",html);
            }else if(canReadSource){
                Assert.Contains("aria-label=\"スキーマ一覧の C#\"",html);
                Assert.Contains("Schemas/DraftOnly.cs",html);
                Assert.Contains("class=\"比較エディター\"",html);
                Assert.Contains("data-比較コードコピー=\"a\"",html);
                Assert.Contains("data-比較コードコピー=\"b\"",html);
                Assert.DoesNotContain("class=\"テキストボタン\">Sales</button>",html);
            }else{
                Assert.Contains("この DB の C# ソースを閲覧する権限がありません。",html);
                Assert.DoesNotContain("global::first.Schemas.DraftOnly DraftOnly",html);
                Assert.DoesNotContain("aria-label=\"スキーマ一覧の C#\"",html);
            }
        });
    }

    [Fact]public async Task DraftFunctionMarksOnlyItsBranchAndClearsWhenTheChangeIsUndone(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        var fake=(TreeOperations)(object)operations;
        var database=new CatalogDatabase("first","first","first",1,"",false);
        var published=Designer.AddSchema(Designer.Empty(database.DefinitionId,database.Name),"Sales");
        published=Designer.ApplyQuery(published,new("PublishedView","Sales",DatabaseQueryKind.View,[new("Id","int",false)],[],"int","return [];"));
        var draft=Designer.ApplyQuery(published,new("f","Sales",DatabaseQueryKind.ScalarFunction,[],[],"int","return default;"));
        fake.Databases=new([],0,false,"catalog");
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? rendered=null;
            var output=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<WorkspaceStartup.TestWorkspace>)(value=>rendered=value)},
                {"利用者",new UserInfo("owner",[new("*",ManagementPermission.All)],false)}
            }));
            var workspace=Assert.IsType<WorkspaceStartup.TestWorkspace>(rendered);
            var workspaceType=typeof(管理ワークスペース);
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            workspaceType.GetField("操作受付中か",flags)!.SetValue(workspace,true);
            workspaceType.GetField("DB一覧",flags)!.SetValue(workspace,new[]{database});
            var document=new Document(database,Version(database.Id) with{Definition=published},null);
            document.下書き定義を変更(draft);
            var documents=(Dictionary<string,Document>)workspaceType.GetField("文書一覧",flags)!.GetValue(workspace)!;
            documents.Add(database.Id,document);
            var state=(ツリー展開状態)workspaceType.GetMethod("DBツリー状態",flags)!.Invoke(workspace,[database.Id])!;
            state.展開中か=true;
            state.分類を開閉("",ツリー展開状態.スキーマ分類,true);
            state.スキーマを開閉("Sales",true);
            state.分類を開閉("Sales","Function",true);
            workspace.Refresh();

            var html=System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
            var function=Assert.Single(Designer.Objects(draft),item=>item.Name=="f");
            string[] branch=["databases",database.Id,"group:"+ツリー展開状態.スキーマ分類+":","schema:Sales","group:Function:Sales","query:"+function.Id];
            static string Row(string html,string id){
                var start=html.IndexOf("data-対象-id=\""+id+"\"",StringComparison.Ordinal);
                Assert.True(start>=0,id);
                return html[start..html.IndexOf("</div>",start,StringComparison.Ordinal)];
            }
            foreach(var id in branch){
                var row=Row(html,id);
                Assert.Contains("data-操作アイコン=\"未適用\"",row);
                Assert.Contains("title=\""+表示文言.取得("下書きの定義 · 稼働DBへ未適用")+"\"",row);
            }
            Assert.DoesNotContain("ツリー未適用",Row(html,"group:View:Sales"));
            state.スキーマを開閉("Sales",false);
            workspace.Refresh();
            html=System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
            Assert.Contains("ツリー未適用",Row(html,"schema:Sales"));

            Assert.True(document.下書き履歴を移動(true));
            workspace.Refresh();
            html=System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
            foreach(var id in branch[..^1]){
                Assert.DoesNotContain("ツリー未適用",Row(html,id));
            }
            Assert.DoesNotContain("data-対象-id=\"query:"+function.Id+"\"",html);
        });
    }
    [Fact]public async Task ReopeningAReplacedDefinitionReadsTheNewBody(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        fake.Read=id=>Task.FromResult(Version(id));
        await using var workspace=Workspace(operations);
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        Set(workspace,"カタログ版","old");
        fake.Databases=new([new("first","first","replacement",1,"",false)],0,false,"new");
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        Assert.Contains("選び直",Get<string>(workspace,"案内"));
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        Assert.Equal("replacement",Get<Dictionary<string,Document>>(workspace,"文書一覧")["first"].定義.Id);
    }
    [Fact]public async Task RefreshRemovesMissingDatabaseButKeepsOpenDocumentOnLaterPage(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        fake.Read=id=>Task.FromResult(Version(id));
        await using var workspace=Workspace(operations);
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        await(Task)Invoke(workspace,"DBを開く時Async","second")!;
        var documents=Get<Dictionary<string,Document>>(workspace,"文書一覧");var second=documents["second"];
        fake.Page=(cursor,version)=>Task.FromResult(cursor==0
            ?new CatalogPage<CatalogDatabase>([new("other","other","other",1,"",false)],1,true,"new")
            :new CatalogPage<CatalogDatabase>([second.DB],2,false,"new"));
        await(Task)Invoke(workspace,"更新Async")!;
        Assert.Equal(new[]{"other","second"},Get<CatalogDatabase[]>(workspace,"DB一覧").Select(db=>db.Id));
        Assert.Same(second,Assert.Single(documents).Value);Assert.Equal("second",Get<string>(workspace,"選択DBID"));
    }
    [Theory,InlineData("timeout"),InlineData("network"),InlineData("obsolete")]
    public async Task FirstUnpublishedReadCanRecoverWithoutReopeningTheWorkspace(string failure){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        Set(workspace,"DB一括適用対応か",true);
        fake.Databases=new(Get<CatalogDatabase[]>(workspace,"DB一覧"),0,false,"v1");
        var pending=new TaskCompletionSource<Page<DraftSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Unpublished=pending.Task;
        var initial=(Task)Invoke(workspace,"初回未公開DBを読むAsync")!;
        Set(workspace,"初回未公開DB読込",initial);
        fake.Unpublished=Task.FromResult(new Page<DraftSummary>([new(new("draft","draft",DefinitionKind.Database,"","",false),1,0,DateTimeOffset.UtcNow)],0,false));
        if(failure=="obsolete"){await(Task)Invoke(workspace,"未公開DBを読むAsync")!;}
        pending.SetException(failure switch{
            "timeout"=>new TimeoutException("timeout"),
            "network"=>new System.Net.Http.HttpRequestException("network"),
            _=>(Exception)new IOException("obsolete")
        });
        await initial;
        if(failure!="obsolete"){
            Assert.Equal(failure,Get<string>(workspace,"未公開DB読込エラー"));
            await(Task)Invoke(workspace,"更新Async")!;
        }
        Assert.Null(Get<string?>(workspace,"未公開DB読込エラー"));
        Assert.True(Get<bool>(workspace,"未公開DB読込済みか"));
        Assert.Single(Get<CatalogDatabase[]>(workspace,"DB一覧"),db=>db.Id=="db:draft");
    }
    [Fact]public async Task LateUnpublishedListCannotReintroduceADiscardedDraft(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        var pending=new TaskCompletionSource<Page<DraftSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Unpublished=pending.Task;
        await using var workspace=Workspace(operations);
        var previous=(Task)Invoke(workspace,"未公開DBを読むAsync")!;
        fake.Unpublished=Task.FromResult(new Page<DraftSummary>([],0,false));
        await(Task)Invoke(workspace,"未公開DBを読むAsync")!;
        pending.SetResult(new([new(new("removed","removed",DefinitionKind.Database,"","",false),1,0,DateTimeOffset.UtcNow)],1,false));
        await previous;
        Assert.DoesNotContain(Get<CatalogDatabase[]>(workspace,"DB一覧"),db=>db.Id=="db:removed");
    }
    [Fact]public async Task UnpublishedRefreshKeepsLocalChangesAndDropsOnlyDiscardedDrafts(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        fake.Unpublished=Task.FromResult(new Page<DraftSummary>([],0,false));
        await using var workspace=Workspace(operations);
        var documents=Get<Dictionary<string,Document>>(workspace,"文書一覧");
        foreach(var id in new[]{"local","discarded"}){
            var db=new CatalogDatabase("db:"+id,id,id,0,"",false);
            documents.Add(db.Id,new(db,null,new(Designer.EmptyManagedDatabase(id,id),"owner",id=="local"?0:1,0,DateTimeOffset.UtcNow)));
        }
        Set(workspace,"DB一覧",documents.Values.Select(document=>document.DB).ToArray());
        await(Task)Invoke(workspace,"未公開DBを読むAsync")!;
        Assert.Equal("db:local",Assert.Single(Get<CatalogDatabase[]>(workspace,"DB一覧")).Id);
        Assert.Equal("db:local",Assert.Single(documents).Key);
    }
    [Fact]public async Task LateRefreshCannotReplaceANewerCatalog(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        var pending=new TaskCompletionSource<CatalogPage<CatalogDatabase>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Page=(_,_)=>pending.Task;
        await using var workspace=Workspace(operations);
        var previous=(Task)Invoke(workspace,"更新Async")!;
        fake.Page=(_,_)=>Task.FromResult(new CatalogPage<CatalogDatabase>([],0,false,"new"));
        await(Task)Invoke(workspace,"更新Async")!;
        pending.SetResult(new([new("removed","removed","removed",1,"",false)],1,false,"old"));
        await previous;
        Assert.Equal("new",Get<string>(workspace,"カタログ版"));Assert.Empty(Get<CatalogDatabase[]>(workspace,"DB一覧"));
    }
    [Theory,InlineData(false),InlineData(true)]
    public async Task UnchangedCatalogConfirmationPreventsAnOlderRefreshFromRemovingTheSelection(bool waitingForNextPage){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        fake.Read=id=>Task.FromResult(Version(id));
        await using var workspace=Workspace(operations);
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        var current=Get<CatalogDatabase[]>(workspace,"DB一覧");
        Set(workspace,"カタログ版","current");
        var pending=new TaskCompletionSource<CatalogPage<CatalogDatabase>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Page=(cursor,_)=>waitingForNextPage&&cursor==0
            ?Task.FromResult(new CatalogPage<CatalogDatabase>([],1,true,"old")):pending.Task;
        var previous=(Task)Invoke(workspace,"公開一覧を更新Async",false)!;
        fake.Page=(_,_)=>Task.FromResult(new CatalogPage<CatalogDatabase>(current,0,false,"current"));
        await(Task)Invoke(workspace,"公開一覧を更新Async",false)!;
        pending.SetResult(new([],0,false,"old"));
        await previous;
        Assert.Same(current,Get<CatalogDatabase[]>(workspace,"DB一覧"));
        Assert.Equal("first",Get<string>(workspace,"選択DBID"));
    }
    [Theory,InlineData("refresh"),InlineData("removed"),InlineData("unsupported"),InlineData("timeout"),InlineData("changed"),InlineData("unchanged")]
    public async Task LateRegisteredQueriesCannotReplaceTheCurrentTree(string scenario){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        fake.Read=id=>Task.FromResult(Version(id));
        await using var workspace=Workspace(operations);
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        var pending=new TaskCompletionSource<CatalogPage<DefinitionSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Databases=new(Get<CatalogDatabase[]>(workspace,"DB一覧"),0,false,"v1");
        fake.PendingQueries=pending.Task;
        var previous=(Task)Invoke(workspace,"更新Async")!;
        Assert.False(previous.IsCompleted);
        if(scenario=="unchanged"){
            Assert.False(await(Task<bool>)Invoke(workspace,"公開カタログを照合Async")!);
            pending.SetException(new TimeoutException("現行の要求"));
            await Assert.ThrowsAsync<TimeoutException>(()=>previous);
            return;
        }
        fake.PendingQueries=null;
        fake.Queries=[new(new("current","first",DefinitionKind.Query,"Reports","Run",false),2,"owner",DateTimeOffset.UtcNow,"artifact")];
        if(scenario=="removed"){fake.Databases=new([],0,false,"v2");}
        await(Task)Invoke(workspace,"更新Async")!;
        Set(workspace,"案内","新しい操作の結果");
        if(scenario=="timeout"){pending.SetException(new TimeoutException("旧要求"));}
        else if(scenario=="changed"){pending.SetException(new ManagementException("CatalogChanged","旧版の登録クエリ"));}
        else if(scenario=="unsupported"){pending.SetException(new ManagementException("Unsupported","登録クエリ未対応"));}
        else{pending.SetResult(new([],0,false,"old"));}
        await previous;
        Assert.Equal("新しい操作の結果",Get<string>(workspace,"案内"));
        var queries=Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧");
        if(scenario=="removed"){Assert.DoesNotContain("first",queries);}
        else{Assert.Equal("current",Assert.Single(queries["first"]).Target.DefinitionId);}
    }
    [Theory,InlineData(true),InlineData(false)]
    public async Task PublishedCatalogChecksTheFinalPageAndRecoversAtTheLimit(bool schemas){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        Parameter(workspace,"利用者",new UserInfo("viewer",[new("*",ManagementPermission.View)],false));
        var db=Get<CatalogDatabase[]>(workspace,"DB一覧")[0];
        Task Open()=>(Task)Invoke(workspace,"DB文書を読み込むAsync",db)!;
        var count=8193;
        if(schemas){fake.SchemaPage=request=>Page(request,i=>new CatalogSchema("S"+i));}
        else{fake.ObjectPage=request=>Page(request,i=>new CatalogObject("T"+i,"T"+i,"","Table",""));}
        var published=Get<Dictionary<string,公開DB表示状態>>(workspace,"公開DB一覧");
        Assert.Equal("Limit",(await Assert.ThrowsAsync<ManagementException>(Open)).Code);
        Assert.DoesNotContain(db.Id,published);
        Assert.Equal(0,fake.QueryReads);
        count=8192;
        await Open();
        Assert.Equal(count,schemas?published[db.Id].スキーマ.Length:published[db.Id].オブジェクト.Length);
        CatalogPage<T> Page<T>(CatalogRequest request,Func<int,T> create){
            var first=(int)request.Cursor;
            var end=Math.Min(count,first+100);
            return new(Enumerable.Range(first,end-first).Select(create).ToArray(),end,end<count,"v1");
        }
    }
    [Fact]public async Task ReopeningPublishedDatabaseRetriesFailedQueryList(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        Parameter(workspace,"利用者",new UserInfo("viewer",[new("*",ManagementPermission.View)],false));
        var db=Get<CatalogDatabase[]>(workspace,"DB一覧")[0];
        Task Open()=>(Task)Invoke(workspace,"DB文書を読み込むAsync",db)!;
        fake.PendingQueries=Task.FromException<CatalogPage<DefinitionSummary>>(new IOException("disconnected"));
        await Assert.ThrowsAsync<IOException>(Open);
        fake.PendingQueries=null;
        fake.Queries=[new(new("retry",db.Id,DefinitionKind.Query,"Reports","Run",false),1,"owner",DateTimeOffset.UtcNow,"artifact")];
        await Open();
        await Open();
        Assert.Equal(1,fake.QueryReads);
        Assert.Equal("v1",fake.QueryVersion);
        Assert.Equal("retry",Assert.Single(Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧")[db.Id]).Target.DefinitionId);
    }
    [Theory,InlineData("user"),InlineData("revoked"),InlineData("unsupported")]
    public async Task PublishedTreeRejectsLateQueryListAfterAccessChanges(string scenario){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        Parameter(workspace,"利用者",new UserInfo("viewer",[new("*",ManagementPermission.View)],false));
        var db=Get<CatalogDatabase[]>(workspace,"DB一覧")[0];
        var pending=new TaskCompletionSource<CatalogPage<DefinitionSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.PendingQueries=pending.Task;
        var open=(Task)Invoke(workspace,"DB文書を読み込むAsync",db)!;
        Assert.False(open.IsCompleted);
        Parameter(workspace,"利用者",scenario=="revoked"?new UserInfo("viewer",[],false):new UserInfo("other",[new("*",ManagementPermission.View)],false));
        if(scenario=="unsupported"){pending.SetException(new ManagementException("Unsupported","登録クエリ未対応"));}
        else{pending.SetResult(new([],0,false,"v1"));}
        Assert.Equal("Permission",(await Assert.ThrowsAsync<ManagementException>(()=>open)).Code);
        Assert.DoesNotContain(db.Id,Get<Dictionary<string,公開DB表示状態>>(workspace,"公開DB一覧"));
        Assert.DoesNotContain(db.Id,Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧"));
    }
    [Theory,InlineData(true,false,false),InlineData(false,false,false),InlineData(false,true,false),InlineData(false,true,true),InlineData(false,false,true)]
    public async Task LatePublishedObjectsCannotRestoreAnObsoleteTree(bool removed,bool failed,bool monitor){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        Parameter(workspace,"利用者",new UserInfo("viewer",[new("*",ManagementPermission.View)],false));
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        var pending=new TaskCompletionSource<CatalogPage<CatalogObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Databases=new(Get<CatalogDatabase[]>(workspace,"DB一覧"),0,false,"v1");
        fake.Objects=pending.Task;
        var previous=(Task)Invoke(workspace,monitor?"公開カタログを照合Async":"更新Async")!;
        Assert.False(previous.IsCompleted);
        fake.Databases=new(removed?[]:fake.Databases.Items,0,false,"v2");
        fake.Objects=Task.FromResult(new CatalogPage<CatalogObject>([new("current","current","","Table","")],0,false,"v2"));
        await(Task)Invoke(workspace,"更新Async")!;
        var reads=fake.QueryReads;
        Set(workspace,"公開一覧読込エラー","新しい監視結果");
        if(failed){pending.SetException(new IOException("旧要求"));}
        else{pending.SetResult(new([],0,false,"v1"));}
        await previous;
        Assert.Equal("新しい監視結果",Get<string>(workspace,"公開一覧読込エラー"));
        var published=Get<Dictionary<string,公開DB表示状態>>(workspace,"公開DB一覧");
        if(removed){Assert.DoesNotContain("first",published);}
        else{Assert.Equal("current",Assert.Single(published["first"].オブジェクト).Id);}
        Assert.Equal(reads,fake.QueryReads);
    }
    [Theory,InlineData(true),InlineData(false)]
    public async Task ReorderedRefreshRejectsOldItemsBeforeItReachesTheSameDatabase(bool objects){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        Parameter(workspace,"利用者",new UserInfo("viewer",[new("*",ManagementPermission.View)],false));
        foreach(var id in new[]{"first","second"}){await(Task)Invoke(workspace,"DBを開く時Async",id)!;}
        var databases=Get<CatalogDatabase[]>(workspace,"DB一覧");
        var oldObjects=new TaskCompletionSource<CatalogPage<CatalogObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldQueries=new TaskCompletionSource<CatalogPage<DefinitionSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Databases=new(databases,0,false,"v1");
        if(objects){fake.Objects=oldObjects.Task;}else{fake.PendingQueries=oldQueries.Task;}
        var previous=(Task)Invoke(workspace,"更新Async")!;
        Assert.False(previous.IsCompleted);

        // 新一覧の先頭は second。first の再取得に進む前に旧一覧の first が返る。
        var next=new TaskCompletionSource<CatalogPage<CatalogObject>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Databases=new([..databases.Reverse()],0,false,"v2");
        fake.Objects=next.Task;fake.PendingQueries=null;
        var current=(Task)Invoke(workspace,"公開カタログを照合Async")!;
        Assert.False(current.IsCompleted);
        if(objects){oldObjects.SetResult(new([new("old","old","","Table","")],0,false,"v1"));}
        else{oldQueries.SetResult(new([new(new("old","first",DefinitionKind.Query,"Reports","Old",false),1,"owner",DateTimeOffset.UtcNow,"artifact")],0,false,"v1"));}
        await previous;
        var published=Get<Dictionary<string,公開DB表示状態>>(workspace,"公開DB一覧");
        var queries=Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧");
        var tablesDuringRefresh=published["first"].オブジェクト;
        var queriesDuringRefresh=queries["first"];
        next.SetResult(new([new("current","current","","Table","")],0,false,"v2"));
        await current;
        Assert.Empty(tablesDuringRefresh);
        Assert.Empty(queriesDuringRefresh);
        Assert.Equal("current",Assert.Single(published["first"].オブジェクト).Id);
    }
    [Fact]public async Task FailedNextPageKeepsThePreviousCatalogAndSelection(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        fake.Read=id=>Task.FromResult(Version(id));
        await using var workspace=Workspace(operations);
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        var before=Get<CatalogDatabase[]>(workspace,"DB一覧");
        fake.Page=(cursor,version)=>cursor==0?Task.FromResult(new CatalogPage<CatalogDatabase>([],1,true,"new"))
            :Task.FromException<CatalogPage<CatalogDatabase>>(new IOException("disconnected"));
        await Assert.ThrowsAsync<IOException>(()=>(Task)Invoke(workspace,"更新Async")!);
        Assert.Same(before,Get<CatalogDatabase[]>(workspace,"DB一覧"));
        Assert.Equal("first",Get<string>(workspace,"選択DBID"));
    }
    [Fact]public async Task LatePageCannotAppendRemovedDatabaseAfterRefresh(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        var pending=new TaskCompletionSource<CatalogPage<CatalogDatabase>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Page=(cursor,_)=>cursor==0?Task.FromResult(new CatalogPage<CatalogDatabase>([],0,false,"new")):pending.Task;
        await using var workspace=Workspace(operations);
        Set(workspace,"次ページがあるか",true);Set(workspace,"次カーソル",2L);Set(workspace,"カタログ版","old");
        var more=(Task)Invoke(workspace,"DBの次ページを読むAsync")!;
        await(Task)Invoke(workspace,"更新Async")!;
        pending.SetResult(new([new("removed","removed","removed",1,"",false)],3,false,"old"));
        await more;
        Assert.Empty(Get<CatalogDatabase[]>(workspace,"DB一覧"));
    }
    [Theory,InlineData("first"),InlineData("next"),InlineData("more"),InlineData("authentication"),InlineData("changed"),InlineData("moreChanged")]
    public async Task LateCatalogFailureCannotReplaceANewerResultUnlessAccessWasLost(string phase){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        var pending=new TaskCompletionSource<CatalogPage<CatalogDatabase>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(workspace,"次ページがあるか",true);Set(workspace,"次カーソル",2L);Set(workspace,"カタログ版","old");
        fake.Page=(cursor,_)=>phase=="next"&&cursor==0
            ?Task.FromResult(new CatalogPage<CatalogDatabase>([],1,true,"old")):pending.Task;
        Func<Task> refresh=()=>(Task)Invoke(workspace,"更新Async")!;
        var previous=phase is "more" or "moreChanged"?(Task)Invoke(workspace,"次ページ時Async")!:
            (Task)Invoke(workspace,"処理Async",refresh,"一覧を更新",null,null,null)!;
        Assert.False(previous.IsCompleted);
        fake.Page=(_,_)=>Task.FromResult(new CatalogPage<CatalogDatabase>([],0,false,"new"));
        await refresh();
        var message=Get<string>(workspace,"案内");
        var authentication=phase=="authentication";
        pending.SetException(authentication?new ManagementException("Authentication","expired"):
            phase is "changed" or "moreChanged"?new ManagementException("CatalogChanged","旧版の続き"):new IOException("disconnected"));
        await previous;
        Assert.Equal(!authentication,Get<bool>(workspace,"認証有効か"));
        Assert.Equal(authentication,Get<bool>(workspace,"エラーか"));
        Assert.Equal(authentication?"expired":message,Get<string>(workspace,"案内"));
        Assert.Equal("new",Get<string>(workspace,"カタログ版"));
    }
    [Theory,InlineData("refresh"),InlineData("more"),InlineData("expired"),InlineData("monitor"),InlineData("oldAuthentication")]
    public async Task PreviousUserCatalogResponseCannotChangeTheList(string phase){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        var before=Get<CatalogDatabase[]>(workspace,"DB一覧");
        Set(workspace,"次ページがあるか",true);Set(workspace,"次カーソル",2L);Set(workspace,"カタログ版","current");
        var pending=new TaskCompletionSource<CatalogPage<CatalogDatabase>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Page=(_,_)=>pending.Task;
        var read=(Task)Invoke(workspace,phase switch{"more"=>"DBの次ページを読むAsync","monitor"=>"公開カタログを照合Async",_=>"更新Async"})!;
        Assert.False(read.IsCompleted);
        if(phase=="expired"){Set(workspace,"認証有効か",false);}
        else{Parameter(workspace,"利用者",new UserInfo("other",[new("*",ManagementPermission.All)],false));}
        if(phase=="oldAuthentication"){pending.SetException(new ManagementException("Authentication","expired"));}
        else{pending.SetResult(new([new("old","old","old",1,"",false)],3,false,phase=="more"?"current":"previous"));}
        await read;
        Assert.Same(before,Get<CatalogDatabase[]>(workspace,"DB一覧"));
        Assert.Equal("current",Get<string>(workspace,"カタログ版"));
    }
    [Fact]public async Task CurrentPageVersionFailureStillRequiresRefresh(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        Set(workspace,"次ページがあるか",true);Set(workspace,"次カーソル",2L);Set(workspace,"カタログ版","current");
        fake.Page=(_,_)=>Task.FromException<CatalogPage<CatalogDatabase>>(new ManagementException("CatalogChanged","一覧を更新してください。"));
        await(Task)Invoke(workspace,"次ページ時Async")!;
        Assert.True(Get<bool>(workspace,"エラーか"));
        Assert.Equal("一覧を更新してください。",Get<string>(workspace,"案内"));
    }
    [Fact]public async Task UnpublishedReadFromPreviousUserCannotAppendDrafts(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        var pending=new TaskCompletionSource<Page<DraftSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        ((TreeOperations)(object)operations).Unpublished=pending.Task;
        await using var workspace=Workspace(operations);
        var read=(Task)Invoke(workspace,"未公開DBを読むAsync")!;
        Parameter(workspace,"利用者",new UserInfo("other",[new("*",ManagementPermission.All)],false));
        pending.SetResult(new([new(new("draft","draft",DefinitionKind.Database,"","",false),1,0,DateTimeOffset.UtcNow)],1,false));
        await read;
        Assert.DoesNotContain(Get<CatalogDatabase[]>(workspace,"DB一覧"),db=>db.Id=="db:draft");
        Assert.False(Get<bool>(workspace,"未公開DB読込済みか"));
    }
    [Fact]public async Task DoubleClickOnMoreAppendsThePageOnlyOnce(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        var pending=new TaskCompletionSource<CatalogPage<CatalogDatabase>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads=0;fake.Page=(_,_)=>{reads++;return pending.Task;};
        await using var workspace=Workspace(operations);
        Set(workspace,"次ページがあるか",true);Set(workspace,"次カーソル",2L);Set(workspace,"カタログ版","catalog");
        var first=(Task)Invoke(workspace,"DBの次ページを読むAsync")!;
        var second=(Task)Invoke(workspace,"DBの次ページを読むAsync")!;
        pending.SetResult(new([new("third","third","third",1,"",false)],3,false,"catalog"));
        await Task.WhenAll(first,second);
        Assert.Equal(1,reads);
        Assert.Equal(new[]{"first","second","third"},Get<CatalogDatabase[]>(workspace,"DB一覧").Select(db=>db.Id));
    }
    [Fact]public async Task SelectingAReplacedPublishedDatabaseRefreshesTheTreeWithoutReadingTheOldDefinition(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        fake.Databases=new([new("replacement","first","replacement",1,"",false)],0,false,"new");
        await using var workspace=Workspace(operations);
        Set(workspace,"カタログ版","old");
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        Assert.Equal(0,fake.DefinitionReads);
        Assert.Equal("replacement",Assert.Single(Get<CatalogDatabase[]>(workspace,"DB一覧")).Id);
        Assert.Null(Get<string?>(workspace,"選択DBID"));
        Assert.Contains("選び直",Get<string>(workspace,"案内"));
    }
    [Fact]public async Task SelectingAnUnregisteredPlacementShowsThePlacementErrorWithoutReadingADefinition(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        Set(workspace,"DB一覧",new[]{new CatalogDatabase("placement:first","first","",1,"",false){PlacementError="保存先を確認してください。"}});
        await(Task)Invoke(workspace,"DBを開く時Async","placement:first")!;
        Assert.Equal(0,fake.DefinitionReads);
        Assert.Equal("保存先を確認してください。",Get<string>(workspace,"案内"));
    }
    [Fact]public async Task AnIncompatiblePublishedDatabaseStopsAtSelectionAndExpansion(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        var db=Get<CatalogDatabase[]>(workspace,"DB一覧")[0] with{HostCompatibilityError="共有 DLL が不一致です: Database"};
        Set(workspace,"DB一覧",new[]{db});
        await(Task)Invoke(workspace,"DBを開く時Async",db.Id)!;
        await(Task)Invoke(workspace,"DBツリー開閉時Async",db.Id,true)!;
        Assert.Equal(0,fake.DefinitionReads);
        Assert.Contains("Database",Get<string>(workspace,"案内"));
        Assert.False(((ツリー展開状態)Invoke(workspace,"DBツリー状態",db.Id)!).展開中か);
    }
    [Fact]public async Task SelectingADatabaseKeepsItsCurrentExpansionState(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();((TreeOperations)(object)operations).Read=id=>Task.FromResult(Version(id));await using var workspace=Workspace(operations);
        await(Task)Invoke(workspace,"DBを開くAsync","first")!;var state=(ツリー展開状態)Invoke(workspace,"DBツリー状態","first")!;Assert.False(state.展開中か);Assert.Equal("first",Get<string>(workspace,"選択DBID"));
        await(Task)Invoke(workspace,"DBツリーを開閉Async","first",true)!;await(Task)Invoke(workspace,"DBを開くAsync","first")!;Assert.True(state.展開中か);
    }

    [Fact]public async Task SelectingAnIncompatibleDatabaseWithAPersistedDeletionOpensItsDraft(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        var fake=(TreeOperations)(object)operations;
        var published=Version("first");
        fake.Read=_=>Task.FromResult(published);
        fake.Draft=new(published.Definition,"owner",published.Version,1,DateTimeOffset.UtcNow){
            DatabaseChange=new("first",Delete:true)
        };
        var database=new CatalogDatabase("first","first","first",1,"",false){
            HostCompatibilityError="共有 DLL が不一致です: Database",DeletionPending=true
        };
        fake.Databases=new([],0,false,"catalog");
        using var services=new ServiceCollection().AddLogging().AddSingleton(operations)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? rendered=null;
            var output=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<WorkspaceStartup.TestWorkspace>)(value=>rendered=value)},
                {"利用者",new UserInfo("owner",[new("*",ManagementPermission.All)],false)}
            }));
            var workspace=Assert.IsType<WorkspaceStartup.TestWorkspace>(rendered);
            fake.Databases=new([database],0,false,"catalog");
            typeof(管理ワークスペース).GetField("DB一覧",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(workspace,new[]{database});
            typeof(管理ワークスペース).GetField("操作受付中か",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(workspace,true);
            typeof(管理ワークスペース).GetField("選択DBID",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(workspace,"system");
            typeof(管理ワークスペース).GetField("システムビュー表示",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(workspace,"StorageStatus");
            workspace.Refresh();
            Assert.DoesNotContain("この変更を適用</button>",System.Net.WebUtility.HtmlDecode(output.ToHtmlString()));
            await(Task)typeof(管理ワークスペース).GetMethod("DBを開く時Async",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(workspace,[database.Id])!;
            workspace.Refresh();

            var html=System.Net.WebUtility.HtmlDecode(output.ToHtmlString());
            Assert.Contains("現在の公開版と下書き",html);
            Assert.Contains("データベース「first」を削除予定です。",html);
            Assert.DoesNotContain("下書きを保管</button>",html);
            Assert.DoesNotContain("比較エディター",html);
            Assert.Matches("(?s)<button[^>]*class=\"主要ボタン\"[^>]*>.*?この変更を適用</button>",html);
            Assert.Equal(1,fake.DefinitionReads);
            Assert.Equal(0,fake.QueryReads);
        });
    }
    [Fact]public async Task OpeningADatabaseTreeUsesRegisteredQueryMetadataWhenThePublishedDllCannotBeLoaded(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        fake.Read=id=>Task.FromResult(Version(id));fake.RejectPublishedFunctions=true;
        fake.Queries=[new(new("report","second",DefinitionKind.Query,"Reports","Run",false),2,"owner",DateTimeOffset.UtcNow,"artifact")];
        await using var workspace=Workspace(operations);
        await(Task)Invoke(workspace,"DBツリー開閉時Async","second",true)!;
        Assert.True(((ツリー展開状態)Invoke(workspace,"DBツリー状態","second")!).展開中か);
        Assert.False(Get<bool>(workspace,"エラーか"));
        var function=Assert.Single(Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧")["second"]);
        Assert.Equal(new FunctionTarget(FunctionOrigin.RegisteredEntry,"second","report","report"),function.Target);
        Assert.Equal("Run",function.EntryMember);
    }
    [Fact]public async Task LeafSelectionUsesTheCatalogIdentityAndDoesNotAlsoSelectItsSchema(){
        var objects=new CatalogObject[]{new("Items","Items","","Table","Item"),new("dbo0.Items","Items","dbo0","Table","Item"),new("dbo1.Items","Items","dbo1","Table","Item"),new("dbo0.ItemList","ItemList","dbo0","View","Item")};
        var parameters=new Dictionary<string,object?>{{"スキーマ",new[]{"dbo0","dbo1"}},{"オブジェクト",objects},{"選択スキーマ","dbo0"},{"選択オブジェクト",objects[1]}};
        var html=await Render<DBオブジェクトツリー>(parameters);
        Assert.Equal(1,html.Split("data-選択中=\"true\"",StringSplitOptions.None).Length-1);
        Assert.Contains("data-対象-id=\"table:dbo0.Items\" data-選択中=\"true\"",html);
        Assert.Contains("data-対象-id=\"table:Items\" data-選択中=\"false\"",html);
        Assert.Contains("data-対象-id=\"table:dbo1.Items\" data-選択中=\"false\"",html);
        Assert.Contains("data-対象-id=\"schema:dbo0\" data-選択中=\"false\"",html);
        parameters["選択オブジェクト"]=null;
        html=await Render<DBオブジェクトツリー>(parameters);
        Assert.Equal(1,html.Split("data-選択中=\"true\"",StringSplitOptions.None).Length-1);
        Assert.Contains("data-対象-id=\"schema:dbo0\" data-選択中=\"true\"",html);
    }
    [Fact]public async Task TableSelectionSurvivesDocumentTabsAndIsScopedToTheActiveDatabase(){
        await using var workspace=Workspace(DispatchProxy.Create<IManagementOperations,TreeOperations>());
        var definition=Designer.Apply(Designer.Empty("first","first"),new("Items","dbo0",[new("Id","int",true)],[]));
        var document=new Document(new("first","first","first",1,"",false),new(definition,1,"owner",DateTimeOffset.UtcNow),null);
        Get<Dictionary<string,Document>>(workspace,"文書一覧").Add("first",document);
        Invoke(workspace,"文書を選ぶ","first");Invoke(workspace,"表データ表示時","dbo0.Items");
        var current=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[Get<string>(workspace,"選択作業文書ID")];
        foreach(var display in current.表示項目){
            await (Task)Invoke(workspace,"対象タブを開くAsync",current,display)!;
            Assert.Equal(display,current.表示);
            var selected=(CatalogObject)Invoke(workspace,"ツリー選択オブジェクト","first")!;
            Assert.Equal("dbo0.Items",selected.Id);Assert.Equal("Table",selected.Kind);
            Assert.Null(Invoke(workspace,"ツリー選択オブジェクト","second"));
        }
        Invoke(workspace,"スキーマを選ぶ","dbo0");
        Assert.Null(Invoke(workspace,"ツリー選択オブジェクト","first"));
        Assert.Equal("dbo0.Items",Get<string>(workspace,"選択表名"));
        Invoke(workspace,"表データ表示時","dbo0.Items");
        Assert.NotNull(Invoke(workspace,"ツリー選択オブジェクト","first"));
        Invoke(workspace,"文書を選ぶ","first");
        Assert.Null(Invoke(workspace,"ツリー選択オブジェクト","first"));
    }
    [Fact]public async Task ViewAndPlanSelectionUseTheDefinitionAndQualifiedObjectIdentity(){
        await using var workspace=Workspace(DispatchProxy.Create<IManagementOperations,TreeOperations>());
        var definition=Designer.ApplyQuery(Designer.AddSchema(Designer.Empty("first","first"),"dbo0"),new("ItemList","dbo0",DatabaseQueryKind.View,[new("Id","int",false)],[],"int","return [];"));
        var document=new Document(new("first","first","first",1,"",false),new(definition,1,"owner",DateTimeOffset.UtcNow),null);
        Get<Dictionary<string,Document>>(workspace,"文書一覧").Add("first",document);
        Invoke(workspace,"文書を選ぶ","first");Invoke(workspace,"問い合わせ表示時",document,"dbo0.ItemList");
        var selected=(CatalogObject)Invoke(workspace,"ツリー選択オブジェクト","first")!;
        Assert.Equal("dbo0.ItemList",selected.Id);Assert.Equal("View",selected.Kind);
        var current=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[Get<string>(workspace,"選択作業文書ID")];
        await (Task)Invoke(workspace,"対象タブを開くAsync",current,"実行計画")!;
        Assert.Equal("dbo0.ItemList",((CatalogObject)Invoke(workspace,"ツリー選択オブジェクト","first")!).Id);
        Assert.Null(Invoke(workspace,"ツリー選択オブジェクト","second"));
        Invoke(workspace,"スキーマを選ぶ","dbo0");
        Assert.Null(Invoke(workspace,"ツリー選択オブジェクト","first"));
    }
    [Theory]
    [InlineData("Table","Table")]
    [InlineData("View","View")]
    [InlineData("Function","ScalarFunction")]
    [InlineData("Property","Property")]
    public async Task CreatingATreeObjectOpensItsDocumentInTheCorrectDatabase(string group,string kind){
        await using var workspace=Workspace(DispatchProxy.Create<IManagementOperations,TreeOperations>());
        var documents=Get<Dictionary<string,Document>>(workspace,"文書一覧");
        foreach(var id in new[]{"first","second"}){
            var definition=Designer.AddSchema(Designer.Empty(id,id),"dbo0");
            documents.Add(id,new(new(id,id,id,1,"",false),new(definition,1,"owner",DateTimeOffset.UtcNow),null));
        }
        var first=(ツリー対象操作)Invoke(workspace,"ツリー操作","first")!;
        var second=(ツリー対象操作)Invoke(workspace,"ツリー操作","second")!;
        Assert.Null((await first.作成("dbo0",group,"Item")).案内);
        Assert.Null((await second.作成("dbo0",group,"Item")).案内);

        Assert.Null(Invoke(workspace,"ツリー選択オブジェクト","first"));
        var selection=Assert.IsType<CatalogObject>(Invoke(workspace,"ツリー選択オブジェクト","second"));
        Assert.Equal("dbo0.Item",selection.Id);
        Assert.Equal(kind,selection.Kind);
        var selectedId=Get<string>(workspace,"選択作業文書ID");
        var document=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[selectedId];
        Assert.Equal("second",document.DBID);
        Assert.Equal(selection,document.対象);
        if(kind=="ScalarFunction"){
            Assert.Equal("C#",document.表示);
            var definition=documents["second"].定義;
            var html=System.Net.WebUtility.HtmlDecode(await Render<対象文書ビュー>(new(){
                {"状態",document},{"定義",definition},{"下書きありか",true},{"編集可能か",true},
                {"編集中の計画に対応するか",true},{"表示中か",true}
            }));
            Assert.Contains("比較エディター",html);
            Assert.DoesNotContain("定義を編集",html);
            Assert.DoesNotContain("編集中のC#を検証しています。",html);
            Assert.Contains(表示文言.取得("C#・実行計画"),html);
            Assert.Contains("class=\"対象の実行計画\"",html);
        }

        Assert.NotNull((await first.作成("dbo0",group,"invalid-name")).案内);
        Assert.Equal(selectedId,Get<string>(workspace,"選択作業文書ID"));
    }
    [Fact]public async Task CreatingASchemaSelectsItsTreeRowAndOpensItsDocument(){
        await using var workspace=Workspace(DispatchProxy.Create<IManagementOperations,TreeOperations>());
        var definition=Designer.Empty("first","first");
        Get<Dictionary<string,Document>>(workspace,"文書一覧").Add("first",new(new("first","first","first",1,"",false),new(definition,1,"owner",DateTimeOffset.UtcNow),null));
        var actions=(ツリー対象操作)Invoke(workspace,"ツリー操作","first")!;
        Assert.Null((await actions.スキーマ作成("dbo0")).案内);
        Assert.Equal("dbo0",Invoke(workspace,"ツリー選択スキーマ","first"));
        Assert.Null(Invoke(workspace,"ツリー選択オブジェクト","first"));
        var selectedId=Get<string>(workspace,"選択作業文書ID");
        var document=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[selectedId];
        Assert.Equal("dbo0",document.スキーマ);
        Assert.Equal("first",document.DBID);
    }

    [Fact]public async Task DeletingFromTheMenuIsAllowedDuringItsOwnPendingOperation(){
        await using var workspace=Workspace(DispatchProxy.Create<IManagementOperations,TreeOperations>());
        var definition=Designer.ApplyQuery(Designer.AddSchema(Designer.Empty("first","first"),"dbo0"),
            new("Find","dbo0",DatabaseQueryKind.ScalarFunction,[],[],"int","return 1;"));
        var document=new Document(new("first","first","first",1,"",false),new(definition,1,"owner",DateTimeOffset.UtcNow),null);
        Get<Dictionary<string,Document>>(workspace,"文書一覧").Add("first",document);
        var function=Assert.Single(document.オブジェクト,item=>item.Id=="dbo0.Find");
        var pending=Get<System.Collections.IList>(workspace,"実行中の操作");
        var entryType=pending.GetType().GetGenericArguments()[0];
        pending.Add(Activator.CreateInstance(entryType,1L,"削除しています…",null,Environment.TickCount64,false,null));
        var occupied=await (Task<ツリー操作結果>)Invoke(workspace,"ツリー削除Async","first",function,false)!;
        Assert.NotNull(occupied.案内);
        var removed=await (Task<ツリー操作結果>)Invoke(workspace,"ツリー削除Async","first",function,true)!;
        Assert.Null(removed.案内);
        Assert.DoesNotContain(document.オブジェクト,item=>item.Id==function.Id);
    }

    [Fact]public async Task SchemaAndKindCollapseKeepTheirOwnStateWhenTheirParentIsReopened(){
        var state=new ツリー展開状態();
        state.スキーマを開閉("dbo0",true);state.分類を開閉("","Table",true);state.分類を開閉("dbo0","Table",true);state.分類を開閉("dbo0","View",true);state.分類を開閉("dbo0","Function",true);
        var objects=new CatalogObject[]{new("Items","Items","","Table","Item"),new("dbo0.Items","Items","dbo0","Table","Item"),new("dbo0.List","List","dbo0","View","Item"),new("dbo0.Find","Find","dbo0","TableFunction","Item")};
        var parameters=new Dictionary<string,object?>{{"スキーマ",new[]{"dbo0"}},{"オブジェクト",objects},{"展開状態",state}};
        var expanded=await Render<DBオブジェクトツリー>(parameters);
        Assert.Contains("data-対象-id=\"table:Items\"",expanded);Assert.Contains("data-対象-id=\"table:dbo0.Items\"",expanded);
        Assert.Contains("data-対象-id=\"query:dbo0.Find\"",expanded);
        state.分類を開閉("dbo0","Table",false);
        var kindClosed=System.Net.WebUtility.HtmlDecode(await Render<DBオブジェクトツリー>(parameters));
        Assert.Contains("data-対象-id=\"table:dbo0.Items\"",kindClosed);Assert.Contains("class=\"オブジェクト子一覧\" hidden",kindClosed);
        Assert.Contains("data-対象-id=\"table:Items\"",kindClosed);Assert.Contains("data-対象-id=\"query:dbo0.List\"",kindClosed);
        state.スキーマを開閉("dbo0",false);
        var schemaClosed=System.Net.WebUtility.HtmlDecode(await Render<DBオブジェクトツリー>(parameters));
        Assert.Contains("data-対象-id=\"group:View:dbo0\"",schemaClosed);Assert.Contains("class=\"スキーマ子一覧\" hidden",schemaClosed);Assert.Contains("aria-expanded=\"false\"",schemaClosed);
        state.スキーマを開閉("dbo0",true);
        var reopened=System.Net.WebUtility.HtmlDecode(await Render<DBオブジェクトツリー>(parameters));
        Assert.Contains("class=\"オブジェクト子一覧\" hidden",reopened);Assert.False(state.分類展開中か("dbo0","Table"));Assert.Contains("data-対象-id=\"query:dbo0.List\"",reopened);
        state.分類を開閉("dbo0","Table",true);
        Assert.Contains("data-対象-id=\"table:dbo0.Items\"",await Render<DBオブジェクトツリー>(parameters));
    }

    [Theory]
    [InlineData("Sales",false)]
    [InlineData("dbo",false)]
    [InlineData("dbo",true)]
    public async Task ExpandedDraftTableFunctionShowsItsParameterAndResultColumn(string schema,bool addColumnsFirst){
        var definition=Designer.AddSchema(Designer.Empty("first","first"),schema);
        if(schema=="dbo"){
            // SQL Server の既存インポートで使われる拡張クラスの配置。
            definition=definition with{Source=definition.Source with{Files=[..definition.Source.Files,new("ImportedFunctions.cs","""
                namespace first.Functions{
                    public static partial class dbo{
                        extension(global::first.Database.Readers.dbo.IReader q){
                            public string? ufnLeadingZeros(int? value)=>null;
                        }
                    }
                }
                """)]}};
        }
        if(addColumnsFirst){
            definition=Designer.ApplyQuery(definition,new("func",schema,DatabaseQueryKind.ScalarFunction,[],[],"int","return default;"));
            var scalar=Designer.Objects(definition).Single(item=>item.Id==schema+".func");
            var baseline=Designer.ReadObjectDefinition(definition,scalar);
            var result=Designer.ChangeFunctionResultShape(definition,baseline,[new("Column","int",false)]);
            Assert.True(result.Succeeded);
            definition=result.Definition!;
            var table=Designer.Objects(definition).Single(item=>item.Id==scalar.Id);
            baseline=Designer.ReadObjectDefinition(definition,table);
            result=Designer.ApplyObjectStructure(definition,baseline,baseline.Columns,[new("parameter","int")],baseline.ReturnType);
            Assert.True(result.Succeeded);
            definition=result.Definition!;
        }else{
            definition=Designer.ApplyQuery(definition,new("func",schema,DatabaseQueryKind.TableFunction,
                [new("Column","int",false)],[new("parameter","int")],"global::Seamless.Collections.ISet<funcResult>","return global::Seamless.Linq.Set.Empty<funcResult>();"));
        }
        var function=Assert.Single(Designer.Objects(definition),item=>item.Id==schema+".func"&&item.Kind=="TableFunction");
        var state=new ツリー展開状態();
        state.展開中か=true;
        state.スキーマを開閉(schema,true);
        state.分類を開閉(schema,"Function",true);
        state.テーブルを開閉(function.Id,true);
        var html=System.Net.WebUtility.HtmlDecode(await Render<DBオブジェクトツリー>(new(){
            {"定義",definition},{"オブジェクト",new[]{function}},{"スキーマ",new[]{schema}},{"展開状態",state},
            {"公開済みか",(Func<CatalogObject,bool>)(_=>false)},{"編集可能か",true}
        }));
        Assert.Contains("data-列名=\"parameter\"",html);
        Assert.Contains("data-列名=\"Column\"",html);
    }

    [Fact]public async Task SharedCaretUsesAbsoluteArrowKeyStateWithoutSelectingTheRow(){
        var component=new 対象操作ホスト();var state=false;var selections=0;var changes=0;
        Parameter(component,"展開中か",false);
        Parameter(component,"選択時",EventCallback.Factory.Create(this,()=>selections++));
        Parameter(component,"展開変更時",EventCallback.Factory.Create<bool>(this,value=>{state=value;changes++;Parameter(component,"展開中か",value);}));
        await (Task)Invoke(component,"キー押下時Async",new KeyboardEventArgs{Key="ArrowRight"})!;
        Assert.True(state);Assert.Equal(1,changes);
        await (Task)Invoke(component,"キー押下時Async",new KeyboardEventArgs{Key="ArrowRight"})!;
        Assert.Equal(1,changes);
        await (Task)Invoke(component,"枝キー押下時Async",new KeyboardEventArgs{Key="ArrowLeft"})!;
        Assert.False(state);Assert.Equal(2,changes);Assert.Equal(0,selections);
        var html=System.Net.WebUtility.HtmlDecode(await Render<対象操作ホスト>(new(){{"ID","db"},{"名前","Example"},{"展開中か",false}}));
        Assert.Contains("type=\"button\" class=\"枝の開閉\"",html);
        Assert.Contains("aria-expanded=\"false\"",html);
    }

    [Fact]public async Task ExpandingAnotherDatabaseReadsItsDefinitionWithoutChangingTheEditor(){
        var reads=0;
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        ((TreeOperations)(object)operations).Read=id=>{reads++;return Task.FromResult(Version(id));};
        await using var workspace=Workspace(operations);
        await (Task)Invoke(workspace,"DBを開くAsync","first")!;
        Set(workspace,"選択表名","UnsavedSelection");
        var first=Get<Dictionary<string,Document>>(workspace,"文書一覧")["first"];
        first.定義=Designer.AddSchema(first.定義,"pending_schema");
        await (Task)Invoke(workspace,"DBツリーを開閉Async","second",true)!;
        Assert.Equal("first",Get<string>(workspace,"選択DBID"));Assert.Equal("UnsavedSelection",Get<string>(workspace,"選択表名"));
        Assert.True(first.未保管か);Assert.Equal(2,reads);
        Assert.Equal(new[]{"first"},Get<文書タブ順序>(workspace,"タブ順序").順序);
        var secondState=(ツリー展開状態)Invoke(workspace,"DBツリー状態","second")!;
        secondState.分類を開閉("","View",false);
        await (Task)Invoke(workspace,"DBツリーを開閉Async","second",false)!;
        await (Task)Invoke(workspace,"DBツリーを開閉Async","second",true)!;
        Assert.Same(secondState,Invoke(workspace,"DBツリー状態","second"));Assert.False(secondState.分類展開中か("","View"));Assert.Equal(2,reads);
        Invoke(workspace,"ツリースキーマ選択時","second","dbo0");
        Assert.Equal("second",Get<string>(workspace,"選択DBID"));Assert.Equal("dbo0",Get<string>(workspace,"選択スキーマ名"));
    }

    [Fact]public async Task CollapseWhileADefinitionIsLoadingStaysCollapsedAfterTheReadCompletes(){
        var pending=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        ((TreeOperations)(object)operations).Read=_=>pending.Task;
        await using var workspace=Workspace(operations);
        var opening=(Task)Invoke(workspace,"DBツリーを開閉Async","second",true)!;
        await (Task)Invoke(workspace,"DBツリーを開閉Async","second",false)!;
        pending.SetResult(Version("second"));await opening;
        Assert.False(((ツリー展開状態)Invoke(workspace,"DBツリー状態","second")!).展開中か);
        Assert.Null(Get<string?>(workspace,"選択DBID"));
        Assert.True(Get<Dictionary<string,Document>>(workspace,"文書一覧").ContainsKey("second"));
    }

    [Theory,InlineData("definition"),InlineData("queries")]
    public async Task FailedDatabaseOpenKeepsTheCurrentDocumentUntilRetrySucceeds(string step){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        fake.Read=id=>Task.FromResult(Version(id));
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        var selected=Get<string>(workspace,"選択作業文書ID");
        Set(workspace,"選択表名","Items");
        var pending=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<T> Fail<T>(){await pending.Task;throw new IOException("接続が切れました");}
        if(step=="definition"){fake.Read=_=>Fail<DefinitionVersion>();}
        else{fake.PendingQueries=Fail<CatalogPage<DefinitionSummary>>();}
        var opening=(Task)Invoke(workspace,"DBを開く時Async","second")!;
        Assert.False(opening.IsCompleted);
        var during=Get<string?>(workspace,"選択作業文書ID");
        pending.SetResult();await opening;
        Assert.Equal("接続が切れました",Get<string>(workspace,"案内"));
        Assert.Equal("first",Get<string>(workspace,"選択DBID"));
        Assert.Equal(selected,during);
        Assert.Equal(selected,Get<string>(workspace,"選択作業文書ID"));
        Assert.Equal("Items",Get<string>(workspace,"選択表名"));
        Assert.Equal("first",Assert.Single(Get<文書タブ順序>(workspace,"タブ順序").順序));
        fake.Read=id=>Task.FromResult(Version(id));fake.PendingQueries=null;
        await(Task)Invoke(workspace,"DBを開く時Async","second")!;
        Assert.False(Get<bool>(workspace,"エラーか"));
        Assert.Equal("second",Get<string>(workspace,"選択DBID"));
        Assert.Equal("second",Get<string>(workspace,"選択作業文書ID"));
    }
    [Theory,InlineData("success"),InlineData("current"),InlineData("differentUser"),InlineData("permission"),InlineData("draftUser"),InlineData("removed")]
    public async Task RegisteredFunctionRequiresTheOriginalEditorThroughBothReads(string result){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        fake.Read=id=>Task.FromResult(Version(id));
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        await PrepareRegisteredFunction(workspace,fake);
        var definition=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var draft=new TaskCompletionSource<Draft?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(result=="draftUser"){fake.PendingDraft=draft.Task;}
        else{fake.Read=_=>definition.Task;}
        var opening=OpenRegisteredFunction(workspace);
        Assert.False(opening.IsCompleted);
        if(result=="permission"){Parameter(workspace,"利用者",new UserInfo("owner",[new("*",ManagementPermission.View)],false));}
        else if(result is "differentUser" or "draftUser"){Parameter(workspace,"利用者",new UserInfo("other",[new("*",ManagementPermission.All)],false));}
        if(result=="removed"){Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧").Remove("second");}
        if(result=="current"){definition.SetException(new IOException("関数を取得できません"));}
        else if(result=="draftUser"){draft.SetResult(null);}
        else{definition.SetResult(new(Designer.Empty("report","Reports") with{Kind=DefinitionKind.Query},2,"owner",DateTimeOffset.UtcNow));}
        await opening;
        if(result=="success"){
            Assert.False(Get<bool>(workspace,"エラーか"));
            Assert.Equal("second",Get<string>(workspace,"選択DBID"));
            var selected=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[Get<string>(workspace,"選択作業文書ID")];
            Assert.Equal("report",selected.定義ID);
            Assert.True(selected.登録関数か);
            Assert.Contains("second",Get<文書タブ順序>(workspace,"タブ順序").順序);
            return;
        }
        Assert.Empty(Get<Dictionary<string,Document>>(workspace,"関数定義文書"));
        if(result!="draftUser"){Assert.DoesNotContain("report",fake.DraftRequests);}
        Assert.Equal("first",Get<string>(workspace,"選択作業文書ID"));
        Assert.Equal("first",Assert.Single(Get<文書タブ順序>(workspace,"タブ順序").順序));
        if(result=="current"){Assert.Equal("関数を取得できません",Get<string>(workspace,"案内"));}
        if(result=="permission"){Assert.True(Get<bool>(workspace,"エラーか"));}
        if(result=="removed"){Assert.Contains("選び直",Get<string>(workspace,"案内"));}
    }
    private static async Task PrepareRegisteredFunction(管理ワークスペース workspace,TreeOperations fake){
        fake.Queries=[new(new("report","second",DefinitionKind.Query,"Reports","Run",false),2,"owner",DateTimeOffset.UtcNow,"artifact")];
        await(Task)Invoke(workspace,"DBツリー開閉時Async","second",true)!;
    }
    private static Task OpenRegisteredFunction(管理ワークスペース workspace)=>(Task)Invoke(workspace,"ツリー項目選択時","second",new CatalogObject("registered:report","Run","","RegisteredFunction",""),false,"C#")!;
    [Theory,InlineData("database","failed"),InlineData("database","success"),InlineData("database","authentication")]
    [InlineData("storage","failed"),InlineData("storage","success"),InlineData("storage","authentication")]
    [InlineData("function","failed"),InlineData("function","success"),InlineData("function","authentication")]
    public async Task LateOpenCannotReplaceTheNewSelectionOrItsMessage(string source,string result){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        var pending=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var target=source=="function"?"report":"second";
        fake.Read=id=>id==target?pending.Task:Task.FromResult(Version(id));
        if(source=="function"){await PrepareRegisteredFunction(workspace,fake);}
        var opening=(Task)(source switch{
            "storage"=>Invoke(workspace,"配置表を開くAsync",("second","Items")),
            "function"=>OpenRegisteredFunction(workspace),
            _=>Invoke(workspace,"DBを開く時Async","second")
        })!;
        Assert.False(opening.IsCompleted);
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        Set(workspace,"案内","新しい操作の結果");
        if(result=="success"){pending.SetResult(Version(target));}
        else if(result=="authentication"){pending.SetException(new ManagementException("Authentication","expired"));}
        else{pending.SetException(new IOException("旧要求"));}
        await opening;
        Assert.DoesNotContain("report",fake.DraftRequests);
        Assert.Equal("first",Get<string>(workspace,"選択DBID"));
        Assert.Equal("first",Get<string>(workspace,"選択作業文書ID"));
        Assert.Equal(result=="authentication"?"expired":"新しい操作の結果",Get<string>(workspace,"案内"));
        Assert.Equal(result=="authentication",Get<bool>(workspace,"エラーか"));
        Assert.Equal(result!="authentication",Get<bool>(workspace,"認証有効か"));
    }

    [Fact]public async Task ObsoleteSelectionCannotReportAMissingDatabaseOverTheCurrentSelection(){
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var fake=(TreeOperations)(object)operations;
        await using var workspace=Workspace(operations);
        fake.Read=id=>Task.FromResult(Version(id));
        Set(workspace,"カタログ版","v1");
        var pending=new TaskCompletionSource<CatalogPage<CatalogDatabase>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Page=(_,_)=>pending.Task;
        var opening=(Task)Invoke(workspace,"DBを開く時Async","second")!;
        Assert.False(opening.IsCompleted);
        var current=new CatalogPage<CatalogDatabase>([Get<CatalogDatabase[]>(workspace,"DB一覧")[0]],0,false,"v2");
        fake.Page=(_,_)=>Task.FromResult(current);
        await(Task)Invoke(workspace,"DBを開く時Async","first")!;
        Set(workspace,"案内","現在の操作");
        pending.SetResult(current);await opening;
        Assert.Equal("first",Get<string>(workspace,"選択DBID"));
        Assert.False(Get<bool>(workspace,"エラーか"));
        Assert.Equal("現在の操作",Get<string>(workspace,"案内"));
    }

    [Fact]public async Task DatabaseCaretRemainsActiveWhileSelectionIsLoading(){
        var pending=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);var reads=0;
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        ((TreeOperations)(object)operations).Read=id=>{reads++;if(reads==1){return pending.Task;}return Task.FromResult(Version(id));};
        await using var workspace=Workspace(operations);
        var selecting=(Task)Invoke(workspace,"DBを開く時Async","second")!;
        Assert.False(selecting.IsCompleted);Assert.NotEmpty(Get<System.Collections.IList>(workspace,"実行中の操作"));
        var expanding=(Task)Invoke(workspace,"DBツリー開閉時Async","second",true)!;
        var active=Get<System.Collections.IList>(workspace,"実行中の操作").Cast<object>().Last();
        var plan=Assert.IsType<OperationProgress>(active.GetType().GetProperty("進捗")!.GetValue(active));
        Assert.Equal(1,plan.DoneSteps);
        Assert.Equal("DB定義とスキーマの読み込み",plan.Current?.Name);
        var state=(ツリー展開状態)Invoke(workspace,"DBツリー状態","second")!;Assert.True(state.展開中か);
        await(Task)Invoke(workspace,"DBツリー開閉時Async","second",false)!;Assert.False(state.展開中か);
        pending.SetResult(Version("second"));
        await Task.WhenAll(selecting,expanding);
        Assert.Equal(1,reads);
        Assert.False(state.展開中か);Assert.Equal("second",Get<string>(workspace,"選択DBID"));
    }

    [Fact]public async Task RemovingDatabaseInvalidatesThePendingReadBeforeReopeningItsId(){
        var pending=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();var reads=0;
        ((TreeOperations)(object)operations).Read=id=>++reads==1?pending.Task:Task.FromResult(Version(id));
        await using var workspace=Workspace(operations);
        var opening=(Task)Invoke(workspace,"DBツリーを開閉Async","second",true)!;
        Invoke(workspace,"DB文書を外す",new CatalogDatabase("second","second","second",1,"",false));
        var reopening=(Task)Invoke(workspace,"DBツリーを開閉Async","second",true)!;
        pending.SetResult(Version("obsolete"));
        await reopening;
        Assert.Equal(2,reads);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>opening);
        Assert.Equal("second",Get<Dictionary<string,Document>>(workspace,"文書一覧")["second"].定義.Id);
        Assert.True(((ツリー展開状態)Invoke(workspace,"DBツリー状態","second")!).展開中か);
    }

    [Fact]public async Task RemovingDatabaseReleasesItsEditorsAndExpansionOnly(){
        await using var workspace=Workspace(DispatchProxy.Create<IManagementOperations,TreeOperations>());
        var editors=Get<Dictionary<(Document,bool),変更ソース表示>>(workspace,"DB比較欄");
        var documents=Get<Dictionary<string,Document>>(workspace,"文書一覧");
        foreach(var id in new[]{"first","second"}){
            var document=new Document(new(id,id,id,1,"",false),Version(id),null);
            documents.Add(id,document);
            editors.Add((document,false),new());editors.Add((document,true),new());
            ((ツリー展開状態)Invoke(workspace,"DBツリー状態",id)!).展開中か=true;
        }
        Invoke(workspace,"DB文書を外す",documents["first"].DB);
        Assert.Equal(2,editors.Count);
        Assert.All(editors.Keys,key=>Assert.Same(documents["second"],key.Item1));
        Assert.False(((ツリー展開状態)Invoke(workspace,"DBツリー状態","first")!).展開中か);
        Assert.True(((ツリー展開状態)Invoke(workspace,"DBツリー状態","second")!).展開中か);
    }

    private static 管理ワークスペース Workspace(IManagementOperations operations){
        var workspace=new 管理ワークスペース();Parameter(workspace,"管理操作",operations);Parameter(workspace,"利用者",new UserInfo("owner",[new("*",ManagementPermission.All)],false));
        Set(workspace,"DB一覧",new[]{new CatalogDatabase("first","first","first",1,"",false),new("second","second","second",1,"",false)});return workspace;
    }
    private static DefinitionVersion Version(string id)=>new(Designer.Empty(id,id),1,"owner",DateTimeOffset.UtcNow);
    private static async Task<string> Render<T>(Dictionary<string,object?> parameters)where T:IComponent{
        using var provider=new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime,StaticRenderScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async()=>{
            var output=await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters));return output.ToHtmlString();
        });
    }
    private static object? Invoke(object target,string name,params object?[] args)=>target.GetType().GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(target,args);
    private static T Get<T>(object target,string name)=>(T)target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(target)!;
    private static void Set(object target,string name,object? value)=>target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(target,value);
    private static void Parameter(object target,string name,object? value)=>target.GetType().GetProperty(name,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.SetValue(target,value);
    [Theory]
    [InlineData("switch")][InlineData("dispose")][InlineData("repeat")][InlineData("error")]
    [InlineData("refresh")][InlineData("return")][InlineData("reopen")]
    public async Task StorageOpenOnlyCompletesOnceForTheCurrentSelection(string action){
        var opened=new List<string>();
        using var services=new ServiceCollection().AddKeyedSingleton<Action<string>>("OpenStorageDirectory",opened.Add).BuildServiceProvider();
        var operations=DispatchProxy.Create<IManagementOperations,TreeOperations>();
        var pending=new TaskCompletionSource<ServerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        ((TreeOperations)operations).Info=pending.Task;
        var view=new 保存先状態ビュー();
        Parameter(view,"サービス",services);Parameter(view,"管理操作",operations);
        Invoke(view,"選ぶ","first");
        Task Open()=>(Task)Invoke(view,"保存先を開くAsync")!;
        var opening=Open();
        Assert.False(opening.IsCompleted);
        var duplicate=action=="repeat"?Open():Task.CompletedTask;
        if(action=="dispose"){view.Dispose();}
        if(action is "switch" or "error" or "return" or "reopen"){Invoke(view,"選ぶ","second");}
        if(action=="return"){Invoke(view,"選ぶ","first");}
        if(action=="refresh"){await (Task)Invoke(view,"再読込Async")!;}
        if(action=="reopen"){
            ((TreeOperations)operations).Info=null;
            await Open();
        }
        if(action=="error"){pending.SetException(new IOException("old request"));}
        else{pending.SetResult(new ServerInfo(Guid.NewGuid(),"fixture","fixture",[]));}
        await Task.WhenAll(opening,duplicate);
        Assert.Null(Get<string?>(view,"失敗"));
        if(action=="repeat"){Assert.Equal("first",Assert.Single(opened));}
        else if(action=="reopen"){Assert.Equal("second",Assert.Single(opened));}
        else{Assert.Empty(opened);}
        if(action!="dispose"){view.Dispose();}
    }
    public class TreeOperations:DispatchProxy{
        public Task<ServerInfo>? Info;
        public Func<string,Task<DefinitionVersion>> Read=null!;
        public bool RejectPublishedFunctions;
        public Task<Page<DraftSummary>>? Unpublished;
        public Func<long,string,Task<CatalogPage<CatalogDatabase>>>? Page;
        public CatalogPage<CatalogDatabase>? Databases;
        public Task<Draft?>? PendingDraft;
        public readonly List<string> DraftRequests=[];
        public int DefinitionReads;
        public int QueryReads;
        public string? QueryVersion;
        public Draft? Draft;
        public Func<CatalogRequest,CatalogPage<CatalogSchema>>? SchemaPage;
        public Func<CatalogRequest,CatalogPage<CatalogObject>>? ObjectPage;
        public Task<CatalogPage<CatalogObject>> Objects=Task.FromResult(new CatalogPage<CatalogObject>([],0,false,"v1"));
        public Task<CatalogPage<DefinitionSummary>>? PendingQueries;
        public DefinitionSummary[] Queries=[];
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.Name switch{
            nameof(IManagementOperations.InfoAsync)=>this.Info??Task.FromResult(new ServerInfo(Guid.NewGuid(),"fixture","fixture",[])),
            nameof(IManagementOperations.ReadRowsAsync) when args![0] is TableRowsRequest{Database:"system",Table:"StorageStatus"}=>Task.FromResult(new TableRows(0,[],false)),
            nameof(IManagementOperations.GetDefinitionAsync)=>this.ReadDefinition((string)args![0]!),
            nameof(IManagementOperations.UnpublishedDatabasesAsync) when this.Unpublished is not null=>this.Unpublished,
            nameof(IManagementOperations.DatabasesAsync) when this.Page is not null=>this.Page((long)args![0]!, (string)args[1]!),
            nameof(IManagementOperations.DatabasesAsync) when this.Databases is not null=>Task.FromResult(this.Databases),
            nameof(IManagementOperations.FindDraftAsync)=>ReadDraft((string)args![0]!),
            nameof(IManagementOperations.FunctionsAsync) when this.RejectPublishedFunctions=>Task.FromException<CatalogPage<FunctionSummary>>(new ManagementException("BuildMismatch","保管済み成果物が変更されています: dependency-004.dll")),
            nameof(IManagementOperations.FunctionsAsync)=>Task.FromResult(new CatalogPage<FunctionSummary>([],0,false,"")),
            nameof(IManagementOperations.SchemasAsync) when this.SchemaPage is not null=>Task.FromResult(this.SchemaPage((CatalogRequest)args![0]!)),
            nameof(IManagementOperations.ObjectsAsync) when this.ObjectPage is not null=>Task.FromResult(this.ObjectPage((CatalogRequest)args![0]!)),
            nameof(IManagementOperations.SchemasAsync)=>Task.FromResult(new CatalogPage<CatalogSchema>([],0,false,this.Databases?.VersionToken??"v1")),
            nameof(IManagementOperations.ObjectsAsync)=>this.Objects,
            nameof(IManagementOperations.QueriesAsync)=>this.PendingQueries??this.ReadQueries((CatalogRequest)args![0]!),
            _=>throw new InvalidOperationException(method.Name)
        };
        private Task<Draft?> ReadDraft(string id){this.DraftRequests.Add(id);return this.PendingDraft??Task.FromResult(this.Draft);}
        private Task<DefinitionVersion> ReadDefinition(string id){this.DefinitionReads++;return this.Read(id);}
        private Task<CatalogPage<DefinitionSummary>> ReadQueries(CatalogRequest request){
            this.QueryVersion=request.VersionToken;
            this.QueryReads++;
            return Task.FromResult(new CatalogPage<DefinitionSummary>(this.Queries,0,false,""));
        }
    }
}
