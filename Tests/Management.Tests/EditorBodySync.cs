using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.RenderTree;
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
        const string next="string s=@\"A\fB\u0085C\u2028D\u2029E\";";
        Assert.True(await run.Editor.入力を同期Async(next,3));
        Assert.Equal(next,run.Changed());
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
#pragma warning disable BL0006
    [Fact]
    public async Task ConflictSavesTheLatestCandidateEvenWhenAnOlderEditorNotifiesAfterAdoption(){
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new ConflictRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var saved=new List<string?>();
            await renderer.ShowAsync("元",saved);
            var first=renderer.Candidate;
            await renderer.InputAsync("修正");
            await renderer.InputAsync("元");
            await renderer.SaveAsync();
            await renderer.AdoptDiskAsync();
            await first.値変更時.InvokeAsync("以前の通知");
            await renderer.SaveAsync();
            await renderer.ShowAsync("別の競合",saved);
            await renderer.SaveAsync();
            await renderer.InputAsync("新しい候補");
            await renderer.SaveAsync();
            Assert.Equal(new[]{"元","外部","新しい候補"},saved);
        });
    }
    [Fact]
    public async Task RecheckingTheSameConflictKeepsInputButChangedFilesRequireNewApproval(){
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,NoScripts>().BuildServiceProvider();
        await using var renderer=new ConflictRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var saved=new List<string?>();
            var id=Guid.NewGuid();
            await renderer.ShowAsync("元",saved,id);
            await renderer.InputAsync("自分の編集");
            var editor=renderer.Candidate;
            await renderer.ShowAsync("元",saved,id);
            Assert.Same(editor,renderer.Candidate);
            await renderer.SaveAsync();
            await renderer.ShowAsync("更新後",saved,id,"disk2");
            await editor.値変更時.InvokeAsync("遅延通知");
            await renderer.SaveAsync();
            Assert.Equal(new[]{"自分の編集"},saved);
            Assert.Equal("更新後",renderer.Candidate.値);
            await renderer.AdoptDiskAsync();
            await renderer.SaveAsync();
            Assert.Equal(new[]{"自分の編集","外部"},saved);
        });
    }
    private sealed class ConflictRenderer(IServiceProvider services,ILoggerFactory logger):Renderer(services,logger){
        public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
        private int? root;
        internal Task ShowAsync(string value,List<string?> saved,Guid? id=null,string diskHash="disk"){
            this.root??=this.AssignRootComponentId(this.InstantiateComponent(typeof(ソース競合表示)));
            return this.RenderRootComponentAsync(this.root.Value,ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"競合",new SourceConflict(id??Guid.NewGuid(),diskHash,"manager",[new("Db.cs","基準",value,"外部",value,"外部")])},
                {"保存時",EventCallback.Factory.Create<Dictionary<string,string?>>(this,files=>saved.Add(files["Db.cs"]))}
            }));
        }
        private IEnumerable<RenderTreeFrame> Frames(int id){
            var frames=this.GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count);
        }
        private RenderTreeFrame EditorFrame=>this.Frames(this.root!.Value).Single(frame=>frame.FrameType==RenderTreeFrameType.Component&&frame.Component is コードエディター{即時同期か:true});
        internal コードエディター Candidate=>(コードエディター)this.EditorFrame.Component;
        internal Task InputAsync(string text){
            var input=this.Frames(this.EditorFrame.ComponentId).Single(frame=>frame.FrameType==RenderTreeFrameType.Attribute&&frame.AttributeName=="oninput");
            return this.DispatchEventAsync(input.AttributeEventHandlerId,null,new ChangeEventArgs{Value=text});
        }
        private IEnumerable<ulong> Buttons=>this.Frames(this.root!.Value).Where(frame=>frame.FrameType==RenderTreeFrameType.Attribute&&frame.AttributeName=="onclick").Select(frame=>frame.AttributeEventHandlerId);
        internal Task AdoptDiskAsync()=>this.DispatchEventAsync(this.Buttons.SkipLast(1).Last(),null,new MouseEventArgs());
        internal Task SaveAsync()=>this.DispatchEventAsync(this.Buttons.Last(),null,new MouseEventArgs());
        protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.FromCanceled(new CancellationToken(true));
        protected override void HandleException(Exception exception)=>throw new InvalidOperationException("競合画面を描画できません。",exception);
    }
#pragma warning restore BL0006
    private sealed class NoScripts:IJSRuntime{
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>throw new NotSupportedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>throw new NotSupportedException();
    }
}
