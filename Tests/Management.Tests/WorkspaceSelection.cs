using System.Reflection;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class WorkspaceSelection{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DatabaseTabsKeepBothDefinitionLanguagesFirst(bool relational){
        await using var workspace=new 管理ワークスペース();
        const BindingFlags instance=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        var type=typeof(管理ワークスペース);
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("tabs","TabsDb");
        var database=new CatalogDatabase("db:tabs","TabsDb","tabs",1,"",false){HasRelationalSource=relational};
        var published=new DefinitionVersion(definition,1,"owner",DateTimeOffset.UtcNow);
        var document=new Seamless.Management.Components.文書状態(database,published,null);
        var target=new 対象文書状態(database.Id,definition.Id);
        type.GetProperty("利用者",instance)!.SetValue(workspace,new UserInfo("owner",[new("*",ManagementPermission.All)],false));
        ((System.Collections.IDictionary)type.GetField("対象文書一覧",instance)!.GetValue(workspace)!).Add(target.ID,target);
        type.GetField("選択作業文書ID",instance)!.SetValue(workspace,target.ID);
        var tabs=(Array)type.GetMethod("表示できるDBタブ",instance)!.Invoke(workspace,[document])!;
        var label=type.GetMethod("DBタブ名",BindingFlags.Static|BindingFlags.NonPublic)!;
        var actual=tabs.Cast<object>().Select(tab=>(string)label.Invoke(null,[tab])!).ToArray();
        string[] expected=["C#定義","REL定義","C#クエリ","RELクエリ","SQLクエリ"];
        Assert.Equal(expected,actual);
    }
    [Fact]
    public void PublishedDefinitionSharesItsStructureUntilTheDraftChanges(){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("structure","StructureDb");
        var database=new CatalogDatabase("db:structure","StructureDb","structure",1,"",false);
        var document=new Seamless.Management.Components.文書状態(database,new(definition,1,"owner",DateTimeOffset.UtcNow),null);
        Assert.Same(document.オブジェクト,document.公開オブジェクト一覧);
        Assert.Same(document.スキーマ,document.公開スキーマ一覧);
        document.下書き定義を変更(Seamless.Management.DatabaseDesigner.Apply(document.定義,
            new("Items","",[new("Id","int",true)],[])));
        Assert.Contains(document.オブジェクト,item=>item.Name=="Items");
        Assert.DoesNotContain(document.公開オブジェクト一覧,item=>item.Name=="Items");
    }
    [Fact]
    public async Task DiscardRemovesTheStoredDraftEvenWhenTheOpenDocumentHasRevisionZero(){
        await using var workspace=new 管理ワークスペース();
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        var type=typeof(管理ワークスペース);
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("stored","db");
        var database=new CatalogDatabase("db:stored","db","stored",0,"",false);
        var local=new Draft(definition,"owner",0,0,DateTimeOffset.UtcNow){DatabaseChange=new(null)};
        var operations=DispatchProxy.Create<IManagementOperations,DraftDiscardOperations>();
        var fake=(DraftDiscardOperations)(object)operations;
        fake.Stored=local with{Revision=1};
        type.GetProperty("管理操作",flags)!.SetValue(workspace,operations);
        type.GetProperty("スクリプト",flags)!.SetValue(workspace,new ConfirmDiscard());
        type.GetProperty("利用者",flags)!.SetValue(workspace,new UserInfo("owner",[new("*",ManagementPermission.Edit)],false));
        type.GetField("DB一括適用対応か",flags)!.SetValue(workspace,true);
        type.GetField("DB一覧",flags)!.SetValue(workspace,new[]{database});
        var documents=(System.Collections.IDictionary)type.GetField("文書一覧",flags)!.GetValue(workspace)!;
        var documentType=documents.GetType().GetGenericArguments()[1];
        documents.Add(database.Id,Activator.CreateInstance(documentType,[database,null,local,CancellationToken.None]));

        await (Task)type.GetMethod("DB削除を切り替えるAsync",flags)!.Invoke(workspace,[database])!;

        Assert.Equal(new DraftKey("stored",1),fake.Discarded);
        Assert.Null(fake.Stored);
        Assert.Empty((CatalogDatabase[])type.GetField("DB一覧",flags)!.GetValue(workspace)!);
    }

    public class DraftDiscardOperations:WorkspaceStartup.EmptyOperations{
        internal Draft? Stored;
        internal DraftKey? Discarded;
        protected override object? Invoke(MethodInfo? method,object?[]? args){
            switch(method!.Name){
                case nameof(IManagementOperations.FindDraftAsync):
                    return Task.FromResult(this.Stored);
                case nameof(IManagementOperations.DiscardUnpublishedDatabaseAsync):
                    this.Discarded=(DraftKey)args![0]!;
                    if(this.Discarded.Revision!=this.Stored?.Revision){return Task.FromResult(false);}
                    this.Stored=null;
                    return Task.FromResult(true);
                default:
                    return base.Invoke(method,args);
            }
        }
    }

    private sealed class ConfirmDiscard:IJSRuntime{
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>
            ValueTask.FromResult((TValue)(object)(identifier=="confirm"));
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>
            this.InvokeAsync<TValue>(identifier,args);
    }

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
