# 製品MVCCの代表測定

実行プロジェクトは `Benchmark/Experiments/Experiments.csproj`。`-p:ExperimentMode=ProductTransactions` でこの用途を選び、従来の引数を `--` の後へ渡す。データと報告書はFへ配置する。

中間ValueTupleとGroupJoinの比較は`TestSeamless/Invoke-FlinqCarrierComparison.ps1`を使う。旧版と改善版のF上の保存ソースを、同じ`Program.cs`、`Program.OrderedComparison.cs`、`OrderedComparisonQueries.cs`でReleaseビルドし、両方のmanifestを渡す。DBのMemory／Storageとworker上限1／4、配列・List・Tsavorite・Persistedを4,096／16,384行で比較する。Spill用のセルは16,384行で親予算を18MiBにする。

```powershell
& .\TestSeamless\Invoke-FlinqCarrierComparison.ps1 -BeforeSource $before -BeforeManifest $beforeManifest -AfterSource $after -AfterManifest $afterManifest -LogRoot $logRoot
```

`-Smoke`はDBと配列の各一条件。`-Cells`には再実行するセル番号を指定できる。全実行では旧版・改善版・通常LINQの実行順を巡回し、各queryの10反復と保持量を分けて記録する。値や寿命が一致しない旧版の形、Spill条件の資源上限到達は、個別のreport.jsonのUnavailableへ記録する。summary.csvには検証できた標本だけを載せる。

`-IsolatedQuery CarrierJoinOnly -Cells 0,2,3`は4,096行のDB条件で匿名複合キーJoinだけを実行する。`-IsolatedQuery JoinMultipleOnly`はJoin後2段整列だけを実行する。いずれも同じfixtureで旧版・改善版をビルドし、`-Cells`でDB条件を指定する。

`--carrier-comparison <Fのデータルート> <Fのreport.json> <source SHA-256> 16384 Memory 4 FLinq 5 GroupJoinSpill` は、親予算18 MiB、ページ16 KiBでGroupJoinの件数取得と一致列の所有化を測る。FLinqは各形状で実際の一時領域予約を要求し、所有した一致列の内容と同じ内側groupの共有を取引確定後に照合する。通常LINQの対照は同じ条件で `Linq` を指定する。

`--client-results <Fのデータルート> <Fのreport.json> <source SHA-256> 16384 RawBuffered` は、同じ型付きNativeフレームをメモリ上の入力から読む。4,096／16,384行で `Stream`、`Memory`、`Persisted`、`Raw`、`RawBuffered`、`RawValidated` を指定できる。受信と保存の完了まで、再列挙の初行と完了まで、managed割当、作業予算、一時ファイル容量を別々に記録する。バッファ付きの2経路は64 KiBを予算に計上する。 `RawValidated` は保存前にNativeの型付き検査を行い、切り詰めた行の拒否も確認する。保持経路は受信元を閉じてから行順と値を2回照合し、全ファイルと予約が解放されることを確かめる。

Joinの処理区間を観察するときは`TestSeamless/Invoke-FlinqJoinSampling.ps1 -Source $after -Manifest $afterManifest -LogRoot $traceRoot`を使う。別プロセスの.NETスタック標本を採る。待機を含むスレッド時間の推定であり、通常の時間比較とは別に扱う。`-AnalyzeOnly`は保存済みの変換済みトレースから処理区間を集計する。

Join・整列の追加経路の比較は`TestSeamless/Invoke-MvccOrderedComparison.ps1`を使う。既定はRelease、4,096/16,384行、Memory/Storage、query worker上限1/4、FLinq/通常LINQ、各形状2回warmup後10反復。Join結果は入力と同じ件数に抑える。恒等キーのJoin整列、途中投影を含む複数整列Join、GroupBy集計の恒等キー整列、groupを返す複数整列を比較する。通常LINQは同じ版付きRowsをIEnumerableとして読む。取引はOptimisticで、クエリ同士は同時実行しない。worker上限は一クエリ内部の設定である。

```powershell
& .\TestSeamless\Invoke-MvccOrderedComparison.ps1 `
    -TaskRoot 'F:\Seamless\ordered-comparison' `
    -LogRoot 'F:\CodexTemp\Seamless\ordered-comparison'
```

完了後は`TestSeamless/Test-MvccOrderedComparison.ps1 -LogRoot 'F:\CodexTemp\Seamless\ordered-comparison'`で全16条件・640標本、結果/入力/生成コードのhash、強制ビルド、CPU/予算の返却を監査し、JSONとCSVの中央値表を出力する。

実装前後の時間を比較する場合は、異なるFの個別TaskRoot/LogRootでそれぞれ上の16条件を保存した後、`Invoke-MvccOrderedRevisionComparison.ps1 -BaselineLogRoot ... -CandidateLogRoot ... -LogRoot ...`を使う。保存済みのDLLを再ビルドせず、同じ行数/保存方式/workerの中で旧FLinq・新FLinq・旧LINQ・新LINQを巡回する。全32プロセス・1,280標本・128メモリ観測を別のFのLogRootへ残し、`Test-MvccOrderedRevisionComparison.ps1 -LogRoot ...`で監査する。旧版は保存snapshotと照合し、新版は現在の入力とも照合する。全runtime DLLと生成物のhashも確認する。異なる測定日時の中央値だけを比べるより同居負荷の変動を抑える方法だが、OSの実時間スケジューリングの揺れを除去するものではない。

各条件/flavorを別プロセスで逐次実行し、flavorの実行順と反復内のquery順を巡回する。TieredCompilation=0、ログに収まるwarm状態。初期投入・取引開始/enlist/Commit・結果照合を時間とmanaged割当から除く。各出力の全要素とgroup内順序を通常LINQの期待値へ照合し、取引終了後のgroup寿命、CPU枠と親予算の返却も確認する。予備検証は`-Configuration Debug -Repeats 3 -Smoke`で4,096行/Memory/worker1の2方式だけを実行する。

予算ピークは実メモリ量とは異なる。測定専用コードが、処理の動いていないcaller所有の親ResourceBudgetの非公開peakカウンターだけを現在値へ戻す。予約の現在値・上限・製品APIは変更しない。通常LINQのLookup/整列/結果は共有予算へ登録されないため、予約量が小さいことを実使用メモリが小さい根拠にしない。managed割当は全workerを含むプロセス全体の増分。GC後の結果保持量とOS private bytes/working setは時間標本と別の観測で、結果をKeepAliveする。OS値はDB/runtime/cacheも含み、各queryの厳密なピークではない。累積プロセスピークも個別queryへ帰属させない。DB親予算64MiB・ログ上限4MiB・索引64KiBで、行データを64MiB確保する設定ではない。

同条件の製品比較には`Invoke-MvccComparison.ps1`を使う。通常nativeは`Set<int,Row>`、取引側は同じint/Rowを持つ`TransactionRows`とし、Auto符号化、主索引2MiB、ページ64KiB、ログ上限32MiBを揃える。DB側の`IndexSize`はbucket数なので32,768を渡す。`SharedStoreOptions`で既存StoreのFixed growthを指定し、ログ上限の自動拡大を止める。既定のDB設定は変更しない。保持履歴24MiB、metadata等も含む親予算128MiBで、行データを128MiB確保する指定ではない。

runnerはオフラインの復元を使う。Garnet 2.2.5と推移依存を含むパッケージは`LogRoot/packages`の隔離キャッシュへ事前に用意する。新しいTaskRootで既存の自分のLogRootを再利用すれば、揃っているキャッシュを利用できる。ビルド結果や各実行のmanifestは固有のartifactディレクトリに保存し、比較用の固定ビルドは`comparison-build.json`で照合する。

```powershell
& .\TestSeamless\Invoke-MvccComparison.ps1 `
    -TaskRoot 'F:\Seamless\comparison' `
    -LogRoot 'F:\CodexTemp\Seamless\comparison' `
    -Rows 10000 -StorageMode Memory -OperationsPerWorker 64 -Stage all
# 同じTaskRoot/LogRootで、残る保存方式と行数には-UseExistingBuildを指定する。
```

1万/10万行×Memory/Storageを各5反復する。1万行では古い読取専用snapshotを保持した8版条件も測る。Where付きCount、Sum、64群のGroupBy、64キーを外側に持つJoinを、通常native/取引それぞれのFLinqとBCL LINQで比較する。1版条件には取引開始・commit・disposeを含むEndToEndもある。古いsnapshotは開始済みのKernelだけを測る。生成コードでは比較メソッド自身の展開とnativeの`.Iterate`を検査する。

独立取引の同時数1/2/4/8、読取100/95/50%、一様/1%集中をExclusive/Optimisticで交互に実行し、自動再試行せず成功した更新だけを独立モデルと照合する。クエリ内worker上限1/2/4/8とは別の軸である。worker指定は取引クエリの上限で、実際のworker数やnative側の並列方式と同じとは限らない。取引本体の重なりはBegin後からCommit前までの読取・変更準備区間で数える。RNG・標本・モデル更新などのハーネス費用も混在取引の時間に含まれる。

4件の実行結果を`Rows`、`Storage`、`Result`の配列として`matrix-results.json`へ保存し、同じLogRootの`comparison-build.json`とともに監査する。

```powershell
& .\TestSeamless\Test-MvccComparison.ps1 `
    -MatrixFile 'F:\CodexTemp\Seamless\comparison\matrix-results.json' `
    -OutputFile 'F:\CodexTemp\Seamless\comparison\comparison-audit.json'
```

監査はterminal receipt、ソース/生成コード/DLLのhash、全条件・反復・巡回順序、独立した期待値、成功/競合件数、資源・CPU返却を確認し、中央値を出力する。測定後に別作業で実行入力が変わった場合、通常は拒否する。`-FrozenInputs`を明示すれば測定したsnapshotを監査し、現在入力との差をhash付きで列挙する。この結果を現在の作業ツリーの性能とは呼ばない。新しい実行入力の性能を確認するには新規snapshotをビルドする。

この比較はログに収まるデータのウォーム測定である。5回のquery標本を安定したtail分布とは呼ばない。プロセスのmanaged割当、Storeの予約量、累積ピークworking setは別の指標とし、終了後のファイル長も測定中のピーク・物理ディスク割当と区別する。native内部の既存私有lookupに同じ共有予算が適用されない箇所もあり、全資源の上限が同一とは主張しない。

保存方式は`-StorageMode Memory|Storage`で選択する（既定Memory）。`-OperationsPerWorker`は8～4096、既定128。結果v2には保存方式と取引数を記録する。Storageは新規の私有領域に業務WALを作り、終了後の再オープンでも行数と総和を照合し、その所要時間を別レコードへ記録する。小規模確認は`-Rows 256 -StorageMode Storage -OperationsPerWorker 8`を使う。通常終了からの再オープンであり、プロセス強制終了の試験とは区別する。

`TestSeamless/Invoke-MvccCrash.ps1 -TaskRoot ... -LogRoot ...`は別の64行試験で、commitが返った直後に`Environment.Exit(73)`でfinally/Dispose/checkpointを通さず終了する。次の独立プロセスがWALから全キー・値を復元することを照合する。writerの73は期待した終了コードとして記録し、readerの正常終了と値の照合を全体成功の条件にする。確定途中の各障害点、電源断、Gatewayを網羅した試験ではない。

製品の生成DB、共通TransactionCoordinator、版付きTsavorite、FLinqをそのまま使う測定入口。採用試験用の`TransactionModes`とは別の結果形式を使う。Memory、Exclusive/Optimistic、query worker上限1/4、100%の全走査、点操作の同時取引1/4、読取95%/50%、一様/1%集中を扱う。各点操作セルはworker当たり128取引、3反復で、競合の業務再試行を行わない。既定1万行、代表条件10万行までに制限する。

通常LINQ/native FLinqの全走査、並列Count、分割GroupBy/Joinの値を照合する。初期データは4,096行ずつ投入し、投入後の共通checkpointから測定する。10万行分の依存を一つの取引に抱えるためにmetadata予算を増やさない。成功処理量、成功時p50/p95/p99、競合、割当、共通資源ピークとCPU利用数をJSONへ残す。成功した更新総数と保存値の総和も各セルで照合し、照合の時間・割当は点操作の測定から除く。各点操作セル後の共通checkpointで回収し、短いセルの結果を長期保持時の成績とは呼ばない。JIT・ページキャッシュ・同居処理の影響を含む測定であり、Gateway、Persistent、障害復旧、長期運転の全体受入を代替しない。

```powershell
& .\TestSeamless\Invoke-MvccProbe.ps1 `
    -TaskRoot 'F:\Seamless\MvccImplementation\my-run' `
    -LogRoot 'F:\CodexTemp\Seamless\MvccImplementation\my-run' `
    -Rows 100000
```

runnerはFの隔離snapshotをReleaseビルドし、生成コードのnative走査・Count分割・GroupBy/Join接続を検査してから、共通8論理CPU以内で実行する。Fの個別領域に実データと結果、source/生成コードのhash、PID・生成時刻・affinityとログを残す。巨大な全件複製やOSキャッシュの消去は行わない。Debug/Releaseの正確性回帰は`Invoke-MvccValidation.ps1`で別途実行する。

`TestSeamless/Invoke-MvccEndurance.ps1 -TaskRoot ... -LogRoot ... -Cycles 32`は、Memory/Storageそれぞれ256行で反復する独立した検証入口。各周期で古い読取りを保持したまま4つの更新取引を準備し、別行の更新をworker当たり8回確定する。更新後にも古い全行・FLinq Count/Sum/GroupBy/Joinを照合し、新しい取引は独立した256要素の期待値モデルと照合する。業務処理を自動再実行しない。各周期で共通の履歴回収と保存を通し、Storageは8周期ごとと最後に再オープンする。

周期数は1～512、既定32。`-Configuration Debug`も指定できる。Dに専用データ、Fにソース/生成コードhash・実行receipt・各周期の資源/CPU・成功更新数・所要時間を記録する。現在値と旧値、反復回収、再オープンの整合性を確認する有限回の試験であり、無期限の連続運転やGatewayの長期運転、性能受入の完了とは扱わない。

行数は256のまま、共有メモリ予算は32MiBとする。Tsavoriteの既存の固定配列と、再オープン時に新旧allocatorが重なる費用を計上するためであり、32MiBの行データを確保する指定ではない。履歴保持とmetadataの個別上限は維持する。予約量と実メモリの違い、nativeの固定費は実装設計書の資源会計を参照する。

`-Workload Churn`を指定すると、同じキーについて更新・削除・再挿入を3周期で繰り返す。削除状態も独立して確定・回収・保存する。存在フラグを持つ256要素の独立モデルと、全行・点検索・Count/Sum・各group・欠けた外側キーを持つJoinを比較し、更新中の古い読取りも変更前の結果を保持することを確認する。

ChurnのStorageは8周期ごとの共通checkpoint後と最後に、その時点までの結果台帳を明示的に忘却する。忘却前のCommitted、忘却後と再起動後のUnknown、業務行の保持、台帳予約の減少を検証する。既定`-Workload Update`は結果を保持する。JSON v2にはWorkload、更新/削除/再挿入数、存在行数、回収の呼出し所要時間、忘却位置と前後の予約値、最終再起動後の状態を記録する。予約値はプロセスの実メモリ量と区別する。回収の内訳は共通Coordinatorから直接取得したReclaimDrainMilliseconds（受付から物理処理開始まで）、ReclaimPhysicalMilliseconds（物理回収・保存・再取得・共通後始末）、ReclaimInternalMilliseconds（両者の合計）を記録する。ReclaimMillisecondsは呼出し側で測る全体時間として残す。ReclaimSequenceは運転世代内の番号で、再オープンで新しいdomainになれば再び初期値から始まる。待機時間はTask開始待ちと開始前の準備を含み、CPU時間とは区別する。

```powershell
& .\TestSeamless\Invoke-MvccEndurance.ps1 `
    -TaskRoot 'F:\Seamless\MvccImplementation\churn' `
    -LogRoot 'F:\CodexTemp\Seamless\MvccImplementation\churn' `
    -Workload Churn -Cycles 512 -Configuration Release
```

## クライアントの結果保持

`--client-results <data-root> <report.json> <source-sha256> <4096|16384> <mode>` は、同じNative行フレームを逐次消費、型付きメモリ、Persisted、フレーム直接保存、Tsavoriteで比較する。modeは `Stream`、`Memory`、`Persisted`、`Raw`、`RawBuffered`、`RawValidated`、`Adaptive`、`TsavoriteMemory`、`TsavoriteTemporary`。Adaptiveは検査済みのフレームを128 KiBでファイルへ移す。Tsavoriteは受信序数をキーとする辞書に保存し、再生時は序数順に点取得する。この比較は事前生成したMemoryStream上で実行する。

`--client-result-socket <data-root> <report.json> <source-sha256>` は、ループバックの実ソケットで、メモリ保持と途中の一時ファイル移行を確認する。正常時は接続終了後に2回読み直し、途中で列挙を終えてからの再読込、重複した列挙の拒否、結果破棄時の予約返却を照合する。切断・取消・不正な行・予算不足では、完了を返さず予約とファイルを解放する。

`--client-result-socket-comparison <data-root> <report.json> <source-sha256> <4096|16384> <mode>` は、同じフレーム列を実ソケットで送って受信時間と接続終了後の再生時間を別に計測する。modeは `Stream`、`TypedMemory`、`Persisted`、`RawMemory`、`Adaptive`。Adaptiveでは検査済みのフレームを128 KiBの保持閾値でファイルへ移す。保持経路は再生を2回照合し、破棄時の予算返却を確認する。

クライアント結果保持の各コマンドのデータとレポートは F 上の絶対パスを指定する。`Invoke-MvccValidation.ps1` の `-TaskRoot` と `-LogRoot` も F を指定し、ビルド後のDLLを `Invoke-LocalProcess.ps1` で実行する。
## 製品取引の一時変更集合を2ファイルにする試験

`Benchmark/Experiments/Experiments.csproj` を Release の `-p:ExperimentMode=ProductSpill` でビルドする。試験用の `ProductSpill.dll --product-spill <data-root> <report.json>` を `TestSeamless/Invoke-LocalProcess.ps1` から実行する。ストレージ付きSharedV2、Optimistic、CanonicalV1、Tsavoriteの製品コンテナを使う。現在の計測コマンドは製品の2ファイル方式を使用する。以下の4ファイル方式の測定値は一本化前の比較記録。メモリ内の変更集合、製品での保存点のスナップショット、WAL、Tsavoriteの反映・復旧は共通経路を使う。

1,024キーの確定、全体取消、後半を保存点まで戻して確定、同じ32キーを繰り返し更新して後半を戻して確定を測る。削除と更新は範囲操作でまとめる。比較用の取引メモリ上限は4 KiBとして、32キーの負荷を含めてディスク退避を通るようにする。準備・保存点復元・確定または取消・全体の時間を記録する。各負荷で2取引をウォームアップし、6取引ずつ4反復する。消したキーの補充、確定後の全行・全キー照合は計測外。

復旧試験では `--product-spill-crash <private|durable|installed> <data-root> <write.json>` を新規のデータディレクトリで起動する。シードの1,024行をチェックポイントに保存し、一時変更中、WAL同期後のTsavorite反映前、確定が呼び出し元へ戻った直後のいずれかで終了コード73により終了する。再起動は同じデータルートで `--product-spill-crash <read-private|read-durable|read-installed> <data-root> <read.json>` を実行する。WAL同期前の終了では元の1,024行、同期後の終了では削除を反映した896行を件数・内容・キー検索で検査する。保存点の復元に使う一時ファイルは復旧の入力に含まれない。停止試験はプロセス終了を対象とする。

復旧試験では、書き込み側が実際に2ファイルへ退避したことを検査する。

2026-12-18、Windows、Release、最大8論理CPUで、製品経路の32標本・192取引と異常終了後の6回の再起動が合格した。事前の検査で全負荷の退避実体が4本／2本であることと、正常終了・再起動後に一時ファイルが残っていないことを確認した。変更集合を直接使った検査でも、索引拡張前の保存点への巻き戻しと、同じ保存点の再利用を照合した。

| 負荷 | 全体 4ファイル | 全体 2ファイル | 保存点復元のみ 4 / 2ファイル |
| --- | ---: | ---: | ---: |
| 1,024キーの確定 | 209.22 ms | 190.40 ms | — |
| 1,024キーの全体取消 | 132.45 ms | 89.25 ms | — |
| 1,024キーの保存点復元後に確定 | 1,154.48 ms | 728.50 ms | 126.31 / 68.45 ms |
| 同じ32キーの保存点復元後に確定 | 957.04 ms | 514.90 ms | 8.11 / 2.87 ms |

各セルは、6取引ごとの平均を4反復した中央値。通常確定の準備は93.67 → 65.48 ms、確定工程は116.09 → 124.92 msだった。保存点付きの時間差には、製品が保存点や文単位の保存点のために作る変更集合のコピーも含む。通常のメモリ上限64 MiBで退避が起きない取引への性能効果、並行書き込み、別のOS、電源断は未評価。これは一本化前の比較記録。[製品経路の測定値](../../../bin/product-change-set-20261218-verified/measurement.json)

### 既定64 MiBでの単独・並行書き込み

同じ `ProductSpill.dll` を `--product-spill-default-budget <data-root> <report.json>` で実行する。`data-root` には空のディレクトリを指定する。SharedV2、Optimistic、ストレージ付きTsavoriteを使用し、取引メモリ上限は製品既定の64 MiBとする。製品のcodecによるキー・行の符号化長と変更集合の課金式を使い、1取引あたり約8・62・76 MiBに当たる3種類の一括挿入を用意する。挿入後に実際の退避ファイル数と予算課金の差分を観測する。並行条件では同じDBの同じ表に2取引を開き、互いに重複しないキー範囲を挿入する。2取引が準備を終えたことを確認してから確定を許可する。

通常のWAL上限は1フレーム4 MiBで、変更集合の64 MiBとは独立している。大きい2条件については4 MiBのまま確定を試し、`ResourceLimit` で取り消されることと、可視行が増えないことを確認する。そのうえで、同じ楽観的取引経路のまま、専用DBだけWALフレーム上限を32 MiBに設定して実際の確定を比較する。既定のWAL制限を変更したときの結果は別に扱う。

WALの上限確認は各負荷で1回、確定計測は1回のウォームアップと3回の測定を行う。準備と確定の壁時計時間、各取引の時間と結果、確定前の共有メモリと一時ストレージの課金差分、退避ファイル数を保存する。測定用DBのTsavoriteログメモリは256 MiB、DB共有メモリ上限は768 MiBとし、一時変更集合の上限とは別に設定する。計測後に同じ製品取引経路で投入した全キーを点検索し、確定後の行と値、または取り消し後の不在を照合する。

2026-12-18、Windows・Release・最大8論理CPU。下表は2方式のバッチ全体の時間を各3反復した中央値。並行は2取引とも完了するまで。近傍と退避ありの確定比較には32 MiBの試験用WALを使った。

| 1取引の負荷 | 書き込み | WAL | 現行4ファイル版 | 試作2ファイル版 |
| --- | --- | ---: | ---: | ---: |
| 327行、8.02 MiB相当、退避なし | 単独 | 4 MiB | 137 ms | 120 ms |
| 327行、8.02 MiB相当、退避なし | 2取引並行 | 4 MiB | 216 ms | 181 ms |
| 2,309行、62.02 MiB相当、退避なし | 単独 | 32 MiB | 305 ms | 353 ms |
| 2,309行、62.02 MiB相当、退避なし | 2取引並行 | 32 MiB | 679 ms | 826 ms |
| 2,823行、76.02 MiB相当、退避あり | 単独 | 32 MiB | 912 ms | 975 ms |
| 2,823行、76.02 MiB相当、退避あり | 2取引並行 | 32 MiB | 2,359 ms | 4,688 ms |

退避なしの両負荷は両方式とも一時ファイル0本で、準備完了時の共有メモリ課金差分も一致した。退避ありの単独では4本／2本、並行では8本／4本。一時ストレージの課金は単独で約19.16／19.24 MiB、並行で約38.31／38.48 MiBだった。実際に退避が発生した並行確定では、試作の準備中央値が453 → 349 msに短縮した。全体で試作が速かったのは対応する3反復中2回で、各方式に28.58秒と31.73秒の遅い反復が各1回あった。確定全体の優位を判断できるだけの再現性は得られていない。

既定4 MiBのWALでは、近傍・退避ありの単独と並行の計12取引がすべて資源上限で取り消された。退避ありの取り消し完了までの観測値は単独525 → 351 ms、並行630 → 468 msで、各方式・条件につき1反復。既定変更の根拠にはせず、退避後の準備費用の観測として扱う。[生データ](../../../bin/product-spill-64m-20261218-verified/measurement.json)

最終実行は確定計測36バッチ・54取引、ウォームアップ18取引、上限確認12取引を完走した。確定後の値、WALの上限による取り消し後の不在、一時ファイルの解放を確認した。最初の試行は後処理の進捗が確認できず中断し、点検索による検証と上記のログメモリ設定で再実行した。当時は既定変更を保留した。

### 既定64 MiB・4 MiBで退避から保存点へ戻す取引

`ProductSpill.dll --product-spill-savepoint-budget <data-root> <report.json>` を `TestSeamless/Invoke-LocalProcess.ps1` から実行する。既定の取引上限64 MiBとWALフレーム上限4 MiBを使用する。同じ表に327行を挿入して保存点を置き、追加の2,496行を挿入してディスクへ退避した後、保存点へ戻して327行だけ確定する。退避しなければ、途中の2,823行の変更集合は約76 MiB相当になる。

単独と同じDBへの2取引並行を計測する。並行時はキー範囲を分け、両取引が退避してから保存点復元を、両取引の復元後に確定を許可する。各並行度で1回のウォームアップと6回の計測を行う。退避までの準備、保存点復元、確定の壁時計時間を分けて測る。ファイル数と一時ストレージの課金の確認は計測区間から外す。

復元前に1取引あたり2本、復元後に0本となり、一時ストレージの課金が開始前に戻ることを確かめる。確定後にTsavoriteで残す行と消す行の全キーを照合し、実際のWALを製品のデコーダーで読んでLSN・取引ID・行数・値を照合する。製品の保存点は保持したスナップショットを取り直してから大きい変更集合を破棄する。

2026-12-19、Windows・Release・最大8論理CPU。同じ実行ファイルで新規DBを使って2回完走した。両実行で計測48バッチ・72取引が合格。ウォームアップを含めた84個のWALフレームはすべて327行・2,168,401 Bだった。Tsavoriteには保存点前の327行だけが残り、後から加えた2,496行は全キーが不在だった。保存点復元の直前に観測した一時ストレージ課金は、1取引あたり現行20,088,064 B、試作20,176,125 B。

| 書き込み | 全体の中央値 4ファイル | 全体の中央値 2ファイル | 対応差の中央値 2−4 | 2ファイルの短い組 |
| --- | ---: | ---: | ---: | ---: |
| 単独 | 829.34 ms | 1,029.97 ms | −7.59 ms | 6/12 |
| 2取引並行 | 1,556.52 ms | 1,115.67 ms | −295.40 ms | 8/12 |

全体の中央値は各方式の全12標本から取り、対応差は同じ実行・反復内の差を取ってから集計した。並行では両取引の完了までを1標本とする。並行の対応差は準備−269.86 ms、保存点復元+0.24 ms、確定+36.19 ms。両実行とも並行の全体中央値は2ファイル側で短かったが、個々の反復には数秒以上の差もあった。主な差は退避までの準備にあった。単独の計測では安定した短縮を確認できず、その後の利用者決定で2ファイル方式を既定にした。[初回データ](../../../bin/product-spill-savepoint-20261219/measurement.json)・[再実行データ](../../../bin/product-spill-savepoint-20261219/measurement-repeat.json)
