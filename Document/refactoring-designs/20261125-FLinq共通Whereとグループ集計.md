# FLinq の共通 Where とグループ集計

## 目的

同一メソッドで消費する2本の射影が同じソースと述語を使うとき、意味を保てる形で入力走査と述語評価を共有する。同じグループの `Sum` と `Average` は既存の融合が適用できることを確かめる。

## 整数キーの範囲と初出順

列挙子の宣言、集計、解放は同じ方式を使う。配列の偶奇別件数を専用の変数で数える場合は、その変数だけを読み書きする。整数キーを直接添字に使う場合は、最小値を引いた位置に件数などを格納し、初出順に元のキーを返す。作業用の出現印と集計値は読み取り前に初期化する。

キーの範囲は Roslyn の演算情報から求める。独自の Abs、演算子のオーバーロード、uint から int への変換だけでは非負とみなせない。正の定数 m に対して符号が不明な int の剰余は 1−m から m−1 までを含む。配列化と遅延列挙でこの判定を共有し、負のキーも保持する。集計対象のグループ数に制限がある場合は、制限を扱える経路で集計する。

## 現在の接続先

- `TryBuildLocalMethodBodyCore` は、展開対象メソッドの文を順に処理する。それぞれの演算子を処理する前の元のセマンティックモデルで、隣接する消費箇所、ソースのシンボル、演算子の束縛を確認できる。
- 集合演算は `SetCallLowering` 後に `System.Linq` の演算と `Distinct` に展開される。中間の保存と各出力の契約を決めるため、元の束縛を保持する。
- グループ集計は `GroupByFusionPass` が下流の要求を調べ、`GroupByAggregateFusion` がキー別状態を更新するコードを生成する。まず `GroupByMultipleAggregateTests` で現行コードを調べる。

## 共通 Where の判断

1. ソースと述語の束縛が同じで、元の評価が観測する状態と順序を保てる2本の完全消費を一つのループへまとめる。射影と保存順を比較し、交互に実行しても例外・副作用の順序が変わらない形だけを選ぶ。
2. 射影を順に完了する必要があり、共通の入力と述語の結果を再利用できる場合は、先に入力を走査して1本目の出力を作りながら、通過した元要素を保存する。2本目だけが保存した要素を読む。列は順序と重複を保つ。Tsavorite の集合演算ではディスク上の `Persisted.Set<T>` を使い、各射影の後の重複除去を維持する。
3. 列挙の副作用、入力更新、保護マーク、未確定の消費、途中停止がある場合は独立した評価を維持する。一時保存を選んだ場合は、正常終了、例外、取消で解放する。

## 検証と計測

生成コードと試験用の回数計測で、入力走査、述語評価、書き込み、読み戻しとグループ再列挙を確認する。結果は集合の内容、列の順序・重複、集計のキー・値・例外を照合する。速度の測定では計装を外し、Tsavorite の常駐と退避、通過率とキー偏りを変える。GroupBy は入力だけが予算を超える場合とキー別状態も超える場合を分けて扱う。

## 合意状態

経路の採用順、保存形式、比較条件は2026年11月25日の利用者指定による。

## 実装と確認

- 隣り合う2つの `ToArray()` の消費を、元のソース記号、述語の引数の束縛、整数演算と保護マークから判定する。配列の直接融合は入力を1回読み、順序と重複を保つ。例外順序を保つ必要がある場合は列に `List<T>` を使う。Tsavorite 集合の保存経路は `Persisted.Set<T>` を作成し、射影後の重複を枝ごとに除く。実型が照合できない場合は独立に列挙する。
- 匿名型が生成器内部のタプルへ変換される形では、既存の GroupBy 集計を使う。整数・decimal の平均は累積の桁あふれを記録し、そのグループの結果を消費するときに例外を出す。float の合計・平均は double で累積し、結果で float へ丸める。
- Windows Debug の通常入口で生成器テスト20件が成功。配列の直接融合と例外順序を保つ保存、Tsavorite集合の中間ディスク保存、匿名GroupBy射影のキー別集計、long平均のオーバーフローと途中停止を確認した。実行ログと生成コードは `Work/flinq-composition-r2-7e67e2ff` にある。
- Windows Release の通常入口で21件が成功。評価保護マーク付き述語と入力の再代入を含む形では、両枝の独立評価・呼出回数・結果を確認した。実行ログと生成コードは `Work/flinq-composition-release-8303d806` にある。
- 通常Workerに `EvictTsavoriteLog` を追加した。有効時は一時ディスクストアの入力を全件退避し、ログの先頭と末尾のアドレス一致を確認してから実行する。Windows Release の固定ケース3件を常駐・退避で実行し、全6実行の結果一致とアセンブリ解放を確認した。証跡は `Work/tsavorite-worker-residency-ad125e82/cases/chain-corpus-depth-2-stride-1.jsonl`。
- 固定seed `0x51E7` の直線チェイン6件も常駐・退避で実行し、全12実行の結果が一致した。入力条件、IR、生成式とWorker結果は `Work/tsavorite-fixed-seed-r2-d710a04e/cases`。生成器変更前後の候補を照合するため、既存Debugバイナリと現在のRelease候補のハッシュを `Work/flinq-cohort-provenance-20261125` に保存した。
- 実際の `Tsavorite.Set<T>` と `Tsavorite.HashSet<T>` の両方で生成器が集合契約を選び、中間結果を `Persisted.Set<T>` に保存することを Windows Release の4件で確認した。実行ログは `Work/flinq-release-controlled-20261125/set1-regression`。
- 索引版の Release で固定 seed `0x51E7` の同一1,024件を両枝で消費し、3方式とも System.Linq の結果と照合した。計測用呼び出しの接続と採用方式は `intercepted/generated` の生成コードで確認した。表は各条件14サンプルの中央値を示す。

| 方式 | 常駐時間 | 退避時間 | 退避時の割り当て | 退避時のプロセス読取転送量 |
| --- | ---: | ---: | ---: | ---: |
| 独立2走査 | 1.228 ms | 181.738 ms | 616,160 B/回 | 6,447,104 B/回 |
| 中間結果共有 | 396.905 ms | 417.425 ms | 436,272 B/回 | 3,223,552 B/回 |
| 直接融合 | 0.100 ms | 97.912 ms | 374,128 B/回 | 3,223,552 B/回 |

中間結果共有には checked の射影を使い、今回の入力で両枝を同じ値に揃えた。3方式のうち中間結果共有だけに書込転送が発生し、退避時の中央値は142 B/回だった。退避時の時間範囲は独立162.568〜304.473 ms、中間結果共有308.238〜451.792 ms、直接融合87.295〜146.186 ms。ピークワーキングセットの生値は子プロセス起動以降の高水位。証跡は `Work/flinq-release-controlled-20261125/intercepted/log-summary.json` と同じディレクトリの各実行記録・バイナリハッシュ。

同一プローブで4,096件を測り、通過件数を512件から3,584件へ増やした。索引版の完全退避で中央値は独立969.714 ms、保存共有988.043 ms、直接融合474.220 ms。プロセスの読み取り転送量は順に30,466,048 B、15,233,024 B、15,233,024 Bだった。この比較は独立側でパイプライン融合のオプションを無効化している。証跡は `Work/flinq-release-controlled-20261125/intercepted-4096/log-summary.json`。

- Windows Release の `TsavoriteSharedWhereRandomTests` が4件成功した。固定 seed `0x51E7` で、直接共有、保存共有、評価保護、異なる述語、異なる入力の5形と、同一グループに対する合計・平均を生成し、それぞれ常駐・完全退避で照合した。評価保護では入力件数の2倍の述語呼び出しを確認した。初回は VSTest が testhost と通信できず、同一の Release DLL をローカル接続可能な環境で再実行した。証跡は `Work/flinq-release-controlled-20261125/random-branches-groups-release-r2` の実行結果、生成コード、入力 JSON。
- 最終の Release 検証では、同じテスト DLL で局所再利用・共通 Where・グループ集計・ランダム分岐の20件と、通常 Worker の固定チェイン・ランダム直線チェインの4件が成功した。バイナリハッシュ、TRX と採取した生成コードは `Work/flinq-release-controlled-20261125/final-flinq-release/`、Worker の TRX・入力・結果は同じ親ディレクトリの `final-worker-release/`。

| 型 | 機能 | 導入 | 指示の根拠 | 判定 |
| --- | --- | --- | --- | --- |
| `WorkerStorageSettings.EvictTsavoriteLog` | ベンチマークの入力ログを全件退避してから実行する | 11/25 | 常駐と実ディスク退避を分けて比較する利用者指定 | Dynamic Worker の一時ストアで使用 |

### Release の生成器差分比較

索引版 Runtime とコアを固定し、同一プローブの生成器だけを切り替えた。対照生成器は現行ソースを基に、局所再利用の適用と共通 Where の選択を外し、グループ集計実装を `31bf7b3e` の内容へ戻した。対照側にも現在の公開マーク名を維持した。対象の3ファイル、ハッシュと Release ビルド記録は `Work/flinq-release-controlled-20261125/generator-control-r2/`。以前の作業ツリー全体を保存したビルドは確認できていないため、この対照には対象機能の差を調べる用途を限定する。

固定 seed `0x51E7` の1,024件を常駐・完全退避の両方で実行し、すべて System.Linq の値と照合した。常駐時の表は各候補14サンプルの中央値。

| ケース | 対照→現在の時間 | 対照→現在の割り当て |
| --- | ---: | ---: |
| Sum 単独 | 0.624→0.587 ms | 696→696 B/回 |
| ラムダの共通式 | 0.449→0.675 ms | 696→696 B/回 |
| GroupBy→Select、16キー | 0.566→0.555 ms | 8,688→976 B/回 |
| GroupBy→Select、偏りあり | 0.661→0.577 ms | 70,440→4,848 B/回 |
| GroupBy の結果選択子、16キー | 0.562→0.460 ms | 8,688→976 B/回 |

常駐・退避とも各候補の時間範囲は全ケースで重なった。退避時の読み取り転送量の中央値は全ケース3,223,552 B/回、書き込みは0。実測の範囲、行/秒、割り当て、プロセスのピークメモリは `Work/flinq-release-controlled-20261125/generator-supplement-1024/log-summary.json`。局所再利用は同じ乗算式を1回だけ生成し、後続ではその変数を使うことを `current-probe-obj` の `SupplementCases` の生成コードで確認した。

### 固定 seed の Release 版間比較

`0x51E7` の回帰試験が保存した実際の式と入力を再利用した。同じ参照 DLL で、旧列挙・対照生成器、索引列挙・対照生成器、索引列挙・現行生成器の3構成を比較した。枝は各64行、グループ集計は128行。常駐・完全退避のそれぞれで、比較候補ごとに2プロセスを起動し、各7サンプルを採った。旧列挙と対照生成器は対象箇所だけを差し替えた構成である。

| 退避ケース | 旧列挙・対照 | 索引列挙・対照 | 索引列挙・現行 |
| --- | ---: | ---: | ---: |
| 直接融合の候補 | 19.953 ms | 0.998 ms | 0.423 ms |
| 中間保存の候補 | 19.245 ms | 0.917 ms | 128.269 ms |
| 評価保護 | 18.705 ms | 0.839 ms | 0.679 ms |
| 異なる述語 | 18.542 ms | 0.992 ms | 0.698 ms |
| 異なる入力 | 19.625 ms | 0.933 ms | 0.862 ms |
| 同一グループの合計・平均 | 33.679 ms | 0.654 ms | 0.529 ms |

現行生成器では直接融合と中間保存の両方で、読み取り転送量が索引版の対照生成器の8,192から4,096 B/回に減少した。中間保存だけに142 B/回の書き込みがあった。計測結果、分布、行/秒、割り当て、ピークメモリ、各バイナリと入力のハッシュは `Work/flinq-release-controlled-20261125/full-random-51e7/`。生成器と生成コードは同じ親ディレクトリの `generator-control-r4/` にある。

### 固定1,024件の Release 版間比較

単独操作、2枝、局所再利用、GroupBy の合計13ケースも3構成で比較した。各条件の14サンプルを `full-log-1024/log-summary.json` と `full-supplement-1024/log-summary.json` に集計した。独立2走査では2枝の間に代入を置き、個々のパイプラインに適用できる最適化は有効にした。退避時の抜粋は以下のとおり。

| ケース | 旧列挙・対照 | 索引列挙・対照 | 索引列挙・現行 |
| --- | ---: | ---: | ---: |
| Count(predicate) | 75.686 ms | 112.053 ms | 107.183 ms |
| Sum(selector) | 70.917 ms | 110.683 ms | 96.005 ms |
| Where→Select 2枝、独立 | 118.694 ms | 213.640 ms | 1,484.707 ms |
| Where→Select 2枝、保存の候補 | 119.327 ms | 198.372 ms | 2,433.912 ms |
| Where→Select 2枝、直接融合の候補 | 125.788 ms | 223.360 ms | 1,653.221 ms |
| GroupBy の結果選択子 | 124.929 ms | 143.941 ms | 144.169 ms |

このバッチの現行3方式では経過時間が大きく変動し、独立152〜7,788 ms、保存249〜8,476 ms、直接79〜6,261 msの範囲が重なった。読み取り転送量は独立6,447,104 B/回、保存・直接ともに3,223,552 B/回で、先行バッチと一致した。対照生成器の退避試行1回は単独5ケースの完了後に150秒で時間切れになった。残りを同一ハッシュのバイナリで再実行し、合格済み10試行を再利用した。最終集計の `evidence` が採用した実行先を示す。マシン・SDK・キャッシュ条件は `Work/flinq-release-controlled-20261125/measurement-environment.json` にある。

### 入力とキー別状態の容量

Release の索引版で同じ文字列40,960件を完全退避した。文字列の UTF-16 内容だけで70 MiB、保存したログの範囲は約36.57 MiB、Tsavorite のログ用メモリは4 MiB。16キーでは文字列先頭の1文字で、40,960キーでは文字列全体でグループ化した。両方とも、生成された `DictionarySlim` のキー別状態を入力1走査で更新し、長さの合計・平均を同じ状態から出力する。マネージヒープを制限した実行では `GC.GetGCMemoryInfo()` で64 MiBを確認した。

| キー数 | マネージヒープ上限 | 結果 | 処理時間 | プロセスのピークワーキングセット |
| ---: | --- | --- | ---: | ---: |
| 16 | 64 MiB | 合計・平均のチェックサム一致 | 27.54 s | 83,451,904 B |
| 40,960 | 個別指定なし | 合計・平均のチェックサム一致 | 31.38 s | 155,602,944 B |
| 40,960 | 64 MiB | 入力準備・完全退避完了後、集計中にメモリ不足 | — | — |

完走した2条件の読み取り転送量はいずれも7,046,265,856 B、書き込みは0。キー状態をディスクへ退避する経路は生成されなかった。容量の結果は各条件1実行で、性能の母集団推定には使わない。初回の98,304件は集計で180秒の制限に達した。32 MiBでは16キーでも集計中にメモリ不足になり、24 MiBでは入力準備が完了しなかった。証跡は `Work/flinq-release-controlled-20261125/group-capacity-64mib-40960/capacity-summary.json` および同ディレクトリの実行ログ。生成コードは `generator-control-r4/current-probe-obj` の `CapacityCases` にある。

### 保存済み Release 成果物からの再実行

リポジトリルートで実行する。既存の生データを保護するため、未使用の出力名を指定する。各スクリプトは `TestSeamless/Invoke-LocalProcess.ps1` を通してCPU 0〜2を使用する。

```powershell
$base = Join-Path $PWD 'Work/flinq-release-controlled-20261125'
$current = Join-Path $base 'generator-control-r4/current-probe'
$previous = Join-Path $base 'generator-control-r4/previous-probe'
& "$base/MeasureLog.ps1" -Root "$base/rerun-random" -Comparison Full -Suite random `
    -Counts @(128) -CurrentProbe $current -PreviousProbe $previous
& "$base/MeasureLog.ps1" -Root "$base/rerun-log" -Comparison Full -Suite log `
    -Counts @(1024) -CurrentProbe $current -PreviousProbe $previous
& "$base/MeasureLog.ps1" -Root "$base/rerun-supplement" -Comparison Full -Suite supplement `
    -Counts @(1024) -CurrentProbe $current -PreviousProbe $previous
& "$base/MeasureCapacity.ps1" -Root "$base/rerun-capacity" -Probe "$current/Probe.dll"
```

ランダム比較は `random-branches-groups-release-r2/generated` の `*.input.cs` と `*.input.json` を使う。`PrepareRandomPerformance.ps1` は保存した式をプローブへ取り込む。`PrepareGeneratorControl.ps1` と `BuildGeneratorControl.ps1` は対照の3ファイルと両方の Release プローブを新規の作業先へ生成する。通常の版間測定はウォームアップ後に行い、OS のキャッシュを全体消去する操作は行っていない。
