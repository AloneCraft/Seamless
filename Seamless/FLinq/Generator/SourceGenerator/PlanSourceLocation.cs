using Microsoft.CodeAnalysis;

namespace Seamless.FLinq.Generator;

internal readonly record struct PlanSourceLocation(string Path,int Start,int Length){
    internal const string AnnotationKind="SeamlessOriginalCallRange";

    internal static SyntaxAnnotation Annotation(SyntaxNode node)=>new(AnnotationKind,
        FormattableString.Invariant($"{Convert.ToBase64String(Encoding.UTF8.GetBytes(node.SyntaxTree.FilePath))}:{node.SpanStart}:{node.Span.Length}"));

    internal static string FusedMarker(PlanSourceLocation[] sources){
        var value=string.Join(";",sources.Select(location=>FormattableString.Invariant($"{location.Path}:{location.Start}:{location.Length}")));
        using var hash=System.Security.Cryptography.SHA256.Create();
        return "flinq-fused:"+Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }

    internal static IEnumerable<PlanSourceLocation> Read(SyntaxNode node){
        foreach(var annotation in node.GetAnnotations(AnnotationKind)){
            var parts=annotation.Data?.Split(':');
            if(parts?.Length!=3||!int.TryParse(parts[1],out var start)||!int.TryParse(parts[2],out var length)){continue;}
            yield return new(Encoding.UTF8.GetString(Convert.FromBase64String(parts[0])),start,length);
        }
    }
}
