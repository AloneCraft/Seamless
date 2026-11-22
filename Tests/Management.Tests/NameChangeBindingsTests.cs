using System.Reflection;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;
using DraftDocument=Seamless.Management.Components.文書状態;

namespace Management.Tests;

public sealed class NameChangeBindingsTests{
    [Theory]
    [InlineData(false,"Enumerable.Where")]
    [InlineData(true,"LinqEnumerable2.Where")]
    public void NameChangeOffersTwoWaysToPreserveThePreviouslyBoundExtension(bool collidingType,string shortCall){
        var source=Source("rows.Where(x=>x>0).ToArray()");
        var added=Append(source,"""
            namespace App{
                public static class ClashingExtensions{
                    public static global::System.Collections.Generic.IEnumerable<int> Where(this int[] input,global::System.Func<int,bool> predicate)=>input;
                }
            }
            """+(collidingType?"namespace App{class Enumerable{} class LinqEnumerable{}}":""));
        var result=NameChangeBindings.Analyze(source,added,new RuntimeCompiler().CompileSchemaForEditing);
        Assert.Contains(shortCall,Assert.IsType<NameChangeBindings.Choice>(result.Short).Preview);
        Assert.Contains("global::System.Linq.Enumerable.Where",Assert.IsType<NameChangeBindings.Choice>(result.Full).Preview);
        if(collidingType){Assert.Contains("using LinqEnumerable2 = global::System.Linq.Enumerable;",result.Short!.Preview);}
        foreach(var choice in new[]{result.Short!,result.Full!}){
            using var compiled=new RuntimeCompiler().Compile(choice.Definition.Source);
            Assert.DoesNotContain(compiled.Result.Diagnostics,item=>item.Severity=="Error");
        }
    }

    [Fact]
    public void AStaticCallCanKeepItsFormAndUseAQualifiedType(){
        var source=Source("Enumerable.Range(0, 1).ToArray()");
        var added=Append(source,"namespace App{class Enumerable{public static int[] Range(int start,int count)=>[];}}");
        var result=NameChangeBindings.Analyze(source,added,new RuntimeCompiler().CompileSchemaForEditing);
        Assert.Contains("global::System.Linq.Enumerable.Range(0, 1)",Assert.IsType<NameChangeBindings.Choice>(result.Full).Preview);
    }

    [Fact]
    public void UnchangedReferencesDoNotRequireConfirmation(){
        var source=Source("rows.Where(x=>x>0).ToArray()");
        var added=Designer.Apply(source,new("Ordinary","",[new("Id","int",true)],[]));
        var result=NameChangeBindings.Analyze(source,added,new RuntimeCompiler().CompileSchemaForEditing);
        Assert.False(result.NeedsChoice);
        Assert.Same(added,result.Candidate);
    }

    [Fact]
    public void ExistingTableReferencesFollowTheIntendedRename(){
        var source=Designer.EmptyManagedDatabase("db0","db0");
        source=Designer.Apply(source,new("Prior","",[new("Id","int",true)],[]));
        source=Designer.CreateStarterView(source,"v","",type=>"return q.Prior.Where(row=>row.Id>0).Select(row=>new "+type+"(row.Id));");
        var changed=Designer.Apply(source,Designer.Read(source,"Prior") with{Name="Renamed",OriginalPath="Prior"});
        var result=NameChangeBindings.Analyze(source,changed,new RuntimeCompiler().CompileSchemaForEditing,("Prior","Renamed"));
        Assert.False(result.NeedsChoice);
        Assert.Contains("q.Renamed.Where",Assert.Single(result.Candidate.Source.Files).Text);
        using var built=new RuntimeCompiler().Compile(result.Candidate.Source);
        Assert.DoesNotContain(built.Result.Diagnostics,item=>item.Severity=="Error");
    }

    [Fact]
    public void DatabaseNamespaceRenamePreservesItsOwnQualifiedReferences(){
        var source=Designer.EmptyManagedDatabase("db0","db0");
        source=Designer.Apply(source,new("Rows","",[new("Id","int",true)],[]));
        source=Designer.CreateStarterView(source,"v","",type=>"return q.Rows.Where(row=>row.Id>0).Select(row=>new "+type+"(row.Id));");
        var changed=Designer.PrepareManagedDatabase(source,"NewName");
        var result=NameChangeBindings.Analyze(source,changed,new RuntimeCompiler().CompileSchemaForEditing);
        Assert.False(result.NeedsChoice);
        Assert.Equal("NewName.cs",Assert.Single(result.Candidate.Source.Files).Path);
    }

    [Fact]
    public void UnsafeConditionalAccessDoesNotGetARewrite(){
        var source=Source("rows?.Where(x=>x>0).ToArray() ?? []");
        var added=Append(source,"namespace App{static class Local{public static int[] Where(this int[] input,global::System.Func<int,bool> predicate)=>input;}}");
        var error=Assert.Throws<ManagementException>(()=>NameChangeBindings.Analyze(source,added,new RuntimeCompiler().CompileSchemaForEditing));
        Assert.Contains("自動修正ができません",error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrAConcurrentDraftLeavesTheSourceAndNameUncommitted(bool stale){
        var original=Source("Enumerable.Range(0, 1).ToArray()");
        var next=Append(original,"namespace App{class Enumerable{public static int[] Range(int start,int count)=>[];}}");
        var database=new CatalogDatabase("db:first","db0",original.Id,0,"",false);
        var document=new DraftDocument(database,null,new(original,"owner",1,0,DateTimeOffset.UtcNow));
        var oldDraft=document.定義;
        var dialog=new DialogChoice();
        await using var workspace=new 管理ワークスペース();
        const BindingFlags fields=BindingFlags.Instance|BindingFlags.NonPublic;
        typeof(管理ワークスペース).GetField("モジュール",fields)!.SetValue(workspace,dialog);
        typeof(管理ワークスペース).GetProperty("利用者",fields|BindingFlags.Public)!.SetValue(workspace,new UserInfo("owner",[new("*",ManagementPermission.All)],false));
        var operation=(Task<ツリー操作結果>)typeof(管理ワークスペース).GetMethod("下書きを更新Async",fields)!.Invoke(workspace,
            [document,(Func<Definition,Definition>)(_=>next),true,null])!;
        Assert.False(operation.IsCompleted);
        var latest=stale?Append(oldDraft,"// concurrent draft"):oldDraft;
        document.定義=latest;
        dialog.Decision.SetResult(stale?"full":"cancel");
        var result=await operation;
        Assert.Equal(!stale,result.キャンセルか);
        if(stale){Assert.Contains("確認中に定義が変わりました",result.案内);}
        Assert.Same(latest,document.定義);
    }

    private sealed class DialogChoice:IJSObjectReference{
        internal TaskCompletionSource<string> Decision{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>this.InvokeAsync<TValue>(identifier,CancellationToken.None,args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args){
            Assert.Equal("名前参照確認",identifier);
            return (TValue)(object)await this.Decision.Task.WaitAsync(cancellationToken);
        }
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }

    private static Definition Source(string expression)=>Append(Designer.EmptyManagedDatabase("db0","db0"),
        "namespace App{using global::System.Linq; public static class Consumer{public static int[] Read(int[] rows)=>"+expression+";}}");

    private static Definition Append(Definition definition,string source){
        var file=Assert.Single(definition.Source.Files);
        return definition with{Source=definition.Source with{Files=[file with{Text=file.Text+"\n"+source}]}};
    }
}
