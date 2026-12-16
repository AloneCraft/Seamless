# テストの責務とDynamic回帰ケース

FLinqの振る舞い検証は `Benchmark.Dynamic.Tests` とWorkerの `--regressions` から、共通の `RegressionSuite` で実行する。元の期待値、例外、評価回数、順序、解放、割当量のassertionをソース資産として保持し、独自型と補助ソースを含む一式をRoslynでコンパイルする。ZLinqとの比較を含む演算子カタログも同じ一覧にある。現在のGUIは「ライブ検証」で生成した問い合わせをWorkerへ渡す。

## 実行する場所

| 対象 | 所有プロジェクト／入口 |
|---|---|
| FLinq・System.Linq・ZLinqの振る舞い、評価回数、例外、解放 | `Benchmark.Dynamic.Tests` の `RegressionSuiteTests` とWorkerの `--regressions` |
| 現行GUIの実行、同一シードの再実行、展開コード表示、保存結果 | `Benchmark.Dynamic.Tests/Gui` の隔離デスクトップ試験 |
| 生成器の診断、キャッシュ、言語構文、最適化契約、計数器の正負例 | `Benchmark.Dynamic.Tests` の共通契約Theoryと `DynamicFallbackCaptureTests` |
| 実MSBuildでのpartial・ジェネリック・独自型の展開 | `Benchmark.Dynamic.Tests/StaticBuildContracts.cs` の3ケース |
| DBモデル生成、スキーマ、RDBMS生成 | `Tests/Database.Query.Tests/Compilation` |
| DB問い合わせ、ビュー、TPC-Hの問い合わせ | `Tests/Database.Query.Tests` |
| トランザクション、読み取り解放、永続化と復旧 | `Tests/Database.Query.Tests/Transactions` |
| SQL Server変換と実接続、DBツール連携 | `Tests/Database.Query.Tests/Verification` |
| Tsavorite固有の容量、件数、保存と並列区間 | `Tests/Seamless.Core.Tests/Tsavorite` |
| Persisted固有のコレクション | `Tests/Seamless.Core.Tests/Persisted` |
| 共通ストア・実行制御 | `Tests/Seamless.Core.Tests` |
| Headlessの理想型解決 | `Benchmark/Benchmark.Infrastructure.Tests` のWindows target |
| ベンチマークIL監査・理想版比較・ParameterSweep | `Benchmark/Benchmark.Infrastructure.Tests` のnet10.0 target |
| Scalableの計画・実行・Persisted／Tsavoriteコレクションと所有権 | `Benchmark/Benchmark.Scalable.Tests`。共有ソースをBENCH_AS_TESTで含める |
| ベンチマーク共通ロジックと旧画面の契約 | `Benchmark/Benchmark.Infrastructure.Tests`。純粋ロジックはnet10.0、Windows画面の契約はnet10.0-windows |
| 共通fixture、AdventureWorks生成モデル、Roslyn試験ヘルパー | `Tests/Seamless.TestKit` |

## 2026年11月17日の構成

台帳は152件から129件、テストは22件から10件へ集約した。内訳はテスト12件、支援ライブラリ2件、CLI2件、TPC Persisted版4件、実験定義3件の削減である。実行結果は `F:/Seamless/pr17` に保存し、移動対応は `Document/refactoring-designs/20261117-project-migration.json`、比較元は同証拠領域の `baseline.json` に記録する。台帳の件数と試験の合格は個別に確認する。

残る試験ホストはDynamic、Core、Database.Query、Database.SqlTranslation、Management、TPC、Infrastructure、Scalable、NetShop、TestSeamlessの10件である。Gatewayの自己起動・強制終了・transport probeはManagementの入口へdispatchし、Transactionsの自己起動はCoreの入口で保持する。SQL Server関数はSqlTranslationの手動生成器試験へ移した。

一般的なグループ化の振る舞いは共通RegressionSuiteで実行する。コンパイラー警告・生成コード形状の保証は `CoreGroupingRegressionTests` に集約し、比較器4種類のケースを共通ソースへ移した。実行時fallbackの正負例とALC解放の確認も維持する。

実SQL Serverの必須レーンは `SEAMLESS_REQUIRE_SQLSERVER_TESTS=1` と `SEAMLESS_SQLSERVER_TEST_CONNECTION`、EGenの必須レーンは `TPCE_REQUIRE_EGEN=1` を設定する。GatewayのSQL Server比較4件も同じSQL必須レーンへ接続し、PRINTなどに固定のサンプルDBを要求しない。依存環境欠如、0件、Skipを必須レーンの合格へ数えない。接続欠如とEGen欠如の負例では各1件が実際に失敗し、Skip 0であることを確認する。

ScalableとParameterSweepのCLIはDynamic Workerに集約した。通常のWorkerプロトコルと同じ実行ファイルで、明示したサブコマンドへdispatchする。

```powershell
dotnet run --project Benchmark/Benchmark.Dynamic.Worker -- scalable <従来のScalable引数>
dotnet run --project Benchmark/Benchmark.Dynamic.Worker -- parameter-sweep <従来のJSON引数>
```

CLIの説明・履歴・小規模パラメーター探索は統合前後で比較した。ライブラリの実体を示す指紋は再ビルドに伴い変わるため、双方の実値を記録して照合する。

実験4用途は `Benchmark/Experiments/Experiments.csproj` の `ExperimentMode` で独立ビルドする。値は `TransactionModes`、`ProductTransactions`、`HistoryStoreModes`、`GroupByLazyBench`。既定値は `TransactionModes`。各用途のアセンブリ名、ソース、コンパイラー設定、自己起動契約を保持し、bin／objを用途別に分ける。CIも4用途をDebug／Releaseでビルドする。

```powershell
dotnet run --project Benchmark/Experiments/Experiments.csproj -p:ExperimentMode=HistoryStoreModes -- <従来の引数>
```

比較用の34定義は残す。同じプロジェクトを異なる設定で参照する概念実証では、通常の復元が一方の設定のassetsだけを作り、他方がNETSDK1004になった。独立した出力と測定条件を維持できることを追加削減の条件とする。

## Dynamicの実行

操作は各タブの左上にまとめる。「ソース別の結果」の全選択と進捗はそのタブだけに表示し、見出しはライブ検証と同じ入力元名で System と Seamless を区別する。

「ライブ検証」で Source と要素型を選ぶ。「開始」はペア全組み合わせ、3段全組み合わせ、ランダム探索の順に進める。実行中に左のステージを押すと、その段階の先頭から再開する。

「シード再現」は指定した Seed と試行番号からランダム探索を開始する。Seed は符号なし64ビットの10進数、`0x` 付き16進数、または64桁の16進数を使う。試行番号は 0 ～ 2147483647 の整数。範囲外や未入力の場合はその欄を直すまで新しい実行を始めない。「停止」で終了し、同じ条件で再現できる。再実行時の QueryHash は queryId を含むので、同じ処理の照合には `QueryWorkloadIdentity`、入力ハッシュ、実行結果を使う。

一時停止中もシードを指定し直せる。前の処理が終了し、次の実行枠を確保したら、前回の結果・グラフ・一時停止状態を消す。再現用テストのコピーは新しい結果が届いてから有効にする。飛ばした段階に完了印を付けず、停止後は実行中の印を消す。

生成した検証コード、FLinq展開後のコード、再現用xUnitテストを画面へ表示する。コンパイル失敗、実行失敗、フォールバック、アセンブリ解放失敗、Skip、中止を問い合わせの合格に含めない。

一般的な演算子比較はSystem.Linq・FLinq最適化なし・FLinq・ZLinqの共通カタログで行う。実装固有のfixtureや計数契約を持つ回帰ケースは、そのケース内のassertionを実行する。Workerの回帰CLIで `--database` と `--results` を指定すると、実行結果と指紋を記録し、結果JSONLと並ぶ `.generated.cs` に展開コード全文を保存する。

自動検証の基本入口は次のとおり。

```powershell
dotnet test Benchmark.Dynamic.Tests/Benchmark.Dynamic.Tests.csproj -p:CoreOnly=true -c Debug
dotnet test Benchmark.Dynamic.Tests/Benchmark.Dynamic.Tests.csproj -c Release --filter 'Category!=ChainCorpusFull&Category!=Survey'
```

WorkerのCLIでも同じケースを指定できる。`<Worker.dll>` は実際にビルドした `Benchmark.Dynamic.Worker.dll` のパスに置き換える。

```powershell
dotnet <Worker.dll> --regressions --list
dotnet <Worker.dll> --regressions --case Test.System.Linq.Intercept.Chain1.Where.predicate_Static
dotnet <Worker.dll> --regressions
```

既存の固定ケースIDと「理想コード」タブを維持する。固定比較の契約試験はSystem・FLinq最適化なし・FLinq・Ideal・ZLinqの5実装を確認する。回帰ケースの独自のfixtureとassertionも保持する。

## 守る条件

- 展開時のFLINQ002と失敗マーカーを検査し、実行時も入れ子の計数範囲をまたいでフォールバックを観測する。例外やCounter.Resetで発生事実を消さない。
- WorkerのDynamicQueryValidatorも共通のDynamicFallbackCaptureを使う。例外一致後のfallbackはExpansionIncompleteとし、意味不一致や実行失敗でもfallback情報を保持する。正常・例外・入れ子・リセット・取消はCoreOnlyとWindowsの同じ契約試験で確認する。固定ケースはSystem、FLinqUnoptimized、FLinq、Ideal、ZLinqの5実装と4比較結果を検査する。
- 生成コードの形状は、診断用属性、手順コメント、非実行テキストを除いて検査する。診断メタデータ自体の契約は元の生成物を検査する。
- 期待値の受け渡しに使うdynamicは、呼出元の静的型を解決してコンパイルする。比較結果を維持し、DLRによる回帰アセンブリの保持を避ける。
- xunit.assertの型別キャッシュも回帰ソースと同じ解放可能コンテキストに置く。テスト本体の合格と、コレクション後処理の解放成功は別に確認する。
- 速度の短い順序固定測定を機能テストの合否にしない。値と割当量を検証し、時間はTimingObservationに保持する。速度比較は独立した測定経路で行う。
- 容量不足を試すfixtureは固定成長を明示する。見込み件数なしの並列区間で通常の大量書込みを試すfixtureは、ログ容量を開始前に確保する。

## LINQメソッドの網羅と連鎖の検証

- チェイン1(`Chain1`)は `Enumerable` の公開メソッドを1メソッド1ファイルで持つ。`CoreEnumerableSurfaceCoverageTests` がリフレクションで数えるので、.NET を上げて `Enumerable` に新メソッド(例: .NET 11 の `FullJoin`)が増えると失敗する。失敗したら、チェイン1にファイルを足し、`EnumerableComparisonCatalog` へ足し、ランダム生成の演算子表(`OperatorCatalog.cs`)へ載せるか、載せない理由を同テストの `NotInRandomGeneration` に書く。
- 連鎖(チェイン2相当)は手書きせず、`DynamicChainCorpusTests` が演算子表から組み合わせを列挙して、System / FLinq(最適化なし・あり) / ZLinq で比べる。書き方は IR の `Style` で切り替える(メソッド形、`列.Consume(consumer)` で受ける Consume 形、クエリ構文)。クエリ構文は FLinq の2経路だけに出し、続けて書ける演算子(Where / Select / OrderBy+ThenBy / SelectMany / Join / GroupJoin / GroupBy / Cast)を1つのクエリ式にまとめる。Select は let と `select new{…} into` にも書き分ける(ノード名から決める)。Take など書けない演算子は括弧で閉じてメソッドで続ける。書き出しは `QuerySourceEmitter.QuerySyntax.cs`。
- クエリ式が拡張メソッドへ正しく変換されるかは3つで見る。①`DynamicChainCorpusTests` のクエリ構文版(1個は全組み合わせ、2個は間引き。夜間は全件)。②`DynamicQuerySyntaxRandomTests`: 乱数の連鎖をクエリ式で書き、メソッド形では通るのにクエリ式で落ちたものだけを失敗にする(普段 64 件、夜間 1000 件、環境変数 `BENCHMARK_QUERY_RANDOM_COUNT` で変更)。1個・2個の次にこれを回す。③`QuerySyntaxLoweringShapeTests`(Migration/SourceGenerator): 書き換え結果がコンパイラの変換と同じ呼び出し列になること、最適化後の生成コードに匿名型・参照型のタプル・展開失敗が残らないこと(値型の ValueTuple の一時変数は許す)。
- 物理メモリの見張りによる取り消し(Canceled)は結果ではないので、`DynamicWorkerRetry` が待ってやり直す。それでも取り消されたら判定不能として失敗にする。
- 連鎖の試験は `-p:CoreOnly=true` でも回る(MAUI を入れない)。例: `dotnet test Benchmark.Dynamic.Tests/Benchmark.Dynamic.Tests.csproj -p:CoreOnly=true --filter "FullyQualifiedName~クエリ構文で書く中間演算子"`。
- 演算子表に載せていないもの: `TryGetNonEnumeratedCount`(列の作り方で結果が正当に変わる)、`Empty` / `Repeat` / `Sequence` / `InfiniteSequence`(元の列の種類)。手書きで残している連鎖は `CountBy_Select` と `AggregateBy_Select` だけ(IR では `CountBy` / `AggregateBy` が終端のため表せない)。

## 環境依存の確認

実SQL Server連携には `SEAMLESS_SQLSERVER_TEST_CONNECTION` が必要。未設定の場合は明示的なSkipとなる。2026-11-04の実接続試験では既存SQL Serverに専用DBを作り、データ・ログ・COPY_ONLYバックアップをFへ配置した。今回の接続先と配置は `F:/Seamless/pr17/sql-environment.json` に記録する。11月4日の試験DBは削除済みである。CLI連携の追加DBと子ビルドも `SEAMLESS_TEST_DATA_ROOT` 配下を使う。

GUIの実画面試験は、`BENCHMARK_DYNAMIC_APP_PATH` に実行するアプリの絶対パスを指定する。`BENCHMARK_DYNAMIC_GUI_MODE=IsolatedDesktop` を設定すると、`Benchmark.Dynamic.Tests/Gui` から `tools/testing/Invoke-IsolatedGuiCheck.ps1` を呼ぶ。専用Win32デスクトップ上でUI AutomationのInvoke・Value・ScrollItemパターンを使い、起動、シード再現、停止、同一シードの再実行、展開コードの可視表示を検査する。保存DBの問い合わせ・値・比較結果・計測した4実装・ALC解放と、画面に表示した元ソースも照合する。ウィンドウ描画はPrintWindowでPNGへ保存する。モード未指定の場合はAppiumの接続先を `BENCHMARK_DYNAMIC_APPIUM_SERVER` で指定できる。内部API、画面描画、実OS入力の確認は別々に記録する。

アプリの履歴DBを配置するフォルダーは `SEAMLESS_BENCHMARK_DATA_ROOT` で指定できる。隔離GUI試験では結果ディレクトリ配下の `profile` を指定し、アプリの実行パス、生成時刻、DLLのSHA-256、デスクトップ名と工程別の画面画像を保存する。

ローカルの比較検証は子プロセスを含む共通の最大8論理 CPU を守り、[実行規約](../AGENTS.md)に従う。隔離する成果物・検証 DB・ログは `F:/Seamless/` 以下で実行ごとに分ける。

監査対象のベンチマークDLLはInfrastructure.Testsのビルドが出力する `AuditedBenchmarkPaths.txt` から解決する。ScalableのTsavorite試験はログ容量の設定を維持し、実ストアと同じ予約会計でoverflow pool・管理配列・alignmentを含む有限予算を確保する。

## 旧テストの移行記録と再照合

[移行台帳](refactoring-designs/20261104-test-migration.json)に移行元598ファイルの対応・ハッシュ（検証済み595、廃止3）、移行前の2,250ケースと移動先の対応を保存している。2026年11月4日時点の結果は欠落・未検証ともに0件。移行時の手順と集計の詳細は Git の `794a9be95` で参照できる。


2026年11月17日のプロジェクト統合で移した357ファイルの対応とハッシュは、`git show 5ccab4a84:Document/refactoring-designs/20261117-project-migration.json` で確認できる。現在のプロジェクト一覧は `All.slnx` を参照する。
既存の記録を再照合するには `tools/testing/audit_retired_test_coverage.py` の `--logs` に記録の親フォルダー、`--checks` に対象フォルダー名を列挙する。各フォルダーの `receipt.json` は合格が必要。同じフォルダー内で TRX のテスト名と結果 JSONL の ID が完全一致する記録は、再実行分を含めて一度だけ数える。合格記録があれば合格1件とし、メソッド別の件数は構成間の最大値を使う。欠落や合格件数の不足があれば終了コードは1。同じメソッドの引数ごとの同一性は検証しない。
