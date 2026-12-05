# Tests/Database

手書きの C# で DB を定義し、ビルド時の生成器（DB 生成器・FLinq 生成器）に通して、**型付きで直接呼んで**確かめる試験を置く。
リフレクションや名前の文字列は使わない。ビルドは Tests/Database.Query.Tests（`../Database/**/*.cs` を取り込む）。
ただし `SQLの経路/` は Gateway の部品（Server.csproj）を使うので、Tests/Management.Tests でビルドする。

## 校正による方式の切り替えの試験

どれも、手書きの DB の公開ビュー（または SQL 文）に固定の校正値を登録し、通常の入口から2回以上読んで、校正値どおりに方式が選ばれ、実際にその方式で走ることを確かめる。
実測で校正値を作ることと、どちらが速いかは扱わない（自動校正Test.cs と、ベンチマーク）。
台帳（Document/performance/20261203-校正確認用DB.md）で、SQL Server のビューでの発動を確かめられたのは候補16（結合の主キー探索）と26（日付の述語）だけで、ほかは「発動未観測」だった。

| ファイル | 候補 | 切り替える方式 | 校正値の登録 | SQL Server のビューでの発動 |
|---|---|---|---|---|
| 結合の方式選択Test.cs | 16 | ハッシュ結合 ↔ 主キー探索 | `ResourceBudget.結合校正を公開する` | 観測済み |
| 校正と結合方式/予約付きハッシュTest.cs | 16d・20・32j | 固定ハッシュ ↔ 型付き主キー探索 ↔ 予約付きハッシュ（2列の主キー） | 同上（型付き複合キーの校正値つき） | 未観測 |
| 校正と結合方式/左外部結合の主キー探索Test.cs | 16（左外部結合） | ハッシュ結合 ↔ 主キー探索（`Set.LeftJoinPairsWithPrimaryKey`） | 同上（演算箇所はビューに書いた文字列） | 左外部結合の3ビューで発動せず |
| 校正と結合方式/ビュー展開後の述語Test.cs | 26 | 結合前に絞る ↔ ビュー適用後に絞る（両方向） | `ExpandedViewPredicateCalibration.固定の校正値を登録する`（試験用に追加した internal の口。計測と同じ規則） | 観測済み |
| SQLの経路/整数存在判定Test.cs | 11・33e | ハッシュ ↔ 線形探索（SQL の `IN (定数の一覧)`） | `SqlQueryEngine` に保存形式の校正データを渡す | 未観測 |

共有の補助は `校正と結合方式/結合の試験用統計.cs`（固定の結合の校正値を登録する）。

### 通常の入口の試験にしていない校正

| 機構（候補） | 理由 |
|---|---|
| 整数 GROUP BY（29a） | 通常の経路から呼ばれていない（試験用の入口だけ）。方式選択の関数は Query/整数グループ集計校正Tests.cs が直接確かめている |
| 常駐結合の費用モデル（20・32a・32n） | 比較の入口（`ImportedJoinComparisonMode.ResidentModel`）からだけ選ばれ、通常の選択では使われない |
| 退避領域の配置（14・32o・33ほか） | DB の通常の入口からは届かない。3つの判断（GroupBySpillPlacement・OrderBySpillPlacement・SharedWhereStorePlacement）はどれも、入力が保存先を持つ集合（`IQueryStorageSource`）であることを前提にし、集計と共有の絞り込みはさらに要素が `int` であることを求める。DB の表は行の型を持つ辞書で、ビューは `ExecutionScope.Query` を通らない。SQL の `ORDER BY`（`SqlBoundedOperators.SortInScope`）は通るが、入力が SQL の行なので保存先が分からず、いつも「InputStorageUnknown」で既定の作業フォルダになる。切り替えは Seamless.Core.Tests の ScopedQuery.cs（`PlacementSnapshotControlsNewGroupBySpillsAndSharedWhereStores`）と QueryIntermediateTests.cs（`OrderByUsesMatchingSortMeasurementOnlyWhenRunsAreWritten`）が、集合を直接使って確かめている |
| 適応 NUMA 件数集計（38d） | 複数 NUMA ノードの機械でないと候補側に入れない。未着手 |
| 相関 COUNT | 校正値ではなく、メモリの予約の可否で選ぶ |

## 名前と制約の試験

| ファイル | 確かめること |
|---|---|
| 名前と制約/識別子から決まるSQLの名前Test.cs | `[SqlName]`（スキーマ・表・列）、`[ForeignKey<親の行型>]`（1列のキーを2本で指す・2列のキーを nameof で指す）、`[Index]`（自動の名前・`Name=`）が、目録（`SeamlessCatalogReader`）と DDL（`SqlServerSchemaScript`）に SQL の名前で出ること。外部キーが確定時に宣言した列どうしで検査され、自動の制約名で拒否されること |

## 書き方

- DB は試験ファイルの中に手書きの C# で書く。ファイルごとに別の名前空間（根）を作り、`internal static partial class DatabaseGenerator;` を置く。
- 表は `<根>.Tables[.<スキーマ>]` の partial struct に `[Key]` を付けて宣言する。ビューの行型は `<根>.Views[.<スキーマ>]`。ビュー・関数の定義は `extension(Container.I<スキーマ>Reader q){…}`。
- Container・スキーマ型は partial で書く（書き忘れは SDB014）。表・スキーマ・ビューの入口は生成器が自動で宣言する（`c.dbo.明細一覧`）。
- 公開クエリ・校正の対象は `c.Statistics.Views…`（`ViewCalibration`）から型付きで取る。
- FLinq は LINQ を使う本体を別の名前空間へ書き写す。そのため、LINQ のラムダや本体の中では、相対名ではなく `global::` から始まる完全な名前で書く。
- 実測して校正値を作る試験と、固定の校正値で方式の切り替えを見る試験は分ける。

## 移した試験

| いまの場所 | 元の場所 | 内容 |
|---|---|---|
| 結合の方式選択Test.cs | Tests/Database.Query.Tests/Transactions/DatabaseViewJoinDispatch.cs を置き換え | 固定の校正値（ハッシュ1・主キー100 → ハッシュ100・主キー1）で、ハッシュ結合から主キー探索へ切り替わる |
| 校正と結合方式/自動校正Test.cs | Transactions/DatabaseViewCalibration.cs | 手動校正・アイドル時の自動校正（開始・中断・再開・破棄） |
| ビューの動き/段階別セッションTest.cs | Transactions/DatabaseViewBoundaryTests.cs の1件 | 段階別セッションが別の取引の確定後も1つのスナップショットを保つ |
| ビューの展開/初期化子の束縛Test.cs | Transactions/DatabaseViewInitializerRegression.cs の1件目 | 初期化子の対象が呼び出し側のメンバー・引数と混ざらない |
| ビューの展開/ビューの射影の初期化子Test.cs | 同じファイルの2件目 | ビューの射影の初期化子で代入した列が展開後も保たれる |
| ビューの展開/ビューの補助の呼び出しTest.cs | Transactions/DatabaseViewPrivateHelperTests.cs | ビューの本体から呼ぶ補助とその例外が、展開後も保たれる |

## 移していない試験（理由別）

移さない理由は次の5つ。いずれも「文字列でソースを書く形が試験の本体」であり、手書きの C# にすると確かめたいことが確かめられなくなる。

### 1. 生成されたソースの文字列を確かめる（FLinq が書き方ごとにどう展開するか）
ビルド時に生成されるコードは、試験の中から文字列として取り出せない。

- Database.Query.Tests/Transactions/DatabaseTransactionExpansionTests.cs（`.Conditions`・`.GroupConditions`・`.GroupLifetime`・`.GroupResults`・`.Terminals` を含む）
- Database.Query.Tests/Transactions/DatabaseViewBoundaryTests.cs（段階別セッションの1件を除く、残り）。生成された C# の中身（`Set.LeftJoinPairs`、`TryGetJoinIndex`、メンバーアクセスなど）を確かめている。
- Database.Query.Tests/Transactions/DatabaseViewExpansionCatalog.cs（生成コードに `Set.` の呼び出しが残らないこと）
- Database.Query.Tests/Transactions/DatabaseViewLiteralRegression.cs（生成コードが型名を完全修飾すること）
- Database.Query.Tests/Verification/FlinqJoinNullKeys.cs
- Database.Query.Tests/FLinq/Generator/SourceGenerator/StandaloneCalibrationSourceTests.cs

### 2. 生成器・アナライザーそのものの試験（診断・出力コードの確認）
- Database.Query.Tests/Compilation/Migration/SourceGenerator/ の7ファイル（DatabaseContainerGeneratorTests・DatabaseDeclaredRecordGeneratorTests・DatabaseMaterializedViewGeneratorTests・DatabaseNativeClientGenerator・DatabaseSetImportGeneratorTests・DatabaseAccessPolicyAnalyzerTests・RelationalAssignmentAnalyzerTests）
- Database.Query.Tests/Compilation/Migration/Seamless/Database/Rdbms/RdbmsSourceGeneratorTests.cs
- Seamless.TestKit/Compilation/GeneratorTestHelpers.cs（上の試験の補助）

### 3. SQL から C# を作る取り込み生成器・公開コンパイルが対象
`CSharpDatabaseGenerator.Generate` や `NativeDatabaseCompiler.Emit` の結果を確かめている。

- Database.Query.Tests/Compilation/CSharpDatabaseGenerator.cs・NativeDatabaseCompiler.cs・SqlDefinitionConverter.cs
- Database.Query.Tests/ExpandedViewPredicateCalibrationTests.cs
- Database.Query.Tests/Verification/ の EarlyIntegerJoinPredicate・ImportedJoinDecisionTests・ImportedPrimaryKeyLookupTests・ImportedSnapshotAverageTests・ImportedTriggerMutationQueries・PublishedViewExport・TranslatedViewImport

### 4. 実 SQL Server との往復
- Database.Query.Tests/Verification/SqlServerExportRoundTrip.cs・SqlServerRoundtrip.cs

### 5. SQL を変換した結果をコンパイルして比べる
- Database.SqlTranslation.Tests/ の Functions/AggregateFunctions.cs・GroupByExpansion.cs・Harness/TranslationCompiler.cs

### 6. Manager・Gateway・通信・監査が対象（Management.Tests）
Manager の設計器・コード補完・実行計画・下書き・公開、Gateway の SQL・認証・通信が対象で、「DB を実行時にコンパイルすること」自体が試験の入力になっている。ここは未精査（試験名と呼んでいる部品からの判定）。

- 設計器・コード補完・実行計画・下書き：AdHocQueries・CSharpCodeCompletionTests・DatabaseDesigner*・Designer*（DesignerDirectSets・DesignerGeneratedTables・DesignerNamesAndBodies・DesignerSchemaRemoval）・ExecutionPlan*・NameChangeBindingsTests・ManagerSchemaTransitions・ObjectDefinitionEditing・QueryPlan*・SourceBuildArtifactStorage・SourceProjectBuildInspection*・VisualQueryGraphTests・TableSelectionTests・NativeRowEditingTests・NativeWorkflow・NativeCatalog・GeneratedSourceViewing・ManagedDatabaseBuildMarker・SameNameMigration・MigrationTimingProbe・TransportCodePolicy・DraftSdkBuilds・DraftStartup
- Gateway・通信・認証・監査：Gateway/*・GatewaySubjectStatus・GatewayTdsTransactionAuthorization・NativeGatewayCommandAuthorization・NativeTls・ManagementTransport・ManagementServer・ManagementService・ManagementAuditOperations・ReadAuditMethods・AuditDeliveryTests・QueryAuditMetadata・DatabasePublishEventTests・AsyncObjectExecution・NativeQueryExecutionSnapshots

## 移せる見込みがあるが、今回は未着手のもの

Manager の公開経路を入口にしているが、確かめているのは DB の動き（関係・制約・方式の判断・資源）に近い試験。1件ずつ中身を読み、確かめているのが生成物や Manager の動きでなければ、この形に移せる。

- Management.Tests/NativeRelations.cs・NativeRelationScenarios.cs（関係の循環・外部キーを確定時に検査）
- Management.Tests/NativeDatabaseConstraintTests.cs（DB 制約）
- Management.Tests/OptimizationDecisionContracts.cs（方式の判断の契約。2000行超で、Manager 経由の試験も混ざる）
- Management.Tests/JoinLookupResourceProbe.cs（結合の資源の計測）
- Management.Tests/ExternalImport.cs・ExternalTableStorage.cs（取り込みと表の保存先）

## 判定の基準

- **移せる**：確かめているのが DB の動き（結果・判断・行・取引）だけで、生成されたソースの文字列や、生成器・コンパイラ・Manager の出力を確かめていない。
- **移せない**：生成されたソースの文字列、生成器の診断、コンパイル・公開そのもの、SQL Server との往復、Manager・Gateway の動きを確かめている。
