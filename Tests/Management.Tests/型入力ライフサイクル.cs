using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class 型入力ライフサイクル{
    [Fact]public async Task キャレット確認前に入力を反映し閉じた候補を遅い応答で開かない(){
        var 操作=new 試験参照();
        var モジュール=new 試験参照{入力操作=操作,子=new 試験参照()};
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new 試験ランタイム(モジュール)).BuildServiceProvider();
        await using var renderer=new 入力描画(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            string? 保管値=null;
            var 入力=await renderer.開始Async(値=>保管値=値);
            var 入力中=renderer.入力Async("int");
            await 操作.位置受付.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var 直後=保管値;
            try{await 入力.閉じるAsync();}
            finally{操作.応答.TrySetResult();await 入力中;}
            Assert.Equal("int",直後);
            Assert.Equal("false",renderer.属性("aria-expanded"));
        });
    }
    [Fact]public async Task 確定は表示した一覧だけに適用し閉じた一覧を開き直さない(){
        var 操作=new 試験参照();
        var モジュール=new 試験参照{入力操作=操作,子=new 試験参照()};
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new 試験ランタイム(モジュール)).BuildServiceProvider();
        await using var renderer=new 入力描画(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var 変更=new List<string>();
            var 入力=await renderer.開始Async(変更.Add);
            await 入力.キー入力Async("ArrowDown",true,0,0);
            var 前=long.Parse((string)renderer.属性("data-completion-version"));
            await renderer.更新Async("",["bool","string"]);
            await 入力.キー入力Async("Enter",false,0,前);
            Assert.Empty(変更);
            Assert.Null(操作.置換版);
            var 今=long.Parse((string)renderer.属性("data-completion-version"));
            await renderer.更新Async("",["bool","string"]);
            await 入力.キー入力Async("Enter",false,0,今);
            Assert.Equal("bool",Assert.Single(変更));
            Assert.Equal(今,操作.置換版);
            await 入力.キー入力Async("Enter",false,0,今);
            Assert.Equal("false",renderer.属性("aria-expanded"));
            Assert.Single(変更);
        });
    }
    [Fact]public async Task 全候補の更新で入力値と選択した型を保つ(){
        var モジュール=new 試験参照{子=new 試験参照()};
        using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new 試験ランタイム(モジュール)).BuildServiceProvider();
        await using var renderer=new 入力描画(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            var 入力=await renderer.開始Async(_=>{});
            await renderer.更新Async("int",["int","string"]);
            await 入力.キー入力Async("ArrowDown",true,3,0);
            await 入力.キー入力Async("ArrowDown",false,3,0);
            Assert.Equal(renderer.属性("aria-controls")+"-1",renderer.属性("aria-activedescendant"));
            await renderer.更新Async("int",["bool","int","string"]);
            Assert.Equal(renderer.属性("aria-controls")+"-2",renderer.属性("aria-activedescendant"));
            await renderer.更新Async("int",["bool","int"]);
            Assert.Equal(renderer.属性("aria-controls")+"-1",renderer.属性("aria-activedescendant"));
        });
    }
#pragma warning disable BL0006
    private sealed class 入力描画(IServiceProvider services,ILoggerFactory logger):Renderer(services,logger){
        private int ID;
        public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
        internal async Task<型入力> 開始Async(Action<string> 変更){
            var 入力=(型入力)this.InstantiateComponent(typeof(型入力));
            this.ID=this.AssignRootComponentId(入力);
            await this.RenderRootComponentAsync(this.ID,ParameterView.FromDictionary(new Dictionary<string,object?>{
                {"指定候補のみか",true},{"候補",new[]{"int","string"}},{"値変更時",EventCallback.Factory.Create(this,変更)}
            }));
            return 入力;
        }
        internal Task 更新Async(string 値,string[] 候補)=>this.RenderRootComponentAsync(this.ID,ParameterView.FromDictionary(new Dictionary<string,object?>{
            {"値",値},{"候補",候補}
        }));
        private RenderTreeFrame 属性枠(string 名前){
            var 枠=this.GetCurrentRenderTreeFrames(this.ID);
            return Assert.Single(枠.Array.Take(枠.Count),item=>item.FrameType==RenderTreeFrameType.Attribute&&item.AttributeName==名前);
        }
        internal object 属性(string 名前)=>this.属性枠(名前).AttributeValue;
        internal Task 入力Async(string 値)=>this.DispatchEventAsync(this.属性枠("oninput").AttributeEventHandlerId,null,new ChangeEventArgs{Value=値});
        protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.CompletedTask;
        protected override void HandleException(Exception exception)=>throw new InvalidOperationException("型入力の描画に失敗しました。",exception);
    }
#pragma warning restore BL0006
    [Fact]public async Task JS応答待ちに再描画されてもポップを一度だけ破棄する(){
        var ポップ=new 試験参照{破棄を待たせるか=true};
        var モジュール=new 試験参照{子=ポップ};
        await using var 入力=new 試験入力();
        typeof(型入力).GetProperty("スクリプト",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(入力,new 試験ランタイム(モジュール));
        await 入力.描画後Async();
        var 状態=typeof(型入力).GetField("表示中か",BindingFlags.Instance|BindingFlags.NonPublic)!;
        状態.SetValue(入力,true);
        await 入力.描画後Async();
        状態.SetValue(入力,false);
        var 最初=入力.描画後Async();
        await ポップ.破棄受付.Task;
        var 重複=入力.描画後Async();
        try{
            Assert.Equal(1,ポップ.破棄呼び出し数);
        }finally{
            ポップ.応答.TrySetResult();
            await Task.WhenAll(最初,重複);
        }
        Assert.Equal(1,ポップ.参照解放数);
    }
    private sealed class 試験入力:型入力{
        public Task 描画後Async()=>base.OnAfterRenderAsync(false);
    }
    private sealed class 試験ランタイム(IJSObjectReference モジュール):IJSRuntime{
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>ValueTask.FromResult((TValue)モジュール);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)=>this.InvokeAsync<TValue>(identifier,args);
    }
    private sealed class 試験参照:IJSObjectReference{
        public 試験参照? 入力操作{get;init;}
        public TaskCompletionSource 位置受付{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public 試験参照? 子{get;init;}
        public bool 破棄を待たせるか{get;init;}
        public int 破棄呼び出し数,参照解放数;
        public long? 置換版;
        public TaskCompletionSource 破棄受付{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource 応答{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>this.InvokeAsync<TValue>(identifier,default,args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args){
            if(identifier=="dispose"){
                this.破棄呼び出し数++;
                this.破棄受付.TrySetResult();
                if(this.破棄を待たせるか){await this.応答.Task.WaitAsync(cancellationToken);}
            }
            if(identifier=="型入力を初期化"){return (TValue)(object)(this.入力操作??new 試験参照());}
            if(identifier=="replace"){this.置換版=(long)args![^1]!;return (TValue)(object)true;}
            if(identifier=="inputState"){
                this.位置受付.TrySetResult();
                await this.応答.Task.WaitAsync(cancellationToken);
                return System.Text.Json.JsonSerializer.Deserialize<TValue>("""{"Caret":3,"Focused":true}""")!;
            }
            if(typeof(TValue)==typeof(IJSObjectReference)){return (TValue)(object)this.子!;}
            return default!;
        }
        public ValueTask DisposeAsync(){this.参照解放数++;return ValueTask.CompletedTask;}
    }
}
