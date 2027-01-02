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
    /// <summary>テンプレートの代わりに、部品を使わない4プロジェクトを用意する。items は全プロジェクトに足す項目。</summary>
    private (string Staging,string Target) Staged(string name,string items=""){
        var target=this.Folder(name);
        var staging=this.Folder(name+"/.seamless/new",[
            ..new[]{"Schema","Server","Client","Migration"}.Select(role=>($"{name}.{role}/{name}.{role}.csproj","<Project Sdk=\"Microsoft.NET.Sdk\"/>")),
            ("Directory.Build.props","<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>"+items+"</ItemGroup></Project>"),
            ("Directory.Build.targets","<Project/>"),
            ("Directory.Packages.props","<Project/>"),
            ("NuGet.Config","<configuration><packageSources><clear/></packageSources></configuration>"),
            (name+".slnx","<Solution><Configurations><BuildType Name=\"Debug\"/><BuildType Name=\"Release\"/></Configurations>"+
                string.Concat(new[]{"Schema","Server","Client","Migration"}.Select(role=>$"<Project Path=\"{name}.{role}/{name}.{role}.csproj\"/>"))+"</Solution>")]);
        return(staging,target);
    }
    /// <summary>復元が obj の直下に書くファイルの、中身と更新時刻。</summary>
    private static string[] RestoredFiles(string folder)=>
        [..Directory.GetDirectories(folder,"*.*").Select(path=>Path.Combine(path,"obj")).Where(Directory.Exists).SelectMany(Directory.GetFiles).Order(StringComparer.Ordinal)
            .Select(path=>Path.GetRelativePath(folder,path)+" "+File.GetLastWriteTimeUtc(path).Ticks+" "+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))))];
    /// <summary>作った直後は復元済みで、F5 や IDE の復元も、取り込みのビルドも、同じファイルを書き直さない。書き直すと、重なったときに片方が失敗する。</summary>
    [Fact]
    public async Task ANewSolutionIsRestoredSoLaterRestoresWriteNothing(){
        const string name="実用見本";
        var (staging,folder)=this.Staged(name);
        await SolutionScaffold.PlaceAsync(staging,folder,name,name,default);
        var restored=RestoredFiles(folder);
        Assert.Equal(4,restored.Count(file=>file.Contains("project.assets.json",StringComparison.Ordinal)));
        await SolutionCommands.DotnetAsync(["restore",name+".slnx"],folder,"復元",default);
        Assert.Equal(restored,RestoredFiles(folder));
        await SolutionCommands.BuildAsync(DevelopmentProjects.Read(folder)!,"Release",default);
        Assert.Equal(restored,RestoredFiles(folder));
    }
    /// <summary>ソリューションを置くと、開いている IDE が復元を始める。自分の復元と重ならないように、復元が終わるまで置かない。</summary>
    [Fact]
    public async Task TheSolutionAppearsOnlyAfterTheRestore(){
        // ソリューションが先にあると、無い部品を求めて復元が失敗する。
        var (staging,folder)=this.Staged("Late","<PackageReference Include=\"Missing.Package\" Version=\"1.0.0\" Condition=\"Exists('$(MSBuildThisFileDirectory)Late.slnx')\"/>");
        await SolutionScaffold.PlaceAsync(staging,folder,"Late","Late",default);
        Assert.True(File.Exists(Path.Combine(folder,"Late.slnx")));
    }
    [Fact]
    public async Task AFailedRestoreLeavesThePlaceAsItWas(){
        var (staging,folder)=this.Staged("Offline","<PackageReference Include=\"Missing.Package\" Version=\"1.0.0\"/>");
        const string existing="<Solution/>";
        File.WriteAllText(Path.Combine(folder,"Offline.slnx"),existing);
        var error=await Assert.ThrowsAsync<ManagementException>(()=>SolutionScaffold.PlaceAsync(staging,folder,"Offline","Offline",default));
        Assert.Equal("BuildFailed",error.Code);
        Assert.Contains("Missing.Package",error.Message,StringComparison.Ordinal);
        Assert.Equal([".seamless","Offline.slnx"],Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(existing,File.ReadAllText(Path.Combine(folder,"Offline.slnx")));
    }
    /// <summary>復元の間に利用者や IDE が書いたソリューションの変更は、消さずに残す。</summary>
    [Fact]
    public async Task ChangesToTheSolutionDuringTheRestoreAreKept(){
        var (staging,folder)=this.Staged("Busy");
        var solution=Path.Combine(folder,"Busy.slnx");
        File.WriteAllText(solution,"<Solution/>");
        var placing=SolutionScaffold.PlaceAsync(staging,folder,"Busy","Busy",default);
        // 復元用のソリューションができるのは、復元を始める直前。
        await Until(()=>File.Exists(Path.Combine(staging,"restore.slnx")));
        File.WriteAllText(solution,"<Solution><Folder Name=\"/メモ/\"/></Solution>");
        await placing;
        var text=File.ReadAllText(solution);
        Assert.Contains("/メモ/",text,StringComparison.Ordinal);
        Assert.Contains("Busy.Server.csproj",text,StringComparison.Ordinal);
    }
    /// <summary>片付けるファイルをほかのプログラムが開いていても、手を放すまで待って全部を戻し、復元の失敗の理由を伝える。</summary>
    [Fact]
    public async Task AFailedRestoreWaitsForFilesInUseAndKeepsItsReason(){
        var (staging,folder)=this.Staged("Used","<PackageReference Include=\"Missing.Package\" Version=\"1.0.0\"/>");
        var placing=SolutionScaffold.PlaceAsync(staging,folder,"Used","Used",default);
        await Until(()=>File.Exists(Path.Combine(staging,"restore.slnx")));
        using(new FileStream(Path.Combine(folder,"Directory.Build.targets"),FileMode.Open,FileAccess.Read,FileShare.Read)){
            // 片付けは obj から始まる。
            var created=Path.Combine(folder,"Used.Schema","obj");
            await Until(()=>Directory.Exists(created));
            await Until(()=>!Directory.Exists(created));
            await Task.Delay(500);
        }
        var error=await Assert.ThrowsAsync<ManagementException>(()=>placing);
        Assert.Contains("Missing.Package",error.Message,StringComparison.Ordinal);
        Assert.Equal([".seamless"],Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
    }
    private static async Task Until(Func<bool> done){
        var clock=System.Diagnostics.Stopwatch.StartNew();
        while(!done()){
            Assert.True(clock.Elapsed<TimeSpan.FromMinutes(1),"待っている状態になりません。");
            await Task.Delay(5);
        }
    }
    /// <summary>窓を閉じても作成は続くので、作っている間に開き直したときは、ほかのプロジェクトと取り違えずにそう伝える。</summary>
    [Fact]
    public async Task APlaceBeingCreatedSaysSoUntilItIsFinished(){
        var folder=this.Folder("Making",Projects("Shop"));
        await using(new WorkFolder(folder,"new")){
            Assert.Contains("作っています",SolutionScaffold.Inspect(folder).Reason,StringComparison.Ordinal);
        }
        // 停電などで印だけが残っても、作っている途中とは数えない。
        File.WriteAllText(Path.Combine(folder,".seamless","new-"+Guid.NewGuid().ToString("N")+".lock"),"");
        Assert.DoesNotContain("作っています",SolutionScaffold.Inspect(folder).Reason,StringComparison.Ordinal);
    }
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
        Assert.Equal(problem,SolutionCommands.DescribeProblems(problem+@" [C:\Shop\Shop.slnx]"));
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
