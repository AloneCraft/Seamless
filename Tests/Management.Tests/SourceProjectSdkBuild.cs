using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Xml.Linq;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

// 段階7(2)：DLL の場所を空にして検査を頼むと、Manager がソースプロジェクトを SDK でビルドし、その出力(IDE のビルドと同じ TargetPath)を検査する。
// 設計：Document/refactoring-designs/20261115-Managerの設計と実装の照合.md の段階7。
public sealed partial class SourceProjectBuildInspection{
    private static Definition RelationalProjectDefinition(){
        static SourceFile Read(string name){
            using var stream=typeof(RelationalSampleDatabase).Assembly.GetManifestResourceStream("Seamless.Management.RelationalSample."+name)!;
            using var reader=new StreamReader(stream);
            return new(name,reader.ReadToEnd());
        }
        return new("sample","RELサンプル",DefinitionKind.Database,"RELサンプル.Database","",
            new("1",[Read("RELサンプル.cs"),Read("見本.rel")],[]));
    }
    [Fact]
    public async Task RelationalProjectRejectsMissingInputBeforeFirstSynchronization(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rel-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root,"Directory.Build.targets"),"""<Project><ItemGroup><AdditionalFiles Remove="**/*.rel"/></ItemGroup></Project>""");
        var definition=RelationalProjectDefinition();
        var directory=Path.Combine(root,"project");
        using var sources=new SourceProjectService();
        var error=await Assert.ThrowsAsync<ManagementException>(()=>sources.CreateSourceProjectAsync(new(directory,definition.Database,new(definition,1,0))));
        Assert.Equal("Conflict",error.Code);
        Assert.Contains("見本.rel",error.Message);
        Assert.Equal(definition.Source.Hash(),SourceWorkspace.Open(directory).Current.Definition.Source.Hash());
    }
    [Fact]
    public async Task RelationalProjectKeepsTheSourceAcrossReopenAndSdkInspection(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"rel-"+Guid.NewGuid().ToString("N"));
        var definition=RelationalProjectDefinition();
        var rel=definition.Source.Files.Single(file=>file.Path=="見本.rel");
        var directory=Path.Combine(root,"project");
        using var sources=new SourceProjectService();
        var created=await sources.CreateSourceProjectAsync(new(directory,definition.Database,new(definition,1,0)));
        Assert.Equal(rel,Assert.Single(created.Source!.Files,file=>file.Path==rel.Path));
        // SDK の項目評価は生成したプロジェクトのまま、参照だけを試験中の版にそろえる。
        var project=XElement.Load(created.ProjectPath);
        project.Descendants("PackageReference").Single().ReplaceWith(DirectReferenceProject(created).Element("ItemGroup")!.Elements());
        project.Save(created.ProjectPath);
        foreach(var folder in new[]{"bin","obj",".seamless"}){
            Directory.CreateDirectory(Path.Combine(directory,folder));
            File.WriteAllText(Path.Combine(directory,folder,"退避.rel"),rel.Text);
        }
        using var reopened=new SourceProjectService();
        var opened=await reopened.OpenSourceProjectAsync(new(created.ProjectPath));
        Assert.Equal(rel,Assert.Single(opened.Source!.Files,file=>file.Path.EndsWith(".rel",StringComparison.OrdinalIgnoreCase)));
        var artifacts=Path.Combine(root,"build");
        await Build(opened.ProjectPath,artifacts);
        var workspace=SourceWorkspace.Open(directory);
        var assembly=Path.Combine(artifacts,"bin",definition.Database,"debug",definition.Database+".dll");
        SourceProjectBuild Inspect()=>SourceBuildArtifactInspector.Inspect(new(opened.Id,workspace.Current,workspace.State.ProjectBinding!),assembly,CancellationToken.None);
        Assert.NotEmpty(Inspect().PdbSha256);
        Assert.Contains(Directory.EnumerateFiles(Path.Combine(artifacts,"obj"),"*.cs",SearchOption.AllDirectories),
            path=>File.ReadAllText(path).Contains("顧客の注文",StringComparison.Ordinal));
        AssertRelationalEntryPoints(assembly,Path.Combine(directory,rel.Path));
        File.AppendAllText(Path.Combine(directory,rel.Path),"\n");
        Assert.Equal("BuildMismatch",Assert.Throws<ManagementException>(()=>Inspect()).Code);
    }
    private static void AssertRelationalEntryPoints(string assembly,string path){
        using var pe=new PEReader(File.OpenRead(assembly));
        using var pdb=MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Path.ChangeExtension(assembly,".pdb")));
        var metadata=pe.GetMetadataReader();
        var symbols=pdb.GetMetadataReader();
        var lines=File.ReadAllLines(path);
        foreach(var name in new[]{"在庫切れ商品","顧客の注文"}){
            var line=Array.FindIndex(lines,text=>text.StartsWith(name,StringComparison.Ordinal))+1;
            Assert.True(line>0);
            var entries=metadata.MethodDefinitions
                .Where(handle=>{
                    var method=metadata.GetString(metadata.GetMethodDefinition(handle).Name);
                    return method==name||method=="get_"+name;
                })
                .Select(handle=>symbols.GetMethodDebugInformation(handle).GetSequencePoints().FirstOrDefault(point=>!point.IsHidden))
                .Where(point=>!point.Document.IsNil&&symbols.GetString(symbols.GetDocument(point.Document).Name)==path);
            Assert.Equal(line,Assert.Single(entries).StartLine);
        }
    }
    [Fact]
    public async Task EmptyAssemblyPathBuildsTheProjectWithTheSdkThenInspectsIt(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sdk-build-"+Guid.NewGuid().ToString("N"));
        using var host=InProcessManagementHost.Create(Path.Combine(root,"store"));
        IManagementOperations operations=host;IManagementSourceOperations sources=host;
        Assert.Contains("OwnerSourceSdkBuildV1",(await operations.InfoAsync()).Capabilities);
        var definition=Seamless.Management.DatabaseDesigner.Empty("sdkbuilt","SdkBuilt");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Rows","",[new("Id","int",true),new("Value","int",false)],[]));
        var draft=await operations.SaveDraftAsync(new(definition,0,0));
        var preview=await operations.PreviewAsync(new(definition.Id,draft.Revision));
        Assert.Equal(OperationState.Succeeded,(await operations.ApplyAsync(new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()))).State);
        var published=await operations.GetDefinitionAsync(definition.Id);
        var document=await sources.CreateSourceProjectAsync(new(Path.Combine(root,"project"),"SdkBuilt",new(published.Definition,published.Version,0)));
        draft=await sources.SaveSourceProjectDraftAsync(document.Id);
        // パッケージの置き場に頼らず、試験の部品を直接参照する(既存の検査の試験と同じ)。
        var project=DirectReferenceProject(document);
        await File.WriteAllTextAsync(document.ProjectPath,project.ToString());
        var request=new SourceProjectBuildRequest(document.Id,"",draft.Definition.Source.Hash());
        var result=await sources.InspectSourceProjectBuildAsync(request);
        Assert.Equal(definition.Id,result.DefinitionId);
        Assert.Equal(draft.Revision,result.DraftRevision);
        var image=Path.Combine(Path.GetDirectoryName(document.ProjectPath)!,"bin","Debug","net10.0","SdkBuilt.dll");
        Assert.True(File.Exists(image),"SDK のビルドの出力がありません: "+image);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(image))),result.AssemblySha256);
        // 取り込みも同じく空の場所で頼める(ビルドし直しても同じ DLL なので同じ成果物になる)。
        var imported=await sources.ImportSourceProjectBuildAsync(new(request,result.BundleHash));
        Assert.Equal(result.BundleHash,imported.Build.BundleHash);
        // ビルドが通らなければ、SDK の出力を付けて止める(ソースは変えず、プロジェクトにわざと失敗する手順を足す)。
        var failing=new XElement(project);failing.Add(new XElement("Target",new XAttribute("Name","SeamlessIntentionalFailure"),new XAttribute("BeforeTargets","CoreCompile"),
            new XElement("Error",new XAttribute("Text","seamless-intentional-build-failure"))));
        await File.WriteAllTextAsync(document.ProjectPath,failing.ToString());
        try{
            var error=await Assert.ThrowsAsync<ManagementException>(()=>sources.InspectSourceProjectBuildAsync(request));
            Assert.Equal("BuildFailed",error.Code);
            Assert.Contains("seamless-intentional-build-failure",error.Message);
        }finally{await File.WriteAllTextAsync(document.ProjectPath,project.ToString());}
        var selected=new DraftKey(definition.Id,draft.Revision){BundleHash=imported.Build.BundleHash};
        preview=await operations.PreviewAsync(selected);
        Assert.True(preview.CanApply,string.Join("\n",preview.Diagnostics.Select(item=>item.Message)));
        var applied=await operations.ApplyAsync(new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()){
            BundleHash=imported.Build.BundleHash
        });
        Assert.Equal(OperationState.Succeeded,applied.State);
        var current=await operations.GetDefinitionAsync(definition.Id);
        Assert.Equal(imported.Build.BundleHash,current.ArtifactHash);
        var active=Path.Combine(root,"store","generate","SdkBuilt","Database.dll");
        Assert.Equal(result.AssemblySha256,Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(active))));
    }

    private static IEnumerable<string> ReferencePaths(){
        var runtime=global::Seamless.Execution.CompilationReferences.Paths.ToDictionary(path=>Path.GetFileName(path)!,StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(AppContext.BaseDirectory,"*.dll").Select(path=>runtime.GetValueOrDefault(Path.GetFileName(path),path));
    }

    private static XElement DirectReferenceProject(SourceProjectDocument document){
        var references=ReferencePaths().Select(path=>
            new XElement("Reference",new XAttribute("Include",Path.GetFileNameWithoutExtension(path)),new XElement("HintPath",path),new XElement("Private","true")));
        return new XElement("Project",new XAttribute("Sdk","Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",new XElement("TargetFramework","net10.0"),new XElement("LangVersion","14"),new XElement("Nullable","enable"),
                new XElement("DebugType","portable"),new XElement("EnableNETAnalyzers","false"),new XElement("NuGetAudit","false"),new XElement("DefineConstants",string.Join(";",document.Source!.Defines??[]))),
            new XElement("ItemGroup",references,new XElement("Analyzer",new XAttribute("Include",Path.Combine(AppContext.BaseDirectory,"Seamless.Database.Generator.dll")))));
    }

    // 段階7(2)：作業領域の画面の「反映・ビルド・取り込み」は、1回の操作で DB の下書きへの反映・SDK のビルドと検査・取り込みまで進める。
    // 適用は、移行の内容を DB 画面の「変更を確認」で確かめてから明示で行う(この操作では適用しない)。
    [Fact]
    public async Task OneWorkspaceActionAppliesTheDraftBuildsInspectsAndImports(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"sdk-one-action-"+Guid.NewGuid().ToString("N"));
        using var host=InProcessManagementHost.Create(Path.Combine(root,"store"));
        IManagementOperations operations=host;IManagementSourceOperations sources=host;
        var definition=Seamless.Management.DatabaseDesigner.Empty("oneaction","OneAction");
        definition=Seamless.Management.DatabaseDesigner.Apply(definition,new("Rows","",[new("Id","int",true),new("Value","int",false)],[]));
        var draft=await operations.SaveDraftAsync(new(definition,0,0));
        var preview=await operations.PreviewAsync(new(definition.Id,draft.Revision));
        Assert.Equal(OperationState.Succeeded,(await operations.ApplyAsync(new(definition.Id,draft.Revision,preview.Token,Guid.NewGuid()))).State);
        var published=await operations.GetDefinitionAsync(definition.Id);
        var document=await sources.CreateSourceProjectAsync(new(Path.Combine(root,"project"),"OneAction",new(published.Definition,published.Version,0)));
        await File.WriteAllTextAsync(document.ProjectPath,DirectReferenceProject(document).ToString());
        await using var screen=new Seamless.Management.Components.プロジェクト作業領域();
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var type=typeof(Seamless.Management.Components.プロジェクト作業領域);
        type.GetProperty("作成済みプロジェクト")!.SetValue(screen,document);
        type.GetProperty("管理操作",flags)!.SetValue(screen,host);
        type.GetProperty("下書き反映可能か")!.SetValue(screen,true);
        type.GetProperty("成果物検査可能か")!.SetValue(screen,true);
        type.GetProperty("SDKビルド可能か")!.SetValue(screen,true);
        type.GetProperty("成果物取込可能か")!.SetValue(screen,true);
        type.GetMethod("OnParametersSet",flags)!.Invoke(screen,null);
        var current=type.GetField("現在",flags)!.GetValue(screen)!;
        await (Task)type.GetMethod("反映してビルドし取込時Async",flags)!.Invoke(screen,[current])!;
        Assert.False((bool)type.GetField("エラーか",flags)!.GetValue(screen)!,(string?)type.GetField("案内",flags)!.GetValue(screen));
        Assert.Contains("取り込みました",Assert.IsType<string>(current.GetType().GetField("成果物案内")!.GetValue(current)));
        // 反映した下書きの版に、SDK のビルドの成果物が取り込まれている。公開の版は変わらない(適用はしない)。
        var saved=await operations.GetDraftAsync(definition.Id);
        Assert.True(saved.Revision>draft.Revision);
        var imported=await sources.FindImportedSourceBuildAsync(new(definition.Id,saved.Revision));
        Assert.NotNull(imported);
        Assert.Equal(saved.Definition.Source.Hash(),imported.Build.SourceHash);
        Assert.Equal(published.Version,(await operations.GetDefinitionAsync(definition.Id)).Version);
        Assert.True(File.Exists(Path.Combine(root,"project","bin","Debug","net10.0","OneAction.dll")));
    }
}
