using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class VisualQueryGraphTests{
    [Fact]
    public async Task DelayedOutputSelectionCannotSelectANodeInTheReloadedGraph(){
        var definition=NativeWorkflow.Database();
        const string path="Manager.AdHocQuery.cs";
        var prefix="using System.Linq; static class Entry { public static object Run(global::"+definition.EntryType+".IReader q){ return ";
        var snapshot=definition.Source with{Files=[..definition.Source.Files,new(path,prefix+"\n;\n}}")]};
        var range=new コード補完範囲(snapshot,path,prefix.Length,0);
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new WiringRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            await renderer.Show("q.Rows.Where(row => row.Value > 2)",range);
            var old=renderer.Outputs().ToArray();
            Assert.True(old.Length>1);
            renderer.Pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
            try{
                await renderer.Show("1",range);
                await renderer.Click(renderer.Clicks().First());
                foreach(var output in old){
                    await renderer.Click(output);
                    Assert.False(renderer.HasTarget);
                }
                await renderer.Click(renderer.Outputs().Single());
                Assert.True(renderer.HasTarget);
            }finally{renderer.Pending.TrySetResult();}
        });
    }

#pragma warning disable BL0006 // 旧画面の描画応答が戻るまでイベントを保持する。
    private sealed class WiringRenderer(IServiceProvider services,ILoggerFactory logger):Renderer(services,logger){
        public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
        internal TaskCompletionSource? Pending;
        private int? id;
        internal Task Show(string text,コード補完範囲 range){
            this.id??=this.AssignRootComponentId(this.InstantiateComponent(typeof(クエリ配線図)));
            return this.RenderRootComponentAsync(this.id.Value,ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(クエリ配線図.本文)]=text,[nameof(クエリ配線図.補完範囲)]=range
            }));
        }
        internal Task Click(ulong id)=>this.DispatchEventAsync(id,null,new MouseEventArgs());
        private RenderTreeFrame[] Frames(){
            var frames=this.GetCurrentRenderTreeFrames(this.id!.Value);
            return frames.Array.AsSpan(0,frames.Count).ToArray();
        }
        internal IEnumerable<ulong> Clicks()=>this.Frames().Where(f=>f.FrameType==RenderTreeFrameType.Attribute&&f.AttributeName=="onclick").Select(f=>f.AttributeEventHandlerId);
        internal IEnumerable<ulong> Outputs(){
            var frames=this.Frames();
            for(var i=0;i<frames.Length;i++){
                if(frames[i].FrameType!=RenderTreeFrameType.Element||frames[i].ElementName!="button"){continue;}
                var attributes=frames.Skip(i+1).TakeWhile(f=>f.FrameType==RenderTreeFrameType.Attribute).ToArray();
                if(attributes.Any(f=>f.AttributeName=="aria-pressed")){
                    yield return attributes.Single(f=>f.AttributeName=="onclick").AttributeEventHandlerId;
                }
            }
        }
        internal bool HasTarget=>this.Frames().Any(f=>f.FrameType==RenderTreeFrameType.Element&&f.ElementName=="select");
        protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Pending?.Task??Task.CompletedTask;
        protected override void HandleException(Exception error)=>throw new InvalidOperationException("配線図の描画に失敗しました。",error);
    }
#pragma warning restore BL0006

    [Fact]
    public void ManagerSourceFindsTheGeneratedReaderTableAndBindsItsQuery(){
        var definition=NativeWorkflow.Database();
        const string path="Manager.AdHocQuery.cs";
        var prefix="using System.Linq; static class Entry { public static object Run(global::"+definition.EntryType+".IReader q){ return ";
        var snapshot=definition.Source with{Files=[..definition.Source.Files,new(path,prefix+"\n;\n}}")]};
        var range=new コード補完範囲(snapshot,path,prefix.Length,0);
        var graph=new VisualQueryGraph(range,"q.Rows.Where(row => row.Value > 2)");
        var table=Assert.Single(graph.Tables,item=>item.Path=="q.@Rows");
        Assert.Contains(table.Keys,key=>key.Name=="Value");
        Assert.Contains(graph.Nodes,node=>node.Label=="Where"&&node.Method is not null);
    }

    [Theory]
    [InlineData("return F(x)+F(x);","F","F(x)",2)]
    [InlineData("var t=F(x); return t+t;","一時変数 t","t",2)]
    public void RepeatedEvaluationAndAStoredValueHaveDistinctWiring(string body,string label,string code,int uses){
        var graph=Read(body);
        var node=Assert.Single(graph.Nodes, node=>node.Label==label&&node.Code==code);
        Assert.Equal(uses,graph.Edges.Count(edge=>edge.From==node.Id&&edge.Target is not null));
    }

    [Fact]
    public void ReplacingOneOccurrenceKeepsTheOtherOccurrenceAndItsComments(){
        const string body="return F(x) /* 左 */ + /* 右 */ F(x) + 10;";
        var graph=Read(body);
        var literal=Assert.Single(graph.Nodes,node=>node.Code=="10");
        var call=Assert.Single(graph.Nodes,node=>node.Code=="F(x)");
        var right=Assert.Single(graph.Edges,edge=>edge.From==call.Id&&edge.Port=="右");
        var edit=Assert.IsType<VisualQueryGraph.Edit>(graph.Rewire(literal.Id,right.Target!.Value));
        Assert.Equal("return F(x) /* 左 */ + /* 右 */ 10 + 10;",body.Remove(edit.Start,edit.Length).Insert(edit.Start,edit.Text));
    }

    [Fact]
    public void CorrelatedArgumentIsWiredToTheOuterDeclaration(){
        const string body="return rows.Where(c => rows.Any(o => o == c));";
        var graph=Read(body);
        var outer=Assert.Single(graph.Nodes,node=>node.Label=="引数 c");
        var inner=Assert.Single(graph.Nodes,node=>node.Label=="引数 o");
        var comparison=Assert.Single(graph.Nodes,node=>node.Label=="==");
        Assert.NotEqual(outer.Scope,inner.Scope);
        Assert.Contains(graph.Edges,edge=>edge.From==outer.Id&&edge.To==comparison.Id&&edge.Port=="右");
        Assert.Contains(graph.Edges,edge=>edge.From==inner.Id&&edge.To==comparison.Id&&edge.Port=="左");
    }

    [Fact]
    public void RewireKeepsShortCircuitAndLabelsTheConditionalInput(){
        const string body="return x != 0 && 2/x > 0;";
        var graph=Read(body);
        var gate=Assert.Single(graph.Nodes,node=>node.Label=="&&");
        var division=Assert.Single(graph.Nodes,node=>node.Label=="/");
        var constant=graph.Nodes.First(node=>node.Code=="0");
        var conditional=Assert.Single(graph.Edges,edge=>edge.To==gate.Id&&edge.Port=="右（左が真の場合）");
        Assert.Equal("2/x > 0",body.Substring(conditional.Target!.Value.Start,conditional.Target.Value.Length));
        var input=Assert.Single(graph.Edges,edge=>edge.To==division.Id&&edge.Port=="左");
        var edit=Assert.IsType<VisualQueryGraph.Edit>(graph.Rewire(constant.Id,input.Target!.Value));
        Assert.Equal("return x != 0 && 0/x > 0;",body.Remove(edit.Start,edit.Length).Insert(edit.Start,edit.Text));
    }

    private static VisualQueryGraph Read(string body){
        var tree=CSharpSyntaxTree.ParseText("using System.Linq; static class C { static int F(int x)=>x; static object Run(int x,int[] rows){"+body+"} }");
        var compilation=CSharpCompilation.Create("Query", [tree],
            new[]{typeof(object).Assembly,typeof(Enumerable).Assembly}.Select(assembly=>MetadataReference.CreateFromFile(assembly.Location))
                .Append(MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!,"System.Runtime.dll"))),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var method=tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(method=>method.Identifier.Text=="Run");
        Assert.DoesNotContain(compilation.GetDiagnostics(),diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error);
        return new(compilation.GetSemanticModel(tree),Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(method.Body!.OpenBraceToken.Span.End,method.Body.CloseBraceToken.SpanStart));
    }
}
