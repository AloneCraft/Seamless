using Seamless.Management;

namespace Management.Tests;

public sealed partial class SourceProjectConfigurations{
    [Fact]public async Task UiAutomaticSynchronizationPreservesTheUserOperationMessage(){
        using var service=new SourceProjectService();
        var opened=await service.OpenSourceProjectAsync(new(CreateProject()));
        await using var component=Component(service,opened,out var document);
        Set(component,"案内","explicit operation failed");Set(component,"エラーか",true);
        Edit(document,"Debug.cs","Value=1","Value=7");
        await Invoke(component,"同期時Async",document,true);
        Assert.Contains("Value=7",File.ReadAllText(Path.Combine(Path.GetDirectoryName(opened.ProjectPath)!,"Debug.cs")));
        Assert.Equal("explicit operation failed",Get(component,"案内"));
        Assert.Equal(true,Get(component,"エラーか"));
    }
    [Fact]public async Task UiDisposalCancelsQueuedUserActions(){
        using var service=new SourceProjectService();
        var opened=await service.OpenSourceProjectAsync(new(CreateProject()));
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls=0;
        var proxy=new ConfigurationOperations(service){Synchronize=async(_,token)=>{
            calls++;
            await release.Task;
            token.ThrowIfCancellationRequested();
            return opened;
        }};
        var component=Component(proxy,opened,out var document);
        var first=Invoke(component,"同期時Async",document,true);
        var queued=Invoke(component,"同期時Async",document,false);
        try{
            Assert.False(queued.IsCompleted);
            await component.DisposeAsync();
            await queued.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1,calls);
        }finally{release.TrySetResult();await Task.WhenAll(first,queued);}
        Assert.Equal(1,calls);
    }
}
