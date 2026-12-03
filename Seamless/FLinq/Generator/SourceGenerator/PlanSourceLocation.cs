using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Seamless.FLinq.Generator;

internal readonly record struct PlanSourceLocation(string Path,int Start,int Length){
    internal const string AnnotationKind="SeamlessOriginalCallRange";

    internal static SyntaxAnnotation Annotation(SyntaxNode node,string kind=AnnotationKind)=>new(kind,
        FormattableString.Invariant($"{Convert.ToBase64String(Encoding.UTF8.GetBytes(node.SyntaxTree.FilePath))}:{node.SpanStart}:{node.Span.Length}"));

    internal static string FusedMarker(PlanSourceLocation[] sources){
        var value=string.Join(";",sources.Select(location=>FormattableString.Invariant($"{location.Path}:{location.Start}:{location.Length}")));
        using var hash=System.Security.Cryptography.SHA256.Create();
        return "flinq-fused:"+Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }

    internal const string PipelineStageMarkerPrefix="flinq-stage-code:";
    internal static string PipelineStageMarker(int fragment,int ordinal)=>PipelineStageMarkerPrefix+QueryProbeMarkers.Stage(fragment,ordinal);
    internal static string PipelineTerminalMarker(int fragment)=>FormattableString.Invariant($"{PipelineStageMarkerPrefix}store:{fragment}");

    private const string ScanReceiverMarkerPrefix="/*flinq-scan-receiver:";
    internal static string ScanReceiverMarker(int fragment)=>FormattableString.Invariant($"{ScanReceiverMarkerPrefix}{fragment}*/");
    internal static string JoinScanReceiverMarker(int join,bool outer)=>
        FormattableString.Invariant($"{ScanReceiverMarkerPrefix}join:{join}:{(outer?"outer":"inner")}*/");
    private static string JoinMethodMarkerName(int join,JoinPlanMethod method)=>
        FormattableString.Invariant($"join-method:{join}:{method}:");

    internal static string JoinMethodMarker(int join,JoinPlanMethod method,string lookupLocal)=>
        QueryProbeMarkers.Comment(JoinMethodMarkerName(join,method)+lookupLocal);

    internal static string? JoinLookupLocal(string markedBody,int join,JoinPlanMethod method){
        var prefix=QueryProbeMarkers.Prefix+JoinMethodMarkerName(join,method);
        var start=markedBody.IndexOf(prefix,StringComparison.Ordinal);
        if(start<0){return null;}
        start+=prefix.Length;
        var end=markedBody.IndexOf("*/",start,StringComparison.Ordinal);
        if(end<=start||end-start>128||markedBody.IndexOf(prefix,end+2,StringComparison.Ordinal)>=0){return null;}
        var local=markedBody.Substring(start,end-start);
        return SyntaxFacts.IsValidIdentifier(local)?local:null;
    }

    internal static IEnumerable<(string Marker,ExpressionSyntax Source)> ScanSites(SyntaxNode scope){
        foreach(var node in scope.DescendantNodes()){
            ExpressionSyntax source;
            IEnumerable<SyntaxTrivia> trivia;
            if(node is ExpressionStatementSyntax{Expression:InvocationExpressionSyntax{
                Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Iterate" or "IterateMeasured" or "IterateParallel" or "IterateParallelMeasured"}} call} statement){
                source=call;
                trivia=statement.GetLeadingTrivia();
            }else if(node is ParenthesizedExpressionSyntax wrapped
                &&wrapped.Expression is (IdentifierNameSyntax or InvocationExpressionSyntax{
                    Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"EnumerateMeasured" or "GetLongCount" or "GetLongCountMeasured"}})){
                source=wrapped.Expression;
                trivia=wrapped.OpenParenToken.TrailingTrivia.Concat(source.GetLeadingTrivia());
            }else{continue;}
            var markers=trivia.Where(item=>item.IsKind(SyntaxKind.MultiLineCommentTrivia)
                &&item.ToString().StartsWith(ScanReceiverMarkerPrefix,StringComparison.Ordinal)).Take(2).ToArray();
            if(markers.Length==1){yield return (markers[0].ToString(),source);}
        }
    }

    internal static IEnumerable<PlanSourceLocation> Read(SyntaxNode node,string kind=AnnotationKind){
        foreach(var annotation in node.GetAnnotations(kind)){
            var parts=annotation.Data?.Split(':');
            if(parts?.Length!=3||!int.TryParse(parts[1],out var start)||!int.TryParse(parts[2],out var length)){continue;}
            yield return new(Encoding.UTF8.GetString(Convert.FromBase64String(parts[0])),start,length);
        }
    }
}
