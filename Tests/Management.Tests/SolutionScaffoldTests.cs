using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

/// <summary>SeamlessDB を作れる場所の判定と、ソリューション名が DB の名前と違うときの認識。</summary>
public sealed class SolutionScaffoldTests:IDisposable{
    private readonly string root=Directory.CreateTempSubdirectory("seamless-scaffold-").FullName;
    public void Dispose()=>Directory.Delete(this.root,true);

    private string Folder(string name,params (string File,string Text)[] files){
        var folder=Path.Combine(this.root,name);
        Directory.CreateDirectory(folder);
        foreach(var (file,text) in files){
            var path=Path.Combine(folder,file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,text);
        }
        return folder;
    }
    private static (string,string)[] Projects(string name)=>
        [..new[]{"Schema","Server","Client","Migration"}.Select(role=>($"{name}.{role}/{name}.{role}.csproj","<Project/>"))];

    [Fact]
    public void DatabaseNameComesFromProjectsNotFromSolutionName(){
        var folder=this.Folder("Import2",[..Projects("AdventureWorks2016"),("Import2.slnx","<Solution><Project Path=\"AdventureWorks2016.Schema/AdventureWorks2016.Schema.csproj\"/></Solution>")]);
        var found=DevelopmentProjects.Read(folder)!;
        Assert.Equal("AdventureWorks2016",found.Name);
        Assert.Equal(Path.Combine(folder,"Import2.slnx"),found.Solution);
        var state=SolutionScaffold.Inspect(folder);
        Assert.Equal(("Import2","AdventureWorks2016",null),(state.SolutionName,state.Database,state.Reason));
    }
    [Fact]
    public void ProjectsNotListedInAnySolutionAreNotRecognized()=>
        Assert.Null(DevelopmentProjects.Read(this.Folder("Other",[..Projects("Shop"),("Other.slnx","<Solution/>")])));
    [Fact]
    public void EmptySolutionAndEmptyFolderCanBeUsed(){
        var solution=SolutionScaffold.Inspect(this.Folder("Folder",("Mine.slnx","<Solution/>")));
        Assert.Equal(("Mine",null,null),(solution.SolutionName,solution.Database,solution.Reason));
        var folder=SolutionScaffold.Inspect(this.Folder("Shop"));
        Assert.Equal(("Shop",null),(folder.SolutionName,folder.Reason));
    }
    [Theory]
    [InlineData("App/App.csproj","<Project/>")]
    [InlineData("Old.sln","")]
    [InlineData("A.slnx","<Solution><Project Path=\"x/x.csproj\"/></Solution>")]
    public void PlacesWithOtherProjectsAreRefused(string file,string text)=>
        Assert.NotNull(SolutionScaffold.Inspect(this.Folder("Refused",(file,text))).Reason);
    [Fact]
    public void LeftoversOfAnInterruptedImportAreListedAndRemovedOnlyWhileNoImportRuns(){
        var folder=this.Folder("Import",[..Projects("Shop"),("Shop.slnx","<Solution/>"),("Shop.Schema/Schema.cs",""),
            ("Shop.Schema/Imported.cs",""),(".seamless/import-1/README.txt","")]);
        var projects=DevelopmentProjects.Read(folder)!;
        using(InterruptedImport.Lock(projects)){Assert.Empty(InterruptedImport.Find(projects));}
        Assert.Equal([Path.Combine("Shop.Schema","Imported.cs"),Path.Combine(".seamless","import-1")],InterruptedImport.Find(projects));
        InterruptedImport.Discard(projects);
        Assert.Empty(InterruptedImport.Find(projects));
        Assert.False(File.Exists(Path.Combine(folder,"Shop.Schema","Imported.cs")));
        Assert.True(File.Exists(Path.Combine(folder,"Shop.Schema","Schema.cs")));
    }
}
