using System.Xml.Linq;

namespace Seamless.Management.Server;

internal sealed partial class DraftSdkBuilder{
    internal CompiledSource BuildSolution(Definition definition,SolutionProjectLink link,long revision,long baseVersion,CancellationToken cancellationToken=default){
        using var use=artifacts.Use();
        lock(this.gate){
            using var workspace=new BuildWorkspace(this.workspaceRoot);
            var sourceDirectory=Path.Combine(workspace.Directory,"source");
            var assemblyLocator=Path.Combine(workspace.Directory,"assembly.txt");
            var files=new List<SourceProjectFile>();
            foreach(var file in definition.Source.Files){
                var path=Path.GetFullPath(file.Path,sourceDirectory);
                if(Path.GetRelativePath(sourceDirectory,path).StartsWith("..",StringComparison.Ordinal)){
                    throw new ManagementException("InvalidRequest","ビルド用ソースのパスが作業領域の外です。");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                WriteIfChanged(path,file.Text);
                files.Add(new(file.Path,path));
            }
            var options=new XDocument(new XElement("Project",
                new XElement("Target",new XAttribute("Name","SeamlessApplyDraftSources"),new XAttribute("BeforeTargets","CoreCompile"),
                    new XAttribute("Condition","'$(MSBuildProjectFullPath)'=='"+EscapeMsbuild(link.Project.Path)+"'"),
                    new XElement("ItemGroup",
                        link.Files.Select(file=>new XElement("_SeamlessDiskSource",new XAttribute("Include",EscapeMsbuild(file.FullPath)))),
                        new XElement("Compile",new XAttribute("Remove","@(_SeamlessDiskSource)"),new XAttribute("MatchOnMetadata","FullPath"),new XAttribute("MatchOnMetadataOptions","PathLike")),
                        new XElement("AdditionalFiles",new XAttribute("Remove","@(_SeamlessDiskSource)"),new XAttribute("MatchOnMetadata","FullPath"),new XAttribute("MatchOnMetadataOptions","PathLike")),
                        files.Select(file=>new XElement(SourceEditor.ProjectItem(file.Path),new XAttribute("Include",EscapeMsbuild(file.FullPath))))),
                    new XElement("WriteLinesToFile",new XAttribute("File",EscapeMsbuild(assemblyLocator)),new XAttribute("Lines","$(TargetPath)"),new XAttribute("Overwrite","true")))));
            var targets=Path.Combine(workspace.Directory,"solution.targets");
            options.Save(targets);
            var intermediates=Path.Combine(workspace.Directory,"definition-obj")+"/";
            var props=Path.Combine(workspace.Directory,"solution.props");
            new XDocument(new XElement("Project",new XElement("PropertyGroup",
                new XAttribute("Condition","'$(MSBuildProjectFullPath)'=='"+EscapeMsbuild(link.Project.Path)+"'"),
                new XElement("BaseIntermediateOutputPath",intermediates),
                new XElement("MSBuildProjectExtensionsPath",intermediates),
                new XElement("CopyLocalLockFileAssemblies","true"),
                new XElement("DefaultItemExcludes","$(DefaultItemExcludes);obj/**;bin/**")))).Save(props);
            var compiler=link.Project.CompilerOptimization??"Default";
            var failure=Run(workspace,link.Project.Path,cancellationToken,[
                "-c",link.Project.Configuration,"-f",link.Project.TargetFramework,
                ..SourceProjectService.DatabaseBuildArguments(link.Project.Path,link.Project.Configuration,compiler),
                // 参照先はIDEと同じ中間パスでビルドし、ホストと同じ成果物の指紋を維持する。
                "-p:OutDir="+Path.Combine(workspace.Directory,"output")+"/",
                "-p:CustomBeforeDirectoryBuildProps="+props,
                "-p:CustomAfterMicrosoftCommonTargets="+targets,
                "-p:SeamlessNativeExport=false",
                "-p:RestoreIgnoreFailedSources=true"
            ]);
            if(failure is not null){return new([],new(definition.Source.Hash(),"",Diagnostics(failure,sourceDirectory,definition.Source),[]));}
            if(!File.Exists(assemblyLocator)){throw new ManagementException("BuildMismatch","選択したプロジェクトに下書きを渡せませんでした。");}
            var assembly=File.ReadAllText(assemblyLocator).Trim();
            var context=new SourceBuildInspectionContext("solution",new(definition,baseVersion,revision),new(link.Project.Path,files.ToArray()){
                Configuration=link.Project.Configuration,CompilerOptimization=compiler
            });
            SourceProjectBuild? inspected=null;
            SourceBuildArtifactInspector.Inspect(context,assembly,cancellationToken,(build,captured)=>{artifacts.Store(build,captured,cancellationToken);inspected=build;});
            return NativeRuntime.FromImported(artifacts.Read(inspected!,cancellationToken));
        }
    }

    private static string EscapeMsbuild(string path)=>path.Replace("%","%25",StringComparison.Ordinal).Replace(";","%3B",StringComparison.Ordinal)
        .Replace("'","%27",StringComparison.Ordinal).Replace("$","%24",StringComparison.Ordinal)
        .Replace("@","%40",StringComparison.Ordinal).Replace("*","%2A",StringComparison.Ordinal).Replace("?","%3F",StringComparison.Ordinal);
}
