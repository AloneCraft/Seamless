# 標準ビューの実計画と全件取得の比較

## 専用DB「校正確認用」

`New-Comparison calibration-fixture calibration-fixture-任意の連番` と生成先の `Run.ps1` で、専用SQL Serverに比較DBを用意し、通常のビュー取り込みと全件取得を実行する。試験名は英小文字・数字・ハイフンを使う。作成前に専用ポートとCPU・メモリ条件を確認し、再実行時はDBの所有マーカー、ファイル名、入力版、行数を照合する。読み取りトランザクションに必要なスナップショット分離は比較DBで有効にする。

入力定義は `calibration-database.sql`、候補IDと照合条件は `calibration-cases.json`。試行0を除いた8回を集計するには、終了記録に対応した `measurements.txt` を `calibration_fixture_report.py <measurements.txt> <summary.json>` に渡す。未実行、計時の欠落、全行不一致は集計に表示される。

整数の内結合条件を右表の入力へ移す対照は `calibration-product` で生成する。現在のReleaseから Database.dll、Runtime.dll、Seamless.FLinq.Generator.dll、Garnet.common.dll、Tsavorite.core.dll、Tsavorite.devices.AzureStorageDevice.dll を生成先の `product` に固定し、SHA-256を `product.sha256` に記録する。専用枠で無効・有効・有効再試行・無効再試行の順に、選択率を変えた3ビューの全結果を照合する。出力された生成式の条件位置と、同じビルドの無効時の経過時間を採否に使う。

主キー探索は同じ固定方法で `calibration-lookup`（左外部結合）、`calibration-inner-lookup`（内結合と出力条件）、`calibration-physical-lookup`（外側基表そのものが64・8,192・32,768行）を選べる。定常試行後に別実行で採る `*.lookup-routes.json` と走査計器を確認し、スイッチが入っていても実経路が得られなかった試行を探索ありとして集計しない。テスト用ランチャーが生成時にコピーした `calibration-database.sql` を試験入力の正本とする。

通常選択の対照は `calibration-automatic-lookup` を指定する。既存の固定ハッシュ・固定主キー探索に加え、`DatabaseJoinBenchmark.Calibrate` が同じクエリの固定方式を2ブロック測り、全値・出現回数・順序が一致して両方の実行順で短縮を再現した場合に、同じDBインスタンスに計測値を登録する。以後は追加走査なしで通常の `DatabaseQuery.Execute` が利用できる。管理済み件数・常駐区分・ストア世代・実行条件が前回と一致する単純基表の内結合を対象とする。直近の計測に使った版とID、選択と実経路は `*.calibration-trials.json` と `*.lookup-routes.json` に記録する。明示指定を優先し、書込み後は取り直す。

標準ビュー `Website.Suppliers` の左外部結合は `calibration-suppliers` で比較する。同じ既存配置・全列取得のまま、整数単一主キーとの等値結合だけを対象とする。NULLキー・不一致行をnullで補い、右が一意と証明できる結合をまたぐ左件数は追加走査せず取得する。定常経過と実経路は `calibration_fixture_report.py <比較のアームディレクトリ> <summary.json> --automatic --suppliers` で集計する。

相関 `COUNT(*)` の同一SQL比較は `calibration-correlated-count` を指定する。元のSQLと配置を固定し、結果の照合、本計時と別の方式記録、読込・待ちを集める。`calibration-dw-eligibility` はDW5世代の実目録から生成した無効・有効の式を比較する。`calibration-standard-regression` は同じ固定Releaseで標準145ビューの全値と出現回数を照合する。それぞれの開始前に専用ポート15468とWSLの排他を確認する。

`prepare.py calibration-standard-measure <新規の実行名>` は標準145ビューの定常測定を生成する。実行ディレクトリの `adopted-calibrations.json` に、採否と実行記録を確認した箇所をDB名、公開ビュー名、校正項目の順で指定する。項目は `ExpandedViewPredicate` または `JoinLookup:<実行記録のSite>`。両方式で同じ固定Releaseを使用し、基準側は校正を登録せず、選択側は指定箇所を現在の入力で計時前に校正する。初回を除く8試行、全結果照合、実行経路、マニフェストのSHA-256を保存する。集計では `--standard-baseline <結果のbaseline配下>`、`--standard-results <結果のselected配下>`、`--standard-roster <views.json>` を指定する。

優先2候補のマニフェストは `prepare_adopted_calibrations.py <実行ディレクトリ>/adopted-calibrations.json --suppliers <比較集計> --fiscal <DWの比較集計>` で生成できる。`--fiscal` は世代別の実行結果に応じて複数指定できる。全結果が一致し、同じ校正経路が反転ブロックでも短縮した箇所だけが入る。照合した集計ファイルとSHA-256、反映を見送った比較は隣接する `adopted-calibrations.evidence.json` に保存する。

標準測定には、近接試験に使ったReleaseのテスト出力一式を実行ディレクトリの `test-app` に保存し、`frozen-tests.sha256` に記録する。同じ固定DLLを使って定常測定を終えた後、専用SQL Serverの枠内で `Database.Query.Tests` を直列実行する。実行ログと `regression.trx` は `query-tests` 配下に保存する。テスト作業領域を分離し、リポジトリの参照は読み取り専用とする。 専用WSLでは `/var/opt/mssql/data` を `SEAMLESS_TEST_SQLSERVER_LINUX_DATA_DIRECTORY` に指定する。試験入口は `AdventureWorks2025` の実ファイル位置と指定先が一致した場合に限り、検証用DBを作成する。

全体回帰で標準14 DBのほかに必要な元DBは `AdventureWorks2016_EXT` と `TPC_C`。専用枠で欠けている元DBを復元する場合は、固定試験版の参照で `RestoreRegressionSource.cs` を単独の実行DLLにコンパイルする。標準比較用chrootの試験出力にDLLを置き、同じ `dotnet exec --runtimeconfig` と `--depsfile` を使って `RestoreRegressionSource.dll <DB名> <chrootから読めるバックアップの絶対パス>` を実行する。バックアップは既存の原本から隔離領域へコピーして使用する。ヘッダーでDB名と完全バックアップを照合し、専用Linuxの15468以外、既存の同名DB、該当しないバックアップは拒否する。復元と不足していた試験の確認は性能計測の終了後に行う。 標準比較に続けて復元する場合は、実行ディレクトリに `regression-backups.tsv` を用意し、DB名とWSLから読めるバックアップの絶対パスをタブで区切って1件ずつ記載する。復元DLLは `supplemental-restore/RestoreRegressionSource.dll` に配置する。標準145ビューの計時終了後、全体回帰の直前に処理し、コピーのハッシュと復元結果を `query-tests/restore-sources.log` に残す。

候補台帳と標準試行の既存の対応を `calibration_coverage.py <採否台帳> <view-plan-comparison-results> <coverage.json>` で集計する。専用の基準・追加試行をスプレッドシートへ渡すには、`calibration_sheet_data.py <output.json> --baseline <summary.json> --experiment <方式ごとのview集計.json>` を使う。入力ファイルは同じオプションを複数指定できる。

Windowsの作業ツリーからWSLで直接起動する比較用シェルにはLF改行が必要。専用DBの復元前に `python -B tools/testing/view-plan-comparison/test_shell_checkout.py` で、Gitのチェックアウト設定と手元のファイルの改行を確認できる。

復元ヘッダーの回帰テストは、復元DLLのコンパイル応答ファイルと同じ参照を使う。テスト用のコピーで `-main:RestoreRegressionSourceTests` と `RestoreRegressionSourceTests.cs` を加え、`-out:` をテストDLLに変更してコンパイルする。固定試験版のruntimeconfigを指定した `dotnet exec` で実行できる。テストはSQL Serverへ接続せず、バックアップ種別と位置の整数型、DB名、種別、位置、バックアップセット数を検証する。

専用WSL `SeamlessFactSql20261130`、専用SQL Server `127.0.0.1,15468` と凍結Releaseを使う。対象の正本は `bin/native-query-matrix-flinq-v1/sql2025-matrix-v1/acceptance-integrated-v2/accepted-versus-baseline.csv`。標準14 DBのうち、ビューを持つ13 DBが145ビューを提供する。WideWorldImportersDWは基表のみ。

## 再現

リポジトリのルートで実行する。各実験には未使用の名前を付ける。下の関数は比較用プログラムを凍結DLLと.NET 10の参照でコンパイルする。出力先の `Run.ps1` がメモリ監視と排他を取得し、1論理CPU、1 GiBのエンジン設定、各2 GiBの外部上限とスワップなしを設定する。SQL ServerとSeamlessDBの各試行は同じCPUを順番に使う。各ステージの終了を待って次へ進む。

```powershell
$folder='tools/testing/view-plan-comparison'
$repo=(Get-Location).Path
function New-Comparison([string]$stage,[string]$name) {
    & C:/Python314/python.exe -B "$folder/prepare.py" $stage $name
    if($LASTEXITCODE -ne 0){throw '試験版を生成できませんでした。'}
    $dir="$repo/bin/$name"
    $compiler='C:/Program Files/dotnet/sdk/10.0.404/Roslyn/bincore/csc.dll'
    $run=& ./TestSeamless/Invoke-LocalProcess.ps1 -Executable (Get-Command dotnet).Source -Arguments @($compiler,"@$dir/compile.rsp") -WorkingDirectory $repo -ArtifactDirectory "$dir/build" -MaxLogicalProcessors 1 -TimeoutSeconds 100
    if($run.Outcome -ne 'Passed'){throw 'コンパイルに失敗しました。'}
}
New-Comparison sql views-sql-repeat
& ./bin/views-sql-repeat/Run.ps1
New-Comparison native views-native-repeat
& ./bin/views-native-repeat/Run.ps1
New-Comparison paired views-paired-repeat
& ./bin/views-paired-repeat/Run.ps1
New-Comparison plans views-plans-repeat
& ./bin/views-plans-repeat/Run.ps1
New-Comparison costed views-cost-repeat
& "$folder/Validate-Calibration.ps1" -PairedRun views-paired-repeat -CostedRun views-cost-repeat
New-Comparison dw-graph views-dw-repeat
$leaf='linux-accepted-measure-AdventureWorksDW2016'
& C:/Python314/python.exe -B "$folder/dw_graph.py" bin/flinq-lookup-reuse/fiscal-push/db-views.cs "F:/Seamless/views-sql-repeat/$leaf" bin/views-dw-repeat/dw-graphs.json
& ./bin/views-dw-repeat/Run.ps1
$plans="F:/Seamless/views-plans-repeat/$leaf"
$sql="F:/Seamless/views-sql-repeat/$leaf"
New-Comparison sales views-sales-repeat
$views=(Get-Item "$plans/AdventureWorks2017/native-query-performance-*/sources/Queries/Views.cs").FullName
& C:/Python314/python.exe -B "$folder/sales_graph.py" $views "$sql/AdventureWorks2017/Sales.vSalesPerson/forced.sqlplan" bin/views-sales-repeat/sales-graph.json
& ./bin/views-sales-repeat/Run.ps1
New-Comparison sites views-sites-repeat
Copy-Item bin/views-cost-repeat/join-training.json bin/views-sites-repeat/join-training.json
& C:/Python314/python.exe -B "$folder/point_sites.py" $plans $sql bin/views-sites-repeat/point-sites.json
& ./bin/views-sites-repeat/Run.ps1
New-Comparison aligned views-aligned-repeat
& C:/Python314/python.exe -B "$folder/aligned_site.py" bin/views-dw-repeat/dw-graphs.json bin/views-sites-repeat/point-sites.json bin/views-aligned-repeat/point-sites.json
& ./bin/views-aligned-repeat/Run.ps1
& C:/Python314/python.exe -B "$folder/report.py" bin/views-sql-repeat/views.json $sql "F:/Seamless/views-native-repeat/$leaf" bin/views-repeat-report --paired "F:/Seamless/views-paired-repeat/$leaf" --costed "F:/Seamless/views-cost-repeat/$leaf" --evidence $plans --graphs "F:/Seamless/views-dw-repeat/$leaf" --io "F:/Seamless/views-sites-repeat/$leaf" --sales "F:/Seamless/views-sales-repeat/$leaf" --aligned "F:/Seamless/views-aligned-repeat/$leaf"
```

## 読み方

Sales.vSalesPerson の主比較は営業担当者から始め、既設の単一主キーを使える4箇所を指定する。追加索引の対照は同じ結合順で、住所・メール・電話の3表を対象にする。既存のクエリ内ハッシュ、3索引の構築を含む全件取得、構築済み索引での全件取得の順序を入れ替えて測る。追加索引は不変の試験データに対し、キーと行を保持するメモリ上の整列済み配列を作る。計時範囲内の構築回数・構築時間・予約バイトと、全列照合の結果を `sales-prefix.json` に保存する。予約バイトは実メモリ消費の観測値と区別する。

整数主キーの比較では、カタログと生成式から単一の整数主キーへの等値結合を抽出する。既存ハッシュを使う対照で呼出し方法を変える費用を確認し、直接固定、手動費用、実測費用の各選択を記録する。手動値の1と2は選択を誘導するための相対値である。実測費用は同じ表のハッシュ構築と64件までの探索で校正する。全行一致と各箇所で実際に選んだ経路は `site-comparisons.json` に保存する。中間行数に先頭表の件数を使った推定や、校正標本に含まれないキーの偏りは予測誤差になり得る。

方式が一致しなかった箇所では、独立した走査で照合回数・異なるキー数・NULL数・最多キーの頻度を取り、同じ費用式の件数だけを実測に替える。SQL Serverの実行行数は選択後に比較する。DW2016の商品カテゴリは、元の結合順に加え、SQLと結合順をそろえた場合にも、同じ呼出し方法のハッシュと既存主キー探索を比較する。`aligned-category.json` に実入力件数と各試行を保存する。

`outcomes.json` はビュー単位で重複を除いて数える。`verifiedDirectFasterInBothOrders` は順序反転の両側で組内差の中央値が短縮したビュー数である。計画の一部分を指定できた件数と、全演算が同じことを証明した件数を区別する。SQL Serverの実行CPUは一時プロシージャの最外側の実行統計、使用メモリは実計画に記録されたクエリメモリ許可の使用量である。SeamlessDBの割り当てはクエリ区間のGC割り当て、ワーキングセットは全行取得直後の観測値である。

- `SqlPlans.cs` は自然計画と固定後の実計画を同一データで採取する。固定時は接続内の一時ストアドプロシージャに `USE PLAN` を保持し、全列、値、出現回数を照合する。SQLを別の結合順へ変える実験にはこの比較の値を流用しない。
- `views.csv` の `concurrent_block_sql_ms` は現行SeamlessDBと同じ実行ブロックのSQL中央値。SQLの計時には転送と全列取得、SeamlessDBには通常の `DatabaseQuery.Execute` とアプリ内の全列取得を含む。時刻の初回、取り込み、検証、校正、詳細診断はそれぞれ別区間。
- `sql-operators.json` の各ノードに親と子の位置、演算、索引、キー、述語、出力列、実行行数と反復回数がある。SQLの自然対固定の判定と、SeamlessDB対SQLの一致判定は別欄。`native-storage.json` のバイト数は設定値。実読込・待ちは独立試行の `native-io.json` と対応付ける。
- `LineItemsCandidate.cs` はAdventureWorksDW2016の2ビューの原式を検証した上で、日付述語と7結合を組み替える。固定候補と現行を同じ生成DB・同じストア内の通常入口で交互に12組実行する。SQLと各方式を独立に全行照合する。`dw_graph.py` は5世代の `vDMPrep` のSQL実計画から結合木・外側・構築側を読み取り、元の13列の式を新しいタプル上の同じ列へ束縛する。型・元式・演算が期待に合わない場合は停止する。SQLの入れ子探索をハッシュ結合で実行する箇所や、広い行を保持する箇所は部分一致となる。
- `JoinCalibration.cs` は同じ表データの整数キーを投影した7結合の構築＋照合を独立に測る。手動値は1行当たり構築50 ns、照合30 ns、FiscalYear判定12 ns。実測版は2ブロックの各段中央値と述語費から候補を選ぶ。学習のキーは小さいため、大きな行のコピーや可視性判定の費用は予測しない。検証用の別生成時に `CostedLineItems.cs` が2候補を比べ、選択・校正ファイルのSHA-256・実行コードを保存する。既存製品の全ビュー共通の校正機能への統合は別項目。
- 校正による短縮は検証試行の中で判定する。2通りの実行順のどちらも固定が短縮し全列一致した場合に実測校正を検証する。片方だけ縮んだ場合は手動校正の到達性を確認する。`paired.json` に各観測値と組内差がある。差がばらつく場合は採用を保留する。

### 他の年度での日付絞り込みの再現

現行版の適用可否は、専用実行が保存した5世代のカタログ判定を `fiscal_predicate_report.py <生ログのルート> <集計JSON> --eligibility` で集計する。適用可能・条件不成立・証拠欠落を区別し、生成式と固定版の識別子を保存する。この判定に速度は含めず、全行取得の比較は `--automatic` で別に集計する。

日付条件だけの効果は `New-Comparison fiscal-predicate views-fiscal-predicate-only` と、その出力先の `Run.ps1` で比較する。5世代の同じストアで、元の7結合の順序、キー、2段の射影を維持し、外側の `FiscalYear` 条件だけを `DimDate` 入力へ移す。元の比較式と型変換をそのまま使う。2つの通常DB入口を実行順を反転しながら定常8組測り、SQL Serverの固定計画に対して両方式の全列と出現回数を照合する。対象となる元のビュー定義は凍結済み定義と照合し、形が変わっていたら試験を停止する。


上の `New-Comparison paired views-fiscal-training` と `New-Comparison costed views-fiscal-validation` で比較用DLLを作る。
専用枠の `RunDW.sh` のドライバー実行部にある `exit "$failures"` の直前で次を実行する。

```bash
source "$repo/tools/testing/view-plan-comparison/fiscal_family.sh"
fiscal_families "$repo/bin/views-fiscal-training" "$repo/bin/views-fiscal-validation" || failures=$((failures+1))
```

DW2017・2019・2022・2025の各DBで独立に訓練と検証を行う。各世代で元の2ビューの式をDB名前空間だけ正規化して照合する。日付からの結合順が共通でも、SQL Serverが顧客の結合にマージとソートを使う世代では、試作のハッシュ結合との差が残る。各DBの学習値・適用した計画・全行照合を `fiscal-training`、`fiscal-validation` に保存し、集計時にこれらを含む実験ルートを `--aligned` で渡す。

今回使った追加対照の順序と固定DLLは [実行スクリプト](../../../bin/view-aligned-category-r1/RunDW.sh) に記録した。初回の整数主キー比較で実行できなかったWideWorldImportersの2ビューは [個別実行](../../../bin/view-wwi-site-r1/RunDW.sh) で補った。初回ログと再試行ログを集計する場合は `report.py` に `--site-retry "F:/Seamless/view-wwi-site-r1/$leaf"` を加える。すでに全行照合できたビューと重複する再試行はエラーにする。最終的な比較入力は [SHA-256一覧](../../../bin/view-plan-comparison-results/benchmark-input-sha256.json)、各試行の終了記録は [実行ID一覧](../../../bin/view-plan-comparison-results/run-status.json) から引ける。
