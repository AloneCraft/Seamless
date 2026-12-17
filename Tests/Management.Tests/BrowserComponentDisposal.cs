using System.Reflection;
using Microsoft.JSInterop;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class BrowserComponentDisposal{
    [Fact]public async Task ConnectedAndUninitializedComponentsCanBeDisposedRepeatedly(){
        var component=new 管理ワークスペース();
        var handler=new ScriptObject(false,false);var module=new ScriptObject(false,false);
        Set(component,"相互操作",handler);Set(component,"モジュール",module);
        await component.DisposeAsync();await component.DisposeAsync();
        Assert.Equal(1,handler.Disposals);Assert.Equal(1,module.Disposals);
        await new 管理ワークスペース().DisposeAsync();
        await new 操作メニュー<string>().DisposeAsync();
    }
    [Theory]
    [InlineData(false,false)][InlineData(false,true)]
    [InlineData(true,false)][InlineData(true,true)]
    public async Task DisconnectedModulesDoNotEscapeDisposal(bool menu,bool disconnectHandler){
        IAsyncDisposable component=new 管理ワークスペース();
        var handlerField="相互操作";
        if(menu){component=new 操作メニュー<string>();handlerField="表示";}
        var handler=new ScriptObject(disconnectHandler,disconnectHandler);
        var module=new ScriptObject(false,true);
        Set(component,handlerField,handler);Set(component,"モジュール",module);
        await component.DisposeAsync();
        Assert.Equal(1,module.Disposals);
        await component.DisposeAsync();
        Assert.Equal(1,module.Disposals);
        if(!menu){Assert.Throws<ObjectDisposedException>(()=>Get<CancellationTokenSource>(component,"寿命").Cancel());}
    }
    [Fact]public async Task UnexpectedScriptErrorsRemainVisibleAndManagedCleanupCompletes(){
        var component=new 管理ワークスペース();
        Set(component,"モジュール",new ScriptObject(false,false,new JSException("unexpected script error")));
        await Assert.ThrowsAsync<JSException>(()=>component.DisposeAsync().AsTask());
        Assert.Throws<ObjectDisposedException>(()=>Get<CancellationTokenSource>(component,"寿命").Cancel());
    }
    [Theory]
    [InlineData(typeof(コードエディター),false)][InlineData(typeof(コードエディター),true)]
    [InlineData(typeof(編集グリッド),false)][InlineData(typeof(編集グリッド),true)]
    [InlineData(typeof(型入力),false)][InlineData(typeof(型入力),true)]
    [InlineData(typeof(SQLクエリ),false)][InlineData(typeof(SQLクエリ),true)]
    [InlineData(typeof(管理ワークスペース),false)][InlineData(typeof(管理ワークスペース),true)]
    public async Task CancelledBrowserCleanupReleasesEveryReferenceOnce(Type componentType,bool cancelHandler){
        var component=(IAsyncDisposable)Activator.CreateInstance(componentType)!;
        Exception? invokeError=null;if(cancelHandler){invokeError=new TaskCanceledException("browser closed during handler cleanup");}
        var handler=new ScriptObject(false,false,invokeError:invokeError);
        var module=new ScriptObject(false,false,new TaskCanceledException("browser closed during module cleanup"));
        var handlerField=component switch{管理ワークスペース=>"相互操作",SQLクエリ=>"補完",_=>"操作"};
        Set(component,handlerField,handler);Set(component,"モジュール",module);
        await component.DisposeAsync();await component.DisposeAsync();
        Assert.Equal(1,handler.Disposals);Assert.Equal(1,module.Disposals);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task SqlCompletionReleasesReferencesReturnedDuringDisposal(bool waitForHandler){
        var component=new SQLクエリ();
        var response=new TaskCompletionSource<IJSObjectReference>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler=new ScriptObject(false,false);
        var module=new ScriptObject(false,false,referenceResponse:response.Task);
        var runtime=new ScriptRuntime(waitForHandler?Task.FromResult<IJSObjectReference>(module):response.Task);
        Set(component,"エディター",new コードエディター());
        typeof(SQLクエリ).GetProperty("スクリプト",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(component,runtime);
        var initialization=(Task)typeof(SQLクエリ).GetMethod("OnAfterRenderAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(component,[true])!;
        Assert.False(initialization.IsCompleted);
        var disposal=component.DisposeAsync().AsTask();
        response.SetResult(waitForHandler?handler:module);
        await Task.WhenAll(initialization,disposal).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1,module.Disposals);
        Assert.Equal(waitForHandler?1:0,handler.Disposals);
        Assert.Equal(waitForHandler?1:0,module.Invocations);
        Assert.Equal(waitForHandler?1:0,handler.Invocations);
        await component.DisposeAsync();
        Assert.Equal(1,module.Disposals);
    }
    private static T Get<T>(object target,string name)=>(T)target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(target)!;
    private static void Set(object target,string name,object value)=>target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(target,value);
    private sealed class ScriptRuntime(Task<IJSObjectReference> import):IJSRuntime{
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>this.InvokeAsync<TValue>(identifier,CancellationToken.None,args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args){
            Assert.Equal("import",identifier);
            return (TValue)(object)await import;
        }
    }
    private sealed class ScriptObject(bool disconnectInvoke,bool disconnectDispose,Exception? disposalError=null,Exception? invokeError=null,Task<IJSObjectReference>? referenceResponse=null):IJSObjectReference{
        internal int Disposals{get;private set;}
        internal int Invocations{get;private set;}
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>this.InvokeAsync<TValue>(identifier,CancellationToken.None,args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args){
            this.Invocations++;
            if(referenceResponse is not null){Assert.Equal("SQL補完を初期化",identifier);return AwaitReferenceAsync<TValue>(referenceResponse);}
            if(invokeError is not null){return ValueTask.FromException<TValue>(invokeError);}
            if(disconnectInvoke){return ValueTask.FromException<TValue>(new JSDisconnectedException("circuit disconnected"));}
            return ValueTask.FromResult(default(TValue)!);
        }
        private static async ValueTask<TValue> AwaitReferenceAsync<TValue>(Task<IJSObjectReference> pending)=>(TValue)(object)await pending;
        public ValueTask DisposeAsync(){
            this.Disposals++;
            if(disposalError is not null){return ValueTask.FromException(disposalError);}
            if(disconnectDispose){return ValueTask.FromException(new JSDisconnectedException("circuit disconnected"));}
            return ValueTask.CompletedTask;
        }
    }
}
