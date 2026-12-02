# Windowsファイルキャッシュを使ったFactInternetSales全件走査

**この条件では、WindowsのファイルキャッシュとTsavoriteの現行2枠先読み（B）を継続する。** 先読みを止めたAからBへの変更は、自然な反復走査で16組中11組、対象ファイルの常駐を確認した対照で16組中12組を短縮した。点照合中に返却走査を先行させるCの追加短縮は両条件で再現しなかった。隔離DLLで比較した結果であり、製品のファイルハンドル設定や既定走査を変更するものではない。

| OS側の状態 | PostgreSQL 19 | SeamlessDB A 要求時 | SeamlessDB B 現行 | SeamlessDB C 前倒し | AからBへの組内短縮 | BからCへの組内短縮 |
|---|---:|---:|---:|---:|---:|---:|
| 自然な反復 | 385.6 ms | 139.9 ms | 109.8 ms | 136.2 ms | 7.1 ms、11/16組 | −5.0 ms、6/16組 |
| ファイルを事前に常駐 | 408.8 ms | 170.8 ms | 166.0 ms | 175.9 ms | 17.8 ms、12/16組 | 4.2 ms、9/16組 |

各セルは独立2ブロック、各8定常試行を合わせた中央値。右2欄は同じ組の差を先に取った中央値。逆順ブロックを含む。自然な反復のBのブロック別中央値は163.9／84.3 msであり、速度差の判定には同時期の対照を使った。以前の241.529 msは以前の環境でOSキャッシュ併用を測った値。各ブロックの初回・範囲・CPU・割り当て・組内差・生ログを[測定表](../../bin/fact-prefetch-abc-v1/測定表.md)に記載した。ブロックの最初のネイティブ走査は常にA。初回値は経路の相互比較から外した。

## 比較条件

- 同じWindowsホストのGドライブ、プロセスと子孫は論理CPU 4の1個（マスク0x10）。専用PostgreSQLとSeamlessDBを順番に計時した。対象はFactInternetSalesの60,398行、26列。PostgreSQLはサーバーから.NETクライアントへの転送と型付き列読み出し、SeamlessDBは通常のBeginReadと型付き列挙・列読み出しを含む。SQL Serverは全列の照合元に使用した。
- PostgreSQL 19.0は8 KiB、shared_buffers=1GB、work_mem=4MB、クエリ並列0、I/O方式worker、effective_io_concurrency=16、io_combine_limit=128kB。計時外で対象表を共有バッファから外し、各定常計時前0・後1,372ページ。Windowsのファイルキャッシュは有効。CPUはクライアントとバックエンドを別に計測し、バックエンド値には別プロセスのI/Oワーカーを含まない。PostgreSQLの割り当て欄は.NETクライアント側。
- SeamlessDBは管理予算1 GiB、対象表ログ256 KiB、ページ8 KiB、全方式とも同じ2×8 KiB、ログ順、同じ保存バイトと読み取り専用キャッシュ対応ハンドル。Aは需要時発行、Bは現行の先読み、Cは点照合の完了を待つ前に空いた枠で返却走査を開始。別の既読ページ保持は無効。両エンジンの予算が管理する範囲は異なる。WindowsのOSファイルキャッシュは上記予算の外で、外部2 GiBの上限は今回設定していない。
- 自然な反復はOSのキャッシュを消去せず、要求ファイルの常駐量は未測定。事前常駐対照は、SeamlessDBのログ21ファイル21,511,680 BとPostgreSQLのヒープ11,239,424 Bを読み取り専用でマップして一度触れ、各計時前後にQueryWorkingSetExで確認。全定常試行で対象マップは前後とも全ページ有効。開始時にDB内バッファが低常駐でも、読み取りがOSのメモリで完了し得る。
- Gドライブの入出力は通常権限のWindowsカウンターで採取した。自然な反復の64定常試行中、G全体の読取ゼロは4試行。事前常駐対照は同64試行すべてでG全体の読み取りを観測した。ファイルへの帰属はできず、対象が媒体から読まれた試行の速度は未確定。[計器の対象範囲](../../bin/fact-prefetch-abc-v1/os/README.md)

## 前倒しできた処理

現行Bは同一走査内で、次ページを要求してから現在ページを待つ。枠への書き込みが安全になったことを走査が観測してから発行するまでの遅れは、詳細6試行で要求別中央値0.0002～0.0003 ms、95パーセンタイル0.0009～0.0013 msだった。今回のCは、候補走査が枠を返し、同じバッチの最新版確認が保留されているときに次の返却走査の読み取りを発行する。行の可視性確定と復号のタイミングは維持した。[変更箇所・固定DLL](../../bin/fact-prefetch-abc-v1/engine/return-prefetch/README.md)

- 全デバイス要求はAが3,705回・28,114,944 B、BとCがいずれも3,793回・28,835,840 B。BとCで需要に至らなかった先読みは88回。AとBの差は88×8,192 Bで、先読みに伴う追加読込も費用に含まれる。
- Cは6試行とも17バッチで34要求を点照合完了処理の前に発行した。全34要求を後で使い、32要求は点照合の完了処理が戻るまでに完了した。実際に両者が重なった時間の和集合は1走査につき中央値0.760 ms（0.664～1.096 ms）。診断付きの走査フレームの需要時累積待ちはBが20.565 ms、Cが10.330 ms。I/O完了の計時と点照合・行処理が重なるため、これらの中央値の差を全件時間の短縮量とはみなせない。[全要求と診断結果](../../bin/fact-prefetch-abc-v1/diag-2-summary.json)
- 各方式の全列と重複回数をSQL Serverと照合し、SeamlessDB内の返却順のハッシュも3方式で一致した。PostgreSQLも全件・26列の主キー順照合に合格した。途中終了と故障注入では、先行したページ読込と点照合を同時に保留し、点照合が失敗したときの例外の優先順と、解放待ち後の再走査511行を確認した。[実表の照合](../../bin/fact-prefetch-abc-v1/diag-2/stdout.log)・[小表の故障試験](../../bin/fact-prefetch-abc-v1/validation/probe-gap/README.md)

## 再現

専用回帰と走査計測の終了を確認し、リポジトリ直下から各コマンドを順に実行する。各実行名は未使用のものにする。Compare.ps1は共通ランチャーを経由してCPU 4で実行し、終了記録と試行別JSONを保存する。既存の固定DLLとコピー済みのストアを使用し、各実行の開始時に候補DLLのSHA-256を照合する。準備元のログ21ファイルは[frozen.json](../../bin/fact-prefetch-abc-v1/frozen.json)、エンジンのビルド・固定方法は[試験版の記録](../../bin/fact-prefetch-abc-v1/engine/return-prefetch/engine-manifest.json)を参照。

```powershell
$trial = './bin/fact-prefetch-abc-v1'
& "$trial/Compare.ps1" -Phase diagnose -Run diag-repeat
& "$trial/Compare.ps1" -Phase measure -Run natural-repeat1
& "$trial/Compare.ps1" -Phase measure -Run mapped-repeat1 -Reverse -MappedResident
& "$trial/Compare.ps1" -Phase measure -Run natural-repeat2 -Reverse
& "$trial/Compare.ps1" -Phase measure -Run mapped-repeat2 -MappedResident
& 'C:/Python314/python.exe' -B "$trial/Report.py" diag-repeat natural-repeat1 natural-repeat2 mapped-repeat1 mapped-repeat2
```

[比較ハーネス](../../bin/fact-prefetch-abc-v1/AbcRun.fragment.cs)・[集計コード](../../bin/fact-prefetch-abc-v1/Summarize.py)・[実験の起動・終了とCPU確認](../../bin/fact-prefetch-abc-v1/Run.ps1)・[以前のOSキャッシュ対照](../../bin/fact-prefetch-abc-v1/../fact-pg19-comparison/io-attribution/README.md)
