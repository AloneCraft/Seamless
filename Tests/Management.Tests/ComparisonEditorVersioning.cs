using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

// 比較エディターの新処理: 本文を送らず「版番号 + 変更」だけを受け取る。版が合わない問い合わせは断る。
public sealed class ComparisonEditorVersioning{
    private const string path="relations.cs";

    private static async Task Run(bool editable,Func<変更ソース表示,string,Task> body){
        var definition=new Definition("relations","Relations",DefinitionKind.Database,"Relations.Db","",new("1",[new(path,NativeRelations.Source)],[]));
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",definition},{"公開",definition.Source with{Files=[new(path,NativeRelations.Source+"\n// Published version")]}},{"編集可能か",editable}
            }));
            await body(view!,path);
        });
    }

    private static (string 左,string 右)? 版の本文(変更ソース表示 view,string パス,int 版)=>
        ((string 左,string 右)?)typeof(変更ソース表示).GetMethod("版の本文",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[パス,版]);
    private static void 版を進める(変更ソース表示 view,string 左,string 右,string パス=path)=>
        typeof(変更ソース表示).GetMethod("版を進める",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[パス,左,右]);
    private static int 現在の版(変更ソース表示 view)=>
        (int)typeof(変更ソース表示).GetField("編集版",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
    private static (string 左,string 右) 表示本文(変更ソース表示 view,string パス=path){
        var files=(SourceFileChange[])typeof(変更ソース表示).GetMethod("ファイルを集める",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null)!;
        var shown=((string,string,比較ソース範囲?,比較ソース範囲?))typeof(変更ソース表示).GetMethod("ファイルの表示",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,[files.First(f=>f.Path==パス)])!;
        return (shown.Item1,shown.Item2);
    }

    [Fact]
    public async Task OnlyTheVersionTheBrowserHoldsIsAccepted()=>await Run(false,async(view,パス)=>{
        var (左,右)=表示本文(view);
        // ブラウザーへ本文を渡した直後の版だけが一致する。
        版を進める(view,左,右);
        var version=現在の版(view);
        Assert.NotNull(版の本文(view,パス,version));
        Assert.Null(版の本文(view,パス,version-1));
        Assert.Null(版の本文(view,パス,version+1));
        Assert.Null(版の本文(view,"other.cs",version));
        // 版つきの問い合わせも、古い版・先の版では何も返さない。
        Assert.Null(await view.CompleteV(パス,version+1,0));
        Assert.Null(await view.SignatureV(パス,version-1,0));
        Assert.Null(await view.QuickFixesV(パス,version-1,0));
        Assert.Null(await view.ClosingV(パス,version-1,0));
        Assert.Null(await view.HoverV(パス,version-1,0,true));
        Assert.Null(await view.SymbolsV(パス,version-1,0,true));
    });

    [Fact]
    public async Task RegisteredQueryDraftCompletesMembersOfItsPublishedDatabase(){
        const string queryPath="Query.cs";
        const string prefix="q.A";
        const string text="""
            namespace Relations;
            public static partial class SampleQuery{
                extension(global::Relations.Db.IReader q){
                    public object Run=>q.As;
                }
            }
            """;
        var database=new Definition("sample","Sample",DefinitionKind.Database,"Relations.Db","",
            new("1",[new("relations.cs",NativeRelations.Source)],[]));
        var query=new Definition("query",database.Database,DefinitionKind.Query,"Relations.SampleQuery","Run",new("1",[new(queryPath,text)],[]));
        var target=new CatalogObject("registered:query","Run","","RegisteredFunction","");
        var parts=Seamless.Management.DatabaseDesigner.ReadObjectDefinition(query,target).Parts;
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",query},{"編集可能か",true},
                {"対象一覧",new[]{target}},{"下書き部分一覧",parts},{"全定義表示か",true},
                {"クエリコピー入力",(database,query)}
            }));
            var (left,right)=表示本文(view!,queryPath);
            版を進める(view!,left,right,queryPath);
            var version=現在の版(view!);
            var position=right.IndexOf(prefix,StringComparison.Ordinal)+prefix.Length;
            Assert.True(position>=prefix.Length);
            var result=Assert.IsType<CodeCompletionResult>(await view!.CompleteV(queryPath,version,position));
            Assert.Contains(result.Items,item=>item.InsertText=="As");
            Assert.Equal("As",right.Substring(result.Start,result.Length));
            Assert.Null(await view.CompleteV(queryPath,version-1,position));
        });
    }

    [Fact]
    public async Task BodyChangedOnTheServerSideMakesTheOldVersionStale()=>await Run(false,async(view,パス)=>{
        var (左,右)=表示本文(view);
        // ブラウザーの本文(版の右)とサーバーの本文が食い違うと、同じ版番号でも受け付けない。
        版を進める(view,左,右+"\n// browser only");
        Assert.Null(版の本文(view,パス,現在の版(view)));
        await Task.CompletedTask;
    });

    [Fact]
    public async Task RejectedEditsDoNotAdvanceTheVersion()=>await Run(true,async(view,パス)=>{
        var (左,右)=表示本文(view);
        版を進める(view,左,右);
        var version=現在の版(view);
        var change=new 変更ソース表示.比較入力変更(0,0,"x");
        // 古い版・先の版・空の変更は断り、版を進めない。
        Assert.False(await view.EditV(パス,version-1,[change]));
        Assert.False(await view.EditV(パス,version+1,[change]));
        Assert.False(await view.EditV(パス,version,[]));
        Assert.Equal(version,現在の版(view));
        // 編集できない画面(読み取り専用)では、版が合っていても受け付けない。
    });

    [Fact]
    public async Task ReadOnlyViewRejectsEditsEvenWithTheRightVersion()=>await Run(false,async(view,パス)=>{
        var (左,右)=表示本文(view);
        版を進める(view,左,右);
        var version=現在の版(view);
        Assert.False(await view.EditV(パス,version,[new 変更ソース表示.比較入力変更(0,0,"x")]));
        Assert.Equal(version,現在の版(view));
    });

    // 受け付けた編集は、ビューの本体だけを書き換え、サーバーの本文と版を1つだけ進める。続けて同じ版で送ると断られる。
    [Fact]
    public async Task AcceptedEditChangesOnlyTheViewBodyAndAdvancesTheVersionOnce(){
        var definition=Seamless.Management.DatabaseDesigner.EmptyManagedDatabase("db0","db0");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("t0","",[new("Id","int",true)],[]));
        definition=Seamless.Management.DatabaseDesigner.CreateStarterView(definition,"v1","",type=>"return q.t0.Where(row=>row.Id>0).Select(row=>new "+type+"(row.Id));");
        var objects=Seamless.Management.DatabaseDesigner.Objects(definition);
        var parts=objects.Where(item=>item.Kind=="View").SelectMany(item=>Seamless.Management.DatabaseDesigner.ReadObjectDefinition(definition,item).Parts).ToArray();
        var file=Assert.Single(definition.Source.Files);
        var published=definition with{Source=definition.Source with{Files=[file with{Text=file.Text.Replace("row.Id>0","row.Id>1",StringComparison.Ordinal)}]}};
        var publishedParts=Seamless.Management.DatabaseDesigner.Objects(published).Where(item=>item.Kind=="View")
            .SelectMany(item=>Seamless.Management.DatabaseDesigner.ReadObjectDefinition(published,item).Parts).ToArray();
        await using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            変更ソース表示? view=null;Definition? updated=null;
            await renderer.RenderComponentAsync<Capturing>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<変更ソース表示>)(value=>view=value)},{"定義",definition},{"公開",published.Source},{"編集可能か",true},
                {"対象一覧",objects},{"下書き部分一覧",parts},{"公開部分一覧",publishedParts},
                {"変更時",(Func<(Definition 元,Definition 更新),bool>)(pair=>{updated=pair.更新;return true;})}
            }));
            var (左,右)=表示本文(view!,file.Path);
            版を進める(view!,左,右,file.Path);
            var version=現在の版(view!);
            var at=右.IndexOf(">0",StringComparison.Ordinal);
            Assert.True(at>=0);
            Assert.True(await view!.EditV(file.Path,version,[new 変更ソース表示.比較入力変更(at+1,at+2,"2")]));
            Assert.Equal(version+1,現在の版(view!));
            var text=Assert.Single(updated!.Source.Files).Text;
            Assert.Contains("row.Id>2",text);
            Assert.Equal(file.Text.Replace("row.Id>0","row.Id>2",StringComparison.Ordinal),text);
            // 同じ版でもう一度送ると、もう古い版なので断る。
            Assert.False(await view.EditV(file.Path,version,[new 変更ソース表示.比較入力変更(at+1,at+2,"2")]));
            Assert.Equal(version+1,現在の版(view));
        });
    }

    public sealed class Capturing:変更ソース表示{
        [Parameter]public Action<変更ソース表示> Capture{get;set;}=null!;
        protected override void OnInitialized()=>this.Capture(this);
    }
    // 画面の描画は使わないので、ブラウザー側の呼び出しはすべて何もしない。
    private sealed class NoScripts:IJSRuntime,IJSObjectReference{
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>this.Result<TValue>();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>this.Result<TValue>();
        private ValueTask<TValue> Result<TValue>()=>ValueTask.FromResult(typeof(TValue)==typeof(IJSObjectReference)?(TValue)(object)this:default!);
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
