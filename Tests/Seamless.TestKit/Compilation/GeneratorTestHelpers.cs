using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Seamless.Database.Generator;
using Seamless.FLinq.Generator;

using System.Collections.Immutable;

namespace Test.SourceGenerator;

public static class GeneratorTestHelpers {
    public static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    public static CSharpGeneratorDriver CreateDriver() {
        return CSharpGeneratorDriver.Create(
            generators: [new FLinqIncrementalGenerator().AsSourceGenerator()],
            parseOptions: ParseOptions,
            driverOptions: new GeneratorDriverOptions(
                disabledOutputs: IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));
    }

    public static CSharpGeneratorDriver CreateDatabaseDriver() {
        return CSharpGeneratorDriver.Create(
            generators: [new DatabaseContainerGenerator().AsSourceGenerator(),new DatabaseSchemaGenerator().AsSourceGenerator()],
            parseOptions: ParseOptions,
            driverOptions: new GeneratorDriverOptions(
                disabledOutputs: IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));
    }

    public static CSharpCompilation CreateCompilation(IEnumerable<(string fileName,string source)> sources) {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithNullableContextOptions(NullableContextOptions.Enable);
        var references = NetCoreReferences;
        var syntaxTrees = sources
            .Select(s => CSharpSyntaxTree.ParseText(s.source,ParseOptions,path: s.fileName))
            .ToArray();

        return CSharpCompilation.Create(
            assemblyName: "TestAssembly",
            syntaxTrees: syntaxTrees,
            references: references,
            options: options);
    }

    // 参照のファイルは組み立てのたびに読まず、全試験で共有する。毎回読むと、Linux では回収されるまで10GBを超えてたまる。
    private static readonly ImmutableArray<MetadataReference> NetCoreReferences=GetNetCoreReferences();

    private static ImmutableArray<MetadataReference> GetNetCoreReferences() {
        var trustedAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string??string.Empty;
        var refs = trustedAssemblies
            .Split(Path.PathSeparator)
            .Where(p => !string.IsNullOrWhiteSpace(p)&&File.Exists(p))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .Append(MetadataReference.CreateFromFile(typeof(global::Seamless.Linq.GeneratedCodeHelpers).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(global::Seamless.Database.DatabaseContainer).Assembly.Location))
            .ToImmutableArray();
        return refs;
    }
}
