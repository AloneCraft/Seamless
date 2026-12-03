# AdventureWorksDW2016の2基表・5ビューをSQL Serverと再計測

2026年12月3日（JST）。定常6組のうち、FactInternetSalesは全6組、FactProductInventoryは4組でSeamlessDBが速かった。5ビューはそれぞれ全6組でSQL Serverが速かった。全7対象で値・件数・重複回数が一致した。

同じ専用WSLでSQL Server 2025 CU11（17.0.5065.9）とSeamlessDBを実行した。両者を同じ1論理CPU（WSL CPU 4）に制限し、エンジン予算各1 GiB、外部メモリ上限各2 GiB、スワップなしとした。SeamlessDBは標準14 DBの全行照合に使った凍結Releaseを再利用し、起動時にDLLのSHA-256を照合した。前日のWindows先読み比較で使った隔離版とは異なる。両側で全列を最後まで読み、SQL ServerはTDS転送とクライアント列取得、SeamlessDBはプロセス内の列挙と列取得を計時した。5ビューは通常のDatabaseQuery.ExecuteからFLinq生成版を実行した。取り込み156,927 ms、初回試行、全行照合、実行計画の採取は定常値から除いた。

| 対象 | 行数×列数 | SQL Server ms、中央値（範囲） | SeamlessDB ms、中央値（範囲） | SeamlessDB／SQL Server | SQL論理／物理／先読みページ |
| --- | ---: | ---: | ---: | ---: | ---: |
| dbo.FactInternetSales | 60,398×26 | 105.831（102.010～108.814） | 77.632（74.642～81.275） | 0.73 | 1246／0／0 |
| dbo.FactProductInventory | 776,286×7 | 459.909（407.748～637.346） | 437.308（419.267～549.812） | 0.95 | 3862／0／0 |
| dbo.vAssocSeqLineItems | 32,166×3 | 67.257（58.373～104.534） | 329.452（281.246～381.712） | 4.90 | 2565／0／0 |
| dbo.vAssocSeqOrders | 13,006×4 | 96.203（75.327～237.387） | 363.539（327.260～521.420） | 3.78 | 2638／0／94 |
| dbo.vDMPrep | 60,398×13 | 219.877（176.159～282.897） | 350.043（298.521～528.200） | 1.59 | 2638／0／0 |
| dbo.vTargetMail | 18,484×32 | 204.246（184.175～231.280） | 542.553（428.416～615.341） | 2.66 | 3563／0／0 |
| dbo.vTimeSeries | 370×7 | 203.921（157.652～264.743） | 429.267（254.856～751.718） | 2.11 | 2858／0／0 |

SQL Serverは8 KiBページ。定常各回の物理読み取りは全対象で0、先読みは vAssocSeqOrders の94ページ。別取得の実計画では全対象で実行スレッド0のみを確認した。SeamlessDBは通常バッファ構成で、両Fact表は各128 MiB・8 KiBページ、ビューが参照する DimCustomer は128 MiB・8 KiB、DimDate は16 MiB・8 KiB、DimProduct は128 MiB・128 KiB。SeamlessDB側の常駐率と先読み実発行数は今回の計器では未採取。両側の実行全体のcgroupメモリピークはSQL Server 2,043,244,544 B、SeamlessDB 1,397,293,056 Bで、OOMイベントは0だった。

前回の4論理CPUの値と今回の1論理CPUの値には、実行環境と版の差がある。各回のエンジン間比較を使い、前後の中央値から特定変更の短縮量は算出しない。今回、倍率差の上位は vAssocSeqLineItems（4.90倍）と vAssocSeqOrders（3.78倍）、時間差が最大なのは vTargetMail（338.308 ms）。[前回の7件の実測](20261201-AdventureWorksDW2016の5ビュー実行プロファイル.md)

## 再現と証跡

リポジトリ直下の bin/dw2016-sql-remeasure-20261203 に起動スクリプト Run.ps1、RunDW.sh と集計用 Summarize.py を保存した。Run.ps1 は専用ポート15468の空きを確認し、専用WSL内の排他を取得して実行する。既存の結果を残して再計測する場合は、スクリプトを新しい実行ディレクトリにコピーし、起動ファイルのパス、WSLの作業名、出力先を新しい実行名に変更する。

- [全試行・初回・CPU・割り当て・全行照合集計](../../bin/dw2016-sql-remeasure-20261203/summary.json)
- [実行ログとメモリ上限・ピーク](../../bin/dw2016-sql-remeasure-20261203/attempt/stdout.log)・[終了記録](../../bin/dw2016-sql-remeasure-20261203/attempt/receipt.json)
- 生ログ、7件の実計画、生成コード、matrix.trx、frozen.sha256 は F:/Seamless/dw2016-sql-remeasure-20261203/linux-accepted-measure-AdventureWorksDW2016/ 配下。
