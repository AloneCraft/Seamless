using System.Collections;
using Seamless.Management;
using Seamless.Management.Server;
using Designer=Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class MenuChangeReview{

    [Theory]
    [InlineData("\"#region sample\"",true,false)]
    [InlineData("1 // #pragma warning disable",true,false)]
    [InlineData("123l",true,false)]
    [InlineData("123l;",false,true)]
    [InlineData("return 123l;",false,false)]
    [InlineData("1 + 2 // comment",true,false)]
    [InlineData("1 + 2; // comment",false,true)]
    public void QuerySyntaxClassifiesValidInputEvenWithWarnings(string code,bool expression,bool statement){
        var parsed=NativeRuntime.ParseAdHocSyntax(code);
        Assert.Empty(parsed.Diagnostics);
        Assert.Equal((expression,statement),(parsed.ExpressionOnly,parsed.ExpressionStatement));
    }

    [Theory]
    [InlineData("#if true\n1\n#endif")]
    [InlineData("return 1;\n#pragma warning disable")]
    [InlineData("1\n#region sample\n#endregion")]
    public void QuerySyntaxRejectsDirectivesInEitherForm(string code){
        Assert.Equal("QuerySyntax",Assert.Single(NativeRuntime.ParseAdHocSyntax(code).Diagnostics).Code);
    }
}
