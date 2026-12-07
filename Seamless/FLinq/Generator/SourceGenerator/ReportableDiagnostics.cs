using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Seamless.FLinq.Generator;

/// <summary>利用者のコンパイルにある構文木のファイルの一覧。中身で等しさを比べ、ファイルが増減したときだけ変わる。</summary>
internal sealed class CompilationTreePaths(ImmutableArray<string> paths):IEquatable<CompilationTreePaths>{
    private readonly HashSet<string> set=new(paths,StringComparer.Ordinal);

    public ImmutableArray<string> Paths{get;}=paths;

    public static CompilationTreePaths Of(Compilation compilation)=>
        new(compilation.SyntaxTrees.Select(static tree=>tree.FilePath).OrderBy(static path=>path,StringComparer.Ordinal).ToImmutableArray());

    public bool Contains(string path)=>this.set.Contains(path);

    public bool Equals(CompilationTreePaths? other)=>other is not null&&this.Paths.SequenceEqual(other.Paths,StringComparer.Ordinal);

    public override bool Equals(object? obj)=>this.Equals(obj as CompilationTreePaths);

    public override int GetHashCode(){
        var hash=this.Paths.Length;
        foreach(var path in this.Paths){
            hash=unchecked(hash*31+StringComparer.Ordinal.GetHashCode(path));
        }
        return hash;
    }
}

/// <summary>
/// 生成器の診断を、利用者のコンパイルへ報告できる形にする。
/// FLinq は DB の生成器を自分の中で走らせ直した解析用のコンパイル(DatabaseAnalysisCompilation)を読むので、
/// 診断の位置が、利用者のコンパイルには無い構文木(解析用のコンパイルで生成したビュー・関数の本体など)を指すことがある。
/// Roslyn はそのような位置の診断を例外で拒み、生成器の出力がすべて失われる。
/// そこで、そのような位置は <c>#line</c> で対応づいた元のファイル(関係代数言語の <c>.rel</c> など)の位置に直し、対応が無ければ外す。
/// </summary>
internal static class ReportableDiagnostics{
    public static Diagnostic Adjust(Diagnostic diagnostic,CompilationTreePaths trees){
        var primary=Map(diagnostic.Location,trees);
        var additional=diagnostic.AdditionalLocations.Select(location=>Map(location,trees)).Where(static location=>location!=Location.None).ToArray();
        var changed=primary!=diagnostic.Location||additional.Length!=diagnostic.AdditionalLocations.Count
            ||additional.Where((location,index)=>location!=diagnostic.AdditionalLocations[index]).Any();
        if(!changed){
            return diagnostic;
        }
        var descriptor=diagnostic.Descriptor;
        return Diagnostic.Create(descriptor.Id,descriptor.Category,diagnostic.GetMessage(),diagnostic.Severity,descriptor.DefaultSeverity,descriptor.IsEnabledByDefault,
            diagnostic.WarningLevel,descriptor.Title,descriptor.Description,descriptor.HelpLinkUri,primary,additional,descriptor.CustomTags,diagnostic.Properties);
    }

    private static Location Map(Location location,CompilationTreePaths trees){
        if(!location.IsInSource||location.SourceTree is null||trees.Contains(location.SourceTree.FilePath)){
            return location;
        }
        var mapped=location.GetMappedLineSpan();
        if(!mapped.HasMappedPath){
            return Location.None;
        }
        return Location.Create(mapped.Path,new TextSpan(0,0),mapped.Span);
    }
}
