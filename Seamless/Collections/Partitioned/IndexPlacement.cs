namespace Seamless.Collections.Partitioned;
/// <summary>索引の置き場所。行の置き場所は変わらず、メモリから溢れた分だけを一時ファイルへ移す。</summary>
public enum IndexPlacement{
    /// <summary>メモリだけに置く。索引が上限に入らなければ例外になる。</summary>
    Memory,
    /// <summary>最初から、メモリマップした一時ファイルに置く。</summary>
    Mapped,
    /// <summary>メモリに置き、上限に達したら、索引が上限の半分に収まるまで、区画ごとにメモリマップした一時ファイルへ移す。それでも足りなければ、残りも移す。移した区画はメモリへ戻さない。</summary>
    MoveWhenFull,
}
