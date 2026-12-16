using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Seamless.Management;

public sealed record PendingTablePublication(Guid Id,long DraftRevision,long BaseVersion,string DefinitionHash);
public sealed record WorkspaceState(int Format,DefinitionExport Current,SourceSnapshot Published,SourceSnapshot Synchronized,string? SavedDraftHash,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]PendingTablePublication? PendingTablePublication=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]Guid? ResolvedConflictId=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]Definition? SavedDraftDefinition=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]SourceProjectBinding? ProjectBinding=null){
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ImportedProjectStateHash{get;init;}
    /// <summary>作業領域を作ったときのソース。下書きの保存を確認した記録が無いときに、サーバーの下書きが作ったときの中身のままかを見分けるためだけに使う。同期では変えない。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SourceSnapshot? CreatedSource{get;init;}
}
internal sealed record WorkspaceWrite(string Path,string? Before,string? After);
internal sealed record WorkspaceJournal(WorkspaceState State,WorkspaceWrite[] Writes);

/// <summary>通常のC#プロジェクトと個人下書きの同期。ファイル保存・復旧はビルドもDB公開も行わない。</summary>
public sealed partial class SourceWorkspace{
    public string DirectoryPath{get;}
    public WorkspaceState State{get;private set;}
    public DefinitionExport Current=>this.State.Current;
    public bool HasUnappliedChanges=>!Same(this.State.Published,this.Current.Definition.Source)||this.Current.Definition.Migration is not null;
    public bool NeedsDraftSave=>this.State.SavedDraftHash!=this.Current.Definition.Hash();
    public SourceWatcher? ActiveWatcher{get;set;}
    public SourceWatcher CreateWatcher(Func<IReadOnlyList<string>,Task> onChanged,int debounceMilliseconds=SourceWatcher.DefaultDebounceMilliseconds){
        var watcher=new SourceWatcher(this.DirectoryPath,onChanged,debounceMilliseconds);
        this.ActiveWatcher=watcher;
        return watcher;
    }
    private readonly string? importedMetadata;
    private string Metadata=>this.importedMetadata??Path.Combine(this.DirectoryPath,".seamless");
    internal bool IsDatabaseProject=>this.State.ProjectBinding is not null&&this.Metadata==Path.Combine(this.DirectoryPath,".seamless");
    private SourceWorkspace(string directory,WorkspaceState state,string? importedMetadata=null){this.DirectoryPath=directory;this.State=state;this.importedMetadata=importedMetadata;}
    public static SourceWorkspace Create(string directory,DefinitionExport current,SourceSnapshot published,string repository){
        SourceEditor.Validate(current.Definition.Source);SourceEditor.Validate(published);repository=Path.GetFullPath(repository);
        if(!File.Exists(Path.Combine(repository,"Seamless","Database","Database.csproj"))){throw new ManagementException("Unsupported","ビルドに使うSeamlessリポジトリを指定してください。");}
        directory=Path.GetFullPath(directory);CheckLinks(directory);
        if(Directory.Exists(directory)&&Directory.EnumerateFileSystemEntries(directory).Any()){throw new IOException("空のプロジェクト保存先を指定してください。");}
        Directory.CreateDirectory(directory);Directory.CreateDirectory(Path.Combine(directory,".seamless"));
        var workspace=new SourceWorkspace(directory,new(1,current,published,current.Definition.Source,null){CreatedSource=current.Definition.Source.Freeze()});
        using var lease=workspace.Lock();
        var references=new XElement("ItemGroup");
        references.Add(new XElement("ProjectReference",new XAttribute("Include",Path.Combine(repository,"Seamless","Database","Database.csproj"))));
        foreach(var generator in new[]{"Seamless/Database/Generator/Generator.csproj","Seamless/FLinq/Generator/Compiler.csproj"}){references.Add(new XElement("ProjectReference",new XAttribute("Include",Path.Combine(repository,generator)),new XAttribute("OutputItemType","Analyzer"),new XAttribute("ReferenceOutputAssembly","false")));}
        // Manager が管理する DB の印を、DB 生成器の解析器(使用制限)と生成器へ渡す。
        references.Add(new XElement("CompilerVisibleProperty",new XAttribute("Include","SeamlessManagedDatabase")));
        var project=new XElement("Project",new XAttribute("Sdk","Microsoft.NET.Sdk"),new XElement("PropertyGroup",new XElement("TargetFramework","net10.0"),new XElement("LangVersion","14"),new XElement("Nullable","enable"),new XElement("AllowUnsafeBlocks","true"),new XElement("SeamlessManagedDatabase","true"),new XElement("EnableDefaultCompileItems","false"),new XElement("InterceptorsNamespaces","$(InterceptorsNamespaces);Intercept"),new XElement("DefineConstants",string.Join(";",current.Definition.Source.Defines??[]))),references);
        project.Add(ProjectSources(current.Definition.Source));
        File.WriteAllText(Path.Combine(directory,"Schema.csproj"),project.ToString());
        var sdkPolicy=Path.Combine(repository,"global.json");
        if(File.Exists(sdkPolicy)){
            File.Copy(sdkPolicy,Path.Combine(directory,"global.json"));
        }
        Directory.CreateDirectory(Path.Combine(directory,".vscode"));
        File.WriteAllText(Path.Combine(directory,".vscode","tasks.json"),JsonSerializer.Serialize(new{version="2.0.0",tasks=new[]{new{label="build",type="process",command="dotnet",args=new[]{"build","Schema.csproj"},group=new{kind="build",isDefault=true},problemMatcher=new[]{"$msCompile"}}}},ManagementJson.Options));
        File.WriteAllText(Path.Combine(directory,".gitignore"),"bin/\nobj/\n.seamless/\n");
        workspace.Commit(workspace.State,current.Definition.Source.Files.Select(file=>new WorkspaceWrite(file.Path,null,file.Text)).ToArray());return workspace;
    }
    internal static string ResolvePackageFeed(string? overrideFeed=null){
        var configured=overrideFeed;
        if(string.IsNullOrWhiteSpace(configured)){configured=Environment.GetEnvironmentVariable("SEAMLESS_PACKAGE_FEED");}
        if(!string.IsNullOrWhiteSpace(configured)){
            if(!Directory.Exists(configured)){throw new ManagementException("PackageFeed","指定したSeamlessパッケージのフィードがありません。パスを確認してください。");}
            return Path.GetFullPath(configured);
        }
        var bundled=Path.Combine(Path.GetDirectoryName(global::Seamless.Execution.CompilationReferences.PathFor(typeof(SourceWorkspace).Assembly))!,"packages");
        if(Directory.Exists(bundled)){return bundled;}
        var candidate=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","..","..","Work","VirtualDbFeed"));
        if(Directory.Exists(candidate)){return candidate;}
        var repository=Environment.GetEnvironmentVariable("SEAMLESS_SOURCE_REPOSITORY");
        if(!string.IsNullOrWhiteSpace(repository)&&File.Exists(Path.Combine(repository,"Seamless.slnx"))){
            var feed=Path.GetFullPath(Path.Combine(repository,"Work","VirtualDbFeed"));
            if(Directory.Exists(feed)){return feed;}
        }
        for(var directory=new DirectoryInfo(Environment.CurrentDirectory);directory is not null;directory=directory.Parent){
            var feed=Path.Combine(directory.FullName,"Work","VirtualDbFeed");
            if(File.Exists(Path.Combine(directory.FullName,"Seamless.slnx"))&&Directory.Exists(feed)){return feed;}
        }
        throw new ManagementException("PackageFeed","Seamlessの開発版パッケージが見つかりません。SEAMLESS_PACKAGE_FEEDへフィードのパスを指定してください。");
    }
    public static (SourceWorkspace Workspace,string ProjectPath) CreatePackageProject(string directory,DefinitionExport current,SourceSnapshot published,string databaseName,string? projectName=null,string? packageFeed=null,string? packageVersion=null)=>
        CreatePackageProjectCore(directory,current,published,databaseName,projectName,false,packageFeed,packageVersion);
    internal static (SourceWorkspace Workspace,string ProjectPath) CreatePackageProjectCore(string directory,DefinitionExport current,SourceSnapshot published,string databaseName,string? projectName,bool development,string? packageFeed=null,string? packageVersion=null){
        SourceEditor.Validate(current.Definition.Source);SourceEditor.Validate(published);directory=Path.GetFullPath(directory);CheckLinks(directory);
        if(Directory.Exists(directory)&&Directory.EnumerateFileSystemEntries(directory).Any()){throw new IOException("空のプロジェクト保存先を指定してください。");}
        var feed=ResolvePackageFeed(packageFeed);
        packageVersion??=ResolvePackageReferenceVersion(feed);
        Directory.CreateDirectory(directory);Directory.CreateDirectory(Path.Combine(directory,".seamless"));Directory.CreateDirectory(Path.Combine(directory,".vscode"));
        var name=string.IsNullOrWhiteSpace(projectName)?(string.IsNullOrWhiteSpace(databaseName)?"Schema":databaseName):projectName;
        foreach(var c in Path.GetInvalidFileNameChars()){name=name.Replace(c,'_');}
        var nugetConfig=new XDocument(new XElement("configuration",
            new XElement("packageSources",new XElement("clear"),
                new XElement("add",new XAttribute("key","SeamlessLocal"),new XAttribute("value",feed)),
                new XElement("add",new XAttribute("key","nuget.org"),new XAttribute("value","https://api.nuget.org/v3/index.json"))),
            new XElement("packageSourceMapping",
                new XElement("packageSource",new XAttribute("key","SeamlessLocal"),new XElement("package",new XAttribute("pattern","Seamless")),new XElement("package",new XAttribute("pattern","Seamless.*"))),
                new XElement("packageSource",new XAttribute("key","nuget.org"),new XElement("package",new XAttribute("pattern","*"))))));
        nugetConfig.Save(Path.Combine(directory,"NuGet.Config"));
        var globalJson=@"{
  ""sdk"": {
    ""version"": ""10.0.100"",
    ""rollForward"": ""latestFeature"",
    ""allowPrerelease"": false
  }
}";
        File.WriteAllText(Path.Combine(directory,"global.json"),globalJson);
        File.WriteAllText(Path.Combine(directory,".gitignore"),"bin/\nobj/\n.seamless/\n.vs/\n");
        var files=current.Definition.Source.Files;
        if(files.Length==0){
            files=DatabaseDesigner.EmptyManagedDatabase(current.Definition.Id,name).Source.Files;
            current=current with{Definition=current.Definition with{EntryType=name+"."+DatabaseDesigner.ContainerClassName,Source=current.Definition.Source with{Files=files}}};
            published=current.Definition.Source;
        }
        var projectFile=development?DevelopmentSolution.Create(directory,name,packageVersion,current.Definition):
            WriteDatabaseProject(directory,name,packageVersion,current);
        var sourceRoot=development?Path.Combine(directory,"Server","Database"):directory;
        var projectFiles=files.Select(file=>new SourceProjectFile(file.Path,Path.Combine(sourceRoot,file.Path.Replace('/',Path.DirectorySeparatorChar)))).ToArray();
        var binding=new SourceProjectBinding(projectFile,projectFiles){Configuration=development?DevelopmentSolution.DefaultConfiguration:"Debug"};
        var baseline=development?current.Definition.Freeze():null;
        var workspace=new SourceWorkspace(directory,new(1,current,published,current.Definition.Source,baseline?.Hash(),ProjectBinding:binding,SavedDraftDefinition:baseline){CreatedSource=current.Definition.Source.Freeze()});
        using var lease=workspace.Lock();
        workspace.Commit(workspace.State,files.Select(file=>new WorkspaceWrite(file.Path,null,file.Text)).ToArray());
        return (workspace,projectFile);
    }
    private static string WriteDatabaseProject(string directory,string name,string packageVersion,DefinitionExport current){
        var projectFile=Path.Combine(directory,$"{name}.csproj");
        var tasksJson=JsonSerializer.Serialize(new{version="2.0.0",tasks=new[]{new{label="build",type="process",command="dotnet",args=new[]{"build",$"{name}.csproj"},group=new{kind="build",isDefault=true},problemMatcher=new[]{"$msCompile"}}}},ManagementJson.Options);
        File.WriteAllText(Path.Combine(directory,".vscode","tasks.json"),tasksJson);
        var references=new XElement("ItemGroup");
        references.Add(new XElement("PackageReference",new XAttribute("Include","Seamless"),new XAttribute("Version",packageVersion)));
        // SDK が暗黙に Compile へ入れる C# と同様に、作成後に追加する REL も再評価で拾う。
        references.Add(new XElement("AdditionalFiles",new XAttribute("Include","**/*.rel"),
            new XAttribute("Exclude","$(DefaultItemExcludes);$(DefaultExcludesInProjectFolder);.seamless/**")));
        // Manager が管理する DB の印を、DB 生成器の解析器(使用制限)と生成器へ渡す。
        references.Add(new XElement("CompilerVisibleProperty",new XAttribute("Include","SeamlessManagedDatabase")));
        var project=new XElement("Project",new XAttribute("Sdk","Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement("TargetFramework","net10.0"),
                new XElement("LangVersion","14"),
                new XElement("Nullable","enable"),
                new XElement("AllowUnsafeBlocks","true"),new XElement("SeamlessManagedDatabase","true"),
                new XElement("EnableDefaultCompileItems","true"),
                new XElement("DebugType","portable"),
                new XElement("EmitCompilerGeneratedFiles","true"),
                new XElement("CopyLocalLockFileAssemblies","true"),
                new XElement("InterceptorsNamespaces","$(InterceptorsNamespaces);Intercept"),
                new XElement("DefineConstants",string.Join(";",current.Definition.Source.Defines??[]))),
            references);
        File.WriteAllText(projectFile,project.ToString());
        return projectFile;
    }
    public static SourceWorkspace Open(string directory){
        directory=Path.GetFullPath(directory);CheckLinks(directory);
        var metadata=Path.Combine(directory,".seamless");var pending=Path.Combine(metadata,"pending.json");
        using var lease=Lock(metadata);
        var stateFile=Path.Combine(metadata,"workspace.json");
        var journal=File.Exists(pending)?Read<WorkspaceJournal>(pending):null;
        var state=journal is not null&&!File.Exists(stateFile)?journal.State:Read<WorkspaceState>(stateFile);
        if(state.Format!=1){throw new ManagementException("Unsupported","対応しない同期記録です。");}SourceEditor.Validate(state.Current.Definition.Source);
        var workspace=new SourceWorkspace(directory,state);
        if(journal is not null){workspace.Recover(journal);}
        return workspace;
    }
    public DefinitionExport Synchronize(Definition manager,Definition? managerBase=null){
        using var lease=this.Lock();this.AssertCurrent();
        if(this.State.PendingTablePublication is not null){throw new ManagementException("Busy","単独保存の結果を確認してから作業を同期してください。");}
        if(manager.Id!=this.Current.Definition.Id){throw new ManagementException("Conflict","別のDB定義を同期できません。");}SourceEditor.Validate(manager.Source);
        if(this.ActiveConflict() is not null){throw ConflictPending();}
        var disk=this.ReadDisk();SourceSnapshot merged;
        var input=manager;
        try{if(managerBase is not null){manager=MergeDefinitions(managerBase,manager,this.Current.Definition);}merged=Merge(this.State.Synchronized,manager.Source,disk);}
        catch(ManagementException error)when(error.Code=="Conflict"){
            this.RecordConflict(new(Guid.NewGuid(),this.State.Synchronized,managerBase,input,disk));
            throw ConflictPending();
        }
        var definition=manager with{Source=merged};
        if(SameRecord(this.Current.Definition,definition)&&SameRecord(this.State.Synchronized,merged)){return this.Current;}
        var state=this.State with{Current=this.Current with{Definition=definition},Synchronized=merged};
        this.Commit(state,Writes(disk,merged));return this.Current;
    }
    public void MarkDraftSaved(long revision,long baseVersion,string? savedHash=null){
        using var lease=this.Lock();this.AssertCurrent();
        Definition? definition=this.Current.Definition;
        var currentHash=definition.Hash();
        savedHash??=currentHash;
        if(savedHash!=currentHash){definition=null;}
        this.MarkDraftSaved(revision,baseVersion,savedHash,definition);
    }
    public void MarkDraftSaved(Draft saved){
        using var lease=this.Lock();this.AssertCurrent();
        if(saved.Definition.Id!=this.Current.Definition.Id){throw new ManagementException("Conflict","保存応答の定義が作業領域と一致しません。");}
        this.MarkDraftSaved(saved.Revision,saved.BaseVersion,saved.Definition.Hash(),saved.Definition);
    }
    private void MarkDraftSaved(long revision,long baseVersion,string hash,Definition? definition){
        if(revision<this.Current.DraftRevision){return;}
        this.Commit(this.State with{Current=this.Current with{DraftRevision=revision,BaseVersion=baseVersion},SavedDraftHash=hash,SavedDraftDefinition=definition?.Freeze()},[]);
    }
    public void MarkPublished(Definition definition,long version){
        using var lease=this.Lock();this.AssertCurrent();if(!Same(definition.Source,this.State.Synchronized)){throw new ManagementException("Conflict","適用版と作業ソースが一致しません。");}
        this.Commit(this.State with{Published=definition.Source,Current=this.Current with{Definition=definition,BaseVersion=version},SavedDraftHash=null,SavedDraftDefinition=null},[]);
    }
    public void BeginTablePublication(Guid id,long revision,string hash){
        using var lease=this.Lock();
        this.AssertCurrent();
        if(this.ActiveConflict() is not null){throw ConflictPending();}
        if(this.State.PendingTablePublication is not null||this.Current.DraftRevision!=revision||this.Current.Definition.Hash()!=hash||this.NeedsDraftSave){
            throw new ManagementException("Conflict","公開結果の照会と個人下書きの同期を先に行ってください。");
        }
        this.Commit(this.State with{PendingTablePublication=new(id,revision,this.Current.BaseVersion,hash)},[]);
    }
    public void FinishTablePublication(OperationInfo operation,DefinitionVersion? published=null,Draft? remaining=null){
        using var lease=this.Lock();
        this.AssertCurrent();
        var pending=this.State.PendingTablePublication;
        if(pending is null||pending.Id!=operation.Id||operation.DefinitionId!=this.Current.Definition.Id){
            throw new ManagementException("Conflict","操作IDまたは対象DBが作業記録と一致しません。");
        }
        if(operation.State is OperationState.Failed or OperationState.Cancelled){
            this.Commit(this.State with{PendingTablePublication=null},[]);
            return;
        }
        if(operation.State!=OperationState.Succeeded||published is null||remaining is null||published.Version!=operation.PublishedVersion||
            published.Version!=pending.BaseVersion+1||remaining.BaseVersion!=published.Version||remaining.Revision!=pending.DraftRevision+1||
            published.Definition.Id!=operation.DefinitionId||remaining.Definition.Id!=operation.DefinitionId||
            this.Current.DraftRevision!=pending.DraftRevision||this.Current.Definition.Hash()!=pending.DefinitionHash||
            !Same(remaining.Definition.Source,this.Current.Definition.Source)){
            throw new ManagementException("Conflict","公開版と個人下書きが作業記録と一致しません。内容を保持しています。");
        }
        this.Commit(this.State with{Published=published.Definition.Source,Current=new(remaining.Definition,remaining.BaseVersion,remaining.Revision),
            SavedDraftHash=remaining.Definition.Hash(),SavedDraftDefinition=remaining.Definition.Freeze(),PendingTablePublication=null},[]);
    }
    private SourceSnapshot ReadDisk()=>SourceArchive.ReadSources(this.State.Synchronized,this.ResolveSource);
    private string ResolveSource(SourceFile file){
        var path=this.FilePath(file.Path);
        if(!File.Exists(path)){throw new ManagementException("Conflict","外部でファイルが削除されています。内容を保全しました: "+file.Path);}
        return path;
    }
    // 最初に現れたパスの表記と順序を保つ。照合キーだけを正規化し、本文が空のファイルと削除を区別する。
    internal static List<(string Path,string? First,string? Second,string? Third)> AlignFiles(
        SourceSnapshot first,SourceSnapshot second,SourceSnapshot? third=null){
        var capacity=Math.Max(first.Files.Length,second.Files.Length);
        var rows=new List<(string Path,string? First,string? Second,string? Third)>(capacity);
        var positions=new Dictionary<string,int>(capacity,StringComparer.OrdinalIgnoreCase);
        foreach(var file in first.Files){
            var index=Position(file);
            rows[index]=rows[index] with{First=Add(rows[index].First,file)};
        }
        foreach(var file in second.Files){
            var index=Position(file);
            rows[index]=rows[index] with{Second=Add(rows[index].Second,file)};
        }
        if(third is not null){
            foreach(var file in third.Files){
                var index=Position(file);
                rows[index]=rows[index] with{Third=Add(rows[index].Third,file)};
            }
        }
        return rows;

        int Position(SourceFile file){
            var key=SourceEditor.PathKey(file.Path);
            if(positions.TryGetValue(key,out var index)){return index;}
            positions.Add(key,rows.Count);
            rows.Add((file.Path,null,null,null));
            return rows.Count-1;
        }
        static string Add(string? previous,SourceFile file){
            if(previous is not null||file.Text is null){throw new ManagementException("InvalidRequest","ソースの重複または本文の欠落があります。"+file.Path);}
            return file.Text;
        }
    }
    public static SourceSnapshot Merge(SourceSnapshot baseline,SourceSnapshot manager,SourceSnapshot disk)=>Merge(baseline,manager,disk,null);
    private static SourceSnapshot Merge(SourceSnapshot baseline,SourceSnapshot manager,SourceSnapshot disk,Dictionary<string,string?>? editorConflicts){
        var rows=AlignFiles(baseline,manager,disk);
        var files=new List<SourceFile>(rows.Count);
        foreach(var (path,original,left,right) in rows){
            string? text;
            try{text=MergeFile(path,original,left,right);}
            catch(ManagementException error)when(editorConflicts is not null&&error.Code=="Conflict"){
                // 比較用に限り、重なったファイルは編集開始時の基準と入力を残し、ほかのファイルの統合を続ける。
                editorConflicts.Add(SourceEditor.PathKey(path),original);
                text=left;
            }
            if(text is not null){files.Add(new(path,text));}
        }
        var result=manager with{Files=files.ToArray()};SourceEditor.Validate(result);return result;
    }
    private static string? MergeFile(string path,string? baseline,string? manager,string? disk){
        if(manager==disk||disk==baseline){return manager;}
        if(manager==baseline){return disk;}
        if(baseline is null||manager is null||disk is null){throw new ManagementException("Conflict","ファイルの追加・削除が競合しています: "+path);}
        var (a,b)=FileChanges(baseline,manager,disk);
        if(a.Any(x=>b.Any(y=>ChangesOverlap(x,y)))){throw new ManagementException("Conflict","同じ領域に変更があります: "+path);}
        return ApplyFileChanges(baseline,a.Concat(b));
    }
    private static (TextChange[] Manager,TextChange[] Disk) FileChanges(string baseline,string manager,string disk){
        var tree=CSharpSyntaxTree.ParseText(baseline);
        return (CSharpSyntaxTree.ParseText(manager).GetChanges(tree).ToArray(),CSharpSyntaxTree.ParseText(disk).GetChanges(tree).ToArray());
    }
    private static bool ChangesOverlap(TextChange x,TextChange y){
        if(x==y){return false;}
        // An insertion at a shared boundary can depend on the text the other edit replaces.
        if(x.Span.IsEmpty||y.Span.IsEmpty){return x.Span.IntersectsWith(y.Span);}
        return x.Span.OverlapsWith(y.Span);
    }
    private static string ApplyFileChanges(string baseline,IEnumerable<TextChange> changes)=>
        SourceText.From(baseline).WithChanges(changes.Distinct().OrderBy(change=>change.Span.Start)).ToString();
    public static Definition MergeDefinitions(Definition baseline,Definition left,Definition right)=>MergeDefinitions(baseline,left,right,null);
    private static Definition MergeDefinitions(Definition baseline,Definition left,Definition right,Dictionary<string,string?>? editorConflicts){
        if(baseline.Id!=left.Id||baseline.Id!=right.Id||baseline.Database!=left.Database||baseline.Database!=right.Database){throw new ManagementException("Conflict","異なるDBの編集を統合できません。");}
        // 本文・参照・移行は別々に統合する。属性の照合にファイル全体を含めない。
        var header=MergeEquatable(baseline with{Migration=null},left with{Source=baseline.Source,Migration=null},right with{Source=baseline.Source,Migration=null},"定義の属性");
        var sourceHeader=MergeValue(baseline.Source with{Files=[],Revision=""},left.Source with{Files=[],Revision=""},right.Source with{Files=[],Revision=""},"ソースの参照・コンパイル条件")!;
        var source=Merge(baseline.Source,left.Source,right.Source,editorConflicts);source=sourceHeader with{Files=source.Files,Revision=left.Source.Revision};
        var migration=MergeMigrations(baseline.Migration,left.Migration,right.Migration);return header with{Source=source,Migration=migration};
    }
    private static T MergeEquatable<T>(T baseline,T left,T right,string label)where T:IEquatable<T>{
        if(left.Equals(right)||right.Equals(baseline)){return left;}
        if(left.Equals(baseline)){return right;}
        throw new ManagementException("Conflict",label+"の変更が競合しています。");
    }
    private static T? MergeValue<T>(T? baseline,T? left,T? right,string label){
        var old=JsonSerializer.Serialize(baseline,ManagementJson.Options);var a=JsonSerializer.Serialize(left,ManagementJson.Options);var b=JsonSerializer.Serialize(right,ManagementJson.Options);
        if(a==b||b==old){return left;}if(a==old){return right;}throw new ManagementException("Conflict",label+"の変更が競合しています。");
    }
    private static MigrationDefinition? MergeMigrations(MigrationDefinition? baseline,MigrationDefinition? left,MigrationDefinition? right){
        if(JsonSerializer.Serialize(left,ManagementJson.Options)==JsonSerializer.Serialize(baseline,ManagementJson.Options)){return right;}
        if(JsonSerializer.Serialize(right,ManagementJson.Options)==JsonSerializer.Serialize(baseline,ManagementJson.Options)||JsonSerializer.Serialize(left,ManagementJson.Options)==JsonSerializer.Serialize(right,ManagementJson.Options)){return left;}
        baseline??=new(1,[],[]);left??=new(1,[],[]);right??=new(1,[],[]);baseline=baseline.Freeze();left=left.Freeze();right=right.Freeze();
        var tables=baseline.Tables.Concat(left.Tables).Concat(right.Tables).Select(table=>table.Source).Distinct().Select(key=>MergeValue(baseline.Tables.SingleOrDefault(table=>table.Source==key),left.Tables.SingleOrDefault(table=>table.Source==key),right.Tables.SingleOrDefault(table=>table.Source==key),"表「"+key+"」の移行定義")).OfType<TableMigration>().ToArray();
        string[] Set(string[] before,string[] a,string[] b)=>before.Concat(a).Concat(b).Distinct().Where(key=>MergeEquatable(before.Contains(key),a.Contains(key),b.Contains(key),key)).ToArray();
        var dropped=Set(baseline.DroppedTables,left.DroppedTables,right.DroppedTables);var added=Set(baseline.NewTables??[],left.NewTables??[],right.NewTables??[]);
        if(tables.Length==0&&dropped.Length==0&&added.Length==0){return null;}return new(1,tables,dropped,added);
    }
    private static bool Same(SourceSnapshot first,SourceSnapshot second)=>(first with{Revision=""}).Hash()==(second with{Revision=""}).Hash();
    private static WorkspaceWrite[] Writes(SourceSnapshot before,SourceSnapshot after){
        var writes=new List<WorkspaceWrite>();
        foreach(var (path,original,updated,_) in AlignFiles(before,after)){
            if(original!=updated){writes.Add(new(path,original,updated));}
        }
        return writes.ToArray();
    }
    private FileStream Lock()=>Lock(this.Metadata);
    private static FileStream Lock(string metadata){
        var path=Path.Combine(metadata,"workspace.lock");
        CheckLinks(path);
        return new(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }
    private void AssertCurrent(){
        var path=Path.Combine(this.Metadata,"workspace.json");if(File.Exists(Path.Combine(this.Metadata,"pending.json"))){throw new ManagementException("Conflict","中断した同期を開き直して復旧してください。");}
        if(!File.Exists(path)||!SameRecord(Read<WorkspaceState>(path),this.State)){throw new ManagementException("Conflict","別のManagerが同期記録を更新しました。開き直してください。");}
    }
    private static XElement ProjectSources(SourceSnapshot source)=>new("ItemGroup",new XAttribute("Label","SeamlessSources"),
        source.Files.Select(file=>new XElement(SourceEditor.ProjectItem(file.Path),new XAttribute("Include",file.Path))));

    private void Commit(WorkspaceState state,WorkspaceWrite[] writes){
        if(state.ProjectBinding is not null){
            if(!state.Current.Definition.Source.Files.Select(file=>file.Path).Order(StringComparer.Ordinal).SequenceEqual(state.ProjectBinding.Files.Select(file=>file.Path).Order(StringComparer.Ordinal))){throw new ManagementException("Conflict","Compile対象を変更する場合はプロジェクトを開き直してください。");}
            this.CommitJournal(state,writes);return;
        }
        var path=Path.Combine(this.DirectoryPath,"Schema.csproj");
        CheckLinks(path);
        var before=File.ReadAllText(path);
        var project=XElement.Parse(before);
        var groups=project.Elements("ItemGroup").Where(element=>(string?)element.Attribute("Label")=="SeamlessSources").ToArray();
        if(groups.Length!=1||!XNode.DeepEquals(groups[0],ProjectSources(this.State.Synchronized))){
            throw new ManagementException("Conflict","プロジェクトのソース一覧が外部で変更されています。連携を確認してください。");
        }
        var source=state.Current.Definition.Source;
        if(!source.Files.Select(file=>file.Path).SequenceEqual(this.State.Synchronized.Files.Select(file=>file.Path))){
            groups[0].ReplaceWith(ProjectSources(source));
            writes=[..writes,new("Schema.csproj",before,project.ToString())];
        }
        this.CommitJournal(state,writes);
    }
    private static void CheckNewDestination(string path){
        if(File.Exists(path)||Directory.Exists(path)){
            throw new ManagementException("Conflict","保存先に管理対象外の項目があります。"+path);
        }
        var parent=Path.GetDirectoryName(path);
        while(parent is not null&&!Directory.Exists(parent)){
            if(File.Exists(parent)){throw new ManagementException("Conflict","保存先の親フォルダーと同名のファイルがあります。"+parent);}
            parent=Path.GetDirectoryName(parent);
        }
    }
    private void CommitJournal(WorkspaceState state,WorkspaceWrite[] writes){
        // 新規保存は全件が変更前の状態であることを確認してから復旧記録を残す。
        foreach(var write in writes){
            var path=this.FilePath(write.Path);
            if(write.Before is null){CheckNewDestination(path);}
            else if(ReadOptional(path)!=write.Before){
                throw new ManagementException("Conflict","保存前に外部ファイルが変更されました。"+write.Path);
            }
        }
        var journal=new WorkspaceJournal(state,writes);
        WriteRecord(Path.Combine(this.Metadata,"pending.json"),journal);
        this.ApplyJournal(journal);
    }
    private void Recover(WorkspaceJournal journal){
        // 中断時だけ、一部の書き込みが完了済みでも復旧を続ける。
        foreach(var write in journal.Writes){
            var path=this.FilePath(write.Path);
            var current=ReadOptional(path);
            if(current!=write.Before&&current!=write.After){
                throw new ManagementException("Conflict","同期中に外部保存がありました。ファイルと復旧記録を保持しています: "+write.Path);
            }
            if(current is null&&write.After is not null){CheckNewDestination(path);}
        }
        this.ApplyJournal(journal);
    }
    private void ApplyJournal(WorkspaceJournal journal){
        foreach(var write in journal.Writes){
            var path=this.FilePath(write.Path);
            var current=ReadOptional(path);
            if(current==write.After){continue;}
            if(current!=write.Before){throw new ManagementException("Conflict","同期中に外部保存がありました: "+write.Path);}
            this.ActiveWatcher?.RecordSelfWritten(path,write.After);
            if(write.After is null){File.Delete(path);}else{Directory.CreateDirectory(Path.GetDirectoryName(path)!);Atomic(path,write.After,WriteText,overwrite:write.Before is not null);}
        }
        WriteRecord(Path.Combine(this.Metadata,"workspace.json"),journal.State);this.State=journal.State;File.Delete(Path.Combine(this.Metadata,"pending.json"));
    }
    private static string? ReadOptional(string path){if(File.Exists(path)){return File.ReadAllText(path);}return null;}
    private string FilePath(string relative){
        if(this.State.ProjectBinding is{} binding){
            var file=binding.Files.SingleOrDefault(file=>file.Path==relative)??throw new ManagementException("InvalidRequest","Compile対象以外のファイルは編集できません。");
            CheckLinks(file.FullPath);return file.FullPath;
        }
        if(relative!="Schema.csproj"){SourceEditor.Validate(this.Current.Definition.Source with{Files=[new(relative,"")]});}var path=Path.GetFullPath(Path.Combine(this.DirectoryPath,relative.Replace('\\',Path.DirectorySeparatorChar).Replace('/',Path.DirectorySeparatorChar)));CheckLinks(path);return path;
    }
    internal static void CheckLinks(string path){var full=Path.GetFullPath(path);FileSystemInfo? item=new FileInfo(full);if(Directory.Exists(full)){item=new DirectoryInfo(full);}while(item is not null){if(item.LinkTarget is not null||item.Exists&&(item.Attributes&FileAttributes.ReparsePoint)!=0){throw new IOException("同期対象にリンクは使用できません: "+item.FullName);}if(item is FileInfo file){item=file.Directory;}else{item=((DirectoryInfo)item).Parent;}}}
    // ローカルの同期記録だけで日本語のエスケープによる膨張を防ぐ。公開定義のハッシュ形式は変えない。
    private static readonly JsonSerializerOptions RecordJson=new(ManagementJson.Options){
        Encoder=System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };
    private static bool SameRecord<T>(T left,T right) where T:IEquatable<T> =>
        left.Equals(right)||ManagementJson.Hash(left,RecordJson)==ManagementJson.Hash(right,RecordJson);

    private static void CheckRecordSize(Stream stream){
        if(stream.Length>64*1024*1024){throw new InvalidDataException("同期記録が大きすぎます。");}
    }
    private static T Read<T>(string path){
        CheckLinks(path);
        using var stream=File.OpenRead(path);
        CheckRecordSize(stream);
        return JsonSerializer.Deserialize<T>(stream,RecordJson)??throw new InvalidDataException("同期記録がありません。");
    }
    private static void WriteRecord<T>(string path,T record)=>Atomic(path,record,static(stream,value)=>{
        JsonSerializer.Serialize(stream,value,RecordJson);
        CheckRecordSize(stream);
    });
    internal static void Atomic(string path,string text)=>Atomic(path,text,WriteText);
    private static void WriteText(FileStream stream,string value){
        using var writer=new StreamWriter(stream,leaveOpen:true);
        writer.Write(value);
    }
    private static void Atomic<T>(string path,T value,Action<FileStream,T> write,bool overwrite=true){
        CheckLinks(path);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                write(stream,value);
                stream.Flush(flushToDisk:true);
            }
            File.Move(temporary,path,overwrite);
        }finally{
            if(File.Exists(temporary)){File.Delete(temporary);}
        }
    }
}
