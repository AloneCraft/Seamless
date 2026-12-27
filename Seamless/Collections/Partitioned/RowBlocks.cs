using System;
namespace Seamless.Collections.Partitioned;
/// <summary>行を置く塊の、型によらない決まり。保存したファイルもこの形なので、変えたら <see cref="SavedTable.Format"/> を増やす。</summary>
internal static class RowBlocks{
    /// <summary>表を分ける区画の数。</summary>
    internal const int PartitionCount=64;
    /// <summary>ふつうの塊の大きさ。これより大きい行は、1行だけの塊に置く。</summary>
    internal const int BlockBytes=1<<16;
    /// <summary>不要な行の印の長さ。行の先頭の8バイト単位の位置に1ビットなので、512バイトごとに8バイト。</summary>
    internal static int DeadWords(int size)=>(Math.Min(size,BlockBytes)+511)/512;
}
