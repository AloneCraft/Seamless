namespace Seamless.Collections.Partitioned;
/// <summary>複数のキーをまとめて引くときの処理のしかた。どれを使っても結果は同じ。</summary>
public enum LookupMethod{
    /// <summary>キーを1件ずつ引く。</summary>
    OneByOne,
    /// <summary>次に使うメモリの読み込みを先に頼みながら、キーを引く。</summary>
    Prefetch,
    /// <summary>表の全件を読み、頼まれたキーの行だけを拾う。</summary>
    Scan,
}
/// <summary>まとめて引くときに、メモリの先読みを使うかの設定。</summary>
public enum PrefetchMode{
    /// <summary>表の大きさとキーの数を見て、区切りごとに決める。</summary>
    Auto,
    /// <summary>いつも使う。先読みの命令がない計算機では使わない。</summary>
    Always,
    /// <summary>使わない。</summary>
    Never,
}
/// <summary>まとめて引いた1区切りの記録。使った処理と、選ぶときに見た統計、実際の結果。</summary>
/// <param name="Method">使った処理。</param>
/// <param name="Start">この区切りの最初のキーの番号。</param>
/// <param name="Keys">この区切りで引いたキーの数。</param>
/// <param name="TableCount">選んだときの表の件数。</param>
/// <param name="RemainingKeys">選んだときに残っていたキーの数。この区切りを含む。</param>
/// <param name="SpilledFraction">選ぶときに使った、ファイルを読む割合。ふつうは溢れた行の割合で、見込みが外れた後は直前の区切りの実際の割合。</param>
/// <param name="ExpectedFileReads">1件ずつ引いたときの、ファイルを読む回数の見込み。</param>
/// <param name="ActualFileReads">実際にファイルを読んだ回数。</param>
/// <param name="Found">見つかったキーの数。</param>
/// <param name="Missed">見込みが外れたので、次の区切りは実際の割合で選ぶ。</param>
public readonly record struct LookupStep(LookupMethod Method,int Start,int Keys,long TableCount,int RemainingKeys,double SpilledFraction,long ExpectedFileReads,long ActualFileReads,int Found,bool Missed);
