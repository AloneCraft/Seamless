using Seamless.Management;
using Seamless.Management.Server;
using PublicationService=Seamless.Management.Server.ManagementService;

namespace Management.Tests;

public sealed class SolutionPublication{
    [Fact]
    public void AStoppedWriteCanResumeAfterMovingTheOriginal(){
        var path=SourcePath();
        var operation=Guid.NewGuid().ToString("N");
        File.WriteAllText(path,"original");
        var previous=SourceProjectService.HashSourceFile(path);
        var backup=path+".seamless-"+operation+".bak";
        File.Move(path,backup);

        var write=new SolutionSourceWrite(path,previous,"published");
        PublicationService.FinishSolutionWrite(write,operation);
        PublicationService.FinishSolutionWrite(write,operation);

        Assert.Equal("published",File.ReadAllText(path));
        Assert.Equal("original",File.ReadAllText(backup));
    }

    [Fact]
    public void IdeSaveAfterTheOriginalWasMovedIsPreserved(){
        var path=SourcePath();
        var operation=Guid.NewGuid().ToString("N");
        File.WriteAllText(path,"original");
        var previous=SourceProjectService.HashSourceFile(path);
        var backup=path+".seamless-"+operation+".bak";
        File.Move(path,backup);
        File.WriteAllText(path,"IDE change");

        var write=new SolutionSourceWrite(path,previous,"published");
        Assert.Throws<IOException>(()=>PublicationService.FinishSolutionWrite(write,operation));

        Assert.Equal("IDE change",File.ReadAllText(path));
        Assert.Equal("original",File.ReadAllText(backup));
    }

    private static string SourcePath(){
        var directory=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"solution-publication-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory,"Definition.cs");
    }
}
