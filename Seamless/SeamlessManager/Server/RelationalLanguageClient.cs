using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
namespace Seamless.Management.Server;
internal sealed partial class RelationalLanguageModel{
    private sealed class Source(SourceFile file):AdditionalText{
        public override string Path=>file.Path;
        public override SourceText GetText(CancellationToken cancellationToken=default)=>SourceText.From(file.Text,Encoding.UTF8);
    }
    private sealed class Options(string? property):AnalyzerConfigOptions{
        public override bool TryGetValue(string key,[NotNullWhen(true)]out string? value){
            value=key==property?"true":null;
            return value is not null;
        }
    }
    private sealed class Provider(string property):AnalyzerConfigOptionsProvider{
        private static readonly Options Empty=new(null);
        public override AnalyzerConfigOptions GlobalOptions{get;}=new Options("build_property."+property);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)=>Empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)=>Empty;
    }
    private IEnumerable<CodeReference> ClientReferences(Reference reference){
        var root=new DirectoryInfo(this.root);
        if(!root.Name.Equals("Database",StringComparison.OrdinalIgnoreCase)||root.Parent is not{} server||
            !server.Name.Equals("Server",StringComparison.OrdinalIgnoreCase)||server.Parent is not{} solution){yield break;}
        var client=new DirectoryInfo(Path.Combine(solution.FullName,"Client"));
        if(!client.Exists||(client.Attributes&FileAttributes.ReparsePoint)!=0||!File.Exists(Path.Combine(client.FullName,"Client.csproj"))){yield break;}
        var key=reference.Id.Split(':')[0];
        var schemaReference=reference.Id.StartsWith("schema:",StringComparison.Ordinal);
        if(!this.declarations.TryGetValue(key,out var declaration)&&!schemaReference){yield break;}
        var files=ReadSources(client.FullName,true);
        if(!files.Any(file=>file.Text.Contains(reference.Name,StringComparison.Ordinal))){yield break;}
        // 静的解析専用。DB も Client も製品の生成器で組み立て、DLL や利用者の MSBuild ターゲットは実行しない。
        var parse=new CSharpParseOptions(LanguageVersion.CSharp14);
        var db=CSharpCompilation.Create("Schema",this.definition.Source.Files.Where(SourceEditor.IsCSharp)
            .Select(file=>CSharpSyntaxTree.ParseText(file.Text,parse,file.Path)),SourceEditor.PlatformReferences(),
            new(OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true));
        var databaseGenerators=CSharpGeneratorDriver.Create(
            [new global::Seamless.Database.Generator.DatabaseSchemaGenerator().AsSourceGenerator(),
             new global::Seamless.Database.Generator.DatabaseContainerGenerator().AsSourceGenerator()],
            additionalTexts:[new Source(new(this.path,this.text.ToString()))],parseOptions:parse,optionsProvider:new Provider("SeamlessDatabaseBuild"));
        databaseGenerators.RunGeneratorsAndUpdateCompilation(db,out var schema,out _);
        var trees=files.Select(file=>CSharpSyntaxTree.ParseText(file.Text,parse,Path.Combine(client.FullName,file.Path))).ToArray();
        var application=CSharpCompilation.Create("Application",trees,[..SourceEditor.PlatformReferences(),schema.ToMetadataReference()]);
        var generator=CSharpGeneratorDriver.Create([new global::Seamless.Database.Generator.PublishedClientGenerator().AsSourceGenerator()],
            parseOptions:parse,optionsProvider:new Provider("SeamlessClientBuild"));
        generator.RunGeneratorsAndUpdateCompilation(application,out var result,out var diagnostics);
        if(diagnostics.Any(item=>item.Severity==DiagnosticSeverity.Error)){throw new ArgumentException("Client を解析できません。"+diagnostics.First(item=>item.Severity==DiagnosticSeverity.Error).GetMessage());}
        var typeName="Seamless.Generated.DatabaseClient"+(declaration?.Schema is{} owner?"+"+owner.Text+"Schema":"");
        var clientType=result.GetTypeByMetadataName(typeName)??throw new ArgumentException("Client の公開 API を特定できません。");
        var name=schemaReference?reference.Name:declaration!.Name.Parts.Last().Name;
        foreach(var tree in trees){
            var model=result.GetSemanticModel(tree);
            foreach(var item in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>()){
                var symbol=model.GetSymbolInfo(item).Symbol;
                if(schemaReference){
                    if(symbol is IPropertySymbol property&&property.Name==name&&SymbolEqualityComparer.Default.Equals(property.ContainingType,clientType)){
                        yield return new(new Uri(tree.FilePath).AbsoluteUri,tree.GetText(),item.Identifier.Span,null);
                    }
                    continue;
                }
                if(reference.Id!=key){
                    if(symbol is not IParameterSymbol parameter||parameter.Name!=reference.Name){continue;}
                    symbol=parameter.ContainingSymbol;
                }
                if(symbol is not IMethodSymbol method||!SymbolEqualityComparer.Default.Equals(method.ContainingType,clientType)||
                    (method.Name!=name+"Async"&&method.Name!=name+"StreamAsync")){continue;}
                var span=item.Identifier.Span;
                if(reference.Id==key){
                    var escaped=item.Identifier.Text.StartsWith('@')?1:0;
                    if(!item.Identifier.Text.AsSpan(escaped).StartsWith(name,StringComparison.Ordinal)){
                        throw new ArgumentException("Client のエスケープされた呼び出し名を安全に変更できません。");
                    }
                    span=new TextSpan(span.Start+escaped,name.Length);
                }
                var invocation=item.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault();
                yield return new(new Uri(tree.FilePath).AbsoluteUri,tree.GetText(),span,invocation,method.Parameters.Select(p=>p.Name).ToArray());
            }
        }
    }
}
