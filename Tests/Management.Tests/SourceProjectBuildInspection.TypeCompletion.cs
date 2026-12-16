using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Seamless.Management;
using System.Xml.Linq;

namespace Management.Tests;

public sealed partial class SourceProjectBuildInspection{
    [Fact]public async Task TypeCompletionUsesTheResolvedProjectReferences(){
        var root=Path.Combine(Environment.GetEnvironmentVariable("SEAMLESS_MANAGEMENT_TEST_ROOT")!,"completion-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dependency=Path.Combine(root,"CompletionDependency.dll");
        var compilation=CSharpCompilation.Create("CompletionDependency",[CSharpSyntaxTree.ParseText("namespace CompletionDependency; public class External<T>{ public class Nested{} } internal class Hidden{}")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],new(OutputKind.DynamicallyLinkedLibrary));
        var result=compilation.Emit(dependency);Assert.True(result.Success,string.Join("\n",result.Diagnostics));
        var artifacts=Path.Combine(root,"artifacts");var project=Path.Combine(root,"CompletionConsumer.csproj");
        new XDocument(new XElement("Project",new XElement("PropertyGroup",new XElement("UseArtifactsOutput","true"),new XElement("ArtifactsPath",artifacts)))).Save(Path.Combine(root,"Directory.Build.props"));
        new XDocument(new XElement("Project",new XAttribute("Sdk","Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",new XElement("TargetFramework","net10.0")),
            new XElement("ItemGroup",new XElement("Reference",new XAttribute("Include","CompletionDependency"),new XElement("HintPath",dependency))))).Save(project);
        File.WriteAllText(Path.Combine(root,"Db.cs"),"namespace CompletionSample; internal static partial class DatabaseGenerator; public class LocalType{}");
        var measure=Environment.GetEnvironmentVariable("SEAMLESS_MEASURE_REFERENCES")=="1";
        if(measure){
            var xml=XDocument.Load(project);
            var group=xml.Root!.Element("ItemGroup")!;
            var payload=new byte[1024*1024];
            for(var i=0;i<64;i++){
                var name="Library"+i;
                var dll=Path.Combine(root,name+".dll");
                var emittedLibrary=compilation.RemoveAllSyntaxTrees().WithAssemblyName(name).AddSyntaxTrees(CSharpSyntaxTree.ParseText($"public class {name}{{}}")).Emit(dll,manifestResources:[new ResourceDescription("Payload",()=>new MemoryStream(payload),true)]);
                Assert.True(emittedLibrary.Success);
                group.Add(new XElement("Reference",new XAttribute("Include",name),new XElement("HintPath",dll)));
            }
            xml.Root.Add(new XElement("Target",new XAttribute("Name","RecordResolution"),new XAttribute("AfterTargets","ResolveReferences"),
                new XElement("WriteLinesToFile",new XAttribute("File","resolutions.txt"),new XAttribute("Lines","resolved"))));
            xml.Save(project);
        }
        await Build(project,artifacts);
        using var service=new SourceProjectService();
        var document=await service.OpenSourceProjectAsync(new(project));
        Assert.Null(document.TypeCompletionDiagnostic);
        Assert.Contains("CompletionDependency.External<T>",document.ReferenceTypes);
        Assert.Contains("CompletionDependency.External<T>.Nested",document.ReferenceTypes);
        Assert.DoesNotContain("CompletionDependency.Hidden",document.ReferenceTypes);
        Assert.Contains("global::CompletionSample.LocalType",SourceStructure.Read(document.Source!).Types);
        if(measure){
            var trace=Path.Combine(root,"resolutions.txt");
            var count=File.ReadAllLines(trace).Length;
            for(var i=0;i<6;i++){
                var bytes=GC.GetTotalAllocatedBytes(true);
                var start=System.Diagnostics.Stopwatch.GetTimestamp();
                var next=await service.SynchronizeSourceProjectAsync(new(document.Id,document.Source!,document.Source!));
                Console.WriteLine($"ReferenceSync {i} {GC.GetTotalAllocatedBytes(true)-bytes} {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
                Assert.Equal(document.ReferenceTypes,next.ReferenceTypes);
            }
            Assert.Equal(count,File.ReadAllLines(trace).Length);
        }
        var original=File.ReadAllBytes(dependency);
        var modified=File.GetLastWriteTimeUtc(dependency);
        var changed=compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(CSharpSyntaxTree.ParseText(
            "namespace CompletionDependency; public class Replaced<T>{ public class Nested{} } internal class Hidden{}"));
        using var replacement=new MemoryStream();
        var emitted=changed.Emit(replacement);
        Assert.True(emitted.Success,string.Join("\n",emitted.Diagnostics));
        Assert.Equal(original.LongLength,replacement.Length);
        File.WriteAllBytes(dependency,replacement.ToArray());
        File.SetLastWriteTimeUtc(dependency,modified);
        var synced=await service.SynchronizeSourceProjectAsync(new(document.Id,document.Source!,document.Source!));
        Assert.Null(synced.TypeCompletionDiagnostic);
        Assert.Contains("CompletionDependency.Replaced<T>.Nested",synced.ReferenceTypes);
        Assert.DoesNotContain("CompletionDependency.External<T>",synced.ReferenceTypes);
        using(var locked=new FileStream(dependency,FileMode.Open,FileAccess.Read,FileShare.None)){
            var failed=await service.SynchronizeSourceProjectAsync(new(synced.Id,synced.Source!,synced.Source!));
            Assert.NotNull(failed.TypeCompletionDiagnostic);
            Assert.Empty(failed.ReferenceTypes);
        }
        var recovered=await service.SynchronizeSourceProjectAsync(new(synced.Id,synced.Source!,synced.Source!));
        Assert.Null(recovered.TypeCompletionDiagnostic);
        Assert.Contains("CompletionDependency.Replaced<T>",recovered.ReferenceTypes);
        File.Move(dependency,dependency+".offline");
        var unavailable=await service.SynchronizeSourceProjectAsync(new(recovered.Id,recovered.Source!,recovered.Source!));
        Assert.NotNull(unavailable.TypeCompletionDiagnostic);
        Assert.DoesNotContain("CompletionDependency.Replaced<T>",unavailable.ReferenceTypes);
        File.WriteAllBytes(dependency,original);
        File.SetLastWriteTimeUtc(dependency,modified);
        var restored=await service.SynchronizeSourceProjectAsync(new(unavailable.Id,unavailable.Source!,unavailable.Source!));
        Assert.Null(restored.TypeCompletionDiagnostic);
        Assert.Contains("CompletionDependency.External<T>",restored.ReferenceTypes);
        Assert.DoesNotContain("CompletionDependency.Replaced<T>",restored.ReferenceTypes);
    }
}
