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
    private IEnumerable<CodeReference> ClientReferences(Reference reference,bool includeTypes=true,(RelationalLanguageModel Model,string Name)? rename=null){
        var root=new DirectoryInfo(this.root);
        if(!root.Name.Equals("Database",StringComparison.OrdinalIgnoreCase)||root.Parent is not{} server||
            !server.Name.Equals("Server",StringComparison.OrdinalIgnoreCase)||server.Parent is not{} solution){yield break;}
        var client=new DirectoryInfo(Path.Combine(solution.FullName,"Client"));
        if(!client.Exists||(client.Attributes&FileAttributes.ReparsePoint)!=0||!File.Exists(Path.Combine(client.FullName,"Client.csproj"))){yield break;}
        var key=reference.Id.Split(':')[0];
        var schemaReference=reference.Id.StartsWith("schema:",StringComparison.Ordinal);
        if(!this.declarations.TryGetValue(key,out var declaration)&&!schemaReference){yield break;}
        var files=ReadSources(client.FullName,true);
        if(files.Length==0||rename is null&&!files.Any(file=>file.Text.Contains(reference.Name,StringComparison.Ordinal))){yield break;}
        var trees=files.Select(file=>CSharpSyntaxTree.ParseText(file.Text,ClientParse,Path.Combine(client.FullName,file.Path))).ToArray();
        var result=this.CompileClient(trees);
        var typeName="Seamless.Generated.DatabaseClient"+(declaration?.Schema is{} owner?"+"+owner.Text+"Schema":"");
        var clientType=result.GetTypeByMetadataName(typeName)??throw new ArgumentException("Client の公開 API を特定できません。");
        var name=schemaReference?reference.Name:declaration!.Name.Parts.Last().Name;
        var edits=new List<CodeReference>();
        foreach(var tree in trees){
            var model=result.GetSemanticModel(tree);
            var uri=new Uri(tree.FilePath).AbsoluteUri;
            foreach(var item in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>()){
                var symbol=model.GetSymbolInfo(item).Symbol;
                if(includeTypes&&(schemaReference||reference.Id==key)&&symbol is INamedTypeSymbol nested&&
                    SymbolEqualityComparer.Default.Equals(nested.ContainingType,clientType)&&nested.Name==name+(schemaReference?"Schema":"Row")&&
                    item.Identifier.ValueText==nested.Name){
                    edits.Add(new(uri,tree.GetText(),ClientNameSpan(item,name),null));
                    continue;
                }
                if(schemaReference){
                    if(symbol is IPropertySymbol property&&property.Name==name&&SymbolEqualityComparer.Default.Equals(property.ContainingType,clientType)){
                        edits.Add(new(uri,tree.GetText(),item.Identifier.Span,null));
                    }
                    continue;
                }
                if(reference.Id!=key){
                    if(symbol is not IParameterSymbol parameter||parameter.Name!=reference.Name){continue;}
                    symbol=parameter.ContainingSymbol;
                }
                if(symbol is not IMethodSymbol method||!SymbolEqualityComparer.Default.Equals(method.ContainingType,clientType)||
                    (method.Name!=name+"Async"&&method.Name!=name+"StreamAsync")){continue;}
                var span=reference.Id==key?ClientNameSpan(item,name):item.Identifier.Span;
                // Pick(client.MethodAsync, ...) は Pick への呼び出し。受け渡すメソッドの引数をここで変更しない。
                ExpressionSyntax target=item.Parent switch{
                    MemberAccessExpressionSyntax access when access.Name==item=>access,
                    MemberBindingExpressionSyntax binding when binding.Name==item=>binding,
                    _=>item
                };
                var invocation=target.Parent is InvocationExpressionSyntax call&&call.Expression==target?call:null;
                edits.Add(new(uri,tree.GetText(),span,invocation,method.Parameters.Select(p=>p.Name).ToArray()));
            }
        }
        if(rename is{} change){
            // 行型や count 等の補助引数も再生成されるため、変更後の利用側まで束縛してから差分を渡す。
            var byUri=edits.ToLookup(edit=>edit.Uri);
            var updated=trees.Select(tree=>{
                var replacements=byUri[new Uri(tree.FilePath).AbsoluteUri].OrderBy(edit=>edit.Span.Start).Select(edit=>new TextChange(edit.Span,change.Name));
                return tree.WithChangedText(tree.GetText().WithChanges(replacements));
            }).ToArray();
            var after=change.Model.CompileClient(updated);
            CheckClientDiagnostics(result,after);
        }
        foreach(var edit in edits){yield return edit;}
    }
    private static void CheckClientDiagnostics(Compilation before,Compilation after){
        static IEnumerable<Diagnostic> Errors(Compilation compilation)=>compilation.GetDiagnostics()
            .Where(item=>item.Severity==DiagnosticSeverity.Error&&item.Location.IsInSource);
        static (string?,string,string) Key(Diagnostic error)=>(error.Location.SourceTree?.FilePath,error.Id,error.GetMessage());
        // 外部 GUI などの参照を読み込まない静的解析なので、同じファイルに元からある診断と分ける。
        var errors=Errors(after).ToArray();
        if(errors.Length==0){return;}
        var original=Errors(before).GroupBy(Key).ToDictionary(group=>group.Key,group=>group.Count());
        foreach(var error in errors){
            var key=Key(error);
            if(!original.TryGetValue(key,out var count)||count==0){throw new ArgumentException("変更後の Client に競合があります。"+error.GetMessage());}
            original[key]=count-1;
        }
    }
    private static TextSpan ClientNameSpan(IdentifierNameSyntax item,string name){
        var escaped=item.Identifier.Text.StartsWith('@')?1:0;
        if(!item.Identifier.Text.AsSpan(escaped).StartsWith(name,StringComparison.Ordinal)){
            throw new ArgumentException("Client のエスケープされた呼び出し名を安全に変更できません。");
        }
        return new(item.Identifier.SpanStart+escaped,name.Length);
    }
    private static readonly CSharpParseOptions ClientParse=new(LanguageVersion.CSharp14);
    private Compilation CompileClient(SyntaxTree[] trees){
        // 静的解析専用。DB も Client も製品の生成器で組み立て、DLL や利用者の MSBuild ターゲットは実行しない。
        var parse=ClientParse;
        var db=CSharpCompilation.Create("Schema",this.definition.Source.Files.Where(SourceEditor.IsCSharp)
            .Select(file=>CSharpSyntaxTree.ParseText(file.Text,parse,file.Path)),SourceEditor.PlatformReferences(),
            new(OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true));
        var databaseGenerators=CSharpGeneratorDriver.Create(
            [new global::Seamless.Database.Generator.DatabaseSchemaGenerator().AsSourceGenerator(),
             new global::Seamless.Database.Generator.DatabaseContainerGenerator().AsSourceGenerator()],
            additionalTexts:[new Source(new(this.path,this.text.ToString()))],parseOptions:parse,optionsProvider:new Provider("SeamlessDatabaseBuild"));
        databaseGenerators.RunGeneratorsAndUpdateCompilation(db,out var schema,out _);
        var application=CSharpCompilation.Create("Application",trees,[..SourceEditor.PlatformReferences(),schema.ToMetadataReference()]);
        var generator=CSharpGeneratorDriver.Create([new global::Seamless.Database.Generator.PublishedClientGenerator().AsSourceGenerator()],
            parseOptions:parse,optionsProvider:new Provider("SeamlessClientBuild"));
        generator.RunGeneratorsAndUpdateCompilation(application,out var result,out var diagnostics);
        if(diagnostics.Any(item=>item.Severity==DiagnosticSeverity.Error)){throw new ArgumentException("Client を解析できません。"+diagnostics.First(item=>item.Severity==DiagnosticSeverity.Error).GetMessage());}
        return result;
    }
}
