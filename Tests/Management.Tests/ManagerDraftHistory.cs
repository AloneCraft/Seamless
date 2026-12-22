using Seamless.Management;
using Seamless.Management.Server;
using Designer=global::Seamless.Management.DatabaseDesigner;

namespace Management.Tests;

public sealed class ManagerDraftHistory{

    [Fact]
    public void QueryLocatesSyntaxErrorsInTheEnteredCode(){
        const string code="1\nq.\n2";
        var errors=NativeRuntime.ParseAdHocSyntax(code).Diagnostics;
        Assert.Contains(errors,error=>error.Severity=="Error"&&error.Start>=2&&error.Start<=code.Length);
        Assert.Empty(NativeRuntime.ParseAdHocSyntax("return 1;").Diagnostics);
        Assert.Empty(NativeRuntime.ParseAdHocSyntax("q.Rows").Diagnostics);
    }
}
