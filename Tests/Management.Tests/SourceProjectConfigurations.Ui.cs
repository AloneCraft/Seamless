using System.Collections;
using System.Reflection;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed partial class SourceProjectConfigurations{
    [Fact]public async Task ManualSyncWaitsForAutoSyncAndSavesLaterInput(){
        using var service=new SourceProjectService();
        var project=CreateProject();
        var opened=await service.OpenSourceProjectAsync(new(project));
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls=0;
        var proxy=new ConfigurationOperations(service){Synchronize=async(request,cancellation)=>{
            if(++calls==1){await release.Task;}
            return await service.SynchronizeSourceProjectAsync(request,cancellation);
        }};
        await using var component=Component(proxy,opened,out var document);
        var auto=Invoke(component,"同期時Async",document,true);
        Assert.False(auto.IsCompleted);
        Edit(document,"Debug.cs","Value=1","Value=8");
        var manual=Invoke(component,"同期時Async",document,false);
        Assert.False(manual.IsCompleted);
        Assert.Equal(1,calls);
        release.SetResult();
        await Task.WhenAll(auto,manual);
        Assert.Equal(2,calls);
        Assert.Contains("Value=8",File.ReadAllText(Path.Combine(Path.GetDirectoryName(project)!,"Debug.cs")));
        Assert.Contains("ファイル保存済み",(string)Get(component,"案内")!);
    }
    [Fact]public async Task UiReselectingProjectPreservesUnsavedReleaseFile(){
        var project=CreateProject();using var service=new SourceProjectService();
        var opened=await service.OpenSourceProjectAsync(new(project){Configuration="Release"});
        var proxy=new ConfigurationOperations(service);
        await using var component=Component(proxy,opened,out var document);
        Set(document,"ファイル","Release.cs");
        var edited=Current(document).Files.Single(file=>file.Path=="Release.cs").Text+"\n// 未保存の編集";
        await Invoke(component,"ソース入力時Async",document,edited);
        await Invoke(component,"プロジェクトを開く時Async",project);
        var selected=Get(component,"現在")!;
        Assert.Equal("Release",Info(selected).Configuration);
        Assert.Equal(edited,Current(selected).Files.Single(file=>file.Path=="Release.cs").Text);
        Set(component,"場所",project);
        await Invoke(component,"場所を開く時Async");
        Assert.Same(selected,Get(component,"現在"));
        Assert.Equal(0,proxy.Opens);
        await Invoke(component,"同期時Async",selected,false);
        Assert.Equal(edited,File.ReadAllText(Path.Combine(Path.GetDirectoryName(project)!,"Release.cs")));
    }
    [Fact]public async Task UiReopeningSavedProjectKeepsOnlyASelectionStillInTheNewSource(){
        using var service=new SourceProjectService();
        var project=CreateProject();
        var opened=await service.OpenSourceProjectAsync(new(project));
        await using var component=Component(service,opened,out var document);
        Set(document,"ファイル","Debug.cs");
        object Reopen(SourceProjectDocument latest){
            component.GetType().GetProperty("作成済みプロジェクト")!.SetValue(component,latest);
            component.GetType().GetMethod("OnParametersSet",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(component,null);
            return Get(component,"現在")!;
        }
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(project)!,"Debug.cs"),"// IDEから追記");
        var refreshed=Reopen(await service.OpenSourceProjectAsync(new(project)));
        Assert.Equal("Debug.cs",Get(refreshed,"ファイル"));
        Assert.EndsWith("// IDEから追記",Current(refreshed).Files.Single(file=>file.Path=="Debug.cs").Text);
        var changed=Reopen(await service.OpenSourceProjectAsync(new(project){Configuration="Release"}));
        Assert.Equal(Current(changed).Files.First().Path,Get(changed,"ファイル"));
    }
    [Fact]public async Task UiProjectChangeWaitsForTheLastEditOfTheOriginalFile(){
        using var service=new SourceProjectService();
        var opened=await service.OpenSourceProjectAsync(new(CreateProject()));
        var second=await service.OpenSourceProjectAsync(new(CreateProject()));
        await using var component=Component(service,opened,out var first);
        var other=Activator.CreateInstance(first.GetType(),[second])!;
        ((IDictionary)Get(component,"文書一覧")!).Add(second.Id,other);
        var editor=new コードエディター();
        var browser=new PendingEdit();
        Set(editor,"操作",browser);
        Set(component,"コード入力",editor);
        var move=Invoke(component,"プロジェクトを開く時Async",second.ProjectPath);
        Assert.False(move.IsCompleted);
        Assert.Same(first,Get(component,"現在"));
        var original=Current(first).Files.First();
        await Invoke(component,"ソース入力時Async",first,original.Text+"// 追加");
        browser.Result.SetResult(true);
        await move;
        Assert.Same(other,Get(component,"現在"));
        Assert.EndsWith("// 追加",Current(first).Files.First().Text);
        Assert.Equal(second.Source,Current(other));
        Set(editor,"操作",new PendingEdit());
        var rejected=(PendingEdit)Get(editor,"操作")!;
        rejected.Result.SetResult(false);
        await Invoke(component,"プロジェクトを開く時Async",opened.ProjectPath);
        Assert.Same(other,Get(component,"現在"));
    }
    private sealed class PendingEdit:Microsoft.JSInterop.IJSObjectReference{
        internal readonly TaskCompletionSource<bool> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<T> InvokeAsync<T>(string identifier,object?[]? args)=>this.InvokeAsync<T>(identifier,default,args);
        public async ValueTask<T> InvokeAsync<T>(string identifier,CancellationToken cancellationToken,object?[]? args){
            Assert.Equal("finish",identifier);
            return (T)(object)await this.Result.Task.WaitAsync(cancellationToken);
        }
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    [Fact]public async Task UiUndoReportsRemainingUnsavedProjects(){
        var project=CreateProject();using var service=new SourceProjectService();var opened=await service.OpenSourceProjectAsync(new(project));
        await using var component=Component(service,opened,out var document);
        var states=new List<bool>();
        component.GetType().GetProperty("未保存変更時")!.SetValue(component,Microsoft.AspNetCore.Components.EventCallback.Factory.Create<bool>(new object(),(Action<bool>)states.Add));
        Set(document,"ファイル","Debug.cs");
        var original=Current(document).Files.Single(file=>file.Path=="Debug.cs").Text;
        Task Input(string text)=>Invoke(component,"ソース入力時Async",document,text);
        await Input(original+"//編集");
        await Input(new string(original.AsSpan()));
        var another=await service.OpenSourceProjectAsync(new(CreateProject()));
        var other=Activator.CreateInstance(document.GetType(),[another])!;
        Edit(other,"Debug.cs","Value=1","Value=9");
        ((IDictionary)Get(component,"文書一覧")!).Add(another.Id,other);
        await Input(original+"\n");
        await Input(original);
        Assert.Equal([true,false,true,true],states);
    }
    [Fact]public async Task UiUndoRestoresOriginalLineEndingsBeforeSynchronization(){
        var project=CreateProject();using var service=new SourceProjectService();
        var file=Path.Combine(Path.GetDirectoryName(project)!,"Debug.cs");
        var original=File.ReadAllText(file)+"\r\n//一行\r//二行\n";
        File.WriteAllText(file,original);
        var opened=await service.OpenSourceProjectAsync(new(project));
        await using var component=Component(service,opened,out var document);
        Set(document,"ファイル","Debug.cs");
        var visible=original.Replace("\r\n","\n").Replace('\r','\n');
        await Invoke(component,"ソース入力時Async",document,visible+"//編集");
        Assert.EndsWith("//編集",Current(document).Files.Single(item=>item.Path=="Debug.cs").Text);
        await Invoke(component,"ソース入力時Async",document,visible);
        await Invoke(component,"同期時Async",document,false);
        Assert.Equal(original,File.ReadAllText(file));
    }
    [Fact]public async Task UiSwitchSavesInputBeforeChangingCompileFiles(){
        var project=CreateProject();using var service=new SourceProjectService();var opened=await service.OpenSourceProjectAsync(new(project));
        await using var component=Component(service,opened,out var document);Edit(document,"Debug.cs","Value=1","Value=2");
        await Switch(component,document,"Release");
        Assert.Equal("Release",Info(document).Configuration);Assert.DoesNotContain(Current(document).Files,file=>file.Path=="Debug.cs");
        Assert.Contains("Value=2",File.ReadAllText(Path.Combine(Path.GetDirectoryName(project)!,"Debug.cs")));Assert.False((bool)Get(component,"構成変更中か")!);
    }
    [Fact]public async Task UiSwitchKeepsAdditionalInputAndWaitsForAnotherSynchronization(){
        var project=CreateProject();using var service=new SourceProjectService();var opened=await service.OpenSourceProjectAsync(new(project));
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy=new ConfigurationOperations(service){Synchronize=async(request,cancellation)=>{var response=await service.SynchronizeSourceProjectAsync(request,cancellation);ready.SetResult();await release.Task;return response;}};
        await using var component=Component(proxy,opened,out var document);Edit(document,"Debug.cs","Value=1","Value=2");
        var work=Switch(component,document,"Release");await ready.Task;Edit(document,"Debug.cs","Value=2","Value=9");release.SetResult();await work;
        Assert.Equal(0,proxy.Opens);Assert.Equal("Debug",Info(document).Configuration);Assert.Contains("Value=9",Current(document).Files.Single(file=>file.Path=="Debug.cs").Text);
        Assert.True((bool)Get(document,"同期停止か")!);Assert.False((bool)Get(component,"構成変更中か")!);
    }
    [Fact]public async Task UiSynchronizationFailurePreservesTheInputAndConfiguration(){
        var project=CreateProject();using var service=new SourceProjectService();var opened=await service.OpenSourceProjectAsync(new(project));
        var proxy=new ConfigurationOperations(service){Synchronize=(_,_)=>Task.FromException<SourceProjectDocument>(new ManagementException("SourceConflict","conflict"))};
        await using var component=Component(proxy,opened,out var document);Edit(document,"Debug.cs","Value=1","Value=9");await Switch(component,document,"Release");
        Assert.Equal(0,proxy.Opens);Assert.Equal("Debug",Info(document).Configuration);Assert.Contains("Value=9",Current(document).Files.Single(file=>file.Path=="Debug.cs").Text);Assert.True((bool)Get(document,"競合ありか")!);
    }
    [Fact]public async Task UiLateInputToAnExcludedFileCanBeRecoveredByReevaluation(){
        var project=CreateProject();using var service=new SourceProjectService();var opened=await service.OpenSourceProjectAsync(new(project));
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy=new ConfigurationOperations(service){Open=async(request,cancellation)=>{var response=await service.OpenSourceProjectAsync(request,cancellation);ready.TrySetResult();await release.Task;return response;}};
        await using var component=Component(proxy,opened,out var document);
        var work=Switch(component,document,"Release");await ready.Task;Assert.True((bool)Get(component,"構成変更中か")!);Edit(document,"Debug.cs","Value=1","Value=9");release.SetResult();await work;
        Assert.Equal("Debug",Info(document).Configuration);Assert.Contains("Value=9",Current(document).Files.Single(file=>file.Path=="Debug.cs").Text);Assert.True((bool)Get(document,"同期停止か")!);
        await Invoke(component,"再評価時Async",document);Assert.Equal("Debug",Info(document).Configuration);
        Assert.Contains("Value=9",Current(document).Files.Single(file=>file.Path=="Debug.cs").Text);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateConflictStopsOnlyTheProjectThatWasEdited(bool inspect){
        using var service=new SourceProjectService();
        var project=CreateProject();
        var opened=await service.OpenSourceProjectAsync(new(project));
        var other=await service.OpenSourceProjectAsync(new(CreateProject()));
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy=new ConfigurationOperations(service){Synchronize=async(request,cancellation)=>{
            await release.Task;
            return await service.SynchronizeSourceProjectAsync(request,cancellation);
        }};
        await using var component=Component(proxy,opened,out var first);
        var second=Activator.CreateInstance(first.GetType(),[other])!;
        ((IDictionary)Get(component,"文書一覧")!).Add(other.Id,second);
        Edit(first,"Debug.cs","Value=1","Value=9");
        var path=Path.Combine(Path.GetDirectoryName(project)!,"Debug.cs");
        var work=inspect?Invoke(component,"成果物検査時Async",first):Invoke(component,"同期時Async",first,true);
        Assert.False(work.IsCompleted);
        Set(component,"現在",second);
        Set(component,"案内","次の文書");
        var external=File.ReadAllText(path).Replace("Value=1","Value=30");
        File.WriteAllText(path,external);
        release.SetResult();
        await work;
        Assert.Equal(external,File.ReadAllText(path));
        Assert.Contains("Value=9",Current(first).Files.Single(file=>file.Path=="Debug.cs").Text);
        Assert.True((bool)Get(first,"同期停止か")!);
        Assert.True((bool)Get(first,"競合ありか")!);
        Assert.False((bool)Get(second,"同期停止か")!);
        Assert.False((bool)Get(second,"競合ありか")!);
        Assert.Equal("次の文書",Get(component,"案内"));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReevaluationReflectsWhetherConflictStillExists(bool pending){
        using var service=new SourceProjectService();
        var opened=await service.OpenSourceProjectAsync(new(CreateProject()));
        var proxy=new ConfigurationOperations(service){Open=(_,_)=>Task.FromResult(opened with{HasConflict=pending})};
        await using var component=Component(proxy,opened with{HasConflict=!pending},out var document);
        await Invoke(component,"再評価時Async",document);
        Assert.Equal(pending,Get(document,"同期停止か"));
        Assert.Equal(pending,Get(document,"競合ありか"));
    }
    [Fact]public async Task QueuedSaveMustNotReuseReplacementsForAnotherConflict(){
        using var service=new SourceProjectService();
        var opened=await service.OpenSourceProjectAsync(new(CreateProject()));
        var proxy=new ConfigurationOperations(service);
        await using var component=Component(proxy,opened,out var document);
        var original=new SourceConflict(Guid.NewGuid(),"disk","manager",[]);
        Set(document,"競合",new SourceProjectConflict(original,false));
        var gate=(SemaphoreSlim)Get(component,"操作ゲート")!;
        await gate.WaitAsync();
        var save=Invoke(component,"競合を保存時Async",document,original,new Dictionary<string,string?>{{"Debug.cs","older"}});
        Assert.False(save.IsCompleted);
        var replacement=original with{Id=Guid.NewGuid()};
        Set(document,"競合",new SourceProjectConflict(replacement,false));
        gate.Release();
        await save;
        Assert.Equal(0,proxy.Resolutions);
        Assert.Same(replacement,((SourceProjectConflict)Get(document,"競合")!).Conflict);
        Assert.True((bool)Get(component,"エラーか")!);
    }
    private static プロジェクト作業領域 Component(IManagementSourceOperations operations,SourceProjectDocument opened,out object document){
        var component=new プロジェクト作業領域();var management=operations as IManagementOperations??new ConfigurationOperations(operations);
        typeof(プロジェクト作業領域).GetProperty("管理操作",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.SetValue(component,management);
        var type=typeof(プロジェクト作業領域).GetNestedType("ソース文書",BindingFlags.NonPublic)!;document=Activator.CreateInstance(type,[opened])!;
        Set(component,"現在",document);((IDictionary)Get(component,"文書一覧")!).Add(opened.Id,document);return component;
    }
    private static Task Switch(プロジェクト作業領域 component,object document,string configuration)=>Invoke(component,"構成変更時Async",document,configuration);
    private static Task Invoke(object component,string method,params object[] arguments)=>(Task)component.GetType().GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(component,arguments)!;
    private static object? Get(object target,string field)=>target.GetType().GetField(field,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target,string field,object value)=>target.GetType().GetField(field,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.SetValue(target,value);
    private static SourceSnapshot Current(object document)=>(SourceSnapshot)Get(document,"現在")!;
    private static SourceProjectDocument Info(object document)=>(SourceProjectDocument)Get(document,"情報")!;
    private static void Edit(object document,string path,string before,string after){var source=Current(document);Set(document,"現在",source with{Files=source.Files.Select(file=>{if(file.Path==path){return file with{Text=file.Text.Replace(before,after)};}return file;}).ToArray()});}
    private sealed class ConfigurationOperations(IManagementSourceOperations inner):IManagementSourceOperations,IManagementOperations{
        internal int Opens,Resolutions;
        public Task<SourceProjectConflictResult> ResolveSourceConflictAsync(SourceProjectConflictResolution request,CancellationToken cancellation=default){
            this.Resolutions++;
            return inner.ResolveSourceConflictAsync(request,cancellation);
        }
        internal Func<SourceProjectSynchronization,CancellationToken,Task<SourceProjectDocument>>? Synchronize;
        internal Func<SourceProjectOpenRequest,CancellationToken,Task<SourceProjectDocument>>? Open;
        public Task<SourceDirectory> BrowseSourceDirectoryAsync(string path,CancellationToken cancellation=default)=>inner.BrowseSourceDirectoryAsync(path,cancellation);
        public Task<SourceProjectLocation> OpenSourceLocationAsync(string path,CancellationToken cancellation=default)=>inner.OpenSourceLocationAsync(path,cancellation);
        public Task<SourceProjectDocument> OpenSourceProjectAsync(SourceProjectOpenRequest request,CancellationToken cancellation=default){this.Opens++;if(this.Open is not null){return this.Open(request,cancellation);}return inner.OpenSourceProjectAsync(request,cancellation);}
        public Task<SourceProjectDocument> SynchronizeSourceProjectAsync(SourceProjectSynchronization request,CancellationToken cancellation=default){if(this.Synchronize is not null){return this.Synchronize(request,cancellation);}return inner.SynchronizeSourceProjectAsync(request,cancellation);}
        public Task<SourceProjectDocument> CreateSourceProjectAsync(SourceProjectCreateRequest request,CancellationToken cancellation=default)=>inner.CreateSourceProjectAsync(request,cancellation);
        public Task<ServerInfo> InfoAsync(CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<CatalogPage<CatalogDatabase>> DatabasesAsync(long cursor=0,string versionToken="",CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<CatalogPage<CatalogObject>> ObjectsAsync(CatalogRequest request,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<Draft> GetDraftAsync(string id,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<DefinitionVersion> GetDefinitionAsync(string id,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<Draft> SaveDraftAsync(SaveDraftRequest request,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<BuildResult> BuildAsync(DraftKey key,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<ValidationDatabase> CreateValidationDraftAsync(DraftKey key,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task DropValidationAsync(string id,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<ChangePreview> PreviewAsync(DraftKey key,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<OperationInfo> ApplyAsync(ApplyRequest request,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<OperationInfo> GetOperationAsync(Guid id,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<TableRows> ReadRowsAsync(TableRowsRequest request,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<TableRowCommit> CommitRowsAsync(TableRowBatch batch,CancellationToken cancellation=default)=>throw new NotSupportedException();
        public Task<Seamless.Management.ExecutionPlanDocument[]> PlansAsync(string id,CancellationToken cancellation=default)=>throw new NotSupportedException();
    }
}
