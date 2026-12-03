using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

/// <summary>
/// 展開の部品が生成コードに出す計測点の目印。注釈なので通常版のコンパイル結果には何も残らない。
/// 計測版を作るとき、<see cref="QueryProfileSource"/> が目印の位置へ計測の記録を差し込む。
/// 生成したコードの形(ループの書き方など)から計測の位置を推測しないための仕組み。
/// </summary>
internal static class QueryProbeMarkers{
    /// <summary>この文の直前で、入力の要素を1件受け取った(値を取り出せた後)。</summary>
    internal const string Input="/*flinq-probe:input*/";
    /// <summary>この経路では入力の件数を数えない(例：SIMDの一括加算)。この目印がある本体は入力件数を未収集にする。</summary>
    internal const string Unknown="/*flinq-probe:unknown*/";
    internal const string Prefix="/*flinq-probe:";
    internal const string FlowPrefix=Prefix+"flow:";
    internal const string WhereEntry=Prefix+"where-entry*/";
    internal const string WhereValue=Prefix+"where-value*/";
    internal const string DirectSpanTopK=Prefix+"direct-span-top-k*/";
    internal static string ObserveWhereValue(string local)=>WhereValue+"_="+local+";";
    internal static string Stage(int fragment,int ordinal)=>FormattableString.Invariant($"stage:{fragment}:{ordinal}");
    internal static string DirectCountInput(int fragment)=>FormattableString.Invariant($"direct-count:{fragment}");
    internal static string PredicateCountInput(int fragment)=>FormattableString.Invariant($"predicate-count:{fragment}");
    internal static string ProjectionAnyInput(int fragment)=>FormattableString.Invariant($"projection-any-input:{fragment}");
    internal static string Comment(string marker)=>Prefix+marker+"*/";
    internal static string Flow(string marker,bool output,string? upstream=null,string? value=null)=>
        FlowPrefix+(output?"out":"in")+"|"+marker+"|"+upstream+(value is null?"*/":"|value*/_="+value+";");
    internal static string TerminalTransfer(string upstream)=>FlowPrefix+"sum||"+upstream+"*/";
    internal static string MaterializationStore(string upstream)=>FlowPrefix+"store||"+upstream+"*/";
    /// <summary>目印を取り除く。通常版・実行計画・ハッシュには目印のない本体を使い、生成ソースを目印の導入前と同じにする。</summary>
    internal static string Strip(string text)=>text.IndexOf(Prefix,StringComparison.Ordinal)<0?text:
        System.Text.RegularExpressions.Regex.Replace(text.Replace(Input,"").Replace(Unknown,""),
            @"/\*flinq-probe:(?:(?:direct|predicate)-count|projection-any-input):[0-9]+\*/|(?m:^[ \t]*/\*flinq-probe:(?:flow:[^\r\n]*\*/[^\r\n]*|direct-span-top-k\*/|where-(?:entry|value)\*/[^\r\n]*|join-method:[0-9]+:(?:Hash|PointOrHash):[_a-zA-Z][_a-zA-Z0-9]*\*/)\r?\n)","");
}
