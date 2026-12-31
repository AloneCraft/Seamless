namespace Seamless.Execution;
/// <summary>検証だけで使う切り替え。環境変数 SEAMLESS_TRIAL に、使う物の名前を並べる。製品には入れない。</summary>
internal static class Trial{
    private static readonly string Names=System.Environment.GetEnvironmentVariable("SEAMLESS_TRIAL")??"";
    /// <summary>全件を渡す走査で、行を配列へ写さず、読んだ場所のまま渡す。</summary>
    internal static readonly bool Borrow=Names.Contains("borrow");
    /// <summary>表のファイルを読んでいた時間と、読み終わりを待っていた時間。単位は Stopwatch の刻み。</summary>
    internal static long ReadTicks,WaitTicks;
    internal static readonly System.Collections.Generic.List<System.WeakReference<global::Seamless.Collections.Partitioned.RowsFile>> Files=[];
    /// <summary>読むために開いているファイルを、一度閉じて開き直す。閉じている間に OS の控えを捨てる。</summary>
    internal static void Reopen(System.Action between){
        lock(Files){
            foreach(var one in Files){if(one.TryGetTarget(out var file)){file.CloseForTrial();}}
            between();
            foreach(var one in Files){if(one.TryGetTarget(out var file)){file.OpenForTrial();}}
        }
    }
    /// <summary>1件ずつの列挙で、行を配列へ写さず、読んだ場所から直接値に直す。</summary>
    internal static readonly bool Rows=Names.Contains("rows");
}
