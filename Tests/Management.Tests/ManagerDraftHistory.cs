using Seamless.Management;
using Seamless.Management.Server;
using Designer=global::Seamless.Management.DatabaseDesigner;
using DraftDocument=global::Seamless.Management.Components.文書状態;

namespace Management.Tests;

public sealed class ManagerDraftHistory{
    [Fact]
    public void UndoAndRedoStayWithTheEditedDatabase(){
        var first=Open("First");
        var second=Open("Second");
        first.下書き定義を変更(Designer.AddSchema(first.定義,"Sales"));
        second.下書き定義を変更(Designer.AddSchema(second.定義,"Inventory"));
        Assert.True(first.下書き履歴を移動(true));
        Assert.DoesNotContain("Sales",first.スキーマ);
        Assert.Contains("Inventory",second.スキーマ);
        Assert.True(second.下書き履歴を移動(true));
        Assert.True(first.下書き履歴を移動(false));
        Assert.Contains("Sales",first.スキーマ);
        Assert.DoesNotContain("Inventory",second.スキーマ);
        first.公開完了(2);
        Assert.False(first.取り消し可能か);
        Assert.True(second.やり直し可能か);
    }

    [Fact]
    public void QueryLocatesSyntaxErrorsInTheEnteredCode(){
        const string code="1\nq.\n2";
        var errors=NativeRuntime.ParseAdHocSyntax(code).Diagnostics;
        Assert.Contains(errors,error=>error.Severity=="Error"&&error.Start>=2&&error.Start<=code.Length);
        Assert.Empty(NativeRuntime.ParseAdHocSyntax("return 1;").Diagnostics);
        Assert.Empty(NativeRuntime.ParseAdHocSyntax("q.Rows").Diagnostics);
    }

    private static DraftDocument Open(string name){
        var definition=Designer.EmptyManagedDatabase(name,name);
        return new(new(name,name,name,1,"",false),new(definition,1,"owner",DateTimeOffset.UnixEpoch),null);
    }
}
