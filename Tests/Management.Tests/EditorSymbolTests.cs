using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class EditorSymbolTests{
    [Fact]public async Task SymbolLookupFollowsTheCurrentDeclarationEvenWithIdenticalInput(){
        const string path="Sample.cs";
        const string text="class Sample{int x; int First()=>0; int Second()=>0;}";
        var source=new SourceSnapshot("editor",[new(path,text)],[]);
        var first=new コード補完範囲(source,path,text.IndexOf('0'),1);
        var second=first with{開始=text.LastIndexOf('0')};
        using var services=PublishedMetadataDocuments.RenderServices(new ResultsGridOperations.GridOperations());
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async()=>{
            コードエディター? editor=null;
            RenderFragment child=builder=>{
                builder.OpenComponent<コードエディター>(0);
                builder.AddAttribute(1,"値","x");
                builder.AddAttribute(2,"補完範囲",first);
                builder.AddComponentReferenceCapture(3,value=>editor=(コードエディター)value);
                builder.CloseComponent();
            };
            await renderer.RenderComponentAsync<CascadingValue<bool>>(ParameterView.FromDictionary(
                new Dictionary<string,object?>{{"Value",true},{"ChildContent",child}}));
            Assert.NotNull(await editor!.CodeSymbols(0,1,-1,"x"));
            if(Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_SYMBOLS")=="1"){
                for(var round=0;round<6;round++){
                    var start=System.Diagnostics.Stopwatch.GetTimestamp();
                    var bytes=GC.GetTotalAllocatedBytes(true);
                    for(var i=0;i<1000;i++){await editor.CodeSymbols(0,1,-1,null);}
                    bytes=GC.GetTotalAllocatedBytes(true)-bytes;
                    Console.WriteLine($"Symbols {round} {bytes} {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
                }
            }
            await editor.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string,object?>{{"補完範囲",second}}));
            Assert.NotNull(await editor.CodeSymbols(0,1,-1,null));
            source.Files[0]=new(path,text.Replace("int x;","int y;",StringComparison.Ordinal));
            Assert.Null(await editor.CodeSymbols(0,1,-1,null));
        });
    }

    [Fact]public async Task ChangedArrayCannotPublishThePreviousSymbolIndex(){
        const string path="Sample.cs",text="class Example{}";
        var source=new SourceSnapshot("editor",[new(path,text)],[]);
        using var analysis=new コードシンボル解析();
        using var resume=new ManualResetEventSlim();
        var first=analysis.読む(source,path,text,frozen=>{
            if(!resume.Wait(TimeSpan.FromSeconds(10))){throw new TimeoutException();}
            return frozen!;
        },コードシンボル索引.コンパイル);
        source.Files[0]=new(path,"");
        resume.Set();
        var index=await first;
        Assert.NotNull(index.選ぶ(text.IndexOf("Example",StringComparison.Ordinal)));
        Assert.False(analysis.現在か(first));
    }

    [Fact]public async Task SymbolLookupRetriesTheSameSourceAfterAFailedBuild(){
        const string path="Sample.cs",text="class Example{}";
        var source=new SourceSnapshot("editor",[new(path,text)],[]);
        using var analysis=new コードシンボル解析();
        var calls=0;
        Task<コードシンボル索引> Read()=>analysis.読む(source,path,text,frozen=>{
            if(++calls==1){throw new ManagementException("Validation","first lookup failed");}
            return frozen!;
        },コードシンボル索引.コンパイル);
        await Assert.ThrowsAsync<ManagementException>(Read);
        var index=await Read();
        Assert.NotNull(index.選ぶ(text.IndexOf("Example",StringComparison.Ordinal)));
        Assert.Same(index,await Read());
        Assert.Equal(2,calls);
    }

    [Fact]public void CompletionRanksTheLinqRangeVariableBeforeTypeNames(){
        const string text="using System.Linq; class Example { object Run(int[] rows) => from a in rows select a; }";
        var source=new SourceSnapshot("editor",[new("Query.cs",text)],[]);
        var caret=text.IndexOf("a;",StringComparison.Ordinal)+1;
        var result=new CSharpCodeCompletion().Complete(source,"Query.cs",caret);
        Assert.Equal("a",result.Items[0].InsertText);
        Assert.Equal("RangeVariable",result.Items[0].Kind);
        Assert.Equal("int",result.Items[0].DisplayText);
    }
    [Fact]public void IdentifierHighlightsFollowTheBoundSymbol(){
        const string text="""
            class Example{
                int Value{get;set;}
                event System.Action? Changed;
                void Pick(int number){}
                void Pick(string number){}
                void Run(int[] items){
                    foreach(var item in items){
                        Pick(item);
                        Value=item;
                    }
                    foreach(var item in items){Pick(item);}
                    Pick("value");
                    int var=1;
                    Pick(var);
                    Changed?.Invoke();
                    Changed+=RunLater;
                    Missing();
                }
                void RunLater(){}
            }
            class Other{public int Value; }
            """;
        var source=new SourceSnapshot("editor",[new("Sample.cs",text)],[]);
        var index=new コードシンボル索引(コードシンボル索引.コンパイル(source,CancellationToken.None),"Sample.cs",CancellationToken.None);
        var loop=text.IndexOf("var item",StringComparison.Ordinal);
        Assert.Null(index.選ぶ(loop));
        Assert.Equal(new[]{loop+4,Position("Pick(item)",5),Position("Value=item",6)},Selected(loop+4));
        Assert.Equal(new[]{Position("int Value",4),Position("Value=item")},Selected(Position("Value=item")));
        Assert.Equal(new[]{Position("Action? Changed",8),Position("Changed?.Invoke"),Position("Changed+=RunLater")},Selected(Position("Changed+=RunLater")));
        Assert.Equal(new[]{Position("Pick(int"),Position("Pick(item)"),text.LastIndexOf("Pick(item)",StringComparison.Ordinal),Position("Pick(var)")},Selected(Position("Pick(item)")));
        Assert.Equal(new[]{Position("Pick(string"),Position("Pick(\"value\")")},Selected(Position("Pick(\"value\")")));
        Assert.Null(index.選ぶ(Position("Missing")));
        Assert.Equal(new[]{Position("int var",4),Position("Pick(var)",5)},Selected(Position("Pick(var)",5)));
        Assert.Equal(new コードシンボル索引.宣言位置("Sample.cs",new(loop+4,loop+8)),index.選ぶ(Position("Value=item",6))?.宣言);
        var overload=Position("Pick(string");
        Assert.Equal(new コードシンボル索引.宣言位置("Sample.cs",new(overload,overload+4)),index.選ぶ(Position("Pick(\"value\")"))?.宣言);

        int Position(string token,int offset=0)=>text.IndexOf(token,StringComparison.Ordinal)+offset;
        int[] Selected(int position)=>index.選ぶ(position)!.Value.参照.Select(range=>range.From).ToArray();
    }
}
