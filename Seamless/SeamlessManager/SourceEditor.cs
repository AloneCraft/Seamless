using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.Management;

/// <summary>ソースが正本。GUIの編集は版を照合した文字列範囲の置換だけに限定する。</summary>
public sealed class SourceEditor{
    private static readonly object platformReferencesGate=new();
    private static MetadataReference[]? platformReferences;
    private readonly MetadataReference[] references;
    public SourceEditor(IEnumerable<MetadataReference>? references=null){this.references=references?.ToArray()??PlatformReferences();}
    public static MetadataReference[] PlatformReferences(){
        lock(platformReferencesGate){
            // ホスト更新時に再起動するTPAのメタデータを共有し、配列の所有は呼出しごとに分ける。
            platformReferences??=global::Seamless.Execution.CompilationReferences.Paths
                .Select(path=>(MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();
            return (MetadataReference[])platformReferences.Clone();
        }
    }
    public AnalysisResult Analyze(SourceSnapshot source){
        Validate(source);var options=new CSharpParseOptions(LanguageVersion.CSharp14,preprocessorSymbols:source.Defines??[]);
        var trees=source.Files.Where(IsCSharp).Select(file=>CSharpSyntaxTree.ParseText(file.Text,options,file.Path)).ToArray();
        var compilation=CSharpCompilation.Create("ManagementEditor",trees,this.references,new(OutputKind.DynamicallyLinkedLibrary,nullableContextOptions:NullableContextOptions.Enable));
        var diagnostics=compilation.GetDiagnostics().Where(diagnostic=>diagnostic.Severity==DiagnosticSeverity.Error).Select(ToDiagnostic).ToArray();
        var nodes=new List<EditorNode>();
        foreach(var tree in trees){
            var model=compilation.GetSemanticModel(tree);var root=tree.GetRoot();
            foreach(var node in root.DescendantNodes()){
                string? kind=null,label=null;var editable=true;
                if(node is TypeDeclarationSyntax type){kind="Type";label=type.Identifier.ValueText;}
                else if(node is PropertyDeclarationSyntax property){kind="Property";label=property.Identifier.ValueText;}
                else if(node is FieldDeclarationSyntax field){kind="Field";label=string.Join(",",field.Declaration.Variables.Select(variable=>variable.Identifier.ValueText));}
                else if(node is MethodDeclarationSyntax method){kind="CustomCode";label=method.Identifier.ValueText;}
                else if(node is InvocationExpressionSyntax invocation){
                    var symbol=model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                    if(symbol is not null&&(symbol.ReducedFrom??symbol).ContainingType.ToDisplayString()=="System.Linq.Enumerable"){kind="Operator";label=symbol.Name;editable=symbol.ReducedFrom is not null;}
                }
                if(kind is null){continue;}
                var parent=node.Ancestors().FirstOrDefault(ancestor=>ancestor is TypeDeclarationSyntax or MethodDeclarationSyntax or InvocationExpressionSyntax);
                string? parentId=null;if(parent is not null){parentId=Id(tree.FilePath,parent.SpanStart,parent.Span.Length);}
                nodes.Add(new(Id(tree.FilePath,node.SpanStart,node.Span.Length),kind,label!,tree.FilePath,node.SpanStart,node.Span.Length,parentId,editable));
            }
        }
        var ids=nodes.Select(node=>node.Id).ToHashSet();
        return new(source.Hash(),nodes.Select(node=>{if(node.ParentId is not null&&!ids.Contains(node.ParentId)){return node with{ParentId=null};}return node;}).ToArray(),diagnostics,diagnostics.Length==0);
    }
    public SourceSnapshot Apply(SourceSnapshot source,SourceEdit edit)=>ApplyChecked(source,edit);

    internal static SourceSnapshot ApplyChecked(SourceSnapshot source,SourceEdit edit){
        var size=ValidateAndCount(source);
        if(source.Hash()!=edit.SourceHash){throw new ManagementException("Conflict","編集中のソースが更新されています。");}
        return Replace(source,edit.Path,edit.Start,edit.Length,edit.Replacement,size);
    }

    // その場で同じスナップショットから求めた範囲だけに使う。別の版から届く編集は ApplyChecked で照合する。
    internal static SourceSnapshot Replace(SourceSnapshot source,string path,int start,int length,string replacement)=>
        Replace(source,path,start,length,replacement,ValidateAndCount(source));

    private static SourceSnapshot Replace(SourceSnapshot source,string path,int start,int length,string replacement,int size){
        for(var i=0;i<source.Files.Length;i++){
            var file=source.Files[i];
            if(file.Path!=path){continue;}
            if(start<0||length<0||start>file.Text.Length-length){throw new ManagementException("InvalidRequest","編集範囲が不正です。");}
            if(replacement is null||replacement.Length>MaxCharacters-size+length){throw new ManagementException("InvalidRequest","置換後のソースの容量が不正です。");}
            if(file.Text.AsSpan(start,length).SequenceEqual(replacement)){return source;}
            var updated=string.Concat(file.Text.AsSpan(0,start),replacement.AsSpan(),file.Text.AsSpan(start+length));
            var files=(SourceFile[])source.Files.Clone();
            files[i]=file with{Text=updated};
            return source with{Files=files};
        }
        throw new ManagementException("InvalidRequest","対象ソースがありません。");
    }
    public static DiagnosticInfo ToDiagnostic(Diagnostic diagnostic){
        var location=diagnostic.Location;var span=location.SourceSpan;
        var path=location.SourceTree?.FilePath;
        if(location.Kind==LocationKind.ExternalFile){path=location.GetLineSpan().Path;}
        return new(diagnostic.Id,diagnostic.GetMessage(),path,span.Start,span.Length,diagnostic.Severity.ToString());
    }
    internal static bool IsCSharp(SourceFile file)=>IsCSharpPath(file.Path);
    internal static bool IsCSharpPath(string path)=>path.EndsWith(".cs",StringComparison.OrdinalIgnoreCase);
    internal static bool IsGeneratedRelationalPath(string path)=>path.EndsWith(".Relational.g.cs",StringComparison.Ordinal);
    internal static bool IsRelationalPath(string path)=>path.EndsWith(".rel",StringComparison.OrdinalIgnoreCase);
    internal static string ProjectItem(string path)=>IsRelationalPath(path)?"AdditionalFiles":"Compile";
    internal const int MaxFiles=256;
    internal const int MaxCharacters=4*1024*1024;
    public static void Validate(SourceSnapshot source)=>ValidateAndCount(source);

    private static int ValidateAndCount(SourceSnapshot source){
        if(source.TargetFramework!="net10.0"||source.LanguageVersion!="14"){throw new ManagementException("Unsupported","net10.0 / C# 14 のスナップショットを指定してください。");}
        if(source.Files is not{Length:>=1 and <=MaxFiles}){throw new ManagementException("InvalidRequest","ソースの件数が不正です。");}
        var names=source.Files.Length>1?new HashSet<string>(source.Files.Length,StringComparer.OrdinalIgnoreCase):null;
        var size=0;
        foreach(var file in source.Files){
            if(file?.Text is null||file.Text.Length>MaxCharacters-size){throw new ManagementException("InvalidRequest","ソースの本文または容量が不正です。");}
            size+=file.Text.Length;
            var path=file.Path;
            if(string.IsNullOrWhiteSpace(path)||Path.IsPathRooted(path)||!(IsCSharpPath(path)||IsRelationalPath(path))
                ||path.AsSpan().ContainsAny(":*?\"<>|")||HasInvalidPart(path)){
                throw new ManagementException("InvalidRequest","相対的な .cs または .rel のソースパスが必要です。");
            }
            if(names is not null&&!names.Add(PathKey(path))){
                throw new ManagementException("InvalidRequest","同じ出力先を指すソースパスが重複しています。");
            }
        }
        if(names is not null){
            var lookup=names.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach(var name in names){
                var part=name.AsSpan();
                for(var end=part.LastIndexOf('/');end>=0;end=part.LastIndexOf('/')){
                    part=part[..end];
                    if(lookup.Contains(part)){
                        throw new ManagementException("InvalidRequest",$"ファイルとフォルダーが同じ出力先を指しています。{part}");
                    }
                }
            }
        }
        return size;
    }
    internal static string PathKey(string path)=>path.Replace('\\','/');
    private static bool HasInvalidPart(ReadOnlySpan<char> path){
        foreach(var character in path){if(char.IsControl(character)){return true;}}
        foreach(var range in path.SplitAny("/\\")){
            var part=path[range];
            if(part.IsEmpty||part[^1] is ' ' or '.'){return true;}
        }
        return false;
    }
    private static string Id(string path,int start,int length)=>path+"#"+start+":"+length;
}
