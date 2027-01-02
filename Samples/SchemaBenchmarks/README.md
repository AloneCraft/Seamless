# EdgeCase、Enterprise、TpcE
各 DB はスキーマ定義と同名の `.Seed.cs` の組で使う。EdgeCase と Enterprise は、Table は Row、Relation は Relational に置く。DB 内で同じ制約名を再利用できないため、Relational の外部キー名には Rel_ を付けた。
- EdgeCase は各 9 表。二つの親で列を共有する Child0、逆順、全列キー、全列外部キー、同じ親への二つの外部キー、Unicode と整数の端を含む。生成器が使う C は列名に使えない。
- Enterprise は各 14 表。部品構成、製造指図、在庫、受注、出荷、仕訳、口座と約定を含む。名称に複数の言語を入れる。TPC-E の規格値を測るものではない。
- TpcE は TPC-E の33表。Table だけの1組で、スキーマ名・表名・列名・型・外部キーは、SQL Server の TPC_E を取り込んだ結果と同じ（スキーマ名は dbo）。データは SampleData.Prepare(db, 42) で作る決まった行数の小さな作り物で、規模は変えられない。2組の比較と下の3方式の比較には使わない。TPC-E の公式の計測ではない。定義とデータは `FullyQualifiedName~TpcETablesCompileAndKeepForeignKeys` で確かめる。取り込んだ結果との一致は、TPC_E のある SQL Server を環境変数 `SEAMLESS_SQLSERVER_TEST_CONNECTION` で指して、`FullyQualifiedName~TpcESampleImport` で確かめる。
## 再現
リポジトリ直下で次を実行する。テスト用の一時領域は F ドライブの専用フォルダーに置く。
```powershell
& ./TestSeamless/Invoke-LocalProcess.ps1 -InitializeOnly
$env:SEAMLESS_MANAGEMENT_TEST_ROOT='F:\Seamless\schema-benchmarks'
$env:SEAMLESS_SCHEMA_SIZE='Demo'
dotnet test Tests/Management.Tests/Management.Tests.csproj --filter FullyQualifiedName~BothWorldsCompileAndStoreEquivalentRows --logger "console;verbosity=detailed"
```
| 規模 | 各表の行数 |
|---|---:|
| Empty | 0 |
| Minimal | 1 |
| Demo（既定） | 6 |
| Small | 100 |
| Medium | 1,000 |
| Large | 10,000 |
| XLarge | 100,000 |
| Stress | 1,000,000 |
| Custom | 環境変数 SEAMLESS_SCHEMA_ROWS |
行数とメモリは独立に指定する。`SEAMLESS_SCHEMA_MEMORY` を省略するか `Standard` にすると従来どおり DB 1 GiB、取引64 MiB。`$env:SEAMLESS_SCHEMA_MEMORY='Large'` では DB 8 GiB、取引512 MiB を指定する。これらは試験用の上限であり、行配列、コンパイル、比較用の結果などを含むプロセス全体の上限ではない。設定を切り替えてもデータ・クエリ・検証内容は同じ。試験後は `$env:SEAMLESS_SCHEMA_MEMORY=$null` で元に戻せる。
規模ごとの数はこの試験用の設定値。各試験は別々のメモリ上の DB に seed 42 で生成したデータを入れ、列ごとの値を全行で比較する。キーと件数だけの照合ではない。照合用に結果も保持するため、大規模設定では実メモリと DB の上限を事前に確認する。
SampleData.Prepare で行配列を生成し、返された関数でロードする。それぞれの時間と呼び出しスレッドの割り当てバイト数を分けて記録する。コンパイル、DB を開く処理、結果の照合は範囲外。初回の JIT や遅延初期化を含み、実行順も固定されている。性能の優劣を判定する測定には反復と順序の制御が別途必要。
## 開発用ソリューションとして配布する場合
EdgeCase と Enterprise は別々のソリューションで配布する。各ルートに README.md、global.json、Directory.Build.props、.slnx、.slnLaunch、.gitignore、.vscode と Schema、Server、Client、Migration の各プロジェクトを含める。配布対象はソースと起動設定だけに限定する。DB 本体、接続情報、.seamless、generations、.vs、bin、obj を含めない。
配布対象の Seamless の版を Directory.Build.props に固定し、受取側が取得できる NuGet フィードか別途提供するローカルパッケージを用意する。開発版の番号を公開済みとみなさない。今回の試用版は元の Shop と同じ 0.0.0-seamlessdb.4.d20261230t191510 に合わせて、複合外部キーの参照先を nameof で明記した。正式版に変更する際はキャッシュのない環境で復元し、以下を再確認する。
1. 新しいフォルダーへ展開し、.NET 10 SDK でソリューションをビルドする。開発サーバーを開き、初回公開だけに seed 42 で各表6行を投入する。
2. Row と Relational で同じ先頭の表を読む。AllRows と AllRelations の6行、FindRows(3) と FindRelations(3) の4行、CountRows(3) の4を照合する。
3. 開発用ポートは EdgeCase が 51235、Enterprise が 51237。旧 Shop と EdgeCase は既定のポートが同じため同時に使う場合は起動引数で別の番号を指定する。
4. リリースごとに ZIP とその SHA-256 を発行する。配布先で公開する前に DB や個人の接続設定が混ざっていないことを確認する。
## 3方式での読み取りの比較
同じプロジェクトのフィルターを `FullyQualifiedName~ThreeQueriesReturnTheSameRows` に変更する。定義と投入用のファイルに加え、比較時だけ同名の .Compare.cs と .rel を読み込む。
- FlatRows は事前に結合して格納した Denormalized 表の読み取り。
- JoinedRows は通常の Table 2表を C# で結合。EdgeCase では Child0 と Parent0 を複合キーで、Enterprise では受注明細と受注を受注番号で結合する。
- RelationRows は Relational の同じ2表を .rel の自然結合で読み、同じ列を射影する。
公開クエリの呼び出し、全行の列挙、結果配列の作成、読み取りの終了を計測する。コンパイル、データ投入、事前結合、照合を含めない。初回に全列を照合し、その後も3回の各試行で先頭を交替して同じ結果を確認する。割り当てバイト数は呼び出しスレッドのみ。事前結合を維持する書き込みコストは別途必要。この比較から DB 全体の優劣は判断できない。
## 更新と子集合の読み取り
Release では上の `dotnet test` に `-c Release` を加える。Custom は `$env:SEAMLESS_SCHEMA_ROWS='37'` のように指定する。
- `FullyQualifiedName~WriteCostsPreserveAllRows` は seed 42 で毎回新しい DB を用意する。事前結合の作成は Join、配列化、InsertRange を含む。EdgeCase の Parent0.Value と Enterprise の受注明細.数量に対応する値を全行で1ずつ増やす。Table はキー列挙と UpdateRange、Relation は射影して集合全体を代入する。非正規化表を独立に更新するので、正規化表と同時に書き込む費用は含まない。更新前の結合結果から期待値を作り、3方式の全列・全行を照合する。初回を除外して更新順を交替し3回測定する。
- `FullyQualifiedName~SchemaLookupTests` は該当する子を8行に固定し、全体を100、1,000、10,000行に変える。Children は親を取得して拡張プロパティで子を数え、Filtered は子の外部キーで直接絞る。DB を開く処理は含めず、初回を除いて順序を交替し4回ずつ実行する。最後に親を削除し、無関係の子が残ることも調べる。
100万行の再現には `$env:SEAMLESS_SCHEMA_SIZE='Stress'` と `$env:SEAMLESS_SCHEMA_MEMORY='Large'` の両方を指定し、Release の ThreeQueriesReturnTheSameRows を実行する。[2026-12-31 の測定](../../Document/performance/20261231-百万行Release.csv) は bb160452b の製品コードによる。Standard では当時の行ストアがデータ投入時に512 MiBの上限に達したため、速度は集計していない。
## 自然結合と射影の重複検査
`ThreeQueriesReturnTheSameRows` の実行時に `$env:SEAMLESS_SCHEMA_JOIN_DIAGNOSTICS='1'` を指定すると、通常の3方式に ControlRows を加える。ControlRows は最初の整数キーに 0 を加え、同じ値を返す計算式に変える。主キーを直接残す場合に限った最適化が適用されず、重複検査を行う。計算式の評価も含むので検査単独の計時ではない。
`SEAMLESS_SCHEMA_SIZE=XLarge`、メモリ Standard、Release の [実測96件](../../Document/performance/20270101-自然結合の重複検査.csv) は seed 42 の各表10万行。初回を除外し、実行順を交替して12回、毎回すべての列と件数を照合する。OpenMilliseconds は呼び出しから結果を受け取るまで。TotalMilliseconds はそこから全行の列挙、配列化、読み取りの終了までを含む通算。終了後は `$env:SEAMLESS_SCHEMA_JOIN_DIAGNOSTICS=$null` で戻す。
### 表と関係の結合を同じ実行経路で比べる
ThreeQueriesReturnTheSameRows は初回に各方式の列挙型を Route に記録する。FlatRows、JoinedRows、RelationRows のいずれかが FLinq の ValueEnumerable を使わない場合は試験を失敗にする。クエリ名と列挙型だけで個別の探索戦略までは特定できない。
[100万行の測定結果](../../Document/performance/20270101-表と関係の結合百万行.csv) は Release、SEAMLESS_SCHEMA_SIZE=Stress、SEAMLESS_SCHEMA_MEMORY=Large、診断用の対照なし。初回を除いて順序を交替し3回測定した。以前の測定では Table の Join と Select は通常の LINQ で列挙しており、同じ経路の比較にはこの結果を使う。
### 主キー索引とハッシュ結合を比較する
リポジトリの Management.Tests で ThreeQueriesReturnTheSameRows を Release 実行するとき、SEAMLESS_SCHEMA_SIZE=Large と SEAMLESS_SCHEMA_JOIN_CALIBRATION=1 を指定すると各表1万行で固定方式の結果、校正、実行経路を確認できる。さらに SEAMLESS_SCHEMA_JOIN_LIMIT=10 を指定すると、保存行数を変えずに子を結合前に10行に絞る。指定範囲は1から保存行数まで。全件比較に戻すには LIMIT の環境変数を削除する。
### 同じ受注を繰り返し参照する比較
ThreeQueriesReturnTheSameRows で SEAMLESS_SCHEMA_ONE_PARENT=1 を指定すると、Enterprise の受注明細を受注番号1の連番の明細にし、出荷明細の参照も合わせる。親表の件数は保つ。EdgeCase は変更しない。SEAMLESS_SCHEMA_JOIN_LIMIT とは同時に指定できない。
