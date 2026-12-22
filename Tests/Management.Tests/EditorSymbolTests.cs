using Seamless.Management;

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
}
