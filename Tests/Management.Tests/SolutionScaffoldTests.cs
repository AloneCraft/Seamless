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
    /// <summary>前の作成が途中で終わり、作業用のフォルダーが残っていても、また作れる。</summary>
    [Fact]
    public async Task WorkFilesLeftByAnInterruptedCreationDoNotStopTheNextOne(){
        var folder=this.Folder("Left");
        var left=Path.Combine(folder,".seamless","new-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(left,"Shop.Schema"));
        File.WriteAllText(Path.Combine(left,"Shop.Schema","Shop.Schema.csproj"),"<Project/>");
        Assert.Null(SolutionScaffold.Inspect(folder).Reason);
        await using(new WorkFolder(folder,"new")){Assert.False(Directory.Exists(left));}
    }
    /// <summary>ほかのプログラムが作業用のフォルダーを一瞬だけ開いていても、終わった処理を失敗にしない。</summary>
    [Fact]
    public async Task RemovingWorkFilesWaitsForAnotherProgramToLetGo(){
        var work=Path.Combine(this.Folder("Held",("work/a.txt","")),"work");
        var reading=new FileStream(Path.Combine(work,"a.txt"),FileMode.Open,FileAccess.Read,FileShare.Read);
        var removing=WorkFolder.RemoveAsync(work);
        // Windows では開いている間は消せないので、手を放すまで待つ。Linux では開いていても消せるので、そのまま終わる。
        if(OperatingSystem.IsWindows()){
            await Task.Delay(300);
            Assert.False(removing.IsCompleted);
        }else{
            await removing;
            Assert.False(Directory.Exists(work));
        }
        reading.Dispose();
        await removing;
        Assert.False(Directory.Exists(work));
    }
    /// <summary>VS Code などが空になった作業用のフォルダーをつかんでいても、終わった作成を失敗にしない。</summary>
    [Fact]
    public async Task AHeldEmptyWorkFolderDoesNotFailTheCreation(){
        var work=Directory.CreateDirectory(Path.Combine(this.Folder("HeldEmpty"),".seamless")).FullName;
        if(!OperatingSystem.IsWindows()){
            SolutionScaffold.RemoveEmptyWork(work);
            Assert.False(Directory.Exists(work));
            return;
        }
        // 実行中のプログラムの作業フォルダーは、Windows では消せない。
        using var holder=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe","/c pause"){
            WorkingDirectory=work,RedirectStandardInput=true,RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!;
        try{
            // 子が作業フォルダーをつかむのは起動の途中。何か表示するまでは、まだ消せることがある。
            Assert.NotEqual(0,await holder.StandardOutput.ReadAsync(new char[1]));
            SolutionScaffold.RemoveEmptyWork(work);
            Assert.True(Directory.Exists(work));
        }finally{
            holder.Kill(true);
            await holder.WaitForExitAsync();
        }
        SolutionScaffold.RemoveEmptyWork(work);
        Assert.False(Directory.Exists(work));
    }
    /// <summary>Visual Studio は、作ったファイルを利用者の書き方へ整え直す。整え直しただけの空の構成へは取り込める。</summary>
    [Theory]
    [InlineData("namespace Shop.Schema;\npublic sealed partial class ApplicationDatabase(Seamless.Database.DatabaseContainerOptions options):Seamless.Database.DatabaseContainer(options);",true)]
    [InlineData("namespace Shop.Schema\r\n{\r\n    public sealed partial class ApplicationDatabase(Seamless.Database.DatabaseContainerOptions options) : Seamless.Database.DatabaseContainer(options);\r\n}\r\n",true)]
    [InlineData("namespace Shop.Schema;\npublic sealed partial class ApplicationDatabase(Seamless.Database.DatabaseContainerOptions options):Seamless.Database.DatabaseContainer(options){ public partial Table<Keys.A,Tables.A> As{get;} }",false)]
    [InlineData("namespace Other.Schema;\npublic sealed partial class ApplicationDatabase(Seamless.Database.DatabaseContainerOptions options):Seamless.Database.DatabaseContainer(options);",false)]
    public void OnlyTheUntouchedEmptyDefinitionCanReceiveAnImport(string text,bool empty){
        var folder=this.Folder("Empty",[..Projects("Shop"),("Shop.slnx","<Solution/>"),("Shop.Schema/Schema.cs",""),("Shop.Schema/EmptyDatabase.cs",text)]);
        Assert.Equal(empty,Program.IsEmptySchema(DevelopmentProjects.Read(folder)!));
    }
    /// <summary>EmptyDatabase.cs を残したまま Schema.cs に表を書いたら、もう空ではない。</summary>
    [Theory]
    [InlineData("namespace Shop.Schema;\npublic sealed class Queries(ApplicationDatabase database);",true)]
    [InlineData("namespace Shop.Schema.Tables;\npublic partial struct Item{[Key] public partial int Id{get;}}",false)]
    [InlineData("namespace Shop.Schema.Tables;\npublic partial struct Item{[Key] public partial int",false)]
    public void TablesWrittenInSchemaBlockAnImport(string schema,bool empty){
        const string database="namespace Shop.Schema;\npublic sealed partial class ApplicationDatabase(Seamless.Database.DatabaseContainerOptions options):Seamless.Database.DatabaseContainer(options);";
        var folder=this.Folder("Written",[..Projects("Shop"),("Shop.slnx","<Solution/>"),("Shop.Schema/Schema.cs",schema),("Shop.Schema/EmptyDatabase.cs",database)]);
        Assert.Equal(empty,Program.IsEmptySchema(DevelopmentProjects.Read(folder)!));
    }
    [Fact]
    public void BuildProblemsLeaveOutWarningsAndCountTheRest(){
        var warning=@"C:\Shop\Schema.cs(1,1): warning CS8618: The error handler is null [C:\Shop\Shop.csproj]";
        var problem=@"C:\Shop\Schema.cs(3,5): error CS1002: ; が必要です";
        Assert.Equal(problem,SolutionCommands.DescribeProblems(warning+"\n"+problem+@" [C:\Shop\Shop.Schema.csproj]"+"\r\n"+problem+@" [C:\Shop\Shop.Schema.csproj::TargetFramework=net10.0]"));
        Assert.Equal("MSBUILD : error MSB1009: Project file does not exist.",SolutionCommands.DescribeProblems("MSBUILD : error MSB1009: Project file does not exist."));
        Assert.EndsWith("ほかに 2 件あります。",SolutionCommands.DescribeProblems(string.Join('\n',Enumerable.Range(1,12).Select(line=>$"A.cs({line},1): error CS0103: x"))));
        Assert.Equal("止まりました",SolutionCommands.DescribeProblems("止まりました\n"));
    }
    [Fact]
    public async Task StartingWaitsForAShortReadButNotForARunningServer(){
        var folder=this.Folder("Store");
        var limit=TimeSpan.FromSeconds(30);
        var reading=ManagementStore.OpenExclusiveLock(folder);
        var starting=ManagementStore.WaitForExclusiveLockAsync(folder,limit,default);
        await Task.Delay(200);
        Assert.False(starting.IsCompleted);
        reading.Dispose();
        using(await starting){
            await Assert.ThrowsAsync<IOException>(()=>ManagementStore.WaitForExclusiveLockAsync(folder,TimeSpan.Zero,default));
            var running=LocalManagerConnection.Publish(folder,Guid.NewGuid(),Seamless.Management.LocalServerConnection.NewPipeName());
            var clock=System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAsync<IOException>(()=>ManagementStore.WaitForExclusiveLockAsync(folder,limit,default));
            Assert.True(clock.Elapsed<limit/2);
            running.Remove(folder);
        }
    }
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
