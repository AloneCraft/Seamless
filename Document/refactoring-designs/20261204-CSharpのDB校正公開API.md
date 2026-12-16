# C# で定義した DB の校正公開 API

## 背景と目的

手書きの C# DB から `db.Statistics.CalibrationMode` と `db.Statistics.Views.dbo.View1.Calibrate()` を利用できるようにする。Manager の今すぐ計測と自動校正も同じ DB 側の候補抽出・測定・全行照合・採否判定を使う。

## 現状と引き継ぐ仕様

- [公開クエリ校正の設計](20261203-公開クエリの自動校正.md)の `Statistics/Views/…` と `Statistics/Functions/…` の独立した生成ファイル、展開済み計画の演算 ID、読み取り専用スナップショットを引き継ぐ。`SelectStrategy` は静的メソッドで、変更可能な校正データは対象 DB インスタンスに所属する。
- [候補32jの台帳](../performance/20261130-Seamlessネイティブ最適化のゴールプロンプト.md#校正候補の横断レビュー登録)の手書き C# 実行は、型・キーの条件を満たす `DatabaseQuery.Execute` に低水準 `DatabaseJoinBenchmark.Calibrate` を適用した証拠として再利用する。新 API、自動校正、通常実行の回帰は採用版で新たに照合する。
- Manager の公開世代・成果物・設定版を照合する管理 DB の既存契約と保存形式を引き継ぐ。既存の試行と中断後の再開を `DatabaseJoinCalibrationCheckpoint`、前景調停を `ForegroundQueryActivity` から再利用する。

## 合意済みの寿命

2026-12-04 に確認した。Manager を使わない C# アプリでは、永続 DB も毎回 `Manual` で開く。採用値・中断試行・予約は DB を閉じるまで対象インスタンスに保持する。同じ型の別インスタンスと静的メンバーで値を共有しない。DB 破棄時は自動処理を止める。C# アプリ向けに新しい保存形式や移行を追加しない。

## 実装方針と影響範囲

1. DB 定義生成器から、ビューのスキーマ構造に従ってインスタンスに結び付く API を出力する。型名は DB の入れ子に置き、静的な判定クラスの名前空間を占有しない。FLinq が確定した展開済み計画から、実行箇所と演算 ID の対応を得る。同じ DB 定義のコンパイルで両方の生成物を照合する。
2. DB 層で比較・独立照合・採否判定を共用し、既存の計測結果と実行時判断の記録を使う。手動呼出しはビュー全体を対象とし、対象がない場合も呼び出し元に結果を返す。測定は実データの同一スナップショット・予算で行う。対象 0 件、未測定、条件変更、結果不一致を区別する。
3. 自動処理はインスタンスごとに調停し、前景の読み取りと更新を計測より優先する。自動・手動の実行は重ねない。1 クエリ・1 周に新規 1 箇所、60 秒の既存上限を維持する。中断後は完走試行の条件を照合したうえで再利用する。値更新・失効で対象を再予約し、古い条件の結果を公開しない。
4. Manager は公開版と設定の管理、既存管理 DB への記録、画面表示を担当する。C# の生成 API は Manager を参照しない。比較と採否の実装は DB 層の入口へ移す。

## 検証と採用条件

既存の手書き C# のキー・結合宣言をスキーマ付きの最小例にし、API を参照する同一コンパイルで生成結果を検証する。手動計測と通常実行で校正 ID と演算 ID を照合し、候補なしも確認する。自動試験は開始・中断・再開の記録で検証し、同型別 DB、再設定、Manual、破棄、Manager の再公開を確認する。その後、同じ版で Manager 共用、Database.Query.Tests 全体と標準14サンプル・145ビューを検証し、既存の採否台帳で実行 ID と生ログを追跡する。

## 公開メンバーの根拠

| メンバー | 利用者の指示と契約 | 実装箇所 |
| --- | --- | --- |
| 生成 `Statistics`、`CalibrationMode`、`Views`、各スキーマ・ビューのプロパティ | 要件1・2。具体 DB 型で指定された構文から呼ぶ | [DB定義生成器](../../Shared/Database.Generation/DatabaseContainerGeneration.cs) |
| 生成 `Calibrate()`、`DatabaseViewCalibrationResult` と `DatabaseOperatorCalibrationResult` | 要件2・7・8。候補なし、実行ID・校正ID、比較結果、採用できない理由を返す | [公開結果](../../Seamless/Database/DatabaseViewCalibrationResult.cs) |
| `DatabaseQuery.GetCalibrationSites`、`DatabaseContainer` の生成器向け protected メンバー | 要件2・3。別アセンブリの生成コードが展開済み計画と対象インスタンスの値に接続する | [クエリ契約](../../Seamless/Database/DatabaseQuery.cs)・[DBの校正入口](../../Seamless/Database/DatabaseContainer.Calibration.cs) |
| `DatabaseJoinBenchmarkTrial.PeakBudgetMemoryBytes` | 要件7。全行を得る試行区間中のDB予算に計上されたメモリのピークを記録する | [比較器](../../Seamless/Database/DatabaseJoinBenchmark.cs) |
| Managerの `ObjectExecutionRequest.Calibrate` と `AutomaticCalibration` | 要件6。権限と公開版を確認する既存の操作を通じて今すぐ計測とモード切替を送る | [実行要求](../../Seamless/SeamlessManager/ObjectExecutionContracts.cs)・[設定契約](../../Seamless/SeamlessManager/CatalogContracts.cs) |

## 近接確認

基点 `8c115a0d15e4affa2020ec460b94ceaee5ab85cd` の作業ツリーでビルドしたReleaseを使用した。C#実行 `7ea2c36c-9679-4dcf-ac63-4792b639b4f1` の `Database.dll` SHA-256 は `AFA927A10A0F7992A01DB7D53FBD0D6F7E80D25273770E401A7BF58EC85B8956`。手動と自動の校正ID、演算、値の一致、中断と再開、完走試行2件の再利用は[生ログ](../../bin/csharp-calibration-api/probe/checkpoint-reuse-exec/stdout.log)に記録した。[実行に使用した C#](../../bin/csharp-calibration-api/probe/checkpoint-reuse-case/Definition.cs)・[生成された静的判定型](../../bin/csharp-calibration-api/probe/checkpoint-reuse-case/View1.g.cs)

後続の実行 `c3c3ede4-a4a2-4a3d-89ee-12cdc0bf8646` は、既存 Worker の候補・戦略照合と同じ `Database.dll` SHA-256 `0360D56F3E901DA7E7B5B91B86777EC6D2B3FCACADEDC8CBBF9E4580DA82138A` を使用した。行の更新で再校正を開始し、実行中の `Manual` 設定と DB 破棄の両方で中断した。`audit_calibration_catalog.py --require-review 32j` で候補167件、戦略64件、横断レビュー14機構・22適用箇所の整合を確認した。[生ログ](../../bin/csharp-calibration-api/probe/release-matched-exec/stdout.log)・[照合結果](../../bin/csharp-calibration-api/audit-32j/audit.json)

Manager の近接試験は `7fe5b9aa-732b-462e-8923-897d1673d926` で2件合格。手動計測の実行ID `b38d14a0-129e-4920-a0ae-9b37e4882815`、校正ID `656efa75-93e1-44ea-8e40-59e1918840af` を演算0と通常入口の全4行に照合した。既存の許容遅延率から独立した自動モードの切替、別DBの既定、Managerの再起動・再公開を設定試験で確認した。Managerのモードはホストの稼働中にDB別に保持する。起動時は従来どおり自動。採用した校正試行は既存の公開版・試行履歴に保存する。[Manager試験](../../bin/csharp-calibration-api/manager-manual-07/results/manager-manual.trx)

最終の共通 `Database.dll` の SHA-256 は `873F0B3A2CF5FC5BBC916FF6D4FB11EC40262E91EAD8523AA114CAF4EA66EAC7`。C# 実行 `7cb617d8-b4ef-4e00-bd42-9dfefd9c2671` で、手動の校正ID `3a254a38-294d-474f-8233-3c7ca2a496f6` と演算0の通常発動、全64行一致、別インスタンスの分離を再確認した。自動の校正ID `b3b093fc-e003-4e98-a19f-255d59483836` は先行2試行を再利用。更新後に開始した試行は `Manual` と破棄でそれぞれ中断された。[使用したC#](../../bin/csharp-calibration-api/probe/delivery-case/Definition.cs)・[生成コード](../../bin/csharp-calibration-api/probe/delivery-case/View1.g.cs)・[生ログ](../../bin/csharp-calibration-api/probe/delivery-exec/stdout.log)・[同版Workerの照合](../../bin/csharp-calibration-api/audit-final-32j/audit.json)

関連候補32k・32oを含む同版Workerの横断レビュー照合も合格。Managerの既存の複合試験 `18fcb406-166d-41da-80d5-5dd02c84a8c7` は、演算3・7の校正と最初の通常実行の照合後、サービスを開き直した段階で試験全体の期限に到達した。標準14サンプル・145ビューは開始前の確認で専用WSLに他の比較ジョブの排他があり、監視活動登録も許可されなかったため未実行。[関連候補の照合](../../bin/csharp-calibration-api/audit-final-32j/related-review.json)・[Manager複合試験](../../bin/csharp-calibration-api/manager-release-10/results/manager-release.trx)

再公開だけを検証するManager試験 `3a68ab6b-0471-4c47-8631-dddd06540dc8` は合格した。公開版1で演算0の校正ID `e8971af8-64fe-4729-96f0-59ecf3be9b44` を通常入口が参照した。公開版2では旧校正IDが外れ、全4行の値と出現回数は一致した。[Managerの再公開試験](../../bin/csharp-calibration-api/manager-republish-11/results/manager-republish.trx)

同じ `Database.dll` を使った `Database.Query.Tests` 全体の再実行 `736259e3-ddb5-44a8-82e8-78272d7a28f5` は677件合格、失敗0件。実SQL Serverに接続する100件はスキップ。手書きDBの公開API、自動校正の中断・再開・破棄もこの実行に含む。最初の全体試験はビルドと同じ12分枠に含めたため終端に達しなかった。再実行はビルド済みReleaseを隔離し、試験だけを計時した。正式採否の再開地点は、専用枠を使う実SQL Serverの100件と標準14サンプル・145ビュー。[全体試験](../../bin/csharp-calibration-api/query-suite-final-09/results/query-suite.trx)・[実行記録](../../bin/csharp-calibration-api/query-suite-final-09/process/receipt.json)

採否台帳の並行更新後に Worker を `d50abdf2-124f-4a39-b69f-237b62967848` で再ビルドし、32j・32k・32o の横断レビューと候補167件・戦略64件の最終照合に合格した。[最終照合](../../bin/csharp-calibration-api/audit-release-12/audit.json)

## 結合方式のディスパッチ試験

手書き C# の DB に公開ビュー `dbo.View1` を一つ定義し、通常の DB 生成器で演算0の `Statistics/Views/dbo/View1.g.cs` を生成した。DB インスタンスに固定の試験用校正値を登録し、データとクエリを固定して通常の `DatabaseQuery.Execute` を実行した。`hash-calibration` では `Hash`、`primary-key-calibration` では `PrimaryKey` を選択して実行した。結果は両方とも `(1, 42)` と `(2, 42)`。コンパイル `b527a24a-9423-424c-b375-128c99a20a63`、実行 `94153fdf-3ed3-44b5-885a-73a83523cfde`。所要時間の採否は独立した比較で扱う。当時の試験 `3e47b07f4:Tests/Database.Query.Tests/Transactions/DatabaseViewJoinDispatch.cs`・[生成済みの方式選択](../../bin/csharp-calibration-api/view-join-dispatch/proof/Statistics/Views/dbo/View1.g.cs)・[実行の診断](../../bin/csharp-calibration-api/view-join-dispatch/proof/dispatch.json)

同じ試験ソースと固定製品を使った VSTest 実行 `f09a6b5c-e0b4-458e-a59c-ba47e5683024` でも、該当1件が合格した。[試験結果](../../bin/csharp-calibration-api/view-join-dispatch/results-vstest-02/dispatch.trx)

## 専用枠での回帰

標準回帰 `5c8f33b8-de5e-4900-a1d8-c0f46428df27` は、専用SQL Serverの排他枠を取得し、共有メモリ監視に登録してから実行した。固定Releaseの `Database.dll` は `873F0B3A2CF5FC5BBC916FF6D4FB11EC40262E91EAD8523AA114CAF4EA66EAC7`。標準14サンプルの145ビューと15基表で、対象名・全列の値・件数・多重度が一致した。ビューは `DatabaseQuery.Execute` を使用した。専用区分は1論理CPU、Seamlessの管理メモリ枠は1 GiB。対象名簿、実行元、製品指紋と終端記録を既存の監査器で照合した。[標準回帰監査](../../bin/csharp-calibration-api/formal-acceptance/standard-audit.json)・[生ログの所在](F:/Seamless/csharp-calibration-32j-standard-20261204/linux-accepted-measure-AdventureWorksDW2016)

実SQL Serverの回帰は100件中96件の合格を確認済み。再試験 `23249b50-460a-49b3-b67d-29070977e016` で関係表試験が合格し、取り込み試験は標準14サンプルの個別結果を照合して合格とした。拡張DBの3件、保存先の1件、通常入口の定常比較を再開地点とする。32jの正式採否は保留。[試験名簿との照合](../../bin/csharp-calibration-api/formal-acceptance/sql-audit.json)・[取り込み再試験の終端](../../bin/csharp-calibration-api/formal-acceptance/import-retry/attempt-held-02/receipt.json)

## 変更ファイル

| 範囲 | ファイル |
| --- | --- |
| DBの入口と寿命 | `Seamless/Database/{CalibrationMode,DatabaseViewCalibrationResult,DatabaseQuery,DatabaseContainer,DatabaseContainer.Calibration,DatabaseConcurrencyGate,DatabaseTransactions,ForegroundQueryActivity}.cs`。`ForegroundQueryActivity` は既存の `Gateway/Hosting` から移動 |
| 比較、照合と実行時選択 | `Seamless/Database/{CalibrationRowEncoding,DatabaseJoinBenchmark}.cs`、`Seamless/Execution/{ImportedJoinComparison,PlanCalibrationSnapshot,ResourceBudget,取り込み結合費用校正}.cs`、`Seamless/Transactions/TransactionCoordinator.cs` |
| 生成 | `Shared/Database.Generation/DatabaseContainerGeneration.cs`、`Seamless/FLinq/Generator/SourceGenerator/StandaloneView.cs` |
| Manager | `Seamless/SeamlessManager/{CatalogContracts,ObjectExecutionContracts}.cs`、`Server/{GatewayManagementCatalog,ManagementService.CalibrationSettings,ManagementService.RowEditing,NativeRuntime,NativeRuntime.ObjectExecution,NativeRuntime.PublishedJoinCalibration,PublishedCalibrationTarget}.cs`、`Components/{管理DB校正設定,DB校正比較}.razor` |
| 試験 | `Tests/Database.Query.Tests/Transactions/{DatabaseViewBoundaryTests,DatabaseViewCalibration}.cs`、`Tests/Management.Tests/{DatabaseCalibrationSettingsTests,OptimizationDecisionContracts}.cs` |
| 設計と台帳 | 本文書、`Document/20261114Argon.md`、`Document/作業ツリー.md`、公開クエリの自動校正設計と候補32jの採否台帳 |
