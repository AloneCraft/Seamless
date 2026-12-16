using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

/// <summary>
/// コードエディターの本文の受け渡し(色付けと行番号はブラウザー、本文は入力が止まったときにまとめて送る)を、外から見える動きで確かめる。
/// 設計は Document/refactoring-designs/20261126-エディターの全文送信と1キーごとの往復をなくす.md。
/// </summary>
public sealed class EditorBodySync{
    private const string Input="void M(){string text=\"\";text.Sub;}";
    private const string Before="class C { // preserved\n";

    [Fact]
    public async Task ServerLeavesColorsAndLineNumbersOfTheInputToTheBrowser(){
        var run=await Render(input:"int x=10;");
        Assert.DoesNotContain("<span class=",run.Html);
        Assert.DoesNotContain("data-エディター同期",run.Html);
        Assert.Contains("data-待機中=\"true\"",run.Html);
    }

    [Fact]
    public async Task SyncReportsTheLatestBodyAndSkipsAnUnchangedOne(){
        var run=await Render();
        Assert.True(await run.Editor.入力を同期Async(Input,1));
        Assert.Null(run.Changed());
        Assert.True(await run.Editor.入力を同期Async(Input+" ",2));
        Assert.Equal(Input+" ",run.Changed());
        Assert.False(await run.Editor.入力を同期Async("stale",1));
        Assert.False(await run.Editor.入力を同期Async("duplicate",2));
        Assert.Equal(Input+" ",run.Changed());
        await run.Editor.入力を同期Async("next",3);
        Assert.Equal("next",run.Changed());
    }

    [Fact]
    public async Task ReadOnlyEditorsIgnoreSyncCalls(){
        var run=await Render(readOnly:true);
        Assert.False(await run.Editor.入力を同期Async(Input+" ",2));
        Assert.Null(run.Changed());
    }

    [Fact]
    public async Task CompletionQueriesReflectTheirBodyToTheParent(){
        var run=await Render();
        var latest=Input.Replace("Sub;","Subs;",StringComparison.Ordinal);
        await run.Editor.補完要求Async(latest.IndexOf("Subs",StringComparison.Ordinal)+4,latest);
        Assert.Equal(latest,run.Changed());
    }

    // 親が本文を受け取っている間に描き直されても、古い親の値でブラウザーの入力欄を書き戻さない(打ちかけの文字が消える不具合の再発防止)。
    [Fact]
    public async Task BodyIsNotHandedBackToTheBrowserWhileTheParentIsStillReceivingIt(){
        var source=new SourceSnapshot("r1",[new("Code.cs",Before+Input+" int Other=42;}")],[]);
        using var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var gate=new TaskCompletionSource();
        await renderer.Dispatcher.InvokeAsync(async()=>{
            Editor? editor=null;
            await renderer.RenderComponentAsync<Editor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<Editor>)(value=>editor=value)},{"値",Input},{"補完範囲",new コード補完範囲(source,"Code.cs",Before.Length,Input.Length)},
                {"値変更時",EventCallback.Factory.Create<string>(new object(),(Func<string,Task>)(_=>gate.Task))}
            }));
            var handBack=()=>(string?)typeof(コードエディター).GetMethod("入力欄へ渡す本文",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(editor,null);
            Assert.Equal(Input,handBack());
            var receiving=editor!.入力を同期Async(Input+" ",2);
            Assert.False(receiving.IsCompleted);
            Assert.Null(handBack());
            gate.SetResult();
            await receiving;
            Assert.Equal(Input,handBack());
        });
    }

    private static async Task<(Editor Editor,Func<string?> Changed,string Html)> Render(string? input=null,bool readOnly=false){
        input??=Input;
        var source=new SourceSnapshot("r1",[new("Code.cs",Before+input+" int Other=42;}")],[]);
        var provider=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync<(Editor Editor,Func<string?> Changed,string Html)>(async()=>{
            Editor? editor=null;string? changed=null;
            var root=await renderer.RenderComponentAsync<Editor>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"Capture",(Action<Editor>)(value=>editor=value)},{"値",input},{"読み取り専用か",readOnly},{"補完範囲",new コード補完範囲(source,"Code.cs",Before.Length,input.Length)},
                {"値変更時",EventCallback.Factory.Create<string>(new object(),(Action<string>)(value=>changed=value))}
            }));
            return (editor!,()=>changed,root.ToHtmlString());
        });
    }
    public sealed class Editor:コードエディター{
        [Parameter]public Action<Editor> Capture{get;set;}=null!;
        protected override void OnInitialized(){base.OnInitialized();this.Capture(this);}
    }
    private sealed class NoScripts:IJSRuntime{
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>throw new NotSupportedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>throw new NotSupportedException();
    }
}
