using Microsoft.CodeAnalysis;

namespace Seamless.FLinq.Generator;

/// <summary>
/// ラムダの中の呼び出しを生成コードへ書き写せず、「呼ぶと例外を投げる式」に置き換えた箇所を記録する。
/// <para>
/// 書き写しの関数(<c>RenderExpressionForGeneratedMethod</c>)は静的で、呼び出し元が多く、診断を返す通り道を持たない。
/// そこで傍受メソッドを1つ生成する間だけ記録係を有効にし、置き換えた式のメッセージに目印を入れる。
/// 書き写しは試して捨てることがあるので、記録しただけでは報告しない。最後に出力した本体に目印が残っているものだけを報告する。
/// </para>
/// </summary>
internal sealed class ExpressionInlineFailures {
    [ThreadStatic]
    private static ExpressionInlineFailures? current;

    private readonly ExpressionInlineFailures? previous;
    private readonly List<Record> records = new();

    private ExpressionInlineFailures(ExpressionInlineFailures? previous) {
        this.previous=previous;
    }

    /// <summary>置き換えた1か所。<see cref="Marker"/> は生成コードの例外のメッセージに入れた目印。</summary>
    internal sealed record Record(string Marker,string MethodName,SyntaxNode Node);

    internal IReadOnlyList<Record> Records => this.records;

    /// <summary>傍受メソッドを1つ生成する間だけ記録係を有効にする。入れ子にしても、抜けると元に戻る。</summary>
    internal static ExpressionInlineFailures Begin() {
        var recorder = new ExpressionInlineFailures(current);
        current=recorder;
        return recorder;
    }

    internal void End() {
        if(ReferenceEquals(current,this)) {
            current=this.previous;
        }
    }

    /// <summary>
    /// 置き換えを記録し、例外のメッセージの末尾に付ける目印を返す。記録係が無効なら何も記録せず空文字列を返す。
    /// 目印は閉じ括弧まで含めて照らし合わせるので、1 と 10 を取り違えない。
    /// </summary>
    internal static string Add(IMethodSymbol method,SyntaxNode node) {
        if(current is not { } recorder) {
            return string.Empty;
        }
        var marker = $"[FLinq inline failure {recorder.records.Count+1}]";
        recorder.records.Add(new Record(marker,method.Name,node));
        return " "+marker;
    }
}
