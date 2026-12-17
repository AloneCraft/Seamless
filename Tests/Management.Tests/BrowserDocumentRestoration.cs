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
using Document=Seamless.Management.Components.文書状態;

namespace Management.Tests;

public sealed class BrowserDocumentRestoration{
    private static readonly string Hash=new('A',64);
    private static Definition Definition(string id){var value=Designer.AddSchema(Designer.Apply(Designer.Empty(id,id),new("Items","",[new("Id","int",true)],[])),"dbo0");return value with{Source=value.Source with{Revision="fixture"},Migration=null};}
    private static CatalogDatabase DB(string id)=>new("db:"+id,id,id,1,Hash,false);
    private static ブラウザー保存文書 Reference(string id,string kind="Table",string objectId="Items",string schema="",string view="構造")=>new("db:"+id,1,Hash,id,1,Hash,Definition(id).Hash(),kind,objectId,schema,view);
    private static ブラウザー表示状態 State(ブラウザー保存文書[] documents,int? selected)=>new(4,[],false,0){SidebarWidth=254,SidebarCollapsed=false,DatabaseOrder=[],Documents=documents,SelectedDocument=selected};
    [Fact]public void MixedWorkspacePreservesDataOnlyObjectsAndOptimizationTabs(){
        var items=new (string Kind,string View)[]{("Set","データ"),("SystemView","データ"),("SystemProperty","データ"),("Property","C#"),
            ("View","最適化"),("ScalarFunction","最適化"),("TableFunction","最適化")};
        var template=Reference("a");
        var documents=items.Select(item=>template with{Kind=item.Kind,View=item.View,ObjectId=item.Kind+"1"}).ToArray();
        State(documents,4).検証();
        foreach(var kind in new[]{"Set","SystemView","SystemProperty","Property","RegisteredFunction","Table"}){
            Assert.Throws<InvalidOperationException>(()=>(template with{Kind=kind,View="最適化"}).検証());
        }
    }

    [Fact]public Task PhysicalStoreOpensTableByDefinitionIdWhenTableNamesOverlap()=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");Cache(workspace,"b");Set(workspace,"物理構成表示",true);
        await (Task)Invoke(workspace,"配置表を開くAsync",("b","Items"))!;
        var documents=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧");
        var selected=documents[Get<string>(workspace,"選択作業文書ID")];
        Assert.False(Get<bool>(workspace,"物理構成表示"));
        Assert.Equal("db:b",selected.DBID);Assert.Equal("Items",selected.対象?.Id);
    });
    [Fact]public void FormatFourRequiresBoundedExactMetadataAndKeepsAllEarlierFormatsReadable(){
        var value=State([Reference("a")],0);value.検証();var restored=JsonSerializer.Deserialize<ブラウザー表示状態>(JsonSerializer.Serialize(value))!;restored.検証();Assert.Equal(value.Documents,restored.Documents);Assert.Equal(0,restored.SelectedDocument);
        foreach(var invalid in new[]{value with{Format=3},value with{Documents=null},value with{SelectedDocument=1},value with{Documents=[Reference("a"),Reference("a")]},value with{Documents=Enumerable.Repeat(Reference("a"),33).ToArray()}}){Assert.Throws<InvalidOperationException>(invalid.検証);}
        foreach(var invalid in new[]{Reference("a") with{Version=9007199254740992},Reference("a") with{ArtifactHash="unknown"},Reference("a") with{ObjectId=""},Reference("a") with{View="実行計画"}}){Assert.Throws<InvalidOperationException>(invalid.検証);}
        new ブラウザー表示状態(1,[],false,0).検証();new ブラウザー表示状態(2,[],false,0){SidebarWidth=254,SidebarCollapsed=false}.検証();new ブラウザー表示状態(3,[],false,0){SidebarWidth=254,SidebarCollapsed=false,DatabaseOrder=[]}.検証();
    }
    [Fact]public Task ExactReferencesRestoreOrderedDocumentsAndSelectionWithoutPersistingSourceOrData()=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");Prepare(workspace,[Reference("a","Database","","","DB情報"),Reference("a"),Reference("a","Schema","","dbo0","DB情報")],1);
        Assert.True(await Restore(workspace));Assert.Empty(Get<HashSet<string>>(workspace,"文書復元案内"));var tabs=Get<文書タブ順序>(workspace,"タブ順序").順序;var documents=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧");
        Assert.Equal(new[]{"","Items","dbo0"},tabs.Select(id=>documents[id].名前));Assert.Equal(tabs[1],Get<string>(workspace,"選択作業文書ID"));Assert.Equal("構造",documents[tabs[1]].表示);
        var saved=((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!;Assert.Equal(3,saved.文書.Length);Assert.Equal(1,saved.選択);
        var json=JsonSerializer.Serialize(State(saved.文書,saved.選択));Assert.DoesNotContain("Database.cs",json);Assert.DoesNotContain("public partial",json);Assert.DoesNotContain("Arguments",json);Assert.DoesNotContain("Source",json);Assert.DoesNotContain("ExecutionId",json);
    });
    [Theory][InlineData("version")][InlineData("artifact")][InlineData("definition")][InlineData("missing")][InlineData("permission")]
    public Task ChangedOrMissingReferencesAndPermissionLossNeverFallBackToMatchingNames(string change)=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");var saved=Reference("a");
        if(change=="version"){saved=saved with{DatabaseVersion=2};}if(change=="artifact"){saved=saved with{ArtifactHash=new('B',64)};}if(change=="definition"){saved=saved with{DefinitionHash=new('C',64)};}if(change=="missing"){saved=saved with{ObjectId="RenamedItems"};}if(change=="permission"){SetUser(workspace,new("viewer",[new("*",ManagementPermission.View)],false));}
        Prepare(workspace,[saved],0);Assert.True(await Restore(workspace));Assert.Empty(Get<文書タブ順序>(workspace,"タブ順序").順序);Assert.NotEmpty(Get<HashSet<string>>(workspace,"文書復元案内"));
    });
    [Fact]public Task UnreadPagesRemainPendingAndEmptyDocumentStateClosesOnlyTheInitialTabs()=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");Set(workspace,"次ページがあるか",true);Prepare(workspace,[Reference("b")],0);Assert.False(await Restore(workspace));Assert.Null(Invoke(workspace,"保存文書を取得"));
        Cache(workspace,"b");Set(workspace,"次ページがあるか",false);Assert.True(await Restore(workspace));var selected=Get<string>(workspace,"選択作業文書ID");Assert.Equal("db:b",Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[selected].DBID);
        Prepare(workspace,[],null);Assert.True(await Restore(workspace));Assert.Empty(Get<文書タブ順序>(workspace,"タブ順序").順序);Assert.Null(Get<string?>(workspace,"選択作業文書ID"));
    });
    [Fact]public Task UnsavedCodeRowsAndDefinitionChangesAreExcludedAndNeverCopiedIntoStorage()=>WithWorkspace(workspace=>{
        Cache(workspace,"a");Invoke(workspace,"文書を選ぶ","db:a");var target=(対象文書状態)Invoke(workspace,"対象文書を取得","db:a",Designer.Objects(Definition("a")).Single(item=>item.Id=="Items"),null!,null!)!;
        Get<文書タブ順序>(workspace,"タブ順序").追加(target.ID);target.編集中か=true;
        Assert.Empty((((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!).文書);Assert.NotNull(Get<string>(workspace,"文書保存診断"));
        target.編集中か=false;target.データ編集中か=true;Assert.Empty((((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!).文書);target.データ編集中か=false;
        var definition=Get<Dictionary<string,Document>>(workspace,"文書一覧")["db:a"];definition.定義=definition.定義 with{WritesData=true};Assert.Empty((((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!).文書);return Task.CompletedTask;
    });
    [Theory][InlineData(false)][InlineData(true)]public Task SlowResponsesCannotReplaceNewSelectionOrUseRevokedPermission(bool revoke)=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");Set(workspace,"DB一覧",new[]{DB("a"),DB("b")});var operations=(RestoreOperations)Get<IManagementOperations>(workspace,"管理操作");operations.Delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        Prepare(workspace,[Reference("b")],0);var restore=Restore(workspace);Assert.False(restore.IsCompleted);
        if(revoke){SetUser(workspace,new("owner",[],false));}else{Invoke(workspace,"文書を選ぶ","db:a");}
        operations.Delayed.SetResult(new(Definition("b"),1,"owner",DateTimeOffset.UtcNow,Hash));await restore;
        Assert.DoesNotContain(Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧").Values,item=>item.DBID=="db:b");Assert.NotEmpty(Get<HashSet<string>>(workspace,"文書復元案内"));
        if(revoke){Assert.DoesNotContain("db:b",Get<Dictionary<string,Document>>(workspace,"文書一覧"));}
        else{Assert.Equal("db:a",Get<string>(workspace,"選択DBID"));}
    });
    [Theory,InlineData("cached"),InlineData("normal"),InlineData("selection"),InlineData("permission"),InlineData("user")]
    [InlineData("replaced"),InlineData("changedDuringDraft"),InlineData("tab"),InlineData("sameTab"),InlineData("wrongVersion")]
    [InlineData("wrongArtifact"),InlineData("wrongDefinition"),InlineData("tabClosed")]
    public Task RegisteredFunctionRestorationChecksEachReadAndKeepsTheCurrentSelection(string change)=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");var definition=new Definition("registered-query","a",DefinitionKind.Query,"Functions","Run",new("fixture",[new("Function.cs","public static class Functions { public static int Run()=>3; }")],[]));var hash=new string('C',64);
        var function=new FunctionSummary(new(FunctionOrigin.RegisteredEntry,"db:a",definition.Id,definition.Id),"Registered","",3,hash,false);Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧")["db:a"]=[function];
        var documents=Get<Dictionary<string,Document>>(workspace,"関数定義文書");
        var version=new DefinitionVersion(definition,3,"owner",DateTimeOffset.UtcNow,hash);
        var operations=(RestoreOperations)Get<IManagementOperations>(workspace,"管理操作");
        var tabs=Get<文書タブ順序>(workspace,"タブ順序");
        tabs.追加("db:a");
        if(change=="cached"){documents[definition.Id]=new(DB("a"),version,null);}
        else{operations.Delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);}
        if(change=="changedDuringDraft"){operations.DraftRead=new(TaskCreationOptions.RunContinuationsAsynchronously);operations.Delayed!.SetResult(version);}
        var reference=new ブラウザー保存文書("db:a",1,Hash,definition.Id,3,hash,definition.Hash(),"RegisteredFunction","registered:"+definition.Id,"","構造");
        Prepare(workspace,[reference],0);
        var restore=Restore(workspace);
        if(change!="cached"){
            Assert.False(restore.IsCompleted);
            switch(change){
                case "selection":Invoke(workspace,"文書を選ぶ","db:a");break;
                case "permission":SetUser(workspace,new("owner",[new("*",ManagementPermission.View)],false));break;
                case "user":SetUser(workspace,new("other",[new("*",ManagementPermission.All)],false));break;
                case "tab":tabs.追加("db:b");break;
                case "tabClosed":tabs.削除("db:a");break;
                case "sameTab":Assert.False(tabs.追加("db:a"));break;
                case "replaced":case "changedDuringDraft":Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧")["db:a"]=[function with{Version=4}];break;
            }
            if(change=="changedDuringDraft"){operations.DraftRead!.SetResult(null);}
            else{operations.Delayed!.SetResult(change switch{
                "wrongVersion"=>version with{Version=4},
                "wrongArtifact"=>version with{ArtifactHash=new string('D',64)},
                "wrongDefinition"=>version with{Definition=definition with{Id="other"}},
                _=>version
            });}
        }
        Assert.True(await restore);
        if(change is not ("cached" or "normal" or "sameTab")){
            Assert.Equal(change=="changedDuringDraft"?1:0,operations.DraftReads);
            Assert.Empty(documents);
            Assert.NotEmpty(Get<HashSet<string>>(workspace,"文書復元案内"));
            if(change=="tabClosed"){Assert.Empty(tabs.順序);}
            else{Assert.Equal(change=="tab"?new[]{"db:a","db:b"}:new[]{"db:a"},tabs.順序);}
            return;
        }
        Assert.Empty(Get<HashSet<string>>(workspace,"文書復元案内"));
        var selected=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[Get<string>(workspace,"選択作業文書ID")];Assert.True(selected.登録関数か);Assert.Equal(definition.Id,selected.定義ID);
        var saved=((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!;Assert.Equal(reference,Assert.Single(saved.文書));
    });
    [Fact]public Task SeparateDatabaseViewAndWildcardEditGrantsRestoreTheSameSourceAuthorizedDocument()=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");SetUser(workspace,new("owner",[new("a",ManagementPermission.View),new("*",ManagementPermission.Edit)],false));
        var reference=Reference("a");Prepare(workspace,[reference],0);Assert.True(await Restore(workspace));Assert.Empty(Get<HashSet<string>>(workspace,"文書復元案内"));
        var selected=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[Get<string>(workspace,"選択作業文書ID")];Assert.Equal("Items",selected.対象!.Id);
        var saved=((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!;Assert.Equal(reference,Assert.Single(saved.文書));Assert.Equal(0,saved.選択);
    });
    [Theory][InlineData(false)][InlineData(true)]public Task PublishedReferencesRestoreForViewOnlyAndRejectChangedArtifacts(bool changed)=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");SetUser(workspace,new("owner",[new("a",ManagementPermission.View)],false));
        Get<Dictionary<string,公開DB表示状態>>(workspace,"公開DB一覧")["db:a"]=new(DB("a"),"v",["dbo0"],Designer.Objects(Definition("a")));
        var reference=Reference("a") with{PublishedOnly=true,DefinitionHash="",View="データ"};if(changed){reference=reference with{ArtifactHash=new('B',64)};}
        var state=State([reference],0) with{Format=5};state.検証();Invoke(workspace,"文書復元を準備",state);Assert.True(await Restore(workspace));
        if(changed){Assert.Empty(Get<文書タブ順序>(workspace,"タブ順序").順序);Assert.NotEmpty(Get<HashSet<string>>(workspace,"文書復元案内"));}
        else{Assert.Empty(Get<HashSet<string>>(workspace,"文書復元案内"));var selected=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")[Get<string>(workspace,"選択作業文書ID")];Assert.Equal("Items",selected.対象!.Id);var saved=((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!;Assert.Equal(reference,Assert.Single(saved.文書));}
    });
    [Fact]public Task PublishedDatabaseAndTableRestoreInOrderWithoutTreatingTheirDisplayAsUserNavigation()=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");SetUser(workspace,new("owner",[new("a",ManagementPermission.View)],false));
        Get<Dictionary<string,公開DB表示状態>>(workspace,"公開DB一覧")["db:a"]=new(DB("a"),"v",["dbo0"],Designer.Objects(Definition("a")));Invoke(workspace,"文書を選ぶ","db:a");
        var references=new[]{Reference("a","Database","","","DB情報") with{PublishedOnly=true,DefinitionHash=""},Reference("a") with{PublishedOnly=true,DefinitionHash="",View="データ"}};
        var state=State(references,1) with{Format=5};state.検証();Invoke(workspace,"文書復元を準備",state);Assert.True(await Restore(workspace));Assert.Empty(Get<HashSet<string>>(workspace,"文書復元案内"));
        var tabs=Get<文書タブ順序>(workspace,"タブ順序").順序;var documents=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧");Assert.Equal(new[]{"DB情報","データ"},tabs.Select(id=>documents[id].表示));Assert.Equal("Items",documents[tabs[1]].対象!.Id);Assert.Equal(tabs[1],Get<string>(workspace,"選択作業文書ID"));
        var saved=((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!;Assert.Equal(references,saved.文書);Assert.Equal(1,saved.選択);
    });
    [Theory][InlineData(false)][InlineData(true)]public Task SlowPublishedMetadataCannotReplaceUserSelectionOrUseRevokedPermission(bool revoke)=>WithWorkspace(async workspace=>{
        Cache(workspace,"a");Cache(workspace,"b");SetUser(workspace,new("owner",[new("*",ManagementPermission.View)],false));Invoke(workspace,"文書を選ぶ","db:b");
        var operations=(RestoreOperations)Get<IManagementOperations>(workspace,"管理操作");operations.DelayedSchemas=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var reference=Reference("a") with{PublishedOnly=true,DefinitionHash="",View="データ"};Invoke(workspace,"文書復元を準備",State([reference],0) with{Format=5});var restore=Restore(workspace);Assert.False(restore.IsCompleted);
        if(revoke){SetUser(workspace,new("owner",[],false));}else{Invoke(workspace,"文書を選ぶ","db:b");}
        operations.DelayedSchemas.SetResult(new([],0,false,"v"));await restore;Assert.NotEmpty(Get<HashSet<string>>(workspace,"文書復元案内"));Assert.DoesNotContain(Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧").Values,item=>item.DBID=="db:a"&&item.対象 is not null);Assert.Equal("db:b",Get<string>(workspace,"選択DBID"));
    });
    [Theory][InlineData("removed")][InlineData("changed")][InlineData("editable")][InlineData("permission")]
    public Task InvalidatedRestoreLeavesOtherDocumentsAvailable(string scenario)=>WithWorkspace(async workspace=>{
        Cache(workspace,"b");
        var db=DB("a");
        Set(workspace,"DB一覧",new[]{db,DB("b")});
        Invoke(workspace,"文書を選ぶ","db:b");
        var operations=(RestoreOperations)Get<IManagementOperations>(workspace,"管理操作");
        if(scenario=="editable"){
            operations.Delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);
            Prepare(workspace,[Reference("a")],0);
        }else{
            SetUser(workspace,new("owner",[new("*",ManagementPermission.View)],false));
            operations.DelayedSchemas=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var reference=Reference("a") with{PublishedOnly=true,DefinitionHash="",View="データ"};
            Invoke(workspace,"文書復元を準備",State([reference],0) with{Format=5});
        }
        var restore=Restore(workspace);
        Assert.False(restore.IsCompleted);
        if(scenario=="permission"){SetUser(workspace,new("owner",[new("*",ManagementPermission.All)],false));}
        else if(scenario=="changed"){Set(workspace,"DB一覧",new[]{db with{Version=2},DB("b")});}
        else{Invoke(workspace,"DB文書を外す",db);Set(workspace,"DB一覧",new[]{DB("b")});}
        operations.DelayedSchemas?.SetResult(new([],0,false,"v"));
        operations.Delayed?.SetResult(new(Definition("a"),1,"owner",DateTimeOffset.UtcNow,Hash));
        await restore;
        Assert.NotEmpty(Get<HashSet<string>>(workspace,"文書復元案内"));
        Assert.DoesNotContain(Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧").Values,item=>item.DBID=="db:a");
        Assert.Equal("db:b",Get<string>(workspace,"選択DBID"));
    });
    [Fact]public Task RemovingOneRestoringDatabaseStillOpensTheNextTree()=>WithWorkspace(async workspace=>{
        Cache(workspace,"b");
        var db=DB("a");
        Set(workspace,"DB一覧",new[]{db,DB("b")});
        var storage=new DelayedStorage();
        storage.Release.SetResult();
        Set(workspace,"表示状態情報読込済みか",true);
        Set(workspace,"表示状態操作",storage);
        Get<HashSet<string>>(workspace,"表示状態復元待ちDB").UnionWith(["db:a","db:b"]);
        var operations=(RestoreOperations)Get<IManagementOperations>(workspace,"管理操作");
        operations.Delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var restore=(Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
        Assert.False(restore.IsCompleted);
        Invoke(workspace,"DB文書を外す",db);
        Set(workspace,"DB一覧",new[]{DB("b")});
        operations.Delayed.SetResult(new(Definition("a"),1,"owner",DateTimeOffset.UtcNow,Hash));
        await restore;
        Assert.Equal("db:b",Assert.Single(Assert.Single(storage.Open)));
        Assert.True(((ツリー展開状態)Invoke(workspace,"DBツリー状態","db:b")!).展開中か);
    });
    [Fact]public Task RestoreLimitNoticeFollowsOpeningAndClosingTheLastDocument()=>WithWorkspace(async (workspace,html)=>{
        var storage=new DelayedStorage();
        storage.Release.SetResult();
        Set(workspace,"表示状態情報読込済みか",true);
        Set(workspace,"表示状態操作",storage);
        var order=Get<文書タブ順序>(workspace,"タブ順序");
        for(var index=0;index<33;index++){
            var id="sample"+index;
            Cache(workspace,id);
            Invoke(workspace,"文書を選ぶ","db:"+id);
            order.追加(Get<string>(workspace,"選択作業文書ID"));
        }
        workspace.Refresh();
        await (Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
        Assert.Contains("Ctrl+K",System.Net.WebUtility.HtmlDecode(html()));
        Invoke(workspace,"作業文書を閉じる",order.順序[^1]);
        await (Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
        Assert.DoesNotContain("Ctrl+K",System.Net.WebUtility.HtmlDecode(html()));
        var saved=((ブラウザー保存文書[] 文書,int? 選択))Invoke(workspace,"保存文書を取得")!;
        Assert.Equal(32,saved.文書.Length);
    });
    [Theory][InlineData("tree")][InlineData("document")][InlineData("expired")]
    public Task RestorationNeverWritesToPreviousBrowserSession(string change)=>WithWorkspace(async workspace=>{
        var storage=new DelayedStorage();
        storage.Release.SetResult();
        Set(workspace,"表示状態情報読込済みか",true);
        Set(workspace,"表示状態操作",storage);
        Set(workspace,"DB一覧",new[]{DB("b")});
        var operations=(RestoreOperations)Get<IManagementOperations>(workspace,"管理操作");
        operations.Delayed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        if(change=="document"){Prepare(workspace,[Reference("b")],0);}
        else{Get<HashSet<string>>(workspace,"表示状態復元待ちDB").Add("db:b");}
        var history=typeof(管理ワークスペース).GetProperty("外部接続履歴キー",BindingFlags.Instance|BindingFlags.NonPublic)!;
        Assert.NotNull(history.GetValue(workspace));
        var restore=(Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
        Assert.False(restore.IsCompleted);
        if(change=="expired"){Set(workspace,"認証有効か",false);}
        else{SetUser(workspace,new("other",[new("*",ManagementPermission.All)],false));}
        operations.Delayed.SetResult(new(Definition("b"),1,"owner",DateTimeOffset.UtcNow,Hash));
        await restore;
        Assert.Null(history.GetValue(workspace));
        Assert.Empty(storage.Saved);
        Assert.DoesNotContain("db:b",Get<Dictionary<string,Document>>(workspace,"文書一覧"));
    });
    [Theory,InlineData("import","user"),InlineData("initialize","instance"),InlineData("read","expired")]
    [InlineData("save","user"),InlineData("save","instance"),InlineData("save","disabled"),InlineData("save","expired"),InlineData("save","same")]
    [InlineData("restoreScroll","user")]
    public Task BrowserStorageStopsAfterTheOwnerChangesDuringAnAwait(string step,string change)=>WithWorkspace(async workspace=>{
        var storage=new DelayedStorage{PauseAt=step};
        typeof(管理ワークスペース).GetProperty("スクリプト",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(workspace,storage);
        Set(workspace,"表示状態情報読込済みか",true);
        var prepare=(Task)Invoke(workspace,"ブラウザー表示状態を準備Async")!;
        if(step is "save" or "restoreScroll"){await prepare;}
        var pending=step is "save" or "restoreScroll"?(Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!:prepare;
        Assert.False(pending.IsCompleted);
        switch(change){
            case "expired":Set(workspace,"認証有効か",false);break;
            case "instance":Set(workspace,"表示状態インスタンスID",Guid.NewGuid());break;
            default:SetUser(workspace,new(change=="user"?"other":"owner",[new("*",ManagementPermission.All)],change=="disabled"));break;
        }
        storage.Release.SetResult();
        await pending;
        var expected=new[]{"import","initialize","read","save","restoreScroll"}.TakeWhile(name=>name!=step).Append(step).ToList();
        if(change=="same"){expected.Add("restoreScroll");}
        else if(step!="import"){expected.Add("dispose");}
        Assert.Equal(expected,storage.Calls);
        if(change!="same"){
            await(Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
            Assert.Equal(expected,storage.Calls);
        }
    });
    [Theory,InlineData("read"),InlineData("save"),InlineData("notification"),InlineData("whileSaving")]
    public Task FailedBrowserStorageDetachesTheListenerWithoutResettingTheCurrentImport(string failure)=>WithWorkspace(async workspace=>{
        var storage=new DelayedStorage{FailAt=failure};
        if(failure!="whileSaving"){storage.Release.SetResult();}
        typeof(管理ワークスペース).GetProperty("スクリプト",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(workspace,storage);
        Set(workspace,"表示状態情報読込済みか",true);
        var history=typeof(管理ワークスペース).GetProperty("外部接続履歴キー",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var key=Assert.IsType<string>(history.GetValue(workspace));
        await(Task)Invoke(workspace,"ブラウザー表示状態を準備Async")!;
        if(failure=="notification"){await workspace.表示状態保存失敗Async();}
        var update=(Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
        if(failure=="whileSaving"){
            Assert.False(update.IsCompleted);
            await workspace.表示状態保存失敗Async();
            storage.Release.SetResult();
        }
        await update;
        Assert.Contains("保存・復元できません",Get<string>(workspace,"表示状態診断"));
        Assert.Single(storage.Calls,name=>name=="dispose");
        Assert.DoesNotContain("restoreScroll",storage.Calls);
        Assert.Equal(key,history.GetValue(workspace));
        SetUser(workspace,new("other",[new("*",ManagementPermission.All)],false));
        Assert.Null(history.GetValue(workspace));
        var count=storage.Calls.Count;
        await(Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
        Assert.Equal(count,storage.Calls.Count);
    });
    [Fact]public Task ASlowBrowserSaveKeepsTheLastTreeChangeWithoutAnotherRender()=>WithWorkspace(async workspace=>{
        var storage=new DelayedStorage();
        Set(workspace,"表示状態情報読込済みか",true);
        Set(workspace,"表示状態操作",storage);
        Set(workspace,"システム展開か",false);
        Task Render()=>(Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
        var first=Render();
        Assert.Equal(new[]{false},storage.Saved);
        foreach(var expanded in new[]{true,false,true}){
            Set(workspace,"システム展開か",expanded);
            await Render();
        }
        Assert.Single(storage.Saved);
        storage.Release.SetResult();
        await first;
        Assert.Equal(new[]{false,true},storage.Saved);
        await Render();
        Assert.Equal(2,storage.Saved.Count);
    });
    [Fact]public Task OpenDatabaseChangesIncludePendingIdsWithoutDuplicateSaves()=>WithWorkspace(async workspace=>{
        var storage=new DelayedStorage();
        storage.Release.SetResult();
        Set(workspace,"表示状態情報読込済みか",true);
        Set(workspace,"表示状態操作",storage);
        Task Render()=>(Task)Invoke(workspace,"ブラウザー表示状態を反映Async")!;
        var pending=Get<HashSet<string>>(workspace,"表示状態復元待ちDB");
        pending.Add("db:b");
        var a=(ツリー展開状態)Invoke(workspace,"DBツリー状態","db:a")!;
        a.展開中か=true;
        await Render();
        Assert.Equal(new[]{"db:a","db:b"},Assert.Single(storage.Open));
        var b=(ツリー展開状態)Invoke(workspace,"DBツリー状態","db:b")!;
        b.展開中か=true;
        await Render();
        pending.Remove("db:b");
        await Render();
        Assert.Single(storage.Open);
        a.展開中か=false;
        pending.Add("db:c");
        await Render();
        Assert.Equal(2,storage.Open.Count);
        Assert.Equal(new[]{"db:b","db:c"},storage.Open[1]);
    });
    private sealed class DelayedStorage:IJSObjectReference,IJSRuntime{
        internal string? FailAt;
        internal string PauseAt="save";
        internal readonly List<string> Calls=[];
        internal readonly List<string[]> Open=[];
        internal readonly List<bool> Saved=[];
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>this.InvokeAsync<T>(name,default,args);
        public async ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args){
            this.Calls.Add(name);
            if(name=="save"){
                var state=(ブラウザー表示状態)args![0]!;
                this.Saved.Add(state.SystemExpanded);
                this.Open.Add(state.OpenDatabaseIds);
            }else{Assert.True(name is "import" or "initialize" or "read" or "restoreScroll" or "dispose");}
            if(name==this.FailAt){throw new JSException("storage failed");}
            if(name==this.PauseAt){await this.Release.Task.WaitAsync(token);}
            if(name is "import" or "initialize"){return (T)(object)this;}
            return default!;
        }
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    private static Task WithWorkspace(Func<WorkspaceStartup.TestWorkspace,Task> action)=>WithWorkspace((workspace,_)=>action(workspace));
    private static async Task WithWorkspace(Func<WorkspaceStartup.TestWorkspace,Func<string>,Task> action){
        var operations=DispatchProxy.Create<IManagementOperations,RestoreOperations>();using var provider=PublishedMetadataDocuments.RenderServices(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;var root=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value)},{"利用者",new UserInfo("owner",[new("*",ManagementPermission.All)],false)}}));
            var instance=Guid.NewGuid();Set(workspace!,"表示状態インスタンスID",instance);Assert.Equal(ブラウザー表示状態.保存キー(instance,workspace!.利用者),Invoke(workspace,"表示状態の保存先を設定"));await action(workspace,root.ToHtmlString);
        });
    }
    private static void Cache(管理ワークスペース workspace,string id){
        var db=DB(id);var databases=Get<CatalogDatabase[]>(workspace,"DB一覧");Set(workspace,"DB一覧",databases.Where(item=>item.Id!=db.Id).Append(db).ToArray());Get<Dictionary<string,Document>>(workspace,"文書一覧")[db.Id]=new(db,new(Definition(id),1,"owner",DateTimeOffset.UtcNow,Hash),null);Get<Dictionary<string,FunctionSummary[]>>(workspace,"登録関数一覧")[db.Id]=[];
    }
    private static void Prepare(object workspace,ブラウザー保存文書[] documents,int? selected){var value=State(documents,selected);value.検証();Invoke(workspace,"文書復元を準備",value);}
    private static Task<bool> Restore(object workspace)=>(Task<bool>)Invoke(workspace,"保存文書を復元Async")!;
    private static void SetUser(object workspace,UserInfo user)=>typeof(管理ワークスペース).GetProperty("利用者")!.SetValue(workspace,user);
    private static FieldInfo Field(string name)=>typeof(管理ワークスペース).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!;
    private static T Get<T>(object workspace,string name){if(name=="管理操作"){return(T)typeof(管理ワークスペース).GetProperty(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(workspace)!;}return(T)Field(name).GetValue(workspace)!;}
    private static void Set(object workspace,string name,object value)=>Field(name).SetValue(workspace,value);
    private static object? Invoke(object workspace,string name,params object?[] args)=>typeof(管理ワークスペース).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(workspace,args);
    public class RestoreOperations:DispatchProxy{
        public int DraftReads;
        public TaskCompletionSource<Draft?>? DraftRead;
        private Task<Draft?> ReadDraft(){this.DraftReads++;return this.DraftRead?.Task??Task.FromResult<Draft?>(null);}
        public TaskCompletionSource<DefinitionVersion>? Delayed{get;set;}
        public TaskCompletionSource<CatalogPage<CatalogSchema>>? DelayedSchemas{get;set;}
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.Name switch{
            nameof(IManagementOperations.InfoAsync)=>Task.FromResult(new ServerInfo(Guid.NewGuid(),"fixture","fixture",[])),
            nameof(IManagementOperations.DatabasesAsync)=>Task.FromResult(new CatalogPage<CatalogDatabase>([],0,false,"v")),
            nameof(IManagementOperations.GetDefinitionAsync)=>this.Delayed!.Task,
            nameof(IManagementOperations.FindDraftAsync)=>this.ReadDraft(),
            nameof(IManagementOperations.SchemasAsync)=>this.DelayedSchemas!.Task,
            nameof(IManagementOperations.ObjectsAsync)=>Task.FromResult(new CatalogPage<CatalogObject>(Designer.Objects(Definition("a")),0,false,"v")),
            nameof(IManagementOperations.QueriesAsync)=>Task.FromResult(new CatalogPage<DefinitionSummary>([],0,false,"v")),
            _=>throw new InvalidOperationException("Unexpected operation "+method.Name)
        };
    }
}
