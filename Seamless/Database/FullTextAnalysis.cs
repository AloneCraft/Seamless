namespace Seamless.Database;

/// <summary>本文と検索語へ等しく適用する全文索引の言語解析。</summary>
public abstract class FullTextAnalysis{
    /// <summary>解析結果を変える辞書・設定・実装の変更ごとに変える永続識別子。</summary>
    public abstract string Version{get;}
    /// <summary>テキストを索引に登録する正規化済みの語へ分ける。</summary>
    public abstract IEnumerable<string> Analyze(string text);
}
