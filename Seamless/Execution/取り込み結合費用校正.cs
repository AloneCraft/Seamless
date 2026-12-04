using System;
using System.Collections.Immutable;
using System.Reflection;
using Seamless.Transactions;
namespace Seamless.Execution;
/*
候補32j。公開クエリの同一読取スナップショットで固定ハッシュと主キー探索を測り、
型付き複合キーが適格なら予約付きハッシュも比較する。実行時は演算箇所、公開アセンブリ、
データ版、件数、常駐状態、CPU、メモリ上限と許容遅延率の設定版が適合する場合に使う。

代表結果は実行 eebc079c-76ba-4af8-b7f0-59c30085c592。1,024行と3,584行の両条件で
予約付きハッシュを実行し、固定ハッシュとの全行取得時間の組内差の中央値は −0.268／−0.527 ms。
比較時点の採否は未判定。固定方式ごとの結果と選択規則は予約付きハッシュ戦略.csに記録する。
*/
internal readonly record struct 取り込み結合校正入力(long OuterRows,long InnerRows,ulong OuterResidency,ulong InnerResidency,
    long StoreRevision,int LogicalProcessors,long MemoryLimitBytes);
internal sealed record 取り込み結合費用校正(取り込み結合校正入力 Input,double HashMilliseconds,double PrimaryKeyMilliseconds,string ComparisonId,
    DateTimeOffset MeasuredAt){
    public 型付き複合キー結合費用校正? TypedComposite{get;init;}
    public long? VerifiedPreferenceRevision{get;init;}
    public long? HashPeakBudgetMemoryBytes{get;init;}
    public long? PrimaryKeyPeakBudgetMemoryBytes{get;init;}
    internal ImmutableHashSet<string>? StorageScope{get;init;}
}
internal sealed record 型付き複合キー結合費用校正(double ReservedMilliseconds,long ReservedBytes,long HashLookupPayloadBytes);
internal sealed record 読取スコープ付き結合校正(取り込み結合費用校正 校正値,TransactionScope 読取スコープ,Assembly 公開アセンブリ);
