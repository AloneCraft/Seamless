# Persisted のハッシュ辞書の改名
## 背景
利用者がハッシュ方式なら HashDictionary に改名するよう指定した。
## 現状の観察
固定長、可変長とも SerializedDictionary が UsesKeyIndex を有効にし、SerializedList が PersistedHashIndex を使う。
## 過去設計から引き継ぐ仕様
同一キーの最新値を返す。保存形式と既存の生成メソッド名を維持する。
## 目的
型名から検索方式を識別できるようにする。
## 非目的
バックアップ形式の決定、作業用のソート、ベンチマーク識別子の変更は含めない。
## 提案設計
| 公開メンバー | 機能 | 導入 | 指示の根拠 | 判定 |
|---|---|---|---|---|
| Persisted.HashDictionary<TKey,TValue> | 永続ハッシュ辞書 | 既存型の改名 | 利用者の改名指定 | 採用 |
| Persisted.HashDictionary<TKey,TValue>.Set / Persisted.SortedDictionary<TKey,TValue>.Set | 同値キーの最新値を指定する | 2026-12-19 | 利用者の操作名統一の指示 | 採用 |
| Persisted.HashDictionary<TKey,TValue>.CreateWithSerializers / Persisted.Set<T>.CreateWithSerializer | 明示した保存形式で共通公開型を作る | 2026-12-19 | 専用公開型の整理と明示シリアライザー選択の維持 | 採用 |
## 影響範囲
型宣言、CompactSave の戻り値、生成箇所、明示的な型参照。利用側は再ビルドが必要。
## 移行手順
旧型を残さず参照を一括更新する。
## テスト計画
辞書の既存試験とソート集合の試験を実行し、旧型参照を検索する。
## リスクと対策
標準辞書、Tsavorite、ベンチマーク名を置換対象から外す。
## 検証結果
改名後の Test.Seamless.Persisted.Dictionary と Test.Persisted.Collections.Work.Sorted 系16件合格。Benchmark.Scalable.Core ビルド成功。
## バックアップ用の最新値抽出の部分計測
2026-12-16、.NET 10 Debug、F ドライブ。入力は i=0..19999、キーは i*7919%10000、値は long の i または i の8桁十進表記と x 56文字。各キー2回、削除なし。SortedSet は KeyValuePair のキーだけを比較。ソート予算65536バイト。HashDictionary は初期件数20000、データ容量2000000。各方式で全1万件の一意性と最新値を検査し SequentialList に書く。準備1回、順序を交替して4回。下表は合計時間の実測順と中央値、実行スレッドの割り当て量。所有 Store の作成・最終破棄、実ログ走査、復元、耐障害性の検証を含まない。

|値|方式|4回の時間 (ms)|中央値 (ms)|割り当て (MB)|
|---|---|---|---:|---:|
|long|HashDictionary|393,407,399,350|396|4.7|
|long|SortedSet|837,790,788,797|793.5|47.3|
|long|SortedDictionary|779,811,1928,802|806.5|47.7|
|long|最新行のみ入力|24,24,24,27|24|0.9|
|string|HashDictionary|400,502,403,369|401.5|15.2|
|string|SortedSet|1341,951,1012,978|995|203.5|
|string|SortedDictionary|906,1487,1105,832|1005.5|29.3|
|string|最新行のみ入力|30,29,32,30|30|2.2|

ソート順を要求しない場合の比較。最新行のみ入力は抽出済み配列で、IndexScan の速度は測っていない。主キーは int のみ。自動選択の閾値には使用しない。

## 対照測定　Tsavorite の文字列キー
同日 .NET 10 Debug。CreateTsavorite<string,long> の実型はキーが MemoryPack、値が Blittable。既存の文字列を使い、各1万回準備後に10万回ずつ2組、呼出スレッドの GC.GetAllocatedBytesForCurrentThread の差を測定。別々の符号化済み配列を SpanByteComparer.StaticEquals で照合すると両回0 B。abc の MemoryPack 符号化は両回4,000,000 B、TryGetValue は abc のヒット、abd のミスとも両回36,800,000 B。ASCII 128文字のヒットは55,799,936 Bと48,800,000 B。long キーのヒットは両回32,800,000 B。少数のメモリ常駐行での測定。共通部分の割り当て元は未特定。Release、ディスク読み込み、複合キーには外挿しない。
