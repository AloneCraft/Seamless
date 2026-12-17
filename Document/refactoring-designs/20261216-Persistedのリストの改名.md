# Persisted のリストの改名
## 背景
利用者が順次アクセスと位置指定アクセスを名前で区別するよう指定した。
## 現状の観察
順次リストは長さ付きのレコードを追記する。位置指定リストは参照を含む型と含まない型で格納方法を選ぶ。FLinq は後者のメタデータ名を判定に使う。
## 過去設計から引き継ぐ仕様
追加順、重複、再オープン、位置指定、FLinq の展開を維持する。
## 目的
| 公開メンバー | 機能 | 導入 | 指示の根拠 | 判定 |
|---|---|---|---|---|
| SequentialList | 順次アクセス | AppendOnlyList の改名 | 利用者指定 | 採用 |
| RandomAccessList | 位置指定アクセス | PersistedList の改名 | 利用者指定 | 採用 |
## 非目的
今回の改名でファイル形式・シリアライザー・SortedList の挙動を変えない。
## 提案設計
型、ファイル、生成メソッド、利用側、生成器のメタデータ名を合わせる。既存の名前空間を保つ。
## 影響範囲
利用側は新しい型名と生成メソッド名で再ビルドする。計測結果の識別子は維持する。
## 移行手順
旧型の別名を設けず、参照と試験を一括で移行する。
## 検証結果
Debug で Test.Seamless.Persisted と Test.Persisted.Collections.Work.Sorted に該当する43件が合格。Benchmark.Dynamic.Tests の CoreOnly ビルドで DisplayName に RandomAccessListAsXUsesRandomAccessListRoot または ProviderContainsShapeTests を含む生成契約9件が合格。全件受入は未実施。
## テスト計画
順次アクセスと位置指定の試験、FLinq の生成形の試験、旧参照の検索を行う。
## リスクと対策
一般のテスト用 CreateList と Persisted.Store のファクトリを区別する。D の格納処理共通化は別工程で扱う。
