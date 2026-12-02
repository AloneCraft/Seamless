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
