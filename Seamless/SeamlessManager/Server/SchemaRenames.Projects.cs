using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.Management.Server;
/// <summary>直していない場所。File は Schema プロジェクトのフォルダーから見たパス。行は1から数える。</summary>
internal sealed record RenameDoubt(string Path,int Line,string Text);
/// <summary>名前を変える宣言。ほかのプロジェクトの参照を探すのに使う。</summary>
internal sealed class RenameTargets{
    internal CSharpCompilation? Compilation{get;private set;}
    internal ISymbol[] Symbols{get;private set;}=[];
    internal string Name{get;private set;}="";
    internal void Set(CSharpCompilation compilation,IEnumerable<ISymbol> symbols,string name){
        this.Compilation=compilation;
        this.Symbols=symbols.ToArray();
        this.Name=name;
    }
}
internal static partial class SchemaRenames{
    private const string ImplicitUsings="global using System;global using System.IO;global using System.Collections.Generic;global using System.Linq;"+
        "global using System.Net.Http;global using System.Threading;global using System.Threading.Tasks;";
    /// <summary>Server・Client・Migration の C# のうち、同じ宣言を指す名前を書き換える。</summary>
    internal static (SchemaBufferChange[] Changes,RenameDoubt[] Unresolved) OtherProjects(DevelopmentProjects projects,RenameTargets found,Definition updated,
        IReadOnlyDictionary<string,string> documents){
        if(found.Compilation is not{} schema||found.Symbols.Length==0){return ([],[]);}
        var names=found.Symbols.Select(item=>item.Name).ToHashSet(StringComparer.Ordinal);
        var changes=new List<SchemaBufferChange>();
        var doubts=new List<RenameDoubt>();
        CSharpCompilation? next=null;
        foreach(var role in new[]{"Server","Client","Migration"}){
            var folder=Path.Combine(projects.Root,projects.Name+"."+role);
            var files=ReadSources(projects.SchemaDirectory,folder,documents);
            if(!files.Any(file=>names.Any(name=>file.Text.Contains(name,StringComparison.Ordinal)))){continue;}
            var parse=(CSharpParseOptions)schema.SyntaxTrees.First().Options;
            var trees=files.Select(file=>CSharpSyntaxTree.ParseText(file.Text,parse,file.Path)).ToArray();
            var previous=Project(role,schema,trees.Append(CSharpSyntaxTree.ParseText(ImplicitUsings,parse,"ImplicitUsings.g.cs")));
            var rewritten=trees.ToArray();
            for(var i=0;i<trees.Length;i++){
                var tree=trees[i];
                var model=previous.GetSemanticModel(tree);
                var edits=new List<Microsoft.CodeAnalysis.Text.TextChange>();
                foreach(var node in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()){
                    var old=node.Identifier.ValueText;
                    if(!names.Contains(old)){continue;}
                    var info=model.GetSymbolInfo(node);
                    if(info.Symbol is{} symbol){
                        if(IsSame(found.Symbols,symbol)){edits.Add(new(node.Identifier.Span,found.Name));}
                        continue;
                    }
                    // 型が解決できない式の中は、同じ宣言かを断定できない。書き換えずに知らせる。
                    if(info.CandidateSymbols.Any(item=>IsSame(found.Symbols,item))||node.Parent is MemberAccessExpressionSyntax access&&access.Name==node||
                        node.Parent is MemberBindingExpressionSyntax||node.Parent is QualifiedNameSyntax qualified&&qualified.Right==node){
                        var line=node.GetLocation().GetLineSpan().StartLinePosition.Line;
                        doubts.Add(new(files[i].Path,line+1,tree.GetText().Lines[line].ToString().Trim()));
                    }
                }
                if(edits.Count==0){continue;}
                var text=tree.GetText().WithChanges(edits);
                changes.Add(new(files[i].Path,files[i].Text,text.ToString()));
                rewritten[i]=tree.WithChangedText(text) as CSharpSyntaxTree??throw new InvalidOperationException("C# の構文木を更新できません。");
            }
            next??=Analyze(updated);
            var after=Project(role,next,rewritten.Append(CSharpSyntaxTree.ParseText(ImplicitUsings,parse,"ImplicitUsings.g.cs")));
            CheckAddedErrors(previous,after);
        }
        return (changes.ToArray(),doubts.Distinct().ToArray());
    }
    private static bool IsSame(ISymbol[] targets,ISymbol symbol){
        if(symbol is IMethodSymbol method){symbol=method.ReducedFrom??method;}
        return targets.Any(target=>SymbolEqualityComparer.Default.Equals(target,symbol.OriginalDefinition)||
            symbol.OriginalDefinition.DeclaringSyntaxReferences.Any(reference=>target.DeclaringSyntaxReferences.Any(item=>item.SyntaxTree==reference.SyntaxTree&&item.Span==reference.Span)));
    }
    private static CSharpCompilation Project(string name,CSharpCompilation schema,IEnumerable<SyntaxTree> trees){
        var compilation=CSharpCompilation.Create(name,trees,
            schema.References.Append(schema.ToMetadataReference()).Append(MetadataReference.CreateFromFile(typeof(ApplicationServer<>).Assembly.Location))
                .Append(MetadataReference.CreateFromFile(typeof(Seamless.Database.Client.NativeQueryClient).Assembly.Location)),
            new(OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true,nullableContextOptions:NullableContextOptions.Enable));
        // クライアントの型はビルド時に生成される。解析でも生成しないと、その戻り値を通した参照を直せない。
        GeneratorDriver driver=CSharpGeneratorDriver.Create([new global::Seamless.Database.Generator.DatabaseNativeClientGenerator().AsSourceGenerator()],
            parseOptions:(CSharpParseOptions)schema.SyntaxTrees.First().Options);
        driver.RunGeneratorsAndUpdateCompilation(compilation,out var generated,out _);
        return (CSharpCompilation)generated;
    }
    private static SourceFile[] ReadSources(string schemaDirectory,string folder,IReadOnlyDictionary<string,string> documents){
        if(!Directory.Exists(folder)){return [];}
        var options=new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint};
        return Directory.EnumerateFiles(folder,"*.cs",options).Where(path=>!Path.GetRelativePath(folder,path).Split(Path.DirectorySeparatorChar)[..^1].Any(part=>part is "bin" or "obj"))
            .Order(StringComparer.Ordinal).Select(path=>{
                var relative=Path.GetRelativePath(schemaDirectory,path).Replace('\\','/');
                return new SourceFile(relative,documents.TryGetValue(relative,out var text)?text:File.ReadAllText(path));
            }).ToArray();
    }
}
