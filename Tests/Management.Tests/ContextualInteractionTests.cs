using Seamless.Management.Components;

namespace Management.Tests;

public sealed class ContextualInteractionTests{
    [Fact]public async Task SearchAndExecutionUseTheSameVisibilityAndPermissionRules(){
        var allowed=true;var calls=0;
        var commands=new コマンド登録<string>([
            new("open","開く",target=>target=="table",_=>allowed,_=>{calls++;return Task.CompletedTask;},["表示","open"]),
            new("delete","削除",_=>false,_=>true,_=>throw new InvalidOperationException(),["delete"],破壊的か:true)
        ]);
        Assert.Equal("open",Assert.Single(commands.検索("table","OPEN")).ID);
        Assert.Empty(commands.検索("view",""));
        Assert.Empty(commands.検索("table","delete"));
        allowed=false;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>commands.実行Async("open","table"));
        Assert.Equal(0,calls);
        allowed=true;await commands.実行Async("open","table");Assert.Equal(1,calls);
    }

    [Fact]public async Task AnExecutingCommandCannotBeSubmittedAgain(){
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commands=new コマンド登録<string>([new("run","実行",_=>true,_=>true,_=>release.Task,[])]);
        var first=commands.実行Async("run","target");
        Assert.True(commands.実行中か);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>commands.実行Async("run","target"));
        release.SetResult();await first;
        Assert.False(commands.実行中か);
    }

    [Fact]public void ReopeningADocumentPreservesUniqueOrderUntilItIsClosed(){
        var documents=new 文書タブ順序(["a","b","c"]);
        Assert.False(documents.追加("a"));
        Assert.Equal(["a","b","c"],documents.順序);
        Assert.True(documents.削除("b"));
        Assert.False(documents.削除("b"));
        Assert.True(documents.追加("b"));
        Assert.Equal(["a","c","b"],documents.順序);
    }
}
