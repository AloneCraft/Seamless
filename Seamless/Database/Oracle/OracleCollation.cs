namespace Seamless.Database.Oracle;

/// <summary>SQL Server の照合順序と同じ文字を同じとみなす、Oracle の比べ方。接続の設定に左右されないように、比べる式に必ず書く。</summary>
internal static class OracleCollation{
    internal const string Binary="BINARY";
    // 大文字と小文字などを区別しない比べ方では、文字から作った「比べる値」で比べる。その値は4000バイトで切られ、続きの違いは、エラーも無く無視される。
    // 1文字の「比べる値」は、いちばん長い文字(U+FDFA)で84バイト。
    internal const int LongestKey=3900;
    /// <summary>どんな文字でも、「比べる値」が切られない文字の数。</summary>
    internal const int SafeLength=LongestKey/84;
    /// <summary>「比べる値」が切られないという条件。NULL には不明を返す。</summary>
    internal static string Fits(string text,string collation)=>global::System.FormattableString.Invariant($"LENGTHB(NLSSORT({text},'NLS_SORT={collation}'))<{LongestKey}");
    // S1 はアクセントも、S2 は大文字と小文字・全角と半角・ひらがなとカタカナを区別しない。S3 はどれも区別する。
    // VN は、記号と空白も比べるという指定。何も書かないと、記号と空白を無視する(「a-b」と「ab」が同じになる)。
    private const string rules="_VN_BN_NY_EN_FN_HN_DN_MN";
    internal static string Name(string name){
        var upper=name.ToUpperInvariant();
        if(upper=="ORDINAL"||upper.Contains("_BIN",StringComparison.Ordinal)){return Binary;}
        var language=upper.StartsWith("JAPANESE",StringComparison.Ordinal)?"UCA1210_JAPANESE"
            :upper.StartsWith("LATIN1_GENERAL",StringComparison.Ordinal)||upper.StartsWith("SQL_LATIN1_GENERAL_CP1_",StringComparison.Ordinal)?"UCA1210_DUCET":null;
        var level=(upper.Contains("_CI_AS",StringComparison.Ordinal),upper.Contains("_CI_AI",StringComparison.Ordinal),upper.Contains("_CS_AS",StringComparison.Ordinal),
            upper.Contains("_KS",StringComparison.Ordinal)||upper.Contains("_WS",StringComparison.Ordinal)) switch{
                (true,_,_,false)=>"_S2",
                (_,true,_,false)=>"_S1",
                (_,_,true,true) when upper.Contains("_KS_WS",StringComparison.Ordinal)=>"_S3",
                _=>null
            };
        return language is null||level is null?throw new NotSupportedException("同じ比べ方の照合順序が Oracle にありません。 "+name):language+level+rules;
    }
}
