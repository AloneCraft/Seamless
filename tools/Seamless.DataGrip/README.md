# DataGrip から SeamlessDB を使う

通常の接続には SQL Server 互換の TDS と Microsoft JDBC を使う。[接続方式の決定](../../Document/refactoring-designs/20261111-機能の棚卸し.md)に従い、専用 JDBC の試作は分けて保管している。以下のビルドはリポジトリの [実行規約](../../AGENTS.md) と [ローカル実行手順](../../TestSeamless/Invoke-LocalProcess.ps1)に従い、データとビルドには `F:/Seamless/datagrip-stage1-data-<ID>`、キャッシュとログには `F:/Seamless/datagrip-stage1-cache-<ID>` を指定する。

専用 JDBC の試作は [Build-Stage1.ps1](Build-Stage1.ps1) でビルドする。[Test-Lifecycle.ps1](Test-Lifecycle.ps1) は同じ試験 DB を初回と再起動で使い、各工程の `server` と試験クラス名のフォルダーにログを分ける。起動通知は今回のプロセス ID と生成時刻で照合する。

起動済みの専用サーバーには [Test-Stage1.ps1](Test-Stage1.ps1) に `-DataRoot`、`-CacheRoot`、`-ReadyFile` を指定する。試行ごとに `jdbc-acceptance-<ID>/<試験クラス名>` へ記録し、同じキャッシュ領域でも前回の記録を保持する。両経路とも専用のローカル接続先とサーバーのプロセスを確認してから Java を起動する。

## DataGrip から SQL Server 互換接続で手続きを表示する

DataGrip の SQL Server データソースで `Introspect using JDBC metadata` を有効にする。SeamlessDB 用のカスタム JDBC ドライバーには、Microsoft SQL Server JDBC の JAR と `SeamlessSqlServerDriver` をビルドした JAR の両方を設定し、ドライバークラスに `dev.seamless.jdbc.SeamlessSqlServerDriver` を指定する。接続 URL、認証、TLS、SQL 実行は既存の Microsoft JDBC 接続を使う。

```powershell
New-Item -ItemType Directory -Path $classes -Force | Out-Null
javac -encoding UTF-8 --release 21 -d $classes tools/Seamless.DataGrip/jdbc/src/dev/seamless/jdbc/SeamlessSqlServerDriver.java
if($LASTEXITCODE -ne 0){throw 'JDBC compilation failed'}
jar --create --file $jar -C $classes .
```

`$classes` と `$jar` には検証用の出力ディレクトリと JAR のパスを指定する。DataGrip 2026.3 と Microsoft JDBC 13.6.0.jre11 で確認した。

Microsoft JDBC が返す SQL Server の番号付きルーチンを `;1` の手続きと `;0` の関数に分ける。DataGrip の JDBC イントロスペクターは `PROCEDURE_TYPE=2` を関数として描画するため、SeamlessDB の手続き一覧に限り、番号で特定した手続きを DataGrip の手続き区分へ写す。結果セット、`OUTPUT` 引数、終了コードは通常の SQL 実行から受け取れる。このドライバーは DataGrip のカタログ表示用に使用する。

### Database Explorer から直接読む

DataGrip 2026.3（ビルド263）では、`Build-SqlServerPlugin.ps1 -IdeRoot <DataGripのインストール先> -OutputDirectory <新規の出力先>` で互換プラグインを作り、DataGrip の `Plugins` → `Install Plugin from Disk` から `seamless-datagrip-sqlserver.jar` を登録する。SeamlessDB 用 JDBC ドライバーを選んだ接続で、URL の先頭を `jdbc:seamless-sqlserver://` にする。以降のホスト、ポート、`databaseName` と認証・TLS の設定は同じ JDBC 接続設定を使う。[JetBrains のプラグイン登録手順](https://www.jetbrains.com/help/datagrip/managing-plugins.html#install_plugin_from_disk)

互換プラグインは SeamlessDB のデータグリッドで SQL Server の物理行位置 `%%physloc%%` の取得を省く。引数なしのスカラー関数の `Run Function` は、選んだ関数を呼び出す `SELECT` を生成する。

## SQL Server へ復元する定義を取得する

SeamlessDB を選んだ自動コミットの SQL コンソールで次のコマンドを実行する。選んだ DB 全体の定義参照権限が必要。

```sql
EXEC sys.sp_seamless_script_schema;
```

結果の `ddl` は `GO` 区切りの SQL テキスト。スキーマだけを復元するときは、`before_data`、`after_data` の順で SQL ファイルにまとめ、新しい空の SQL Server DB に適用する。`after_data` はキーと制約、全文索引、残りのビューと手続きの順に復元する。外部キーと CHECK の既存行検証状態も保持する。

全文索引を使うには、適用先に索引の版に対応する検索コンポーネントが必要。SQL Server 2025 for Linux の全文検索パッケージには版1のコンポーネントが含まれないため、定義を復元できても版1の索引を検索できない。[Microsoft の全文索引バージョンの説明](https://learn.microsoft.com/en-us/sql/relational-databases/search/full-text-index-version-upgrade?view=sql-server-ver17#keep-using-version-1-components)

行も移行するときは、DataGrip で出力した INSERT を2段階の間に入れる。IDENTITY 列では `SET IDENTITY_INSERT` を使い、計算列と `rowversion` は INSERT の対象から外す。移行中は元 DB の定義とデータの更新を止める。

SQL Server 向けの定義がない C# 計算式や手続きは、対象名付きのエラーになる。2026-11-22 の Northwind では、Microsoft JDBC から定義を取得し、DataGrip が抽出した行と組み合わせて SQL Server へ復元した。DataGrip の画面での定義の保存操作は未確認。

### 改行を含む値を SQL ファイルに保存する

[SQL-Server-Restore.sql.groovy](SQL-Server-Restore.sql.groovy) を DataGrip のデータ抽出スクリプトとして選べるようにする。追加先は `Files` → `Scratches and Consoles` → `Extensions` → `Database Tools and SQL` → `data` → `extractors`。 [DataGrip の抽出スクリプト追加手順](https://www.jetbrains.com/help/datagrip/data-extractors.html#add-custom-extractor)

- `EXEC sys.sp_seamless_script_schema` の結果を保存すると、`before_data` と `after_data` が復元順に書かれる。途中のコメント位置に、各表から保存した INSERT を入れる。
- 表から保存すると、INSERT を一文ずつ `GO` で区切る。CR または LF を含む文字列は UTF-16 の16進リテラルにして、SQL ファイルの改行変換から値を保護する。DataGrip の採番フラグまたは JDBC の SQL Server 組み込み型名（`int identity` など）から採番列を認識し、INSERT の前後に `SET IDENTITY_INSERT ... ON` と `OFF` を付ける。採番列を省いた出力はエラーになる。DataGrip が計算列または `rowversion`（`timestamp` を含む）と認識した列は抽出スクリプトが INSERT から除き、復元先で生成される。
- バイナリ値はバイト列をそのまま16進リテラルにする。DataGrip から JDBC の `Blob`・`Clob` が渡った場合は、書式変換の前に値を読み切る。DataGrip がすでに途中までしか読み込んでいない場合は抽出が失敗する。失敗した出力は使わず、`Database` → `Data Editor and Viewer` の `Maximum number of bytes loaded per value` を確認し、結果を再取得してから出力する。[DataGrip の値の読み込み設定](https://www.jetbrains.com/help/datagrip/settings-tools-database-data-views.html)

DataGrip 同梱の Groovy 実行環境と試験用のグリッド入力で、この抽出スクリプトを確認した。生成した3行は、SQL ファイルの行末を CRLF から LF に変換して SQL Server で復元しても、文字列とバイナリ値が一致した。実画面からの抽出は受入確認中。

## 専用 JDBC の試作（開発保留）

`SeamlessDriver` はループバック上の専用ホストと試験用 DB `DataGripStage1` を使う。通常接続用の `SeamlessSqlServerDriver` とは通信方式が異なる。[試作プラグイン](plugin/README.md)も専用環境向け。既存 DB、共有サービス、利用中の IDE 設定は変更しない。

- `Stage1Acceptance` と `Stage1GuiProbe` は型・主キー・表の読み書き、`Stage2JdbcAcceptance` はパラメーター、保存点の所属、結果の寿命、エラー後の接続再利用などを検証する。初回と再オープン、Debug と Release を区別する。CLI の成功だけで GUI の編集や表構造変更を受入済みとしない。
- 試作のグリッドでは表別名付き UPDATE、表構造の変更では方言に依存した DDL 生成が未解決。SQL の一律置換で回避せず、取引コンテキストは SQL エンジンで一度だけ管理する。接続前の要求、別接続の取消、フレーム長の上限、取引の所有権と未対応機能の明示も再開時に確認する。
- 試作用のビルド、起動、試験スクリプトは旧出力先を要求するため、現行環境ではそのまま実行しない。再開時には出力先と CPU 制限を現行規約に合わせ、専用の実行領域とロックを使う。停止前に所有記録、PID、生成時刻を照合し、対象の実行領域の停止ファイルを使う。再オープン前に正常停止とオフラインバックアップを確認する。
