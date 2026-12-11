using System.Reflection;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;

namespace Management.Tests;

public sealed class PublishedMetadataDocuments{
    private static ServiceProvider RenderServices(IManagementOperations operations)=>new ServiceCollection()
        .AddLogging().AddSingleton(operations).AddSingleton<IJSRuntime,StaticRenderScripts>()
        .AddSingleton<IManagerBrowserSessions>(_=>new LocalBrowserSessions(Guid.NewGuid()))
        .AddSingleton(provider=>new ManagerStageReplaySession(new(null),provider.GetRequiredService<IManagerBrowserSessions>(),()=>Task.FromResult<string?>(null)))
        .BuildServiceProvider();

    private static async Task OpenCatalogAsync(WorkspaceStartup.TestWorkspace workspace){
        await workspace.ReadCatalogAsync();
        var database=new CatalogDatabase("db:db","Native","db",1,MetadataOperations.Hash,false);
        await (Task)typeof(管理ワークスペース).GetMethod("DB文書を読み込むAsync",BindingFlags.Instance|BindingFlags.NonPublic)!
            .Invoke(workspace,[database])!;
        workspace.Refresh();
    }
    [Theory]
    [InlineData("最適化前","Original body")]
    [InlineData("最適化後","Generated body")]
    [InlineData("取り込み元SQL","SELECT 42")]
    public async Task SelectedPublishedCodeUsesTheReadonlyEditor(string selection,string text){
        var operations=DispatchProxy.Create<IManagementOperations,MetadataOperations>();
        var calls=(MetadataOperations)operations;
        calls.ViewSource=new("Original body","Generated body","SELECT 42");
        var database=new CatalogDatabase("db:db","Native","db",1,MetadataOperations.Hash,false);
        var document=new 対象文書状態(database.Id,database.DefinitionId,MetadataOperations.View){公開表示=selection};
        using var services=RenderServices(operations);
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var output=await renderer.RenderComponentAsync<公開対象文書>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(公開対象文書.DB)]=database,
                [nameof(公開対象文書.状態)]=document,
                [nameof(公開対象文書.表示中か)]=true,
                [nameof(公開対象文書.カタログ版)]="v1"
            }));
            var html=WebUtility.HtmlDecode(output.ToHtmlString());
            var panel=表示タブ列.欄ID(document.ID,selection);
            Assert.Contains($"aria-selected=\"true\" aria-controls=\"{panel}\"",html);
            Assert.Contains($"role=\"tabpanel\" id=\"{panel}\"",html);
            Assert.Contains("data-コードコピー=",html);
            Assert.Contains("readonly",html);
            Assert.Contains(text,html);
            Assert.Equal(0,calls.SourceCalls);
        });
    }
    [Fact]public async Task SharedTabsExposeTheSelectedViewInBothStates(){
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            foreach(var selection in new[]{"source","graph","missing","disabled"}){
                var rendered=await renderer.RenderComponentAsync<表示タブ列>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                    [nameof(表示タブ列.ラベル)]="リレーションシップの表示",
                    [nameof(表示タブ列.項目)]=new 表示タブ列.項目情報[]{new("source","C#"),new("graph","グラフ"),new("disabled","無効",無効か:true)},
                    [nameof(表示タブ列.接頭辞)]="relationship",
                    [nameof(表示タブ列.選択ID)]=selection
                }));
                var sourceSelected=selection!="graph";
                var html=rendered.ToHtmlString();
                Assert.Contains("role=\"tablist\"",html);
                Assert.Contains($"aria-selected=\"{(sourceSelected?"true":"false")}\" aria-controls=\"relationship-source\"",html);
                Assert.Contains($"aria-selected=\"{(sourceSelected?"false":"true")}\" aria-controls=\"relationship-graph\"",html);
                Assert.Contains("aria-controls=\"relationship-disabled\" tabindex=\"-1\" disabled",html);
            }
        });
    }

    [Fact]public async Task RootCatalogSchemaDoesNotCreateAnEmptySchemaBranchOrDuplicateRootObjects(){
        var operations=DispatchProxy.Create<IManagementOperations,MetadataOperations>();
        using var provider=RenderServices(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value)},{"利用者",new UserInfo("viewer",[new("Native",ManagementPermission.View)],false)}}));
            await OpenCatalogAsync(workspace!);
            var documents=(Dictionary<string,公開DB表示状態>)typeof(管理ワークスペース).GetField("公開DB一覧",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(workspace)!;
            var document=documents["db:db"];Assert.Equal("dbo0",Assert.Single(document.スキーマ));
            var tree=await renderer.RenderComponentAsync<DBオブジェクトツリー>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"スキーマ",document.スキーマ},{"オブジェクト",document.オブジェクト}}));
            var html=WebUtility.HtmlDecode(tree.ToHtmlString());Assert.Single(System.Text.RegularExpressions.Regex.Matches(html,"data-対象-id=\"group:Table:\"").Cast<System.Text.RegularExpressions.Match>());Assert.DoesNotContain("data-対象-id=\"schema:\"",html);Assert.Contains("data-対象-id=\"schema:dbo0\"",html);
        });
    }
    [Fact]public async Task ViewerUsesOnlyPublishedMetadataAndReaderReusesTheReadonlyGrid(){
        var operations=DispatchProxy.Create<IManagementOperations,MetadataOperations>();var calls=(MetadataOperations)operations;
        using var provider=RenderServices(operations);await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var rendered=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Capture",(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value)},{"利用者",new UserInfo("viewer",[new("Native",ManagementPermission.View)],false)}}));
            await OpenCatalogAsync(workspace!);
            var overview=WebUtility.HtmlDecode(rendered.ToHtmlString());Assert.DoesNotContain("<h1>Native</h1>",overview);Assert.DoesNotContain("<h1>データベース</h1>",overview);Assert.Contains("role=\"navigation\" aria-label=\"データベース\"",overview);
            typeof(管理ワークスペース).GetMethod("公開対象を開く",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(workspace,["db:db",MetadataOperations.Table]);workspace!.Refresh();
            var html=WebUtility.HtmlDecode(rendered.ToHtmlString());Assert.Contains("公開メタデータ・読取専用",html);Assert.Contains("ReadRows",html);Assert.DoesNotContain("対象のC#",html);Assert.DoesNotContain("role=\"tab\" aria-selected=\"false\"",html);Assert.Equal(0,calls.Reads);Assert.Equal(0,calls.SourceCalls);
            Assert.DoesNotContain("Native · ",html);Assert.DoesNotContain("<h1>Rows</h1>",html);Assert.Contains("data-文書対象=\"Rows\"",html);
            Assert.Contains("CK_disabled <span>CHECK</span> <span>無効</span>",html);
            var commands=typeof(管理ワークスペース).GetField("コマンド",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(workspace)!;
            var target=typeof(管理ワークスペース).GetNestedType("管理対象",BindingFlags.NonPublic)!.GetConstructors().Single(constructor=>constructor.GetParameters().Length==5).Invoke(["表","db:db","Rows","",null]);
            var matches=(System.Collections.IEnumerable)commands.GetType().GetMethod("検索")!.Invoke(commands,[target,""])!;var ids=matches.Cast<object>().Select(command=>(string)command.GetType().GetProperty("ID")!.GetValue(command)!).ToArray();Assert.Empty(ids);Assert.DoesNotContain("表ソース",ids);Assert.DoesNotContain("表を編集",ids);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>(Task)commands.GetType().GetMethod("実行Async")!.Invoke(commands,["表ソース",target])!);
            typeof(管理ワークスペース).GetProperty("利用者")!.SetValue(workspace,new UserInfo("viewer",[new("Native",ManagementPermission.View|ManagementPermission.ReadRows)],false));workspace.Refresh();
            html=WebUtility.HtmlDecode(rendered.ToHtmlString());Assert.Equal(1,calls.Reads);Assert.Contains("class=\"データ表\"",html);Assert.Contains("readonly",html);Assert.DoesNotContain("行を追加</",html);Assert.Equal(0,calls.SourceCalls);
            var saved=((ブラウザー保存文書[] 文書,int? 選択))typeof(管理ワークスペース).GetMethod("保存文書を取得",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(workspace,null)!;var document=Assert.Single(saved.文書,item=>item.Kind=="Table");Assert.True(document.PublishedOnly);Assert.Empty(document.DefinitionHash);
            typeof(管理ワークスペース).GetMethod("公開対象を開く",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(workspace,["db:db",MetadataOperations.View]);
            workspace.Refresh();
            html=WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains("問い合わせの実行",html);
            Assert.DoesNotContain("実行時の計測",html);
            Assert.DoesNotContain("対象のC#",html);
            Assert.Equal(0,calls.SourceCalls);
        });
    }
    [Fact]public void PublishedReferencesRequireFormatFiveAndNeverUseASyntheticSourceHash(){
        var reference=new ブラウザー保存文書("db:db",1,MetadataOperations.Hash,"db",1,MetadataOperations.Hash,"","Table","Rows","","データ"){PublishedOnly=true};reference.検証();
        var state=new ブラウザー表示状態(5,[],false,0){SidebarWidth=254,SidebarCollapsed=false,DatabaseOrder=[],Documents=[reference],SelectedDocument=0};state.検証();Assert.Throws<InvalidOperationException>(()=>(state with{Format=4}).検証());Assert.Throws<InvalidOperationException>(()=>(reference with{View="C#"}).検証());Assert.Throws<InvalidOperationException>(()=>(reference with{DefinitionHash=MetadataOperations.Hash}).検証());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedViewShowsSourceTabsOnlyWhenTheDetailsContainSource(bool hasSource){
        var operations=DispatchProxy.Create<IManagementOperations,MetadataOperations>();
        var calls=(MetadataOperations)operations;
        if(hasSource){calls.ViewSource=new("Original body","Generated body","SELECT 42");}
        using var provider=RenderServices(operations);
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            WorkspaceStartup.TestWorkspace? workspace=null;
            var rendered=await renderer.RenderComponentAsync<WorkspaceStartup.TestWorkspace>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                ["Capture"]=(Action<WorkspaceStartup.TestWorkspace>)(value=>workspace=value),
                ["利用者"]=new UserInfo("viewer",[new("Native",ManagementPermission.View)],false)
            }));
            await OpenCatalogAsync(workspace!);
            typeof(管理ワークスペース).GetMethod("公開対象を開く",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(workspace,["db:db",MetadataOperations.View]);
            workspace!.Refresh();
            var html=WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Equal(hasSource,html.Contains("最適化前の C#",StringComparison.Ordinal));
            Assert.Equal(hasSource,html.Contains("最適化後の C#",StringComparison.Ordinal));
            Assert.Equal(hasSource,html.Contains("取り込み元の SQL",StringComparison.Ordinal));
            Assert.DoesNotContain("Generated body",html);
            Assert.Equal(0,calls.SourceCalls);
        });
    }
    public class MetadataOperations:DispatchProxy{
        internal static readonly string Hash=new('A',64);
        internal static readonly CatalogObject Table=new("Rows","Rows","","Table","Model.Row");
        internal static readonly CatalogObject View=new("All","All","","View","Model.Row");
        internal int Reads,SourceCalls;
        internal CatalogViewSource? ViewSource;
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            switch(method!.Name){
                case nameof(IManagementOperations.InfoAsync):return Task.FromResult(new ServerInfo(Guid.NewGuid(),"fixture","fixture",[]));
                case nameof(IManagementOperations.DatabasesAsync):return Task.FromResult(new CatalogPage<CatalogDatabase>([new("db:db","Native","db",1,Hash,false)],0,false,"v1"));
                case nameof(IManagementOperations.SchemasAsync):return Task.FromResult(new CatalogPage<CatalogSchema>([new(""),new("dbo0")],0,false,"v1"));
                case nameof(IManagementOperations.ObjectsAsync):return Task.FromResult(new CatalogPage<CatalogObject>([Table,View],0,false,"v1"));
                case nameof(IManagementOperations.QueriesAsync):return Task.FromResult(new CatalogPage<DefinitionSummary>([],0,false,"v1"));
                case nameof(IManagementOperations.GetObjectDetailsAsync):
                    var target=((CatalogRequest)args![0]!).ObjectId==View.Id?View:Table;
                    return Task.FromResult(new CatalogObjectDetails(target,[new("Value","int")],[new("Id","int")],[],null,new("db",1,Hash,null,0,0,false)){
                        ViewSource=target==View?this.ViewSource:null,
                        Constraints=target==Table?[new("CK_disabled","CHECK",true)]:null
                    });
                case nameof(IManagementOperations.ReadRowsAsync):this.Reads++;return Task.FromResult(new TableRows(1,[new(ManagementJson.Element(new{Id=1}),ManagementJson.Element(new{Value=7}),Hash)],false,[new("Value","int")]){KeyMembers=[new("Id","int")]});
                case nameof(IManagementOperations.GetDefinitionAsync):case nameof(IManagementOperations.FindDraftAsync):case nameof(IManagementOperations.QueryPlansAsync):this.SourceCalls++;throw new InvalidOperationException("Source APIs must never be called for published metadata.");
                default:throw new InvalidOperationException(method.Name);
            }
        }
    }
}
