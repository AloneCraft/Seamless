using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Seamless.Database;

namespace Seamless.Management.Server;

/// <summary>
/// DB 定義の下書きを dotnet SDK でビルドし、ソースプロジェクトの成果物と同じ検査・保管を通して読み込む。
/// 11/12 の決定：利用者の DB 定義には内蔵のコンパイル(RuntimeCompiler)を使わず、VS・VS Code と同じ SDK のビルドで作る。
/// ビルド単位の一時フォルダーに対象のソースだけを書き出し、検査・保管後に回収する。
/// 設計：Document/refactoring-designs/20261115-Managerの設計と実装の照合.md の段階7。
/// </summary>
internal sealed partial class DraftSdkBuilder(string root,SourceBuildArtifactStore artifacts,bool usesDefaultWorkRoot){
    internal const string PdbRoot="/_/seamless-draft";
    private readonly string workspaceRoot=BuildWorkspace.Recover(root);
    internal string WorkDirectory=>Path.GetDirectoryName(this.workspaceRoot)!;
    internal string WorkLocationLabel{
        get{
            if(usesDefaultWorkRoot){return "ビルド作業先：通常ディスク";}
            if(OperatingSystem.IsWindows()){
                try{
                    if(ManagementPlacement.IsMemfs(new DriveInfo(Path.GetPathRoot(this.workspaceRoot)!))){
                        return "ビルド作業先：MEMFS";
                    }
                }catch(IOException){}catch(UnauthorizedAccessException){}
            }
            return "ビルド作業先：指定フォルダー";
        }
    }
    private static readonly string[] AnalyzerAssemblies=["Seamless.Database.Generator","Seamless.FLinq.Generator"];
    // 参照の根：DB の部品・Seamless.Linq と、取り込んだ DB が使う SQL Server の組み込み関数と bit の型(使わない DB の成果物には入らない)。
    private static readonly Assembly[] ReferenceRoots=[typeof(DatabaseContainer).Assembly,typeof(global::Seamless.Linq.Enumerable).Assembly,typeof(global::Seamless.Database.SqlServer.Types.Bit).Assembly];
    private readonly Lock gate=new();
    internal sealed record BuildObservation(long? Completed,long? Total,string Unit);
    internal static readonly AsyncLocal<Action<BuildObservation>?> ProgressObserver=new();
    private const string CompileMarker="SeamlessBuild:CoreCompile:";

    internal CompiledSource Build(Definition definition,CancellationToken cancellationToken=default,long draftRevision=0,long baseVersion=0,bool includeGenerated=false,Action<string>? importPhase=null){
        using var use=artifacts.Use();
        if(definition.Kind!=DefinitionKind.Database){throw new InvalidOperationException("SDK のビルドは DB 定義だけに使います。");}
        SourceEditor.Validate(definition.Source);
        lock(this.gate){
            using var workspace=new BuildWorkspace(this.workspaceRoot);
            importPhase?.Invoke("PreparingBuild");
            DraftDirectory draft;
            using(OperationProgressBoard.Step("ビルド用ソースの準備")){
                draft=Prepare(workspace.Directory,definition.Source,cancellationToken);
            }
            importPhase?.Invoke("Building");
            var failure=Run(workspace,draft.Project,cancellationToken);
            if(failure is not null){return new([],new(definition.Source.Hash(),"",Diagnostics(failure,draft.Directory,definition.Source),[])){GeneratedSources=includeGenerated?ReadGenerated(draft.Directory):[]};}
            importPhase?.Invoke("InspectingBuild");
            var context=new SourceBuildInspectionContext("server-draft",new(definition,baseVersion,draftRevision),new(draft.Project,draft.Files));
            SourceProjectBuild? inspected=null;
            SourceBuildArtifactInspector.Inspect(context,draft.Assembly,cancellationToken,(build,captured)=>{artifacts.Store(build,captured,cancellationToken);inspected=build;});
            var generated=includeGenerated?ReadGenerated(draft.Directory):[];
            return NativeRuntime.FromImported(artifacts.Read(inspected!,cancellationToken)) with{GeneratedSources=generated};
        }
    }

    /// <summary>
    /// 登録クエリの下書きを、公開済みの DB の成果物(DLL)を参照して SDK でビルドする。入口 QueryEntry は DB 生成器がプロジェクトの設定から作る(ManagedQueryEntryGenerator)。
    /// 監査の情報(入口の識別と問い合わせの形)は、ビルドしたソースと生成ファイルを Roslyn で解析して作る(コンパイルはしない)。
    /// </summary>
    internal CompiledSource BuildQuery(Definition definition,byte[] database,CancellationToken cancellationToken=default){
        using var use=artifacts.Use();
        if(definition.Kind!=DefinitionKind.Query||definition.EntryType is null||definition.EntryMember is null){throw new InvalidOperationException("登録クエリの定義と入口が必要です。");}
        SourceEditor.Validate(definition.Source);
        lock(this.gate){
            var query=new QueryBinding(database,DatabaseName(database),definition.EntryType,definition.EntryMember);
            using var workspace=new BuildWorkspace(this.workspaceRoot);
            var draft=Prepare(workspace.Directory,definition.Source,cancellationToken,query);
            var failure=Run(workspace,draft.Project,cancellationToken);
            if(failure is not null){return new([],new(definition.Source.Hash(),"",Diagnostics(failure,draft.Directory,definition.Source),[]));}
            var context=new SourceBuildInspectionContext("server-draft",new(definition,0,0),new(draft.Project,draft.Files));
            SourceProjectBuild? inspected=null;
            SourceBuildArtifactInspector.Inspect(context,draft.Assembly,cancellationToken,(build,captured)=>{artifacts.Store(build,captured,cancellationToken);inspected=build;});
            var compiled=NativeRuntime.FromImported(artifacts.Read(inspected!,cancellationToken));
            try{return compiled with{AuditMetadata=QueryAudit(definition,draft,query,compiled)};}
            catch{compiled.Dispose();throw;}
        }
    }

    /// <summary>
    /// 生成コードの表示：SDK のビルドが書き出した生成ファイル(DB 生成器・FLinq 生成器)と利用者のファイルを返す(11/15 の決定：表示とビルドの結果を一致させる)。
    /// ビルドが誤りで終わっても、生成器が書き出したファイルは返す。
    /// </summary>
    internal GeneratedSourceFile[] GenerateSources(SourceSnapshot source,CancellationToken cancellationToken=default){
        SourceEditor.Validate(source);
        lock(this.gate){
            cancellationToken.ThrowIfCancellationRequested();
            using var workspace=new BuildWorkspace(this.workspaceRoot);
            var draft=Prepare(workspace.Directory,source,cancellationToken);
            var failure=Run(workspace,draft.Project,cancellationToken);
            var generated=ReadGenerated(draft.Directory);
            if(failure is not null&&generated.Length==0){
                throw new ManagementException("BuildFailed",Diagnostics(failure,draft.Directory,source).First(item=>item.Severity=="Error").Message);
            }
            return [..source.Files.Select(static file=>new GeneratedSourceFile("User",file.Path,file.Text)),..generated];
        }
    }
    private static GeneratedSourceFile[] ReadGenerated(string directory){
            var generated=Path.Combine(directory,"generated");
            if(!Directory.Exists(generated)){return [];}
            var files=new List<GeneratedSourceFile>();
            foreach(var path in Directory.EnumerateFiles(generated,"*.cs",SearchOption.AllDirectories).Order(StringComparer.Ordinal)){
                var relative=Path.GetRelativePath(generated,path);
                var parts=relative.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
                var kind=parts[0] switch{"Seamless.Database.Generator"=>"Database","Seamless.FLinq.Generator"=>"FLinq",_=>null};
                if(kind is null){continue;}
                files.Add(new(kind,RuntimeCompiler.GeneratedHintPath(relative),File.ReadAllText(path,Encoding.UTF8)));
            }
            return files.ToArray();
    }

    /// <summary>
    /// ビルド1回の作業場所に要る空きの見積もり。作業場所の大きさは、ほぼ出力へ写す参照の部品で決まる。
    /// 写すのはサーバーの置き場所にある部品の一部なので、全部の DLL と PDB の合計を上限として使う。
    /// </summary>
    internal static long WorkspaceBytes()=>new DirectoryInfo(AppContext.BaseDirectory).EnumerateFiles()
        .Where(static file=>file.Extension is ".dll" or ".pdb").Sum(static file=>file.Length);

    // 参照する DB の成果物の名前(プロジェクトの参照名と出力の依存の名前)。
    internal static string DatabaseName(byte[] database){
        using var pe=new System.Reflection.PortableExecutable.PEReader(new MemoryStream(database,false));
        var reader=System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        if(!reader.IsAssembly){throw new ManagementException("Validation","参照するDBの成果物が不正です。");}
        return reader.GetString(reader.GetAssemblyDefinition().Name);
    }

    // 監査の情報は、ビルドしたソースと DB 生成器の生成ファイルを解析して作る(内蔵のコンパイルが DB 生成器の後の状態で作っていたのと同じ材料)。
    private static QueryAuditMetadata QueryAudit(Definition definition,DraftDirectory draft,QueryBinding query,CompiledSource compiled){
        var parse=new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp14,preprocessorSymbols:definition.Source.Defines??[]);
        var trees=definition.Source.Files.Where(SourceEditor.IsCSharp).Select(file=>Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(file.Text,parse,file.Path)).ToList();
        var generated=Path.Combine(draft.Directory,"generated","Seamless.Database.Generator");
        if(Directory.Exists(generated)){
            foreach(var path in Directory.EnumerateFiles(generated,"*.cs",SearchOption.AllDirectories).Order(StringComparer.Ordinal)){
                trees.Add(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(File.ReadAllText(path,Encoding.UTF8),parse,path));
            }
        }
        var references=AuditReferences(draft.References).Append(Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(query.Database));
        var compilation=Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("audit",trees,references,new(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true,nullableContextOptions:Microsoft.CodeAnalysis.NullableContextOptions.Enable));
        if(global::Seamless.Database.Generator.ManagedQueryEntryGenerator.FindEntry(compilation,query.EntryType,query.EntryMember) is not{} entry||
            global::Seamless.Database.Generator.ManagedQueryEntryGenerator.AuditMethod(compilation,entry) is not{} method){
            throw new ManagementException("Validation","登録クエリの入口を解析できません。");
        }
        return QueryAuditMetadataBuilder.Create(method,compilation,compiled.AssemblyBytes,draft.SourceHash,compiled.Result.ArtifactHash);
    }

    private static Microsoft.CodeAnalysis.MetadataReference[] AuditReferences(string[] paths){
        // ホストが読み込んでいる参照は再利用し、SDKプロジェクトだけが使うパスを補う。
        var platform=SourceEditor.PlatformReferences();
        var known=new HashSet<string>(platform.OfType<Microsoft.CodeAnalysis.PortableExecutableReference>()
            .Select(reference=>reference.FilePath).OfType<string>(),StringComparer.Ordinal);
        List<Microsoft.CodeAnalysis.MetadataReference>? additional=null;
        foreach(var path in paths){
            if(known.Add(path)){(additional??=[]).Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));}
        }
        return additional is null?platform:[..platform,..additional];
    }

    private sealed record DraftDirectory(string Directory,string Project,string Assembly,SourceProjectFile[] Files,string[] References,string SourceHash);
    // 登録クエリが参照する DB の成果物と入口。
    private sealed record QueryBinding(byte[] Database,string DatabaseName,string EntryType,string EntryMember);
    private sealed class BuildWorkspace:IDisposable{
        private const string OwnerFile="workspace-owner.json";
        private sealed record ProcessIdentity(int Id,long StartedUtc){
            internal static ProcessIdentity Read(Process process)=>new(process.Id,process.StartTime.ToUniversalTime().Ticks);
            internal bool IsRunning(){
                try{using var process=Process.GetProcessById(this.Id);return !process.HasExited&&Read(process)==this;}
                catch(ArgumentException){return false;}
            }
        }
        private sealed record Owner(ProcessIdentity Host,bool Launching,ProcessIdentity? Sdk);
        private Owner owner;
        internal string Directory{get;}
        internal BuildWorkspace(string root){
            using var host=Process.GetCurrentProcess();
            this.owner=new(ProcessIdentity.Read(host),false,null);
            this.Directory=Path.Combine(root,"build-"+Guid.NewGuid().ToString("N"));
            SourceWorkspace.CheckLinks(this.Directory);
            System.IO.Directory.CreateDirectory(this.Directory);
            this.WriteOwner(this.owner);
        }
        internal void Launching()=>this.WriteOwner(this.owner with{Launching=true});
        internal void Started(Process process)=>this.WriteOwner(this.owner with{Launching=false,Sdk=ProcessIdentity.Read(process)});
        private void WriteOwner(Owner value){
            var path=Path.Combine(this.Directory,OwnerFile);
            File.WriteAllText(path+".tmp",System.Text.Json.JsonSerializer.Serialize(value));
            File.Move(path+".tmp",path,overwrite:true);
            this.owner=value;
        }
        public void Dispose(){
            SourceWorkspace.CheckLinks(this.Directory);
            System.IO.Directory.Delete(this.Directory,recursive:true);
            RemoveEmptyRoot(Path.GetDirectoryName(this.Directory)!);
        }
        internal static string Recover(string root){
            root=Path.GetFullPath(root);
            if(!System.IO.Directory.Exists(root)){return root;}
            SourceWorkspace.CheckLinks(root);
            foreach(var path in System.IO.Directory.EnumerateDirectories(root,"build-*",SearchOption.TopDirectoryOnly)){
                if(!Guid.TryParseExact(Path.GetFileName(path).AsSpan(6),"N",out _)){continue;}
                try{
                    var marker=Path.Combine(path,OwnerFile);
                    SourceWorkspace.CheckLinks(marker);
                    if(!File.Exists(marker)||new FileInfo(marker).Length>4096){continue;}
                    var saved=System.Text.Json.JsonSerializer.Deserialize<Owner>(File.ReadAllText(marker));
                    if(saved?.Host is null||saved.Launching||saved.Host.IsRunning()||saved.Sdk?.IsRunning()==true){continue;}
                    System.IO.Directory.Delete(path,recursive:true);
                }catch(Exception error)when(error is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException){
                    System.Diagnostics.Trace.TraceWarning("SDKの一時ディレクトリを確認できません: {0}",error.Message);
                }
            }
            RemoveEmptyRoot(root);
            return root;
        }
        private static void RemoveEmptyRoot(string root){
            try{
                SourceWorkspace.CheckLinks(root);
                if(System.IO.Directory.Exists(root)&&!System.IO.Directory.EnumerateFileSystemEntries(root).Any()){
                    System.IO.Directory.Delete(root);
                }
            }catch(DirectoryNotFoundException){}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){
                Trace.TraceWarning("空のSDK作業フォルダーを回収できません: {0} / {1}",root,error.Message);
            }
        }
    }
    private static DraftDirectory Prepare(string directory,SourceSnapshot source,CancellationToken cancellationToken,QueryBinding? query=null){
        var references=new ItemsFor().Closure(ReferenceRoots);
        var analyzers=AnalyzerAssemblies.Select(item=>global::Seamless.Execution.CompilationReferences.PathFor(Assembly.Load(item))).ToArray();
        var sourceHash=source.Hash();
        cancellationToken.ThrowIfCancellationRequested();
        var name="Seamless.Managed_"+sourceHash[..24];
        var project=Path.Combine(directory,name+".csproj");
        Directory.CreateDirectory(directory);SourceWorkspace.CheckLinks(directory);
        var files=new List<SourceProjectFile>();
        var total=source.Files.Length;
        OperationProgressBoard.SetTotal(total,"files");
        foreach(var file in source.Files){
            cancellationToken.ThrowIfCancellationRequested();
            var path=Path.GetFullPath(Path.Combine(directory,file.Path));
            if(!path.StartsWith(Path.GetFullPath(directory)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)){throw new ManagementException("InvalidRequest","ソースの場所が作業用のフォルダーを外れています: "+file.Path);}
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteIfChanged(path,file.Text);
            files.Add(new(file.Path,path));
            OperationProgressBoard.Add(1);
            ProgressObserver.Value?.Invoke(new(files.Count,total,"files"));
        }
        string? databasePath=null;
        if(query is not null){
            databasePath=Path.Combine(directory,"database",query.DatabaseName+".dll");
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
            if(!File.Exists(databasePath)||!File.ReadAllBytes(databasePath).AsSpan().SequenceEqual(query.Database)){File.WriteAllBytes(databasePath,query.Database);}
        }
        if(query is null){
            var exportSource=new Seamless.Database.Compilation.PublishedSqlObjects(source.Files.Where(SourceEditor.IsCSharp).Select(f=>new Seamless.Database.Compilation.NativeSourceFile(f.Path,f.Text)).ToArray(),source.Defines??[]);
            WriteIfChanged(Path.Combine(directory,Seamless.Database.Compilation.PublishedSqlObjects.Resource),System.Text.Json.JsonSerializer.Serialize(exportSource));
        }
        WriteIfChanged(project,Project(source,name,references,analyzers,query,databasePath));
        return new(directory,project,Path.Combine(directory,"bin",name+".dll"),files.ToArray(),references,sourceHash);
    }

    // 内蔵のコンパイルと同じ参照(Seamless.Database と Seamless.Linq と、それらが参照する部品)をサーバーの部品から直接参照し、出力へ写す(共有の部品のバイトがサーバーと一致する)。
    private static string Project(SourceSnapshot source,string name,string[] references,string[] analyzers,QueryBinding? query,string? databasePath){
        // 登録クエリの実行の文脈(ManagementExecutionContext)も Seamless.Database にあるので、参照は DB の部品だけで済む(サーバーの部品を成果物に入れない)。
        var project=new XElement("Project",new XAttribute("Sdk","Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement("TargetFramework","net10.0"),new XElement("LangVersion","14"),new XElement("Nullable","enable"),new XElement("AllowUnsafeBlocks","true"),
                new XElement("AssemblyName",name),new XElement("RootNamespace",name),new XElement("OutDir","$(MSBuildProjectDirectory)/bin/"),
                new XElement("EnableDefaultCompileItems","false"),new XElement("DebugType","embedded"),new XElement("Deterministic","true"),
                new XElement("PathMap","$(MSBuildProjectDirectory)="+PdbRoot),
                new XElement("EnableNETAnalyzers","false"),new XElement("NuGetAudit","false"),new XElement("GenerateDocumentationFile","false"),
                new XElement("WarningsAsErrors","$(WarningsAsErrors);CS8785;CS9057"),
                new XElement("InterceptorsNamespaces","$(InterceptorsNamespaces);Intercept"),new XElement("SeamlessManagedDatabase","true"),
                new XElement("EmitCompilerGeneratedFiles","true"),new XElement("CompilerGeneratedFilesOutputPath","generated"),
                new XElement("DefineConstants",string.Join(";",source.Defines??[]))),
            new XElement("ItemGroup",
                source.Files.Select(file=>new XElement(SourceEditor.ProjectItem(file.Path),new XAttribute("Include",EscapeMsbuild(file.Path)))),
                query is null?new XElement("EmbeddedResource",new XAttribute("Include",Seamless.Database.Compilation.PublishedSqlObjects.Resource),new XElement("LogicalName",Seamless.Database.Compilation.PublishedSqlObjects.Resource)):null,
                references.Select(path=>new XElement("Reference",new XAttribute("Include",Path.GetFileNameWithoutExtension(path)),new XElement("HintPath",path),new XElement("Private","true"))),
                analyzers.Select(path=>new XElement("Analyzer",new XAttribute("Include",path))),
                new XElement("CompilerVisibleProperty",new XAttribute("Include","SeamlessManagedDatabase")),
                query is null?null:new XElement("Reference",new XAttribute("Include",query.DatabaseName),new XElement("HintPath",databasePath),new XElement("Private","true")),
                query is null?null:new XElement("CompilerVisibleProperty",new XAttribute("Include","SeamlessQueryEntryType")),
                query is null?null:new XElement("CompilerVisibleProperty",new XAttribute("Include","SeamlessQueryEntryMember"))),
            query is null?null:new XElement("PropertyGroup",new XElement("SeamlessQueryEntryType",query.EntryType),new XElement("SeamlessQueryEntryMember",query.EntryMember)),
            // SDK が自動で足す条件定義(TRACE・RELEASE・NET など)を外し、下書きの条件定義だけにする(内蔵のコンパイルと同じ。検査は PDB の定義と下書きの一致を求める)。
            new XElement("Target",new XAttribute("Name","SeamlessDraftDefines"),new XAttribute("BeforeTargets","CoreCompile"),
                new XElement("PropertyGroup",new XElement("DefineConstants",string.Join(";",source.Defines??[]))),
                new XElement("Message",new XAttribute("Importance","High"),new XAttribute("Text",CompileMarker+"@(Compile->Count())"))),
            new XElement("Target",new XAttribute("Name","SeamlessCompileObserved"),new XAttribute("AfterTargets","CoreCompile"),
                new XElement("Message",new XAttribute("Importance","High"),new XAttribute("Text",CompileMarker+"finished"))));
        return project.ToString();
    }

    private sealed class ItemsFor{
        private readonly HashSet<string> seen=new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> paths=[];
        internal string[] Closure(IEnumerable<Assembly> roots){foreach(var assembly in roots){this.Add(assembly);}return this.paths.ToArray();}
        private void Add(Assembly assembly){
            if(assembly.IsDynamic||global::Seamless.Execution.CompilationReferences.IsFramework(assembly)||!this.seen.Add(assembly.GetName().Name!)){return;}
            this.paths.Add(global::Seamless.Execution.CompilationReferences.PathFor(assembly));
            foreach(var reference in assembly.GetReferencedAssemblies()){
                Assembly loaded;try{loaded=Assembly.Load(reference);}catch(FileNotFoundException){continue;}
                this.Add(loaded);
            }
        }
    }

    private static void WriteIfChanged(string path,string text){
        if(File.Exists(path)&&File.ReadAllText(path,Encoding.UTF8)==text){return;}
        File.WriteAllText(path,text,new UTF8Encoding(false));
    }

    // 失敗したらビルドの出力を返す。成功なら null。
    private static string? Run(BuildWorkspace workspace,string project,CancellationToken cancellationToken,string[]? solutionArguments=null){
        cancellationToken.ThrowIfCancellationRequested();
        var executable=SourceProjectService.DotnetHost();
        using var process=new Process{StartInfo=new(executable){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=solutionArguments is null?AppContext.BaseDirectory:Path.GetDirectoryName(project)!,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
        }};
        // A mounted work directory can have unrelated MSBuild settings in its parent directories.
        foreach(var argument in new[]{"build",project,"-nologo","-v:minimal","-tl:off","-m:1","-nodeReuse:false","-p:UseSharedCompilation=false"}
            .Concat(solutionArguments??["-p:Configuration=Release","-p:ImportDirectoryBuildProps=false","-p:ImportDirectoryBuildTargets=false"])){
            process.StartInfo.ArgumentList.Add(argument);
        }
        workspace.Launching();
        if(!process.Start()){throw new ManagementException("Unavailable","SDKを起動できません。");}
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var interrupted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration=deadline.Token.Register(static state=>((TaskCompletionSource)state!).TrySetResult(),interrupted);
        try{
            workspace.Started(process);
            using var outputReader=process.StandardOutput;
            using var errorReader=process.StandardError;
            var output=ReadBuildOutputAsync(outputReader);
            var error=errorReader.ReadToEndAsync();
            var completed=Task.WhenAll(process.WaitForExitAsync(),output,error);
            // 取消は待機タスクの例外にせず、所有する子プロセスを停止してから呼び出し元へ返す。
            if(Task.WhenAny(completed,interrupted.Task).GetAwaiter().GetResult()==interrupted.Task){
                StopBuildProcess(process);
                outputReader.Dispose();
                errorReader.Dispose();
                completed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if(deadline.IsCancellationRequested){
                throw new ManagementException("BuildTimeout","SDK のビルドが制限時間の10分以内に終了しませんでした。");
            }
            completed.GetAwaiter().GetResult();
            var diagnostics=output.GetAwaiter().GetResult()+error.GetAwaiter().GetResult();
            if(process.ExitCode==0){return null;}
            return diagnostics;
        }finally{
            StopBuildProcess(process);
        }
    }

    private static void StopBuildProcess(Process process){
        if(process.HasExited){return;}
        try{process.Kill(entireProcessTree:true);}
        catch(InvalidOperationException)when(process.HasExited){}
        process.WaitForExit();
    }

    private static async Task<string> ReadBuildOutputAsync(StreamReader stream){
        var output=new StringBuilder();
        IDisposable? compile=null;
        try{
            while(await stream.ReadLineAsync().ConfigureAwait(false) is{} line){
                var marker=line.AsSpan().Trim();
                if(marker.StartsWith(CompileMarker,StringComparison.Ordinal)){
                    var value=marker[CompileMarker.Length..];
                    if(long.TryParse(value,out var inputs)){
                        compile?.Dispose();
                        compile=OperationProgressBoard.Step("C# コンパイル",heavy:true,total:inputs,unit:"inputs");
                        ProgressObserver.Value?.Invoke(new(null,inputs,"inputs"));
                        continue;
                    }
                    if(value.SequenceEqual("finished")){
                        compile?.Dispose();
                        compile=null;
                        continue;
                    }
                }
                output.AppendLine(line);
            }
            return output.ToString();
        }finally{compile?.Dispose();}
    }

    // 位置の無い診断(生成器が Location.None で出すもの)は「CSC : error 番号: 文」の形になる。
    [GeneratedRegex(@"^\s*(?<path>.+?)(?:\((?<line>\d+),(?<column>\d+)\)| ): (?<severity>error|warning) (?<code>[A-Za-z0-9]+): (?<message>.*?)(?: \[[^\]]+\])?\s*$")]
    private static partial Regex DiagnosticLine();

    // MSBuild の出力の「ファイル(行,列): error 番号: 文」を、ソースの位置付きの診断に直す(位置の無い診断はファイル無しにする)。読めなければ出力の終わりを1件の診断にする。
    private static DiagnosticInfo[] Diagnostics(string log,string directory,SourceSnapshot source){
        var result=new List<DiagnosticInfo>();var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var line in log.Split('\n')){
            var match=DiagnosticLine().Match(line);if(!match.Success||!seen.Add(line.Trim())){continue;}
            SourceFile? file=null;
            if(match.Groups["line"].Success){
                var relative=Path.GetRelativePath(directory,Path.GetFullPath(match.Groups["path"].Value)).Replace('\\','/');
                file=source.Files.FirstOrDefault(item=>item.Path.Replace('\\','/')==relative);
            }
            var start=0;
            if(file is not null){start=Offset(file.Text,int.Parse(match.Groups["line"].Value,System.Globalization.CultureInfo.InvariantCulture),int.Parse(match.Groups["column"].Value,System.Globalization.CultureInfo.InvariantCulture));}
            var severity=match.Groups["severity"].Value=="error"?"Error":"Warning";
            result.Add(new(match.Groups["code"].Value,match.Groups["message"].Value,file?.Path,start,0,severity));
        }
        if(!result.Any(item=>item.Severity=="Error")){
            var tail=TextPreview.LogTail(log,4000);
            result.Add(new("BuildFailed","SDKのビルドに失敗しました。\n"+tail));
        }
        return result.ToArray();
    }
    private static int Offset(string text,int line,int column){
        var offset=0;
        for(var current=1;current<line&&offset<text.Length;current++){var next=text.IndexOf('\n',offset);if(next<0){return text.Length;}offset=next+1;}
        return Math.Min(text.Length,offset+Math.Max(0,column-1));
    }
}
