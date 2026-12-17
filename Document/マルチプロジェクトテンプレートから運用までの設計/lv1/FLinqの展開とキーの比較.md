# FLinq の展開とキーの比較

## 方針

ハッシュ辞書はバイト列の等価判定とハッシュ計算、ソート辞書はバイト列の大小比較を要求する。集合にも同じ区別を適用する。一つの型引数が両方のインターフェースを実装してよい。これは方式を使用できる条件の一つであり、実行時の速さを保証しない。バックアップの保存順は問わない。FLinq は呼び出し元の演算結果を維持する。

## 集合の比較対象

| 公開メンバー | 機能 | 導入 | 指示の根拠 | 判定 |
|---|---|---|---|---|
| `SortedSet<TValue>` | レコード全体の重複を除く | 既存の1型引数の集合 | 利用者がレコード重複除去を指定 | 設計方針 |
| `SortedSet<TKey,TValue>` | レコード中のキーだけで重複を除き、レコードを返す | 2型引数の集合 | 利用者がキーに対する値の一意性を前提に指定 | 設計方針 |

2型引数の集合は、同一の入力範囲で同じキーなら同じレコードであることを保証できる場合に限る。完全に同じ行が複数回出現してよい。キーが等しい別の行から先頭・末尾を選ぶ処理には使わない。[L3-S05](../lv3/保存と資源管理.md) の仮決定では整列後の確定時に保証違反を検出する。

[IRecord<TKey>](../../../Seamless/Collections/IRecord.cs) の Key と [ISet<TKey,TRecord>](../../../Seamless/Collections/ISet.cs) の ContainsKey、TryGetValue、[Tsavorite の集合](../../../Seamless/Collections/Tsavorite/Stores/SetStore.cs) の型制約を参照する。キーを取り出せることだけでは一意性を証明できない。1型引数の集合でキーを持つ型を使っても、比較範囲を暗黙に変更しない。

FLinq は入力の一意性が既に証明済みなら不要な重複除去を省けるか先に判定する。固定した顧客表を注文に結合し顧客行だけを取り出す場合、同じ顧客行の再出現には2型引数の集合を使える。注文番号も出力する場合、顧客IDだけで除去してはならない。異なる時点の更新履歴も同じキーで異なる値を含むため、最新行の確定を先に行う。

受入では同じ行の反復、同一キーで異なる行、別キーで非キー列が同じ行を区別する。比較対象の選択と、ハッシュ・ソートの方式選択は独立に検証する。

## 型引数の設計案

比較を担う型をキーの符号化形式と結び付ける。int、string などにも適用できるよう、既存の [IStrategy<T>](../../../Seamless/Collections/Serializers/IStrategy.cs) と同様に静的抽象メンバーを持つ型を候補とする。以下は説明用。[L3-S05](../lv3/保存と資源管理.md) では公開型を増やさず既存の比較処理を内部で共用する。

```csharp
internal interface IBitEqualityComparer{
    static abstract long GetHashCode64(ReadOnlySpan<byte> key);
    static abstract bool Equals(ReadOnlySpan<byte> x,ReadOnlySpan<byte> y);
}
internal interface IBitComparer{
    static abstract int Compare(ReadOnlySpan<byte> x,ReadOnlySpan<byte> y);
}
```

- ハッシュ側の型制約は `where TComparer:IBitEqualityComparer`、ソート側は `where TComparer:IBitComparer`。両方を使う処理だけ二つの制約を付ける。具象型が両方を実装していても、開いたジェネリックの本体からは制約で保証された機能だけを呼べる。
- Tsavorite の [SpanByteComparer](../../../Seamless/Tsavorite/Core/Upstream/libs/storage/Tsavorite/cs/src/core/VarLen/SpanByteComparer.cs) の静的処理を共用し、大小比較はバイト列の辞書順とする。Persisted の読み取り予算は比較の引数に持ち込まない。既存の [ByteRange](../../../Seamless/Collections/Serialization/ByteRange.cs) と Tsavorite はハッシュ実装が違う。作成時と検索時で混ぜない。
- 同じ形式・同じ比較範囲で Compare が 0 と Equals が真は同値。等しいキーのハッシュは同じ。衝突時もキーを照合する。比較用のキーと出力する元の行を区別する。ソートに使う入力位置は同一性に含めない。
- 型の実装だけで C# の等価性との一致は保証できない。符号化形式、抽出したキーの範囲、null、明示比較器、正負のゼロ、decimal のスケール、構造体のパディングを検討する。変換元の等価性と一致する証拠がない経路は、元の比較規則で展開する。

## 演算ごとの適用条件

| 現行の入口 | 使い分け |
|---|---|
| [Distinct / DistinctBy](../../../Seamless/FLinq/Generator/SourceGenerator/Linq/Fragments/Distinct.cs) | HashSetSlim などの Add 成功時に最初の行を返す。逐次処理と途中終了を維持する。全件確定が可能で代表行・順序まで再現できる場合に限りソートを候補にする。 |
| Union / Intersect / Except と By 系 | 最初の入力の順序、重複抑止、照合済みの管理を保つ。右入力を確定してから検索できる場面では右側だけソート索引も検討できる。 |
| [GroupBy](../../../Seamless/FLinq/Generator/SourceGenerator/Linq/Fragments/GroupBy.cs) | 初出順のグループ番号、グループ内の入力順、全要素を保持する。索引はキーからグループ番号を引く。集約専用の展開は必要な状態だけを残す。 |
| [Join](../../../Seamless/FLinq/Generator/SourceGenerator/Linq/Fragments/Bases/JoinBase.cs) | 内側の同一キーに複数行を許す。全行を残してグループへの索引だけを比較候補とする。null の扱いと結果順を維持する。件数だけで足りる既存展開を保つ。 |
| [OrderBy / ThenBy](../../../Seamless/FLinq/Generator/SourceGenerator/Linq/Fragments/OrderBy.cs) | 要求された比較順と安定性が必要。バイト列順を使える能力だけでは置換できない。 |
| [共通 Where の保存](../../../Seamless/FLinq/Generator/SourceGenerator/SharedWhereProjection.cs) | CreatePersistedSet の Append は行を保存する。名前を根拠に重複を落とす処理へ変えない。 |
| [DiskLookup](../../../Seamless/Linq/DiskLookup.cs) | 実行時の別経路。既定の符号化キー検索と明示比較器の衝突照合を区別する。 |

## 校正と受入

既存の [GroupByConsumptionPlan](../../../Seamless/FLinq/Generator/SourceGenerator/Linq/Fragments/GroupByConsumptionPlan.cs) と [JoinConsumptionPlan](../../../Seamless/FLinq/Generator/SourceGenerator/Linq/Fragments/JoinConsumptionPlan.cs) で分かる順序・必要な値・途中終了を先に使う。既存の範囲特化や集約で索引不要なら作らない。型制約と演算の要件を両方満たす方式が複数ある場合のみ、同じ結果と資源上限で構築・検索・出力の合計を比較する。今回の部分計測を選択の閾値にしない。

未実施の受入項目。等価のみ・大小のみ・両方の型で生成コードをコンパイルし、未対応の比較メソッドを参照しないことを確認する。衝突、長い共通接頭辞、同一キーの異なる値、明示比較器、途中で例外になる入力と Take(1)、複数一致の Join、再オープンを含める。通常の LINQ と結果の値・順序・評価回数を照合する。[既存の中間処理試験](../../../Tests/Seamless.Core.Tests/QueryIntermediateTests.cs) と生成コードの試験を区別する。
