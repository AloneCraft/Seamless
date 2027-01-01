using System.Diagnostics;
using System.Xml.Linq;
using Seamless.Management;
using Seamless.Management.Server;

namespace Management.Tests;

// 開発者のビルド成果物を扱う試験で使う、プロジェクトの用意とビルド。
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
    private static IEnumerable<string> ReferencePaths(){
        var runtime=global::Seamless.Execution.CompilationReferences.Paths.ToDictionary(path=>Path.GetFileName(path)!,StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(AppContext.BaseDirectory,"*.dll").Select(path=>runtime.GetValueOrDefault(Path.GetFileName(path),path));
    }
    private static XElement DirectReferenceProject(SourceSnapshot source){
        var references=ReferencePaths().Select(path=>
            new XElement("Reference",new XAttribute("Include",Path.GetFileNameWithoutExtension(path)),new XElement("HintPath",path),new XElement("Private","true")));
        return new XElement("Project",new XAttribute("Sdk","Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",new XElement("TargetFramework","net10.0"),new XElement("LangVersion","14"),new XElement("Nullable","enable"),
                new XElement("DebugType","portable"),new XElement("EnableNETAnalyzers","false"),new XElement("NuGetAudit","false"),new XElement("DefineConstants",string.Join(";",source.Defines??[]))),
            new XElement("ItemGroup",references,new XElement("Analyzer",new XAttribute("Include",Path.Combine(AppContext.BaseDirectory,"Seamless.Database.Generator.dll")))));
    }
    /// <summary>定義のソースと、DB 定義のプロジェクトを書き出す。参照は試験中の版の DLL にする。</summary>
    private static (string ProjectPath,SourceProjectFile[] Files) WriteDatabaseProject(string directory,Definition definition){
        Directory.CreateDirectory(directory);
        var files=definition.Source.Files.Select(file=>new SourceProjectFile(file.Path,Path.Combine(directory,file.Path))).ToArray();
        foreach(var (file,target) in definition.Source.Files.Zip(files)){
            Directory.CreateDirectory(Path.GetDirectoryName(target.FullPath)!);File.WriteAllText(target.FullPath,file.Text);
        }
        var project=DirectReferenceProject(definition.Source);
        project.Element("PropertyGroup")!.Add(new XElement("AllowUnsafeBlocks","true"),new XElement("SeamlessManagedDatabase","true"),
            new XElement("EmitCompilerGeneratedFiles","true"),new XElement("CopyLocalLockFileAssemblies","true"),
            new XElement("InterceptorsNamespaces","$(InterceptorsNamespaces);Intercept"));
        project.Element("ItemGroup")!.Add(new XElement("AdditionalFiles",new XAttribute("Include","**/*.rel"),new XAttribute("Exclude","$(DefaultItemExcludes);$(DefaultExcludesInProjectFolder)")),
            new XElement("CompilerVisibleProperty",new XAttribute("Include","SeamlessManagedDatabase")));
        var path=Path.Combine(directory,definition.Database+".csproj");project.Save(path);
        return (path,files);
    }
    private static async Task Build(string project,string artifacts,string configuration="Debug"){
        var executable=Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet","dotnet.exe");
        using var process=new Process{StartInfo=new(executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true}};
        foreach(var argument in new[]{"build",project,"-c",configuration,"--artifacts-path",artifacts,"-m:1","-p:UseSharedCompilation=false","-p:NuGetAudit=false","-nodeReuse:false"}){process.StartInfo.ArgumentList.Add(argument);}
        Assert.True(process.Start());
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var output=process.StandardOutput.ReadToEndAsync(timeout.Token);var error=process.StandardError.ReadToEndAsync(timeout.Token);
        try{await process.WaitForExitAsync(timeout.Token);Assert.True(process.ExitCode==0,await output+await error);}
        finally{if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}}
    }
}
