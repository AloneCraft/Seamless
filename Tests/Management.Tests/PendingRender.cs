using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;

namespace Management.Tests;

// 旧画面の操作を再現するため、描画の完了通知を試験から制御する。
#pragma warning disable BL0006
internal class PendingRender<T>(IServiceProvider services,ILoggerFactory logger):Renderer(services,logger) where T:IComponent{
    public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
    internal TaskCompletionSource? Pending;
    private int? id;
    internal Task Render(Dictionary<string,object?> parameters){
        this.id??=this.AssignRootComponentId(this.InstantiateComponent(typeof(T)));
        return this.RenderRootComponentAsync(this.id.Value,ParameterView.FromDictionary(parameters));
    }
    internal Task Change(ulong id,object value)=>this.DispatchEventAsync(id,null,new ChangeEventArgs{Value=value});
    internal ulong ChangeHandler()=>this.Frames().Single(f=>f.FrameType==RenderTreeFrameType.Attribute&&f.AttributeName=="onchange").AttributeEventHandlerId;
    internal string Attribute(string name){
        var frames=this.Frames();
        var attributes=frames.Concat(frames.Where(f=>f.FrameType==RenderTreeFrameType.Component).SelectMany(f=>{
            var child=this.GetCurrentRenderTreeFrames(f.ComponentId);
            return child.Array.Take(child.Count);
        }));
        return (string)attributes.First(f=>f.FrameType==RenderTreeFrameType.Attribute&&f.AttributeName==name).AttributeValue;
    }
    internal string Text()=>string.Join(" ",this.Frames().Where(f=>f.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup)
        .Select(f=>f.FrameType==RenderTreeFrameType.Text?f.TextContent:f.MarkupContent));
    internal IEnumerable<TChild> Components<TChild>() where TChild:IComponent=>Descendants(this.Frames()).Select(frame=>frame.Component).OfType<TChild>();
    private IEnumerable<RenderTreeFrame> Descendants(IEnumerable<RenderTreeFrame> frames){
        foreach(var frame in frames){
            if(frame.FrameType!=RenderTreeFrameType.Component){continue;}
            yield return frame;
            var child=this.GetCurrentRenderTreeFrames(frame.ComponentId);
            foreach(var component in this.Descendants(child.Array.Take(child.Count))){yield return component;}
        }
    }
    internal Task Click(ulong id)=>this.DispatchEventAsync(id,null,new MouseEventArgs());
    protected RenderTreeFrame[] Frames(){
        var frames=this.GetCurrentRenderTreeFrames(this.id!.Value);
        return frames.Array.AsSpan(0,frames.Count).ToArray();
    }
    internal IEnumerable<ulong> Clicks()=>Handlers("onclick");
    internal IEnumerable<ulong> Handlers(string name,IComponent? component=null){
        if(component is null){return Find(this.Frames());}
        var frames=this.GetCurrentRenderTreeFrames(this.Descendants(this.Frames()).Single(frame=>ReferenceEquals(frame.Component,component)).ComponentId);
        return Find(frames.Array.Take(frames.Count));
        IEnumerable<ulong> Find(IEnumerable<RenderTreeFrame> frames)=>frames.Where(f=>f.FrameType==RenderTreeFrameType.Attribute&&f.AttributeName==name).Select(f=>f.AttributeEventHandlerId);
    }
    internal Task Submit(ulong id)=>this.DispatchEventAsync(id,null,EventArgs.Empty);
    protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Pending?.Task??Task.CompletedTask;
    protected override void HandleException(Exception error)=>throw new InvalidOperationException($"{typeof(T).Name} の描画に失敗しました。",error);
}
#pragma warning restore BL0006
