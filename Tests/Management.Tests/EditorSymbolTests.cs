using Seamless.Management;
using Seamless.Management.Components;

namespace Management.Tests;

public sealed class EditorSymbolTests{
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
