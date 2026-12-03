# FactInternetSales 常駐全列走査のボックス化・割り当て調査

この調査では、通常のDB入口を使い、入れ子の復号と結果消費を型付きにしても残る割り当てを分けて実測した。文字列を除く割り当ては96.10～96.29 B/行で、大半は列挙時のデリゲートとトランザクション操作の管理オブジェクトだった。

## 実測条件

専用Linux環境でSQL ServerとSeamlessDBを順に実行した。各1論理CPU、エンジン予算各1 GiB、cgroup上限各2 GiB、スワップなし。SQL Serverは8 KiBページ、対象クラスタ化索引の初回試行前の常駐1,246ページ、全定常試行の物理読取りと先読みは0。SeamlessDBは対象表のログバッファ設定32 MiB、8 KiBページ、定常の確保21,520,384 B。診断の索引順走査ではページ要求と待ちが0。SQL Serverはクライアントの受信と全列読出し、SeamlessDBはアプリ内の通常生成DB入口・列挙・全列消費までを計時し、生成・初回・全行照合を分けた。

WALセグメント0はSLWAL002、形式2、ヘッダー・セクター各4,096 B、セグメント上限67,108,864 B。元Aと旧失敗コピーのヘッダーのSHA-256、CRC（保存・再計算とも f2f3ee23）、予約領域が一致した。保存カタログ 4f53978a… に対し旧固定生成DLLは 4768384a… を要求した。保存時と同じ生成経路によるDLLで 4f53978a… になり、元ストアの別コピー2つをWAL検証込みで再オープンした。[ヘッダー](../../bin/fact-boxing-rescan-v2/wal-header-inspection/stdout.log)・[失敗時の読取側](../../bin/fact-boxing-rescan-v2/catalog-probe-old-reader/stdout.log)・[再試験の終了記録](../../bin/fact-boxing-rescan-v2/fact-boxing-rescan-v2-attempt/receipt.json)

| 方式 | SQL Server経過中央値・範囲 ms | SeamlessDB経過中央値・範囲 ms | SeamlessDB CPU中央値・範囲 ms | SeamlessDB割り当て中央値・範囲 B |
| --- | ---: | ---: | ---: | ---: |
| 従来 | 248.884（227.481～520.911） | 214.086（184.281～297.197） | 210.109（182.239～293.861） | 86,991,808（86,991,488～86,992,568） |
| 入れ子の型付き復号 | 236.522（88.031～330.747） | 173.259（156.649～255.647） | 171.583（155.233～249.809） | 63,309,088（63,308,976～63,309,720） |
| 型付き全列消費 | 232.309（218.649～424.166） | 151.767（142.454～234.251） | 149.605（141.120～231.099） | 34,322,000（34,321,768～34,322,296） |
| 両方 | 282.675（237.052～415.560） | 153.108（130.782～214.945） | 151.348（129.164～212.506） | 10,639,628（10,639,424～10,640,288） |

2コピーで実行順を反転し、各方式は定常12試行。全8ブロックで60,398行・26列の値と出現回数を照合。SQL Serverのサーバー内計時は方式4のブロックでCPU44.5 ms・経過156.5 ms。取得完了時間との差に対して、伝送・受取り・クライアント処理・サーバー待ちの個別内訳は未取得。全試行と初回は [4方式の集計](../../bin/fact-boxing-rescan-v2/summary.json)、SQLサーバーCPUと計時境界は [SQLの集計](../../bin/fact-boxing-rescan-v2/sql-server-boundary.json)。

## 残存割り当て

方式4の工程別試行では、注文番号の文字列はキー側・行側それぞれ60,412件、各2,416,480 B。文字列を差し引いた同一試行の総量は5,815,448 Bと5,804,384 B（96.285と96.102 B/出力行）。ドライバーの型付き全列消費区間とチャンク格納・取出しの直接計器は0 B。復号時に型付き値をobjectで受け取るフォールバックは0回。残留の大半は走査の「その他」区間。[区間別の値](../../bin/fact-boxing-rescan-v2/phases/summary.json)

固定Runtimeの列挙子のILでは、行を進めるループにFuncのnewobjがあり、TransactionScope.EnterもAccessのnewobjを実行する。単体で測ったサイズはFuncが64 B、Accessが32 B。計器のMoveNext回数は成功60,398回と終端1回で、各1回とした計算では計5,798,304 B。既知の2種類の生成命令はいずれも参照型を生成する。非文字列の残量からこの計算値を引くと6,080～17,144 B。[実バイナリのILとサイズ実測](../../bin/fact-boxing-rescan-v2/alloc-size-verify/stdout.log)

同じ経路を8回走査したEventPipeの有効サンプルは799件。System.Stringが362件、行を進めるFuncが285件、TransactionScope.EnterのAccessが151件、生成DBのSchemaReader0が1件。対象値型のボックスはサンプルに現れなかった。サンプル数を実際のオブジェクト総数には使わない。最初の採取だけはUNIXソケットのパス長で失敗し、短い専用TMPDIRでトレース部分のみ再試行した。[割り当て型とスタック](../../bin/fact-boxing-rescan-v2/phases/trace-retry/trace-analysis/stdout.log)・[再試行の終了記録](../../bin/fact-boxing-rescan-v2/phases/trace-retry/fact-boxing-trace-v2-attempt/receipt.json)

## 格納キー復号だけを省く対照

別の固定対照Runtimeで、両経路の入力・走査順・チャンクの要素型と容量を固定し、対照と候補で格納キー復号だけを切り替えた。SQL Serverは格納キー有りブロック293.477 ms、省略ブロック211.548 ms。SeamlessDBは経過154.262→125.865 ms、CPU152.245→124.741 ms、割り当て10,639,752→8,223,416 B。経過は10/12組で短縮し、組内差の中央値−25.952 ms、−73.303～+69.496 ms。組内割り当て差の中央値−2,416,328 B。全行・全列・出現回数がSQL Serverと一致し、SeamlessDBの主キー列の順序ハッシュも両方式で一致した。両方式の診断ページ読込み0、SQL物理・先読み0。[キーだけを切り替えた全試行](../../bin/fact-boxing-rescan-v2/key/summary.json)

## 固定版と再現

計測用の変更は隔離したドライバーと診断に限る。製品への追加適用と、デリゲート・Accessの生成を省く効果は未検証。別の4論理CPU・表ログ128 MiBの標準比較では、FactInternetSalesの定常中央値がSQL Server 63.990 ms、SeamlessDB 71.082 msだった。[標準比較](../../bin/native-query-matrix-flinq-v1/sql2025-matrix-v1/comparison-nested-read-r3/current-summary/accepted-versus-baseline.csv)

以下のハッシュは4方式で使用したバイナリのSHA-256。

| バイナリ | SHA-256 |
| --- | --- |
| Runtime.dll | d14bc0f8493444a39fb4324512badc157568ee782310f00a6c1bd4b59e72efe0 |
| Database.dll | ddef02acde0407d5ead7b779b6417a6f1733c5df3178e163a1e0fa6d076db85b |
| Tsavorite.core.dll | 6f0650d4df2886bae0d0d6a1c521769b82e71e6cb969507616c0e9c6c1a6a4b0 |
| FactPhaseDriver.dll | 97269762f3e444d810f356ab8ad60bfb65138ba7c90c67667b41facfbb979c0e |

4方式のRuntimeとTsavorite coreは [DLL一式の指紋](../../bin/fact-boxing-rescan-v2/four-arm-identities.sha256)、工程診断は [指紋](../../bin/fact-boxing-rescan-v2/phases/phase-runtime.sha256)、キー復号のみの対照は [指紋](../../bin/fact-boxing-rescan-v2/key/key-runtime.sha256)。保存時の経路で再生成したDLLのSHA-256は d78b033d77c62b6420f75e8b560151314a9f5e04414453b6e08bf78aa2840dab。旧読取側のDatabase.dllと生成DLLは [旧読取の指紋](../../bin/fact-boxing-rescan-v2/catalog-probe-old-reader/stdout.log) の先頭に記録。

専用環境の起動入口は各 `RunScheduled.ps1`。実行済みの試行ディレクトリと所有記録は証拠として保全し、新規試行の入口では専用SQLポートの排他と親ジョブのPID・開始時刻を照合する。元ストアと比較用コピーのパスは [専用Linuxの起動スクリプト](../../bin/fact-boxing-rescan-v2/RunMatrix-FactComparison.sh) に記載。次のコマンドは保存済みのログを再集計する。ログ、ドライバー、トレースは計測ホストのローカル成果物として保存している。

```powershell
C:/Python314/python.exe -B bin/fact-boxing-rescan-v2/Summarize.py
C:/Python314/python.exe -B bin/fact-boxing-rescan-v2/SummarizeSqlBoundary.py
C:/Python314/python.exe -B bin/fact-boxing-rescan-v2/phases/Summarize.py
C:/Python314/python.exe -B bin/fact-boxing-rescan-v2/key/Summarize.py
```

## 列挙時の生成を一つずつ省く対照

同じ1論理CPU、エンジン各1 GiB、外部各2 GiB、スワップなし、8 KiBページで、SQL ServerとSeamlessDBを専用環境で比較した。60,398行・26列を全列消費した。SQL Serverは対象クラスタ化索引の1,246ページが常駐し、全定常試行で物理・先読み0。SeamlessDBは対象ログバッファ32 MiB、索引順走査で読み込み要求・待ち0。SQL ServerはTDS受信と全列取得、SeamlessDBは通常の生成DB入口の列挙と型付き全列消費までを計時した。初回と結果照合は別計時とした。

| SeamlessDBの方式 | SQL Server経過中央値 ms | SeamlessDB経過中央値 ms | SeamlessDB CPU中央値 ms | SeamlessDB割り当て中央値 B |
| --- | ---: | ---: | ---: | ---: |
| 基準 | 221.845 | 115.685 | 115.020 | 10,639,628 |
| 状態渡しでデリゲートだけ省略 | 206.469 | 123.485 | 122.219 | 6,773,976 |
| 具体型でアクセスガードだけ構造体化 | 196.018 | 121.462 | 120.747 | 8,706,760 |

2コピーで実行順を反転し各方式定常12試行。SQL Serverと全6ブロックの値・件数・出現回数が一致し、SeamlessDB内の主キー列順のハッシュも同じだった。基準との差を同じコピー・反復の組で見ると、デリゲートの経過中央値+3.894 ms（−11.049～+29.290）、ガード+6.415 ms（−17.818～+12.335）。割り当てはそれぞれ3,865,728 Bと1,932,832 B削減した。終了時の解放、WALの再生・取消などの近接9件と、並行確定時のスナップショット・例外順・主キー読み取りの追加3件が各方式で合格した。両候補の製品反映は保留とする。[全試行・比較条件と割り当て元の棚卸し](../../bin/fact-enumeration-alloc-r2/report.md)・[全試行の数値](../../bin/fact-enumeration-alloc-r2/summary.json)・[近接試験](../../bin/fact-enumeration-alloc-r2/VerifyNearby.ps1)


基準とデリゲート試作の `Enumerate.MoveNext` のILを比較すると、毎行の捕捉用デリゲート生成と捕捉オブジェクトがなくなり、静的デリゲートはキャッシュが空のときに作られる。アクセスガード試作の `Enter` の `newobj` は値型の初期化で、`Use` と独立メタデータの保持経路にガードの `box` はない。固定Runtime3方式、DB、生成DB、計測用のテストDLLの計6ファイルから生成・配列・ボックス化・アンボックス化の計41,402命令を列挙した。命令の出現は実行回数やヒープ割り当ての証拠と区別する。[ハッシュとILの一覧](../../bin/fact-enumeration-alloc-r2/il-inventory/index.json)・[並行確定等の追試](../../bin/fact-enumeration-alloc-r2/VerifySnapshots.ps1)


既存のEventPipeファイル16本を再解析した。12本に割り当てイベントはなく、FactとWideWorldImportersの回復済みトレースから全区間で各1,659・461,177サンプルと各280・116種類の型とスタックの組を抽出した。残り2本は終端不足。WideWorldImportersの回復版は元の全バイトと一致し、終端1バイトだけが追加されている。停止試験もコピーに終端を1バイト補うと読めたが、割り当てイベントはなかった。設定・コンパイル・開封も含む全区間のサンプルを定常の生成件数へ換算しない。Factの区間外にはページを所有する固定配列、カタログの反射情報、C#生成時のトークン配列がある。WideWorldImportersの保存トレースには行型・キー型・値型・デリゲート・アクセスガードが観測されたが、個々の呼び出し元のシンボルは未解決。今回実表で照合した2候補のほかは、通常入口、頻度、所有権、採否の確認が残る。[既存トレース別の取得状況と型・スタック](../../bin/fact-enumeration-alloc-r2/trace-inventory-r2/index.json)・[停止試験の終端補正結果](../../bin/fact-enumeration-alloc-r2/trace-inventory-r2/stop-footer-only.jsonl)

## 直接呼び出しと構造体の列挙子

既存の読み取りロックの取得・解放と取引の可用性確認を、`MoveNext` の前後に維持した。行を進める箇所は専用メソッドで直接呼び、アクセスガードは具体型の構造体で渡した。独立メタデータのリースは、ガードをインターフェースへ変換せず保持する。行の取得と呼び出し元への受け渡しの順は従来どおり。

| 常駐全列走査 | SQL Server 基準側／直接呼び出し側 ms | SeamlessDB 基準 ms | SeamlessDB 直接呼び出し ms | SeamlessDB CPU 基準／変更 ms | SeamlessDB 割り当て 基準→変更 B |
| --- | ---: | ---: | ---: | ---: | ---: |
| FactInternetSales 60,398行・26列 | 239.960／205.012 | 131.365 | 124.141 | 130.603／123.160 | 10,639,628→4,841,104 |
| FactProductInventory 776,286行・7列 | 450.873／755.854 | 320.978 | 305.163 | 317.639／301.731 | 93,172,976→18,643,456 |

エンジンごとに同じ1論理CPU、メモリ各1 GiB、外部上限各2 GiB、8 KiBページ。SeamlessDBの表ログバッファはそれぞれ32 MiB、128 MiBで各方式とも対象行が常駐し、走査ページ要求・待ちとも0。SQL Serverの論理読取はそれぞれ1,246、3,862ページ、物理・先読み0。SQL ServerはTDSの全列受信、SeamlessDBは通常の生成DB入口の列挙と型付きの全列消費。同じ保存データの2コピーで実行順を反転し、初回を除く各方式12試行。両表でSQL Serverとの値・件数・出現回数およびSeamlessDBの列挙順が一致した。[定常各回と構成](../../bin/fact-direct-advance-v1/summary.json)・[比較の実行ログ](../../bin/fact-direct-advance-v1/fact-direct-advance-v1-attempt/stdout.log)

FactInternetSalesは12組中10組で短縮し、同じコピー・反復の組内経過差は中央値−5.891 ms、範囲−55.882～+26.637 ms。FactProductInventoryは6組で短縮し、組内中央値−3.739 ms、範囲−688.277～+801.980 ms。後者はコピーごとに傾向が逆転したため、速度効果は未確定。直接呼び出しとアクセスガードの組合せは、両表で割り当てが安定して減り、FactInternetSalesでは両コピーで経過時間の中央値も短くなったため製品ソースへ反映した。同じデリゲートを列挙開始時まで引き上げる単独案は基準120.532 ms、候補146.458 ms、対応するSQL Serverの中央値229.871／241.456 msで、製品には入れていない。[デリゲートの引き上げ対照](../../bin/fact-enumerator-hoist-v1/summary.json)

通常のキー付き共有表は基表の列挙子を直接開く。ログ順を選ぶ短いスコープと外部ソートの単一所有カーソルは具体型の構造体で扱う。FLinqは、内側の式が直接生成した `List<T>` だと証明できる `SelectMany` の融合経路で、`List<T>.Enumerator` を直接使う。通常の型付き走査は維持し、公開の `IEnumerable<T>` や派生リストのインターフェースが定める列挙も維持する。融合後の生成コードの具体型と結果順を、早期終了および独自の列挙を実装した派生リストを含めて確認した。[採用した列挙と作業領域の不変条件](../20261114Argon.md#内部クエリの列挙と作業領域)・[FLinq生成・実行ログ](../../bin/internal-enumerator-v1/smoke/run5/stdout.log)

固定長のアドレス照合表だけの短試験では、上限32 KiBの再利用マネージ配列とスタック配列がともに定常0 Bだった。既定の1.5 MiBと8 MiBのワーカーで、スタック容量拡大の一貫した短縮は観測しなかった。配列の速度試験では容量増加による高速化を確認できなかった。ServerとManagerの8 MiB設定は解析の容量方針として扱う。[固定長作業領域とスタック容量の各試行](../../bin/internal-enumerator-v1/liveness-short-summary.json)

### ページ読み込みが発生するログ順走査

初回のコピーに付いていたWALのカタログ識別子は `4768384A…`、生成DB側は `4F53978A…` だった。WALとカタログの照合を維持し、後者と一致する2本の保存コピーを使用した。再試行では対象表だけログバッファを256 KiBに設定し、開始時の実常駐範囲も確認した。[初回の停止ログ](../../bin/fact-liveness-array-v1/fact-liveness-array-v1-attempt/stderr.log)・[再試行の構成](../../bin/fact-liveness-array-v1/fact-liveness-array-v3-attempt/stdout.log)

| 最新版の確認結果の管理 | SQL Server 経過中央値 ms | SeamlessDB 経過中央値 ms（範囲） | SeamlessDB CPU中央値 ms | SeamlessDB 割り当て B | SeamlessDB 累積フレーム待ち ms、2コピー |
| --- | ---: | ---: | ---: | ---: | ---: |
| 辞書 | 305.404 | 393.497（335.655～831.053） | 276.167 | 28,484,540 | 181.608／174.049 |
| 固定長の再利用配列 | 328.829 | 396.566（265.741～837.840） | 285.539 | 27,565,580 | 171.064／139.001 |

各1論理CPU・各1 GiB、外部各2 GiB、8 KiBページ。SeamlessDBは256 KiBの表ログバッファ、両方式とも既存の2フレームのログ順先読みを使用。走査フレームのページ要求は両方式とも3,447件・28,237,824 Bだった。SQL Serverの対象共有バッファは定常各回の前に専用環境だけで準備し、各試行で論理1,246・物理3・先読み1,291ページだった。これらはSQL Serverのページ統計で、媒体へのI/O発行件数とは単位が異なる。SQL ServerはTDS全列取得、SeamlessDBは通常の生成DB入口の型付き全列取得。待ちは専用の診断回で採取した。全60,398行・26列の値と出現回数、SeamlessDBの列挙順が一致した。[定常各回と診断値](../../bin/fact-liveness-array-v1/summary.json)

同じ保存コピー・反復番号で、配列は1走査あたり919,692 Bを減らした。経過差の中央値は+0.738 msで、−523.404～+502.185 msに分布した。短試験の配列処理に差はあったが、実表の経過時間・CPUの改善は確認できなかったため、配列とスタック容量変更は製品に組み込まない。ここでは早い方のSeamlessDBが393.497 msで、対応するSQL Serverは305.404 msだった。[実行バイナリのハッシュ](../../bin/fact-liveness-array-v1/built/identities.sha256)

### 製品コードを使った近接検証

- 外部ソート・読取取引の6件、独立メタデータ取引の7件に合格した。Windowsの `DiskEnumerationPreservesCollidingKeys` の5万行・順次走査は、製品候補と保管済みの変更前Releaseの両方が60秒の停止検出に該当した。専用Linux環境では、ファイル走査の実表を同じ保存データから両方式で読んで全行照合した。[取引・外部ソート](../../bin/internal-enumerator-v1/focused-results/focused.trx)・[独立メタデータ取引](../../bin/internal-enumerator-v1/focused-results/IndependentMetadataTests.trx)・[Windowsの変更前試験](../../bin/internal-enumerator-v1/control-StoreProfiles-r2/stderr.log)
- 取引列挙のILでは、候補も統合Runtimeも毎行の捕捉オブジェクトとデリゲートの生成を省く。アクセスガードの `newobj` は値型を初期化する。 `MoveNextRow` の `unbox.any` は `class` 制約のある変更セット型への参照キャストで、値型のヒープ確保を生まない。[対照IL](../../bin/internal-enumerator-v1/il-control/stdout.log)・[統合RuntimeのIL](../../bin/internal-enumerator-v1/il-integrated/stdout.log)
- FLinqの既存の計測付き配列経路では、`ReturnValue` で `IEnumerable<T>` として受けた結果を配列フィールドへ暗黙に代入し、5箇所で生成コードがコンパイルできなかった。リスト具体型化の差を取り除いた対照でも再現した。配列と証明した経路でのみ配列型への明示変換を生成する。[変更を除いた回帰コンパイル](../../bin/internal-enumerator-v1/flinq-control/list/stderr.log)・[元の生成コード](../../bin/internal-enumerator-v1/flinq-control/generated/System_Linq_Intercept_Optimization_SelectManyFusion_cs.g.cs#L664)

### 直接呼び出しのファイル条件での追試

同じ1論理CPU・各1 GiB・外部各2 GiB、8 KiBページ、SeamlessDBの表ログバッファ256 KiB・ログ順2フレーム先読みを固定し、直接呼び出しとアクセスガードの差分だけを再計測した。2コピーの順を反転し、各方式で初回を除く12回。SQL Serverは毎回、論理1,246・物理3・先読み1,291ページだった。

| 方式 | SQL Server 経過中央値 ms（範囲） | SeamlessDB 経過中央値 ms（範囲） | SeamlessDB CPU中央値 ms | SeamlessDB 割り当て B |
| --- | ---: | ---: | ---: | ---: |
| 基準 | 221.957（87.793～400.926） | 382.286（277.616～1,013.100） | 273.057 | 28,485,248 |
| 直接呼び出し | 231.426（91.363～390.843） | 388.251（267.707～611.535） | 282.112 | 22,687,780 |

全60,398行・26列の値と出現回数はSQL Serverと一致し、SeamlessDBの列挙順は同じだった。SeamlessDBのフレーム要求は両方式とも3,447件、28,237,824 B。診断回の累積待ちはコピーAで231.535→196.471 ms、コピーBで180.748→176.552 ms。定常の組内差は中央値+0.920 msで、範囲−565.689～+200.030 ms。割り当ての組内削減は約5.80 MBだったが、ファイル条件での時間短縮は確認できなかった。残るSQL Serverとの差には、走査フレーム待ちと、最新版確認を含む取得経路が存在する。差の全体をこれらへ帰属できる計測は得ていない。[定常各回と照合](../../bin/fact-direct-cold-v1/summary.json)・[実行バイナリのハッシュ](../../bin/fact-direct-cold-v1/built/identities.sha256)

### 全件走査のストレージ利用の切り分け

上の1論理CPUのファイル対照では、SeamlessDBの走査フレーム要求は両方式とも3,447件・28,237,824 B。SQL Serverの冷却後の定常試行は毎回、論理1,246・物理3・先読み1,291ページだった。SQL Serverの実行計画は別採取で、確認した12件はシリアルのクラスタ化索引の走査、読取・返却60,398行、物理・先読みとも0。10件に結果転送に関わる `ASYNC_NETWORK_IO` が33～98 msあった。冷却後と別採取のため、その時間を定常の読込待ちには使わない。[1論理CPUの集計と実行計画](../../bin/fact-direct-cold-v1/summary.json)

旧4論理CPUの再オープン専用診断は、Tsavoriteの `IDevice.ReadAsync` 発行からコールバック完了までを全件記録した。両コピーの3,793要求、28,835,840 Bの内訳は、8 KiBの走査フレーム3,495件、512 Bの点照合196件、1 KiBの点照合102件。走査フレームが訪れた2,596の一意ページのうち814ページが再読され、追加要求は899回。最新版確認後の行返却で要求した723ページはすべて既読だった。最初の発行から最後の完了まで、未完了が1件以上あった時間はコピーA・Bで42.59%／42.70%。時間加重平均の未完了数は0.687／0.736、最大は両方6件。重複する待機区間は一度だけ数えた。計器が要求ごとにスタックを採取し、全行取得の開始と終了の同一時計記録もないため、定常全行取得区間への換算は保留する。[発行・完了の全件と再読の内訳](../../bin/fact-reread1/summary.json)・[区間和の集計](../../bin/fact-storage-io-v1/reopened-trace-intervals.json)

現在の専用環境で両ストアのマウント先は同じWSL仮想ディスクの `/dev/sdd`（ext4）。対応する `ext4.vhdx` はFドライブ上にあり、Windowsのディスク情報ではSATAのディスク0だった。回帰中に確認したSQL ServerのAdventureWorksDW2016データファイルは、ゲストのファイル記述子に O_DIRECT を持っていた。SeamlessDBの走査用記述子の確認と、ホスト物理ディスクまで届いた要求の分離は未取得。[実ファイルのマウントとフラグ](../../bin/fact-storage-io-v1/placement.json)SQL Serverのファイル読取量・回数・待ちの差分と、SeamlessDBの全読込要求・完了および全列消費区間を採る隔離診断を用意した。SQL Serverの要求発行・完了の対応は専用版で利用可能なイベントを確認し、ゲスト仮想ディスクとホスト物理層の時刻対応は別に検証する。現時点の証跡からは、SQL Serverが連続してストレージを使えることによる短縮量を算出できない。[SQL側の計器確認](../../bin/fact-storage-io-v1/DiscoverSqlIo.sql)・[回帰後の診断入口](../../bin/fact-storage-io-v1/RunAfterRegression.ps1)

### デリゲートの引き上げの同一版対照

同じ保存データのコピーを各ブロックで使い、SQL ServerとSeamlessDBを各1論理CPU・各1 GiB・外部各2 GiBで実行した。8 KiBページ、SeamlessDBの表ログバッファ32 MiBで、SQL Serverは論理読取1,246ページ・物理と先読み0、SeamlessDBはページ読み込みと待ち0だった。各行のデリゲートを作る基準と列挙側に引き上げる候補を順序反転して比較し、前後に基準同士の対照を置いた。各ブロック初回別、定常6回。全60,398行×26列の値と出現回数がSQL Serverと一致し、SeamlessDBの列挙順も一致した。[試行別の経過・CPU・割り当てと環境記録](../../bin/fact-delegate-recheck-v1/summary.json)

| 実行順 | SQL Server 経過中央値 ms（基準側 → 比較側） | SeamlessDB 経過中央値 ms（基準 → 比較） | SeamlessDB 経過の組内中央値差 ms | SeamlessDB 割り当ての組内中央値差 B |
| --- | ---: | ---: | ---: | ---: |
| 基準 → 基準（前） | 243.44 → 196.56 | 120.89 → 119.96 | +1.212 | 0 |
| 基準 → 引き上げ | 200.58 → 361.89 | 123.40 → 170.39 | +49.095 | −3,865,632 |
| 引き上げ → 基準（差は引き上げ − 基準） | 227.10 → 210.26 | 128.84 → 128.88 | −3.823 | −3,865,632 |
| 基準 → 基準（後） | 403.27 → 192.78 | 133.09 → 119.05 | −13.178 | 0 |

SQL Serverは同一版の前後対照でも組内中央値で50.470 msと210.485 ms変動し、サーバー内の経過にも25.5 msと170 msの差があった。WSL全体のCPU圧力にも変動があったが、個々の試行を遅らせた負荷の発生源は未特定。引き上げの割り当て削減は両順で再現し、時間差は実行順で符号が変わった。製品で反映した直接呼び出しは別方式であり、その採用判断は上記の直接呼び出しとアクセスガードの対照に基づく。[実行条件と固定版](../../bin/fact-delegate-recheck-v1/fact-delegate-recheck-v1-attempt/stdout.log)

### ホストのスタック設定と深いSQL

ServerとSeamlessManagerのRelease設定は、CLRが生成するスレッドに8 MiBを要求する。Windowsの隔離プロセスでは、新規スレッドとThreadPoolが1.5→8 MiBに変わり、入口スレッドは1.5 MiBだった。観測時のコミット量は新規スレッド28 KiB、ThreadPool 48 KiBで両設定とも一致した。同じ設定値を使ったLinuxの.NET隔離プロセスでは、既定・明示設定とも新規スレッドとThreadPoolが8 MiBだった。ServerとSeamlessManagerの実Releaseをビルドし、そのruntimeconfigでもWindows・Linuxで新規スレッドとThreadPoolの8 MiBを再確認した。[Windowsの予約とコミット](../../bin/internal-enumerator-v1/query-stack/final-Server-windows/stdout.log)・[Manager](../../bin/internal-enumerator-v1/query-stack/final-SeamlessManager-windows/stdout.log)・[LinuxのRelease設定](../../bin/internal-enumerator-v1/query-stack/final-linux-config/stdout.log)

Windowsの1 MiB隔離ワーカーで、変更前は単純な括弧の深さ512がScriptDom構文解析で終了した。括弧の個数だけを制限した最初の候補では、深さ256の関数が束縛で、同じ深さのスカラー副問い合わせが構文解析で終了した。現在の候補はトークンを一度作り、連続するグループ括弧と、その間に別の構文がある入れ子の費用を区別する。文字列・コメントの括弧はトークン上の深さに含めない。Windows・Linuxの通常SQL入口で単純な括弧256、関数・副問い合わせ各64が成功し、一段超えた入力は診断を返した。すべて同じ子プロセスで続く正常クエリが成功した。Windowsのビュー取り込みでも256が成功し、257はSQLT002を返し、次の正常定義は成功した。確認した範囲はこの三つの構文とビュー取り込みである。[旧版の構文解析](../../bin/internal-enumerator-v1/query-stack/low-512/stderr.log)・[初期候補の関数束縛](../../bin/internal-enumerator-v1/query-stack/shape-function-256/stderr.log)・[Windowsの境界](../../bin/internal-enumerator-v1/query-stack/bounded-r2-function-65/stdout.log)・[Linuxの境界](../../bin/internal-enumerator-v1/query-stack/linux-boundary-r2/stdout.log)

前回からの列挙変更版に対する専用環境の回帰と、解析変更後の版の回帰は別の成果物として扱う。最終版の受入では Database.Query.Tests 自体を Release で生成し、テストDLLと依存ファイル、ScriptDom DLL、実行エンジン・生成器を同じ凍結セットに含める。実行前のハッシュ照合と実行ID、予定のビュー名、全テスト結果を対応付ける。解析の近接回帰に、浅い括弧が多数並ぶ正常入力と、バッチ中の深さ超過前に確定した文を維持する試験を追加した。TDSの互換判定で先行解析する3入口にも同じ検査を接続した。
