using System.Reflection;
using Seamless.Management;
using Seamless.Management.Components;
using Document=Seamless.Management.Components.文書状態;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class ManagerDatabaseLoading{
    [Fact]public async Task RepeatedDatabaseOpenKeepsTheFirstLoadedDocumentAndLaterEdits(){
        var first=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads=0;
        var operations=Operations((_,_)=>{reads++;return first.Task;});
        await using var workspace=Workspace(operations,"first");
        var opening=Open(workspace,"first");var repeated=Open(workspace,"first");
        Assert.Equal(1,reads);
        Assert.False(repeated.IsCompleted);
        first.SetResult(Version("first"));await Task.WhenAll(opening,repeated);
        var document=Get<Dictionary<string,Document>>(workspace,"文書一覧")["first"];
        document.定義=Designer.AddSchema(document.定義,"pending_schema");
        await Open(workspace,"first");
        Assert.Equal(1,reads);
        Assert.Same(document,Get<Dictionary<string,Document>>(workspace,"文書一覧")["first"]);
        Assert.Equal(new[]{"pending_schema"},Designer.Schemas(document.定義));
        Assert.True(document.未保管か);
        Assert.Equal("first",Get<string>(workspace,"選択DBID"));

        Assert.Equal(new[]{"first"},Get<文書タブ順序>(workspace,"タブ順序").順序);
        Assert.False(Get<bool>(workspace,"エラーか"));
    }

    [Fact]public async Task SavingAnEditedDatabaseDoesNotCompileTheDraft(){
        var calls=new List<string>();
        var operations=DispatchProxy.Create<IManagementOperations,ManagerReadState.ReadOperations>();
        ((ManagerReadState.ReadOperations)(object)operations).InvokeRead=(name,args)=>{
            calls.Add(name);
            var request=Assert.IsType<SaveDraftRequest>(args[0]);
            return Task.FromResult(new Draft(request.Definition,"owner",1,request.BaseVersion,DateTimeOffset.UtcNow));
        };
        await using var workspace=Workspace(operations,"first");
        var document=new Document(new("first","first","first",1,"",false),Version("first"),null);
        Get<Dictionary<string,Document>>(workspace,"文書一覧").Add("first",document);
        document.下書き定義を変更(Designer.AddSchema(document.定義,"pending_schema"));
        Assert.True(document.未保管か);
        await SourceEvent(workspace,"下書きを保管Async",document);
        Assert.Equal(nameof(IManagementOperations.SaveDraftAsync),Assert.Single(calls));
        Assert.False(Get<bool>(workspace,"エラーか"));
        Assert.False(document.未保管か);
        Assert.Equal(1,document.下書き版);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task EarlierDatabaseCompletionPreservesTheCurrentSelectionDisplayAndNotice(bool firstCompletesLast){
        var pending=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations=Operations((id,_)=>id=="first"?pending.Task:Task.FromResult(Version(id)));
        await using var workspace=Workspace(operations,"first","second");
        var opening=Open(workspace,"first");
        if(!firstCompletesLast){pending.SetResult(Version("first"));await opening;}
        await Open(workspace,"second");
        var current=Get<Dictionary<string,対象文書状態>>(workspace,"対象文書一覧")["second"];
        current.表示="C#";
        var notice=Get<string>(workspace,"案内");
        if(firstCompletesLast){pending.SetResult(Version("first"));await opening;}
        Assert.Equal("second",Get<string>(workspace,"選択DBID"));
        Assert.Equal(current.ID,Get<string>(workspace,"選択作業文書ID"));
        Assert.Equal("C#",current.表示);
        Assert.Equal(notice,Get<string>(workspace,"案内"));
        Assert.Equal(2,Get<Dictionary<string,Document>>(workspace,"文書一覧").Count);
        Assert.False(Get<bool>(workspace,"エラーか"));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task SourceDraftKeepsEditsUntilPublishedDefinitionArrives(bool duringRead){
        var version=Version("first");
        var pending=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads=0;
        await using var workspace=Workspace(Operations((_,_)=>++reads==1?Task.FromResult(version):pending.Task),"first");
        await Open(workspace,"first");
        var documents=Get<Dictionary<string,Document>>(workspace,"文書一覧");
        var document=documents["first"];
        await SourceEvent(workspace,"ソース下書き反映前Async","first");
        var draft=new Draft(document.定義.Freeze(),"owner",1,1,DateTimeOffset.UtcNow);
        void Edit()=>document.定義=Designer.AddSchema(document.定義,"pending_schema");
        if(!duringRead){Edit();}
        var applying=SourceEvent(workspace,"ソース下書き反映後Async",draft);
        Assert.Equal(2,reads);
        if(duringRead){Edit();}
        pending.SetResult(version);
        await applying;
        Assert.Equal(new[]{"pending_schema"},Designer.Schemas(documents["first"].定義));
        Assert.True(documents["first"].未保管か);
        Assert.Equal(1,documents["first"].下書き版);
    }

    [Theory][InlineData("beforeRead")][InlineData("duringRead")][InlineData("withoutBaseline")]
    public async Task SourceDraftRejectsReplacingAnotherEdit(string timing){
        var version=Version("first");
        var pending=new TaskCompletionSource<DefinitionVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads=0;
        await using var workspace=Workspace(Operations((_,_)=>++reads==1?Task.FromResult(version):pending.Task),"first");
        await Open(workspace,"first");
        var documents=Get<Dictionary<string,Document>>(workspace,"文書一覧");
        var draft=new Draft(version.Definition,"owner",1,1,DateTimeOffset.UtcNow);
        if(timing!="withoutBaseline"){await SourceEvent(workspace,"ソース下書き反映前Async","first");}
        void Replace()=>documents["first"]=new(documents["first"].DB,version,null);
        if(timing=="beforeRead"){Replace();}
        var applying=SourceEvent(workspace,"ソース下書き反映後Async",draft);
        if(timing=="duringRead"){Replace();}
        var edited=documents["first"];
        edited.定義=Designer.AddSchema(edited.定義,"unsaved");
        pending.SetResult(version);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>applying);
        Assert.Equal("Conflict",error.Code);
        Assert.Same(edited,documents["first"]);
        Assert.True(edited.未保管か);
    }

    private static Task SourceEvent(管理ワークスペース workspace,string name,object argument)=>
        (Task)typeof(管理ワークスペース).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(workspace,[argument])!;
    private static IManagementOperations Operations(Func<string,CancellationToken,Task<DefinitionVersion>> read){
        var operations=DispatchProxy.Create<IManagementOperations,LoadingOperations>();
        ((LoadingOperations)(object)operations).Read=read;return operations;
    }
    private static 管理ワークスペース Workspace(IManagementOperations operations,params string[] ids){
        // DB を編集用に開くには、編集の権限を持つ利用者が要る。
        var workspace=new 管理ワークスペース();typeof(管理ワークスペース).GetProperty("利用者")!.SetValue(workspace,new UserInfo("owner",[new("*",ManagementPermission.All)],false));
        typeof(管理ワークスペース).GetProperty("管理操作",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.SetValue(workspace,operations);
        Set(workspace,"DB一覧",ids.Select(id=>new CatalogDatabase(id,id,id,1,"",false)).ToArray());return workspace;
    }
    private static DefinitionVersion Version(string id)=>new(Designer.Empty(id,id),1,"owner",DateTimeOffset.UtcNow);
    private static Task Open(管理ワークスペース workspace,string id)=>(Task)typeof(管理ワークスペース).GetMethod("DBを開くAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(workspace,[id])!;
    private static T Get<T>(object target,string name)=>(T)target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(target)!;
    private static void Set(object target,string name,object value)=>target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(target,value);
    public class LoadingOperations:DispatchProxy{
        public Func<string,CancellationToken,Task<DefinitionVersion>> Read=null!;
        protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.Name switch{
            nameof(IManagementOperations.GetDefinitionAsync)=>this.Read((string)args![0]!, (CancellationToken)args[1]!),
            nameof(IManagementOperations.FindDraftAsync)=>Task.FromResult<Draft?>(null),
            nameof(IManagementOperations.QueriesAsync)=>Task.FromResult(new CatalogPage<DefinitionSummary>([],0,false,"")),
            _=>throw new InvalidOperationException(method.Name)
        };
    }
}
