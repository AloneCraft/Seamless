using System.Reflection;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class WorkspaceSelection{
    [Fact]public async Task ADelayedSelectionCannotReplaceThePhysicalTopology(){
        await using var workspace=new 管理ワークスペース();
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(管理ワークスペース);
        var browser=new DelayedScroll();
        type.GetField("モジュール",flags)!.SetValue(workspace,browser);
        var pending=(Task)type.GetMethod("ツリー分類選択時Async",flags)!.Invoke(workspace,["old","Sales","View"])!;
        Assert.False(pending.IsCompleted);
        await (Task)type.GetMethod("物理構成を選ぶ",flags)!.Invoke(workspace,null)!;
        browser.Continue.SetResult();
        await pending;
        Assert.True((bool)type.GetField("物理構成表示",flags)!.GetValue(workspace)!);
        Assert.Null(type.GetField("選択作業文書ID",flags)!.GetValue(workspace));
    }

    private sealed class DelayedScroll:IJSObjectReference{
        private bool started;
        internal TaskCompletionSource Continue{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args){
            if(identifier=="作業スクロールを確保"&&!this.started){
                this.started=true;
                await this.Continue.Task;
            }
            return default!;
        }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>this.InvokeAsync<TValue>(identifier,args);
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
    [Theory][InlineData(true,true,false)][InlineData(true,false,false)][InlineData(false,true,false)][InlineData(true,true,true)]
    public async Task NewDatabaseInputRequiresDraftSupportAndAReadyDraftListAndWaitsForNameEditing(bool draftSupported,bool draftListReady,bool renaming){
        await using var component=new 管理ワークスペース();
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        component.GetType().GetProperty("利用者",flags)!.SetValue(component,new UserInfo("owner",[new("*",ManagementPermission.All)],false));
        component.GetType().GetField("DB一括適用対応か",flags)!.SetValue(component,draftSupported);
        component.GetType().GetField("未公開DB読込済みか",flags)!.SetValue(component,draftListReady);
        if(renaming){component.GetType().GetField("DB名前変更ID",flags)!.SetValue(component,"db:db");}
        component.GetType().GetMethod("新規DB開始時",flags)!.Invoke(component,null);
        Assert.Equal(draftSupported&&draftListReady&&!renaming,component.GetType().GetField("DB名編集中か",flags)!.GetValue(component));
    }
    [Theory][InlineData(true)][InlineData(false)]
    public async Task ChangingDatabaseClearsThePreviousExecutionContext(bool changeDatabase){
        await using var component=new 管理ワークスペース();
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        FieldInfo Field(string name)=>component.GetType().GetField(name,flags)!;
        var query=new QueryDesign("OldView","",DatabaseQueryKind.View,[],[],"int","return [];");
        Field("選択DBID").SetValue(component,"first");Field("実行問い合わせ").SetValue(component,query);Field("選択表名").SetValue(component,"OldRows");
        Field("保持計画").SetValue(component,Array.CreateInstance(Field("保持計画").FieldType.GetElementType()!,0));
        Field("表示").SetValue(component,Enum.Parse(Field("表示").FieldType,"問い合わせ"));
        var id="first";if(changeDatabase){id="second";}
        component.GetType().GetMethod("文書を選ぶ",flags)!.Invoke(component,[id]);
        if(changeDatabase){
            Assert.Null(Field("実行問い合わせ").GetValue(component));Assert.Null(Field("選択表名").GetValue(component));Assert.Null(Field("保持計画").GetValue(component));Assert.Equal("構造",Field("表示").GetValue(component)!.ToString());
        }else{
            Assert.Same(query,Field("実行問い合わせ").GetValue(component));Assert.Equal("OldRows",Field("選択表名").GetValue(component));Assert.Equal("問い合わせ",Field("表示").GetValue(component)!.ToString());
        }
    }
}
