# SQL Server 往復の未対応定義

## 背景と観測

Northwind 以外の18 DBでスキーマ試験を全件実行した後、データ試験を全件実行した。`test` と `TPC_E` は両段階で成功した。残る16 DBは両段階とも公開 C# からの SQL 生成前の検証で停止し、復元先での行値照合には進まなかった。

失敗時に C# 定義がないと診断された追加索引500件を SQL Server の目録と照合した。通常の行ストア索引は451件（クラスター化31件、非クラスター化420件）、XML 索引は48件、クラスター化列ストア索引は1件だった。この500件にフィルター付き・無効化済みの索引はなかった。ほかに DEFAULT 385件、CHECK 408件、計算列71件、テーブルの DML トリガー61件、データベースの DDL トリガー11件、シーケンス34件、テーブル型6件、セキュリティ述語2件を確認した。モジュールには依存先の失敗による診断も含まれる。

証跡は `Work/non-northwind-roundtrip-results.csv`、`Work/non-northwind-missing-definitions.csv`、`Work/non-northwind-index-catalog.txt`。

## 目的と引き継ぐ仕様

対象は実機で停止した16 DBの定義、データ、SQL Server 上の挙動。取り込みで型付きの C# 定義を作り、公開済みのその定義と SeamlessDB の保存行から復元用 SQL を組み立てる。直接書き出しと `sys.sp_seamless_script_schema` は同じ変換器を使う。元の SQL は調査に使えるが、DDL、モジュール本体、制約式の原文を復元経路に渡さない。表現できない定義が残れば書き出し先の更新前に停止し、完全な対象名、未対応の構文または属性、取得できる場合は C# の位置を返す。

## 実装順

1. **追加索引。** まず451件の通常索引。種類、キー順と昇降順、INCLUDE、一意性、一意制約との区別、適用されるオプションを構造化する。次に XML の主索引・副索引と列ストアの種類を扱う。個別オプションは実機目録で比較し、表現できない項目は診断する。
2. **制約・計算列・依存する型。** DEFAULT、CHECK、計算列に共通の型付き式を使う。文字列、数値、NULL、`LIKE`、型変換、日付関数、照合順序を扱い、SQL の三値論理、計算列の永続化、CHECK の有効状態と既存行の検証状態を再現する。シーケンスとテーブル型を構造化し、参照先を先に作る。シーケンスの定義とデータ復元時の採番状態は個別に照合する。
3. **ビュー・読み取り関数・読み取り手続き。** 最初に共通式と参照先を直し、依存順に変換する。`COALESCE`、日付処理、列型と NULL、引数の順序・既定値・出力、および指定済みの結果順を照合する。下流に派生した診断は依存先の修正後に再計測する。
4. **更新手続き・トリガー・行レベルセキュリティ。** `pubs` の小さな DML トリガーを先に通し、次に更新を伴う `TPC_C` の手続きと残りの DML・DDL トリガーを扱う。型付きモデルで更新対象、処理順、失敗時のトランザクション動作、トリガーの発火条件と有効状態を表現する。復元データの投入による副作用を防ぎ、投入後に本来の状態を復元する。行レベルセキュリティは述語への依存、フィルター・ブロックの区別、有効状態を再現し、許可と拒否の両方を別権限で確認する。

動的 SQL は実機で現れる用途ごとに意味を確認し、型付きモデルで表現できる形から扱う。任意の文字列を実行する代替経路を作らず、未対応の対象には診断を出す。表現可能な処理は C# の型付き定義として記述できるようにする。

## 影響範囲と移行

索引等の調査結果を SQL 文字列に落としていた箇所を、取り込みカタログ、C# 生成、公開定義の読み取り、SQL 生成の順に接続する。旧版の公開定義に構造が欠けている場合は対象付きで診断する。検証では原本を読み取り専用で扱い、修正版で隔離先に取り込み直す。既存の公開 DB と下書きの移行は個別に扱う。

## 検証順と合格条件

- 形式ごとに最小の定義を通し、公開 C# を編集した場合は復元先も編集後の挙動になることを確かめる。未対応式を入れた場合は対象付きの診断が返り、書き出し先が更新されないことも確認する。
- DB 単位では255行の `pubs` を最初の完全往復候補とし、3件の読み取り手続きと DML トリガーを含めて比較する。次に `AdventureWorksDW2016` で共通関数に依存するビューと DDL トリガー、WideWorldImporters 系でシーケンスやテーブル型、`TPC_C` で更新手続き、該当する DB で行レベルセキュリティを確認する。
- 全体受入では18 DBのスキーマを先に比較し、全件の合格後にデータ比較を実行する。スキーマは種類・定義・オプション・状態まで、データは件数と全列値まで照合する。ビュー・手続き・トリガー・権限は代表入力で挙動を確認し、未対応項目のある DB は成功に数えない。Northwind と `TPC_E` を回帰対象に含める。

## 実装と再検証の記録

2026-12-15 から、SQL Server でしか実行できない手続きは取り込みの対象外とし、下見に `ROUTINE_SQL_SERVER_RESTORE` と理由を表示する（[現行仕様](../20261114Argon.md)）。以下の記録のうち、`Restore…` 系の呼び出しで手続きを C# から復元した部分は、この決定より前に公開した C# を読む経路の記録であり、新しい取り込みでは生成しない。

行レベルセキュリティのポリシーは、判定関数のスキーマ名と関数名、対象表と引数列の順序、FILTER・BLOCK と発火操作、状態・スキーマバインドを型付き定義で保持する。WideWorldImporters の判定関数ではロール・ログイン・セッション値と相関副問い合わせを使い、AdventureWorks2016_EXT ではユーザー名・ロールと表結合を使う。ポリシーが参照するテーブル値関数を公開 C# から生成できるまで全体の書き出しを止める。

表を参照しない問い合わせは、C# の1要素の整数配列または `Set.Of` を、定数1行の問い合わせ元として扱う。SQL では定数を射影する `SELECT` を生成し、フィルター結果は0行または1行になる。実テーブルの作成や依存関係の登録は不要。WideWorldImporters のスキーマ再試験で `Application.DetermineCustomerAccess` の問い合わせ元の診断が解消し、次の未対応箇所がロールの参照であることを確認した。

公開 C# のロール判定・ログイン名・ユーザー名・セッション値は、SQL Server の `IS_ROLEMEMBER`、`ORIGINAL_LOGIN`、`USER_NAME`、`SESSION_CONTEXT` として生成する。同じ接続で各組み込みの結果を照合した。定数1行から条件で0行になる場合と、1行で返る値も実機で確認した。証跡は `F:/Seamless/verification/non-northwind-singleton/queries-and-session.trx`。

修正版で WideWorldImporters のスキーマ試験をやり直すと、判定関数内のロール参照を通過し、`SqlSubquery.Scalar` による売上地域名の副問い合わせが最初の未対応となった。関数本体の変換が完了するまではポリシーを含む書き戻しを停止する。証跡は同じディレクトリの `WideWorldImporters-session.trx`。

整数キーの内部結合を含むスカラー副問い合わせと `EXISTS` を公開 C# から生成した。元の WideWorldImporters を読み取り専用で使い、売上地域名、0行時の NULL、複数行時のエラー 512、存在判定の真偽を照合した。全体スキーマの試験では売上地域名を取得する副問い合わせを通過し、セッションの `sql_variant` と文字列の比較が次の未対応になった。証跡は `F:/Seamless/verification/non-northwind-subqueries` の `subqueries.trx` と `WideWorldImporters.trx`。

セッションの `sql_variant` と Unicode 文字列の比較では、文字列側の照合順序を指定して `sql_variant` に変換してから比較する。同じ照合順序での大文字・小文字、異なる照合順序、数値、NULL を実機で照合した。結果列の `?? throw` は左辺が非 NULL 定数のときに定数として生成し、NULL になる可能性がある場合は診断する。証跡は同じディレクトリの `subqueries-constant.trx`。

最新版のスキーマ試験では `Application.DetermineCustomerAccess` の本体を解析でき、関数に残る診断はインラインテーブル値関数の種別と署名を復元できないことに絞られた。次は元の SQL 引数名と型、`SCHEMABINDING` を公開 C# のメタデータに保持し、SQL Server の関数定義として生成する。証跡は `WideWorldImporters-constant.trx`。

単一の問い合わせを返す関数の種別、SQL 引数名と型、`SCHEMABINDING` を公開 C# の属性で保持し、解析した本体から `CREATE FUNCTION … RETURNS TABLE` を生成する。SQL Server のスキーマ束縛に対応するため、派生表を含めて射影する列を列挙する。WideWorldImporters の実関数を隔離 DB に戻し、元の署名と結果列を照合した。全体スキーマの試験では判定関数とポリシーの変換診断が解消し、別の未対応手続きなどで停止する。証跡は `F:/Seamless/verification/non-northwind-inline-predicate` の `inline-predicate-bound.trx` と `WideWorldImporters.trx`。

元の `FilterCustomersBySalesTerritoryRole` も、判定関数と共に公開 C# から単一 SQL ファイルへ生成した。G ドライブ上の隔離 DB で、元のポリシー定義と有効状態を照合し、検証用の利用者はロール所属前に0行、所属後に対象の1行だけを読み、定義に反する更新はエラー 33504 で拒否された。検証 DB と物理ファイルの消失を確認した。証跡は同じディレクトリの `predicate.sql` と `inline-predicate-policy-verified.trx`。

WideWorldImporters の `Website.VehicleTemperatures` は、公開 C# の展開・Unicode 変換・長さ指定から `DECOMPRESS` と `nvarchar(n)` への変換、照合順序を再生成する。実機の隔離 DB で元の全列定義、未圧縮行、圧縮した日本語、1,000文字での切り詰め、NULL を照合した。原本の車両温度表には未圧縮の65,998行があり、圧縮分岐は隔離 DB に加えたデータで検証した。関連試験8件が合格し、検証 DB と MDF・LDF の消失を確認した。証跡は `F:/Seamless/verification/non-northwind-temperature-view/vehicle-view.trx`。

WideWorldImporters 全体の再試験では、ビューの変換診断がなくなった。残る43件のオブジェクト定義の診断はいずれも関数・手続きが対象。価格計算の `Website.CalculateCustomerPrice` は、取り込み時に実行本体が未対応で、C# には例外を返す呼び出し口だけがある。元の関数は表からの変数代入、条件分岐、集約、外側の行を参照する存在判定、`EXECUTE AS OWNER` を使う。次の対応では実行本体と実行主体の両方を保持する。証跡は同じディレクトリの `WideWorldImporters.trx`。

取り込み時のスカラー関数では、同じ SELECT で複数のローカル変数へ代入する文と、入れ子の IF を C# に変換する。実機の `pubs.dbo.jobs` の全14行に、行なしと NULL の入力を加えて確認した。代入先の変数を読みながら同じ SELECT で更新する場合と、呼び出し元以外の権限で実行する `EXECUTE AS` は診断する。公開 C# から代入文を含む SQL 本体を再生成する作業と、実行主体の保持が残る。証跡は `F:/Seamless/verification/non-northwind-routine-assignments/routine-assignments-owner.trx`。

表を読むスカラー関数は、公開 C# の問い合わせ式から対象表とスカラー関数の依存を確認する。SQL の直接書き出し、単一ファイル、Gateway の順序決定は同じ処理を使い、参照先が先に作成される。隔離 DB で読み取り専用のスカラー関数を直接書き出しと単一ファイルの両方から復元し、該当行あり・なしの結果と検証 DB・MDF・LDF の削除を確認した。関連試験3件が合格した。証跡は同じ領域の `scalar-table-order_net10.0_20261126034044.trx`。

作成順の変更後に `pubs` の単一 SQL ファイル往復を再実行し、11表255行の全値、手続き・関数4件、トリガーを含めて未復元オブジェクト0件を確認した。証跡は同じ領域の `pubs-order-data_net10.0_20261126034141.trx`。

Gateway の `sys.sp_seamless_script_schema` でも、権限を検査して公開 C# の編集を反映した SQL を出力し、そのファイルを SQL Server の隔離 DB へ適用できることを確認した。証跡は同じ領域の `gateway-shared-schema-order-final_net10.0_20261126034521.trx`。

SQL Server の目録では `Website.CalculateCustomerPrice` の戻り型は `decimal(18,2)`、実行主体は `OWNER`、解決された所有者は `dbo`。C# の `decimal` だけでは SQL の宣言型・精度・スケールは特定できないため、公開メタデータに明記された `decimal(p,s)` と `numeric(p,s)` を、CLR でその全範囲を表現できる精度28以下で生成する。関数内部でも、代入ごとの丸めを再現できるようにローカル変数の SQL 型を保持する必要がある。

代表関数を公開 C# から直接書き出しと単一ファイルの両方で復元し、引数 `numeric(19,3)` と戻り値 `decimal(18,2)` を SQL Server の目録で確認した。`12.345` が `12.35` になり、NULL がそのまま返ることも照合した。関連試験3件が合格し、試験 DB と MDF・LDF を削除した。証跡は同じ領域の `scalar-decimal-signature_net10.0_20261126034846.trx`。

整数型のローカル変数を使うスカラー関数で、公開 C# の変数宣言、代入、入れ子の条件分岐、問い合わせ結果の複数変数への代入を SQL の文として再生成した。直接書き出しと単一ファイルの復元先で、該当行があるときに2列が代入され分岐を通ることと、0行時に初期値が残ることを確認した。試験 DB と物理ファイルも削除した。証跡は同じ領域の `scalar-procedural-verified_net10.0_20261126035438.trx`。

小数型ローカルは既存の `SqlArithmetic.Fit` を宣言時にも使い、初期値が NULL でも精度・スケールを公開 C# に残す。実機 `pubs.dbo.jobs` の14行と該当なし・NULL の16入力で、SQL Server での計算、取り込んだ C# の実行、公開 C# から復元した SQL Server 関数の結果を照合した。小数の丸めと入れ子の分岐が一致し、検証 DB と MDF・LDF も削除した。証跡は同じ領域の `scalar-decimal-local_net10.0_20261126035820.trx`。

相関副問い合わせは C# の行シンボルから外側の参照を保持し、SQL では問い合わせの深さごとに別名を割り当てる。WideWorldImporters の実データで、二重の `EXISTS` が直近とその外側の行を同時に参照し、同名列を持つ場合も手書き SQL の結果と一致した。証跡は同じ領域の `scalar-correlated-isolated_net10.0_20261126040545.trx`。

数値の `MIN`・`MAX` を、相関フィルターを含む公開 C# からスカラー副問い合わせとして生成する。SQL Server は型のない NULL を集約の入力として受け付けないため、定数評価で値だけが残った場合は、集約メソッドの型引数から SQL の入力型を復元する。実機の `pubs.dbo.jobs` を使い、相関条件付きの `MAX`、0行の `MIN`、全件 NULL の `MIN` を含む18入力を原本の SQL、C#、復元 SQL で照合した。価格計算全体では `@PricingDate date` の署名と `EXECUTE AS OWNER` を含めた復元を確認する。証跡は同じ領域の `scalar-correlated-extremes-typed-null_net10.0_20261126041016.trx`。

公開 C# の `DateOnly` を SQL Server の `date` の引数・戻り値に対応付ける。直接書き出しと単一 SQL ファイルの双方で、復元先の目録が `date` であること、うるう日・最小日付・NULL の値を照合した。証跡は同じ領域の `scalar-date-signature_net10.0_20261126041352.trx`。

WideWorldImporters の `Website.CalculateCustomerPrice` は、価格計算本体の試験用コピーを `EXECUTE AS CALLER` にして、原本から参照4表の必要列と行を取り込んだ。公開 C# と保存行から単一 SQL を生成し、隔離 DB で原本関数と5入力を比較した。うるう日、NULL の日付、存在しない顧客・商品を含めて一致し、検証 DB と MDF・LDF の削除を確認した。原本の `EXECUTE AS OWNER` の再現と WideWorldImporters 全体の試験は残る。証跡は同じ領域の `wide-world-price-body-rebuilt_net10.0_20261126041653.trx`。

`EXECUTE AS OWNER` のスカラー関数は、原本の有効な所有者が `dbo` である場合に、公開 C# から定義を復元する。利用者の往復要件を受けて追加した公開メソッド `SecurityFunctions.RequireSqlServerOwnerExecution` は生成式の先頭で実行され、SeamlessDB での所有者権限による実行を明示的に拒否する。復元器はこの呼び出しを Roslyn のシンボルで判別し、SQL Server 側に `WITH EXECUTE AS OWNER` を生成して、関数の所有者を `dbo` に設定する。他の所有者および SeamlessDB 内での所有者権限の適用は引き続き診断対象。

原本の実行主体を保持した `Website.CalculateCustomerPrice` を同じ4表の検証用データとともに復元した。復元先の目録で `OWNER` と `dbo` を確認し、参照表を別の利用者の所有にした状態で、試験利用者の直接 SELECT が拒否される一方、関数は原本と同じ5件の計算結果を返した。SeamlessDB 側のガードと G ドライブの検証 DB・物理ファイルの削除を確認した。証跡は同じ領域の `wide-world-price-owner-verified_net10.0_20261126042416.trx`。

WideWorldImporters の全スキーマ事前検証を再実行した結果、価格計算関数の診断は消え、関数・手続きの変換診断 `NATIVE_SQL_OBJECT` は42件になった。復元先を作成する前に停止した。証跡は同じ領域の `wide-world-after-owner_net10.0_20261126042524.trx` と `wwi-after-owner.log`。

所有者が `dbo` で、単一結果セットを返す読み取り手続きの `OWNER`、`SET NOCOUNT ON`、`SET XACT_ABORT ON`、`RETURN 0` を公開 C# から復元する。往復要件に基づき、生成した `ImportedDatabaseRoutineAttribute.ProcedureOptions` にフラグを持たせ、実行主体はスカラー関数と同じガードで表す。SQL Server の `datetime2(7)` 引数と日付の結果列を保持し、実機の `Integration.GetMovementUpdates` で100 ns単位の範囲境界、結果行、並び順、結果セットの数、戻り値を原本と照合した。試験 DB と物理ファイルも削除した。証跡は同じ領域の `wide-world-movement_net10.0_20261126043314.trx`。

WideWorldImporters 全体の事前検証では `Integration.GetMovementUpdates`、`GetOrderUpdates`、`GetPurchaseUpdates`、`GetStockHoldingUpdates` の4件の診断が解消した。残る `NATIVE_SQL_OBJECT` は38件で、全体の書き出しは隔離 DB を作成する前に停止した。証跡は同じ領域の `wwi-movement-preflight.log` と `wide-world-movement-preflight_net10.0_20261126043418.trx`。

WideWorldImporters の CHECK 2件と計算列8件を同じ型付き式で保持する。`CASE`、加算、`ISJSON`、`CONCAT`、JSON の値・断片、`CONVERT(bit,…)`、`TRY_CONVERT(datetime2,…)` を SQL Server の式として再生成した。隔離 DB で定義と実行結果を照合し、全体の書き戻し前の検証から CHECK・計算列の診断は消えた。証跡は `F:/Seamless/verification/non-northwind-table-types`。

テーブル型は列の順序・SQL 型・NULL・照合順序、主キー・一意キー・索引とメモリ最適化の設定を型付き定義で保存し、書き出し時に SQL を生成する。WideWorldImporters の4件と AdventureWorks2016_EXT の2件を復元し、メモリ最適化の HASH 索引とバケット数を含め目録を照合した。証跡は `F:/Seamless/verification/non-northwind-table-types/table-types.trx`。

シーケンスは型、開始値、増分、上下限、周期・キャッシュ設定、現在値、最後の単発採番値を C# の構造化メタデータとして保持する。SQL 作成文と採番位置を再現する文をこれらの項目から生成する。列の既定値が名前でシーケンスを参照する場合は、同じ書き出し先に参照先があることを事前に確認する。旧形式の SQL 文だけを持つ公開定義や、採番位置を復元できない定義は対象名付きで診断する。

### 残りの DB の対応順

初回の診断件数は修正前のものなので、最新版のスキーマ試験で残件を取り直す。DB ごとに変換器を作らず、最初に失敗した依存先を直し、修正を使う同系列の DB に広げる。

| 順 | 対象 | 対応と確認 |
|---|---|---|
| 1 | AdventureWorksDW 6件 | DW2016 は31表・1,060,820行の全データ試験に合格。DW2017・2019・2022 と、関数・ビューの定義が異なる DW2025 の全値比較を行う。DW2016_EXT の約2,440万行の全値比較は同系列の最後に単独で実行する。 |
| 2 | TPC_C | 最新版で診断を取り直し、残る更新手続きを型付きの文として変換する。更新前後の行、結果と出力引数、異常時のロールバックを隔離 DB で比較する。 |
| 3 | WideWorldImportersDW、WideWorldImporters | DW を先に使い、シーケンスの定義と復元直後の次回採番を確認する。次に本体でテーブル型・計算列・セキュリティ述語を確認し、許可・拒否の双方と `geography` の値を比較する。 |
| 4 | AdventureWorks 6件 | 2022 を代表に、制約式・計算列を先に直し、依存するビューと関数、更新手続きとトリガーを順に扱う。2016・2017・2019・2025 へ展開し、2016_EXT 固有のテーブル型・セキュリティ述語は WideWorldImporters と共通の仕組みで検証する。 |

`pubs` は完全往復を確認済み。新しい失敗は対象名、最初に失敗した工程、実際の差分を記録する。すべての対応後に、元の18 DBのスキーマとデータを同じ候補で再確認し、目録と物理ファイルから検証用 SQL Server DB の消失を確認する。

スカラー関数の引数名・引数型・戻り型を既存の `ImportedDatabaseRoutineAttribute` で保持する。`ReturnSqlType` は C# の型から区別できない char の長さや SQL 日時型などを復元するための公開プロパティ。関数の実行本体は C# の式・変数代入・条件分岐から解析し、呼び出されるスカラー関数を先に作る。直接書き出し、単一ファイル、Gateway の各入口で同じ変換を使う。`AdventureWorksDW2016` の全体スキーマ試験で、3関数とそれらを参照する `vTimeSeries` を含む5ビューを照合した。証跡は `F:/Seamless/verification/non-northwind-awdw-scalars/schema-length/schema.trx`。

データベース DDL トリガーは、テーブル用トリガーと文・式の型付きモデルを共用する。`EVENTDATA()`、XML の `value()`、変数代入、`PRINT`、`INSERT VALUES` から監査処理を再生成し、発火イベントと有効状態を保持する。`AdventureWorksDW2016` の隔離試験で元の無効状態と有効化後の DDL 監査ログを確認した。この段階ではスカラー関数3件と `vTimeSeries` の変換診断が残っていた。証跡は `Work/published-awdw2016-ddl-restore-final.log`、`Work/published-awdw2016-ddl-preflight.log`。

DML トリガーの発火イベント、変数宣言、`SELECT` による変数代入、条件分岐、`RAISERROR` とロールバックを型付き定義として持つ。原文は取り込み時の解析に使い、再生成は公開 C# の定義を使う。実機 `pubs` のスキーマ試験、全データの単一 SQL ファイル復元試験、公開 C# 編集の回帰試験が合格した。`pubs` は11表255行の全値、ビュー、手続き定義と実行例、トリガー動作が一致し、未復元オブジェクトは0件。証跡は `F:/Seamless/verification/non-northwind-pubs-trigger/schema/schema.trx` と `F:/Seamless/verification/non-northwind-pubs-trigger/data/data.trx`。

読み取り手続きで `ROLLUP` と `GROUPING` を扱う。外部の生成 C# アセンブリから呼ぶ集計・小計判定・キー値の実装を SQL Server 専用の公開型 `SqlRollup` に置く。公開 C# の解析から対応する `GROUP BY ROLLUP` と `GROUPING` を再生成する。実機 `pubs` の集計手続き3件を使う隔離試験で、4実行例の結果値、結果型、指定された順番が一致した。照合記録は `Work/published-pubs-rollup-restore-final.log`。DB 全体のスキーマ試験は `employee_insupd` の診断1件で停止した。

追加索引の構造化と、DEFAULT・CHECK の文字列、数値、`LIKE`、NULL 判定等を実装した。回帰試験3件が合格した。この段階の `pubs` のスキーマ再試験から索引、DEFAULT、CHECK の診断が消え、停止対象が `reptq1`、`reptq2`、`reptq3`、`employee_insupd` に絞られた。

WideWorldImporters の更新取得手続きには、現在表と履歴表から更新候補を集め、候補ごとの日時で `FOR SYSTEM_TIME AS OF` を実行するものがある。生成 C# で時点参照を保持するため、SQL Server 復元専用の `SecurityFunctions.RestoreTemporalAsOf` を使う。書き出しはその呼び出しを解析して SQL Server の句を生成する。対象はシステムバージョン管理された表と `datetime2` 引数を使う復元専用手続き。SeamlessDB での実行や、変換できない時点参照には診断を返す。

単一結果セットを返す手続きの `UNION ALL` は、左右の列型を揃え、各分岐で射影した行を C# で連結する。SQL の書き出しは公開 C# の連結から `UNION ALL` を再生成する。結果列の名前や位置を指定した全体の `ORDER BY` は連結後に適用する。WideWorldImporters の `Integration.GetTransactionUpdates` は両分岐の実行結果と戻り値を隔離 DB で照合した。分岐内の順序指定、`OFFSET`、`DISTINCT` を使う分岐は引き続き未対応。

WideWorldImporters のカーソル付き更新取得7件のうち、`GetPaymentMethodUpdates`、`GetTransactionTypeUpdates`、`GetEmployeeUpdates` を復元できる。SQL Server 専用の `SqlServerTemporalChangeProgram` に、履歴表と現在表、列、変数、最終日時を型付きで保持する。社員履歴では候補を得る両方の SELECT に `IsEmployee <> 0` を適用し、一時表の追加列には `nvarchar`、`bit`、`varbinary(max)` を使う。取り込み時に構造から SQL を再生成し、解析後の文が入力と一致する場合に採用する。公開 C# の `RestoreTemporalChanges` に意味モデルを記録し、書き戻し時に順序付きカーソル、一時表への時点参照結果の挿入と相関更新を再生成する。SeamlessDB 内での OWNER 実行には診断を返す。G の隔離 DB で3手続きの全行、日時境界、戻り値と後片付けを確認した。

`GetStockItemUpdates` では、同じ時点の包装と色を参照する内部結合・左外部結合、結合先の列、`int` と精度・小数桁数付き `decimal`、結果の `ISNULL` を同じ型付き定義に保持する。原本の全671行、日時境界、戻り値を隔離 DB と照合した。

`GetSupplierUpdates` はカテゴリと仕入先自身の更新を別のカーソルで処理し、同じ一時表に順に追加する。追加カーソルの候補表・履歴表、結合後の照合列、初期投入日除外を型付き定義で保持する。原本の全27行、日時境界、戻り値を隔離 DB と照合した。

`GetCityUpdates` は関連する国・州の変更日時を結果行の開始日時として記録する。`geography`、`bigint`、人口が NULL のときの `COALESCE(...,0)` と結果の別名を型付き定義に追加した。`GetCustomerUpdates` と共に全体スキーマ試験の変換診断が解消した。G の隔離 DB で都市116,294行と顧客402行の全値、日時境界、戻り値、検証 DB の削除を照合した。都市の位置情報は SQL Server のシリアライズ済みバイト列で比較した。カーソル付き更新取得7件を同じ試験で確認済み。

手続きの単一結果セットで、返却列に含まれない表の列も `ORDER BY` に使用できる。生成器は末尾に型付きの並べ替え専用列を追加し、公開オーバーロード `ResultSet<行>.WithSqlOrder(row=>(…), …)` に、返す列だけを残す式を渡す。C# は並べ替え後にその列を除き、SQL Server への書き出しは外側の SELECT で元の列だけを選ぶ。`Integration.GetSaleUpdates` の請求明細 ID による並べ替えを保持する。集約、グループ化、DISTINCT を含む問い合わせでは隠し列を追加しない。

採番補正の手続きはシーケンス・スキーマ・表・列の名前と補正幅を型付きで保持する。28件の呼び出し順を復元し、3表で共有する TransactionID が最大値の次まで進むことと、2回目に余分に進まないことを G の隔離 DB で確認した。WideWorldImporters 全体の復元前診断 `NATIVE_SQL_OBJECT` は29件から27件に減った。証跡は `F:/Seamless/verification/non-northwind-routine-assignments` の `wide-world-sequence-maintenance-final_net10.0_20261126060354.trx` と `wwi-sequence-maintenance-preflight.log`。

`WideWorldImportersDW.Integration.GetLastETLCutoffTime` の読み取りと0行時の分岐を、公開 C# と型付きの通知・エラー定義から復元する。元の `sysname` 引数は宣言から保持する。G の隔離 DB で既存の締め時刻、列名、正常時の戻り値0、該当行なしの `PRINT` と例外番号・状態・文言を原本と比較した。採番補正を含めた実機試験2件が合格し、全体スキーマ事前検証では同手続きの診断が消えて23件から22件に減った。証跡は同じ領域の `wide-world-dw-cutoff_net10.0_20261126061957.trx` と `wwi-dw-cutoff-preflight.log`。

`WideWorldImportersDW.Integration.GenerateDateDimensionColumns` の出力で、`nvarchar` の長さ、整数から Unicode 文字列への変換、`DATENAME` と `DATEPART(iso_week,…)` を公開 C# から復元する。空白などを含む SQL 列名は結果型のプロパティに保存する。G の隔離 DB で英語と日本語のセッションそれぞれ6入力を照合した。NULL、うるう日、ISO 週の年境界、会計年度の境界を含む14列の名前・型・NULL 許容性・値が一致した。証跡は同じ領域の `wide-world-dw-date-dimension-columns_net10.0_20261126062754.trx`。

`Integration.PopulateDateDimensionForYear` は対象表・日付列、参照関数、投入列、失敗通知を型付きで保持し、所有者実行と取引を含む手続きに戻す。隔離 DB では2020年の既存行を1件保持し、残る365行を原本関数の出力と照合した。再実行後も366行で、9999年では会計年度 `10000` の `nvarchar(4)` 変換が SQL エラー8115になり、途中の投入行が残らなかった。同じ Unicode 桁あふれを C# の変換にも適用した。全体スキーマの診断は21件から20件に減った。証跡は同じ領域の `wide-world-dw-date-population-verified_net10.0_20261126063906.trx` と `wwi-dw-date-population-preflight.log`。

都市、顧客、社員、支払方法、在庫品目、仕入先、取引種別のステージング移行7手続きは、業務キー、移行先表、コピーする列、履歴の終端日時、取り込み履歴名を型付きの公開 C# に保持する。復元後は最新の未完了取り込み履歴を選び、新しい履歴の最初の開始日時で旧履歴を閉じ、行追加・取り込み履歴・締め時刻の更新を一つの取引で行う。G の隔離 DB で7手続きを作成し、支払方法の正常時と、未完了履歴がない異常時のロールバックを確認した。全体スキーマの変換診断は20件から13件に減った。証跡は同じ領域の `wide-world-dw-staged-dimensions_net10.0_20261126064544.trx` と `wwi-dw-staged-dimensions-preflight.log`。

受注、発注、売上、在庫、取引のファクト移行5手続きは、公開 C# に参照するディメンションとキー、開始時刻を除き終了時刻を含める履歴条件、または最新履歴の選択を保持する。対象キーによる削除、全件切り捨て、追記の三形を SQL Server で復元する。G の隔離 DB では5手続きを作成し、発注で境界日時に旧履歴を使い無関係な発注を保つこと、在庫で最新キーと未登録キーの `0` を使うこと、失敗時に全件切り捨てとステージングの更新が共に戻ることを確認した。全体の変換診断は13件から8件に減った。証跡は同じ領域の `wide-world-dw-staged-facts_net10.0_20261126065333.trx` と `wwi-dw-staged-facts-preflight.log`。

在庫移動はファクト移行と同じキー照合を使い、原本の日時列名 `Last Modifed When` と `MERGE` の照合キー・更新列・投入列を保持する。`Integration.GetLineageKey` は `sysname` と `datetime2(7)` を受け、原本と同じ列名で新しい履歴キーを返す。G の隔離 DB で履歴を採番し、同じ移動キーを保持する更新と新規行の追加、100 ns精度の締め時刻を確認した。DW全体の診断は8件から構成手続き6件に減った。証跡は同じ領域の `wide-world-dw-movement-lineage_net10.0_20261126065943.trx` と `wwi-dw-movement-lineage-preflight.log`。

`Application.Configuration_ReseedETL` は締め時刻、対象ファクト・ディメンション、および初期行の列と値を型付きの公開 C# に保持し、元と同じ順で SQL Server に復元する。G の隔離 DB で2回実行し、ファクト6表が空、ディメンション7表はキー0の初期行だけ、締め時刻は2012年12月31日になることを確認した。日付表、取り込み履歴、ステージングの既存行も保持した。変換診断は6件から5件に減った。証跡は同じ領域の `wide-world-dw-etl-reseed_net10.0_20261126070521.trx` と `wwi-dw-etl-reseed-preflight.log`。

`Application.Configuration_ApplyPolybase` は接続先、ファイル形式と区切り文字、外部表の列型・幅・NULL 許容性、拒否件数を型付きの公開 C# に保持する。元の3つの動的 DDL は取り込み時に構文解析して照合し、復元は構造化した定義から組み立てる。G の隔離 DB で手続きを実行し、PolyBase 未導入の警告、戻り値0、外部表0件を確認した。外部接続を作る分岐は実機の未導入環境で実行していない。変換診断は5件から4件に減った。証跡は同じ領域の `wide-world-dw-polybase-verified_net10.0_20261126071240.trx` と `wwi-dw-polybase-preflight.log`。

`Application.Configuration_ApplyPartitionedColumnstoreIndexing` はパーティション境界と方式、ファイルグループ、ファクト表の主キーと索引列を型付きの公開 C# に保持する。G の隔離 DB に復元して2回実行し、6つの列ストア索引、うち5つのパーティションスキーム、6境界、`USERDATA` の割り当て、発注表の2列主キーと投入した原本行の全値を確認した。検証 DB と MDF・LDF・NDF の削除も確認済み。全体スキーマ事前検証の変換診断は4件から3件に減った。証跡は同じ領域の `wide-world-dw-partitioned-columnstore-verified_net10.0_20261126073332.trx` と `wwi-dw-partitioned-columnstore-preflight.log`。

`Application.Configuration_ConfigureForEnterpriseEdition` は3つの呼び出し先と呼び出し順を公開 C# に保持する。G の隔離 DB に復元し、呼び出しを記録する手続きで列ストア、メモリ最適化、PolyBase の実行順と、呼び出し元の戻り値0を確認した。呼び出し先の実処理を併せた受入には、メモリ最適化構成の復元が必要。全体スキーマ事前検証の変換診断は3件から `Configuration_EnableInMemory` と `Configuration_PopulateLargeSaleTable` の2件に減った。証跡は同じ領域の `wide-world-dw-enterprise-sequence-final_net10.0_20261126074105.trx` と `wwi-dw-enterprise-sequence-preflight.log`。

`Application.Configuration_EnableInMemory` はステージング表12件の列型・幅・精度、NULL 許容性、採番、主キーを公開 C# に保持する。元の動的文と制御構造を構文解析で照合し、復元時に SQL Server 向けの DDL を再生成する。G の隔離 DB で旧ディスク表の置換、12表の `SCHEMA_ONLY`、メモリ最適化ファイルグループ、スナップショット設定、再実行後の行保持、検証用のファイルとフォルダーの消失を確認した。原本の保存先計算は物理ファイル名の `WideWorldImportersDW.mdf` に依存するため、隔離フォルダー内の MDF 名だけを同じにした。全体スキーマ事前検証の変換診断は `Configuration_PopulateLargeSaleTable` の1件。証跡は同じ領域の `wide-world-dw-in-memory-with-new-fixture_net10.0_20261126075138.trx` と `wwi-dw-in-memory-preflight.log`。

同じ候補で `TPC_C` のスキーマを事前検証した。変換診断は `delivery`、`neword`、`ostat`、`payment`、`slev`、`sp_updstats` の手続き6件に絞られている。証跡は同じ領域の `tpc-c-current-preflight.log`。

`TPC_C.dbo.slev` の直近注文数、重複を除く集計、クエリヒント、エラー時の結果、取引を公開 C# から復元する。`dbo.sp_updstats` は明示された `dbo` の実行主体と SQL Server の統計更新呼び出しを保持する。G の隔離 DB で `slev` の4入力を原本と照合し、統計更新の実行権限だけを持つ利用者から `sp_updstats` を実行できることと、検証 DB の削除を確認した。全体スキーマの変換診断は `delivery`、`neword`、`ostat`、`payment` の4件。証跡は同じ領域の `tpc-c-slev-stats-execution_net10.0_20261126080806.trx` と `tpc-c-slev-stats-preflight.log`。

`TPC_C` の `delivery`、`neword`、`ostat`、`payment` では、取引、変数、分岐・反復、表ヒント、更新と `OUTPUT INTO`、結果セットを許可した構文ノードで保持する。公開 C# の定義から SQL Server の構文を再構成し、再解析した構造とエラー報告に関わる元の行位置が一致する場合だけ採用する。G の隔離 DB で全9表と6手続きのスキーマ照合が通り、作れなかったオブジェクトは0件だった。証跡は同じ領域の `tpc-transactional-procedure-lines_net10.0_20261126145432.trx`。

現行候補の全データ試験では、`TPC_C` の9表599,273行と手続き・関数6件、`WideWorldImportersDW` の29表923,643行と手続き・関数25件が原本と一致した。両 DB の未復元オブジェクトは0件。TPC_C の注文照会は顧客ID・姓・該当なしの3入力で全結果セットを照合した。各検証 DB、MDF・LDF、一時ストアは消失を確認した。証跡は同じ領域の `tpc-transactional-procedure-data-final-probe/data.trx` と `wide-world-dw-data-current/data.trx`。

| 公開メンバー | 必要な理由 |
| --- | --- |
| `SecurityFunctions.RestoreTransactionalProcedure` | インポートされた C# アセンブリが、取引手続きの検証済み構文と引数の対応を SQL Server 書き戻し処理へ渡す。実行には SQL Server が必要。 |

`AdventureWorks2016` の最新スキーマ事前検証では、計算列、CHECK、DML トリガーと、ビュー・手続き・関数の変換が残った。計算列には `ISNULL` を含む数値の加減乗算、`hierarchyid.GetLevel()`、関数で作る口座番号、Unicode 文字列への変換がある。従業員の CHECK 2件は日・年単位の `DATEADD` を含む。証跡は同じ領域の `adventureworks2016-current-preflight.log`。

加減乗算、`ISNULL`、幅付き Unicode 変換、階層レベル、日・年の `DATEADD` を型付きの制約・計算列モデルに追加した。AdventureWorks2016 の実際の計算列9件と CHECK 2件を公開 C# から G の隔離 DB に復元し、列の宣言型・NULL 許容性・永続化、数値・NULL・階層・文字列の結果と、不正な生年月日・入社日の拒否を確認した。WideWorldImporters の既存計算列8件も回帰合格。AdventureWorks2016 全体の事前検証では、計算列・CHECK の変換診断は12件から関数に依存する `Sales.Customer.AccountNumber` だけに減った。通常版5件の計算式10件は原本の目録で一致した。証跡は同じ領域の `aw2016-computed-check-verified_net10.0_20261126081830.trx` と `aw2016-expression-preflight/schema.log`。

`Sales.Customer.AccountNumber` の型付き計算式に `dbo.ufnLeadingZeros` の参照を保持し、公開 C# の関数から `SCHEMABINDING`、`varchar(8)`、`REPLICATE`、`DATALENGTH` を復元する。SQL `int` の幅不足は `*` になるが、`bigint` ではエラー8115になるため、生成 C# から元の整数型を取得する。G の隔離 DB で関数が表より先に作られ、NULL・負数・整数の上下限を含む7入力と口座番号および列定義が原本と一致することを確認した。証跡は `F:/Seamless/verification/non-northwind-routine-assignments/aw2016-account-int-type_net10.0_20261126083051.trx`。

AdventureWorks2016 全体の事前検証から口座番号と依存関数の診断が消えた。文書・購買注文・販売注文のステータス表示関数では、整数の定数パターンと既定分岐を持つ `switch` 式の診断が残った。証跡は同じ領域の `adventureworks2016-account-preflight.log`。

整数の定数パターンと既定分岐を持つ C# の `switch` 式を、分岐順を保持した SQL Server の `CASE` として生成する。文書・購買注文・販売注文のステータス関数を G の隔離 DB に戻し、NULL・範囲外・有効なステータスを含む各10入力の戻り値を原本と照合した。口座番号と既存計算列、取り込み診断を含む4試験が合格。証跡は同じ領域の `aw2016-status_net10.0_20261126083547.trx`。

修正版の全体事前検証から3件のステータス表示関数の診断が消えた。残るスカラー関数には `ufnGetAccountingEndDate` のミリ秒指定 `DATEADD`、価格・原価3関数のローカル変数の SQL 型、`ufnGetStock` の NULL 許容な整数の集約がある。証跡は同じ領域の `adventureworks2016-status-preflight.log`。

変換関数とビュー翻訳を SQL Server と照合する既存試験2件も合格した。口座番号とステータス関数の検証で作成した DB の登録は0件で、G の MDF・LDF も消失した。証跡は同じ領域の `aw2016-conversion-regression_net10.0_20261126083801.trx`。

`dbo.ufnGetAccountingEndDate` のミリ秒指定 `DATEADD` を公開 C# から再生成する。`datetime` の丸めを含む元の値 `2004-06-30 23:59:59.997` と戻り型を G の隔離 DB で照合した。関連する4試験が合格し、AdventureWorks2016 全体の事前検証から同関数の診断が消えた。証跡は同じ領域の `aw2016-accounting-date_net10.0_20261126084222.trx` と `adventureworks2016-accounting-date-preflight.log`。

`money` と `smallmoney` は公開 C# で型を指定した変換として保持し、ローカル変数の宣言と変換を SQL Server の同じ型へ戻す。価格・原価関数3件を G の隔離 DB で実行し、製品707の履歴の開始日・終了日、終了日なし、該当行なし、NULL 入力を原本と比較した。関連5試験と、正負の丸め・型の境界・範囲外エラーを含む SQL Server 照合2試験が合格。証跡は同じ領域の `aw2016-money-history_net10.0_20261126084659.trx` と `aw2016-money-oracle_net10.0_20261126084744.trx`。

全体事前検証から価格・原価3件の診断が消えた。`ufnGetStock` の `SUM(int)` は、空の入力が NULL になる SQL Server の式から `IF` による 0 への置換を行う。既存の LINQ の `Sum` は空の入力を0にするため、SQL の集約と空入力の扱いを区別する必要がある。証跡は同じ領域の `adventureworks2016-money-history-preflight.log`。

公開 C# の SQL Server 用整数 `Sum` を、空入力で NULL を返す `SUM` として再生成する。集約結果を1回だけ代入し、`ufnGetStock` 自身の NULL 分岐で 0 にする。原本と G の隔離 DB で製品1の非ゼロ在庫、倉庫6で該当しない製品、存在しない製品、NULL 入力を照合した。価格・日付の回帰を含む5試験が合格。証跡は同じ領域の `aw2016-stock-singleton_net10.0_20261126085503.trx`。

全体の事前検証から在庫関数の診断が消えた。残る `NATIVE_SQL_OBJECT` はビュー9件、手続き10件、テーブル値関数1件。別途、表トリガーの型付き定義も未対応。証跡は同じ領域の `adventureworks2016-stock-preflight.log`。

`Production.vProductModelCatalogDescription` の XML `value()` に、XQuery と `nvarchar(n)` または `nvarchar(max)` の戻り型を保持する。G の隔離 DB に製品カタログ用の XML スキーマとビューを復元し、原本の全結果と出力列定義を照合した。関連6試験が合格し、検証 DB と MDF・LDF の消失を確認した。証跡は同じ領域の `aw2016-xml-value_net10.0_20261126090303.trx`。

`Sales.vStoreWithDemographics` の XML `value()` について `money` と `int` も公開 C# から再生成する。G の隔離 DB で店舗属性の701行・12列、製品カタログの6行・25列について、原本の結果値と列定義を照合した。回帰を含む7試験が合格。証跡は同じ領域の `aw2016-xml-store_net10.0_20261126090843.trx`。

翻訳した C# の XML 評価を SQL Server と照合する試験も合格。全体の復元前診断 `NATIVE_SQL_OBJECT` は両ビューが解消して20件から18件になった。XML の `nodes()` を `CROSS APPLY` または `OUTER APPLY` で使う6ビューは引き続き対応が必要。証跡は同じ領域の `aw2016-xml-store-oracle_net10.0_20261126090941.trx` と `adventureworks2016-xml-store-preflight.log`。

公開 C# の `XmlFunctions.Nodes` を SQL Server の `CROSS APPLY` または `OUTER APPLY` に戻す。節への参照は同じ SQL 問い合わせ内に保ち、元の XML 文書をルートとする XQuery を評価できるようにする。応募者ビュー13行・16列と連絡先ビュー10行・17列の全値・列定義を G の隔離 DB で原本と比較した。回帰を含む9試験が合格。証跡は同じ領域の `aw2016-xml-apply_net10.0_20261126091752.trx`。

全体の復元前診断 `NATIVE_SQL_OBJECT` は18件から16件になった。学歴・職歴・人口統計の3ビューは XML の節展開を通過し、日時文字列の変換が未対応になった。製品手順ビューは数値文字列の変換が未対応。C# 評価の比較試験も合格。証跡は同じ領域の `adventureworks2016-xml-apply-preflight.log` と `aw2016-xml-apply-oracle_net10.0_20261126092157.trx`。

SQL の `DISTINCT` が指定されていない XML 節の射影を、公開 C# の `XmlFunctions.ProjectRows` として区別する。C# のビューは既存の `ISet` に従う。SQL の復元では同じ値を返す複数の節を保持し、明示の `DISTINCT` があるときだけ重複を除く。2節、節なし、NULL 文書を使い、行数、文書ルートを参照した値、CROSS と OUTER の差を実機で確認した。関連10試験が合格。証跡は同じ領域の `aw2016-xml-apply-duplicates_net10.0_20261126092942.trx`。

XML 列を直接返す `SELECT` も、重複を除かない射影を表す `SqlProjection.ProjectRows` に変換する。AdventureWorks の `HumanResources.vEmployee` は XML 型の `AdditionalContactInfo` を直接返す。SQL Server はこの列に `DISTINCT` を適用できない。既存の生成物を再利用する判定に使うビュー翻訳器の版を更新した。

XML の学歴・職歴・人口統計ビューでは既定照合順序の `REPLACE` と書式101の `CONVERT(datetime,…)` を復元する。製品手順では XML 節を2段階で展開し、`decimal(9,4)` の工数を保持する。人口統計の `bit` も保持する。学歴16行・13列、職歴30行・11列、人口統計19,972行・13列、製品手順131行・11列の全値と列定義を比較した。関連14試験と C# 評価の照合1試験が合格。証跡は同じ領域の `aw2016-xml-conversions_net10.0_20261126093802.trx` と `aw2016-xml-conversions-oracle_net10.0_20261126093732.trx`。

`Sales.vSalesPersonSalesByFiscalYears` は、6か月加算した受注日から年を求め、集計前の同値行を保持し、文字列キーに公開 C# の照合順序を適用する。年別の `SUM` が返す `money` は精度・範囲を表す SQL Server 用変換として C# に生成する。G の隔離 DB で14行・7列の全値と列定義を原本と比較し、同じ日・同じ金額の受注2件を両方加算することと6月30日・7月1日の年境界を確認した。回帰を含む3試験が合格。証跡は同じ領域の `aw2016-fiscal-duplicate_net10.0_20261126100024.trx`。

AdventureWorks2016 全体の事前検証からビューの変換診断がなくなった。証跡は同じ領域の `adventureworks2016-fiscal-money-preflight.log`。

引数のない `PRINT` 手続きは、生成された C# の `ISqlProcedureControl` 呼び出しを解析し、`ERROR_*()`、通知の式と順序、`SET NOCOUNT ON`、戻り値0を SQL Server に復元する。転送用目録が全手続きに設定する `HasMutation` は、`PRINT` だけと確認した構文で補正する。`dbo.uspPrintError` は原本と G の隔離 DB で `CATCH` 内外の SqlClient 通知と戻り値が一致した。証跡は同じ領域の `aw2016-print-transfer_net10.0_20261126100924.trx`。

`SqlRecursiveCte.Project` の初期項、再帰項、結果射影、再帰上限を公開 C# から読み、SQL Server の再帰 `UNION ALL` と `OPTION (MAXRECURSION ...)` に戻す。行識別用の `object` は SQL の射影に含めず、重複は `UNION ALL` で保持する。従業員の2手続きでは `hierarchyid` の比較、`GetAncestor`、`ToString` を復元する。G の隔離 DB で部品表87行、使用先100行、上司2行、部下8行の値、結果列定義、指定の並び順、NULL 引数の結果が一致した。循環する部品を追加した試験は `MAXRECURSION 25` で SQL Server のエラー530を返した。既存の通知・売上ビューを含め3試験が合格。証跡は同じ領域の `aw2016-recursive-result_net10.0_20261126102319.trx`。

再帰手続きの対応時点では、全体事前検証に手続き5件、テーブル値関数1件、表トリガー10件が残った。証跡は同じ領域の `adventureworks2016-recursive-hierarchy-preflight.log`。

`dbo.uspLogError` の公開 C# から、整数の `OUTPUT` 既定値、条件分岐、`TRY/CATCH`、ログの挿入、`@@IDENTITY`、`dbo.uspPrintError` 呼び出しを復元した。エラー行番号は元の SQL における文の行を保持し、`CREATE` 前のコメントと空行も数える。G の2つの隔離 DB で元定義と復元定義を実行し、捕捉エラーなし、正常記録、コミット不能な取引、CHECK 違反による記録失敗の4ケースで、戻り値・出力引数・ログ行・通知（エラー行番号32を含む）を照合した。最新の実機近接試験2件が合格し、全体事前検証は手続き4件、テーブル値関数1件、表トリガー10件まで絞れた。証跡は同じ領域の `aw2016-logerror-line_net10.0_20261126103717.trx` と `adventureworks2016-logerror-first-preflight.log`。

従業員のログイン・個人・採用情報を変更する3手続きは、引数の型、キーと更新列、給与履歴の挿入、取引とエラー処理を型付きの公開 C# 定義に保持していた。2026年12月24日に、この専用の形（`RestoreKeyedUpdate`）はやめ、文を1つずつ訳した普通の C# に替えた（[素直な C# への変換](20261224-素直なCSharpへの変換.md)）。以下は当時の検証で、SQL Server へ復元して実行した。原本と復元先で `dbo.Flag`、`hierarchyid`、文字列幅と引数順を照合した。給与履歴の重複時に従業員の変更を取り消し、成功した給与履歴1行と、エラー2627のログ1行が残ることを確認した。エラー行番号も一致した。回帰を含む2試験が合格。全体事前検証に残るのは全文検索手続き1件、テーブル値関数1件、表トリガー10件。証跡は同じ領域の `aw2016-keyed-update-result_net10.0_20261126105157.trx` と `adventureworks2016-keyed-update-preflight.log`。

2026年11月30日の実装では、外部DBから取り込んだ `HumanResources.uspUpdateEmployeeHireInfo` の対応する定義を Gateway の実行経路にも登録する。従業員更新と給与履歴挿入は同じ取引で実行し、給与履歴の主キー重複時は取引を取り消した後、捕捉したエラーを渡して `dbo.uspLogError` を一度呼ぶ。

AdventureWorks2016 の `HumanResources.dEmployee` と `Purchasing.dVendor` は `INSTEAD OF DELETE` と `NOT FOR REPLICATION`、対象0行での早期終了、通知、取引の取消を型付きの公開 C# から復元する。G の隔離 DB で元定義と復元先を実行し、対象2行で通知が1件、エラー3609、対象行の保持、先行書き込みの取消を照合した。トリガーが呼び出す手続きは、書き出し対象に存在し、引数を省略できることを検査する。回帰を含む3試験が合格し、検証 DB と物理ファイルは消失した。証跡は同じ領域の `aw2016-delete-trigger-notifications_net10.0_20261126110650.trx`。

`Production.iWorkOrder` と `Production.uWorkOrder` の `inserted` からの挿入と `UPDATE(列)` を型付きの公開 C# から復元する。対象外列または対象0行の更新で履歴が増えないこと、元定義が `ActualCost` を省略する更新でエラー515が記録され取引が取り消されることを G の隔離 DB で照合した。各文の開始行と分岐の構造を保持し、`ErrorLog.ErrorLine` は原本・復元先とも16になった。同じ候補で `pubs` と AdventureWorksDW2016 のスキーマおよび既存トリガーも一致した。実機の回帰を含む5試験が合格。全体事前検証に残る表トリガーは6件。証跡は同じ領域の `trigger-error-line-branches_net10.0_20261126113301.trx` と `adventureworks2016-work-order-triggers-preflight.log`。

AdventureWorks2016 の購買トリガーは、`INSERT ... SELECT` の内部結合、`UPDATE ... FROM`、相関する `SUM`、`IN (SELECT ...)` を型付き定義に保持する。G の隔離 DB で複数注文の改訂番号、`Status` を含む更新時の改訂抑止、明細と注文の小計を照合した。明細2行の単価更新から結合による履歴4行が発生し、挿入時の3行と合わせた全7行が原本と一致した。対象外の明細は更新日時を保持する。既存トリガーを含む5試験が合格し、検証 DB と物理ファイルは消失した。全体の事前検証では購買の3件が解消し、人物・販売の表トリガー3件、全文検索手続きとテーブル値関数各1件が残る。証跡は同じ領域の `aw2016-purchase-detail_net10.0_20261126114114.trx` と `adventureworks2016-purchase-triggers-preflight.log`。

AdventureWorks2016 の人物と販売明細のトリガーは、XML の `.exist()` と `.modify()`、SQL の `inserted`・`deleted` との結合を型付き定義に保持する。`IndividualSurveySchemaCollection` を再作成した隔離 DB で、空の XML の補完、既存調査項目の保持、販売明細の追加・更新・削除による購入額と取引履歴を照合した。販売注文ヘッダーでは `datetime` の会計年度境界、引数なしスカラー関数、出荷済み注文だけの相関集計を復元した。書き出し前に呼び出す関数の存在と引数を検査する。隔離 DB で担当者と地域の累計、対象外の行、改訂番号が一致した。既存トリガーを含む7試験が合格。証跡は同じ領域の `aw2016-remaining-triggers_net10.0_20261126115415.trx`。

AdventureWorks2016 の表トリガーの変換診断は0件。複文テーブル値関数 `dbo.ufnGetContactInformation` では、SeamlessDB で実行する C# の分岐と行の列挙を、SQL Server の条件分岐と戻り表への挿入へ変換する。G の隔離 DB で原本の引数・結果列の定義と、従業員・仕入先担当者・店舗担当者・個人顧客・NULL・該当なしの結果が一致した。証跡は同じ領域の `contact-function-native-test_net10.0_20261126152408.trx`。

DB 全体の再検査で残った `dbo.uspSearchCandidateResumes` は、公開 C# の型付き構文から `FREETEXTTABLE` と `CONTAINSTABLE`、呼び出し元としての実行、引数の既定値を再生成する。実機 `14700F` では全文検索のインストール状態が0。書き出し先 DB の作成前に機能不足を診断することを実機で確認した。検索順位と結果の比較は全文検索付きの環境で行う。証跡は `adventureworks-full-text-roundtrip-first_net10.0_20261126163939.trx`。

AdventureWorks2017・2022・2025 は全定義の変換を通過し、同じ全文検索の要件で停止した。AdventureWorks2019 では DB ダイアグラムの関数1件と管理手続き7件が未変換で、全文検索の実行条件を確認する前に停止した。証跡は `F:/CodexTemp/AIHarness/runs/20261126-171837-accept-seamless-whole-schema-residual-verified` の各年版ログ。

| 公開メンバー | 必要な理由 |
| --- | --- |
| `ImportedDatabaseRoutineAttribute.ReturnTableTypes` | 公開 C# から戻り表を再生成する際に、C# の型から区別できない元の SQL Server の文字列型・長さなどを戻り列の順番で保持する。 |
| `SecurityFunctions.RestoreRoleMaintenance` | 所有者として実行する SQL Server 固有のロール作成とメンバー追加を、公開 C# で操作と引数として表し、SQL Server への書き出しで引用処理を組み立てる。 |
| `SecurityFunctions.RestorePolicyRemoval` | SQL Server 固有のポリシー解除を公開 C# で表し、ポリシーと述語関数を順に外す処理を生成する。 |
| `SecurityFunctions.RestoreTemporalReactivation` | 取り込み後の時系列テーブルの期間、履歴表との関連付け、取り外す一時トリガーを公開 C# で表す。 |
| `SecurityFunctions.RestoreSimulationCleanup` | データ投入の後に外す手続きと関数の名前と順序を公開 C# で表す。 |
| `ImportedDatabaseRoutineAttribute.NativeSnapshotLanguage` | ネイティブ関数を復元する際に、C# の関数本体からは決まらない SNAPSHOT アトミックブロックの言語を保持する。 |
| `ImportedDatabaseRoutineAttribute.IsNativeTableFunction` | インラインテーブル値関数の C# から、SQL Server のネイティブコンパイル指定を復元する。 |
| `SecurityFunctions.GeneratedRoutineIsMember` | 生成 C# の認証付きロール判定を既存の DB ロール経路で評価し、書き戻し時に `IS_MEMBER` を保持する。 |
| `SqlArithmetic.IsNullResult` | テーブル値関数の C# で既存の評価を保ち、公開 C# から `ISNULL` と `COALESCE` を区別して SQL へ戻す。 |
| `SecurityFunctions.RestoreColumnstoreMaintenance` | 列ストア付きの表・索引・キー列を公開 C# に保持し、設定手続きの SQL を生成する。 |

WideWorldImporters のロール作成・メンバー追加は、存在確認、`sysname` 引数、`QUOTENAME`、`EXECUTE AS OWNER`、通知と失敗時の再送出を復元する。取り込み時に対応する構文を照合し、公開 C# には選んだ操作と入力引数を保持する。G の隔離 DB で実行権限だけを持つ利用者が `]` を含む名前を扱えること、再実行で所属や成功通知が増えないこと、利用者が存在しない場合に元の SQL エラー番号を返すことを確認した。DB 全体の変換診断は26件から24件に減った。証跡は `wide-world-role-maintenance-verified_net10.0_20261126155952.trx` と `wide-world-schema-after-roles/schema.trx`。

`Application.Configuration_RemoveRowLevelSecurity` は、公開 C# にポリシーと述語関数のスキーマ名・オブジェクト名を保持する。G の隔離 DB ではポリシーの解除後に述語関数を削除し、別のポリシーから参照されている場合は51000を返した。参照を外した後の再試行と、解除済みの状態での実行も通った。全体の変換診断は23件。証跡は `wide-world-policy-removal-verified_net10.0_20261126161312.trx` と `wide-world-schema-after-policy-removal/schema.trx`。

`DataLoadSimulation.ReactivateTemporalTablesAfterDataLoad` の公開 C# には、任意で呼ぶセキュリティ設定手続きと、各表の期間列・履歴表・取り外すトリガーを保持する。隔離 DB で17表の期間と履歴表が再設定され、一時トリガーが消え、設定手続きが1回呼ばれることを確認した。全体の変換診断は22件。証跡は `wide-world-temporal-reactivation-first_net10.0_20261126161727.trx` と `wide-world-schema-after-temporal-reactivation_net10.0_20261126161932.trx`。

`Website.ActivateWebsiteLogon` と `Website.ChangePassword` は、公開 C# の型付き構文から所有者実行、人物と既存値の照合、`HASHBYTES`、設定のコピー、対象外の通知と例外を復元する。隔離 DB で実行権限だけの主体が対象行を更新でき、再有効化、誤った既存の値、設定の元になる行の変更を拒否することを確認した。TPC_C の全スキーマ回帰も合格。WideWorldImporters 全体の変換診断は20件。証跡は `wide-world-website-logon-first_net10.0_20261126162532.trx` と `wide-world-schema-after-website-logon.log`。

WideWorldImporters の商品・タグ・顧客・仕入先・人物の検索手続き5件を、`TOP` の引数、結合、検索条件、順序、JSON のルートを含む型付き構文から書き戻す。G の隔離 DB に必要な表の列と行を入れ、通常・NULL・該当なし・0件・複数行の JSON と結果型、負の制限値で返すエラー番号と行番号を原本と照合した。モジュールの先頭の空行も数えてエラー行を復元する。証跡は `wide-world-json-search-verified_net10.0_20261126163609.trx`。

`DataLoadSimulation.Configuration_RemoveDataLoadSimulationProcedures` は、同じスキーマの手続き19件と関数1件を公開 C# に保持する。G の隔離 DB で実行権限だけを与えた利用者が2回呼び、同じ名前の dbo 手続きは保持された。証跡は `filtered-rules-and-simulation-cleanup_net10.0_20261126165211.trx`。

AdventureWorks2016_EXT の3件の状態名関数は、tinyint の条件分岐と戻り値を編集可能な C# の switch として生成する。G の隔離 DB でネイティブコンパイルとスキーマバインドが有効であり、各関数の NULL と9種類の値、戻り値の切り詰めが原本と一致した。証跡は `native-status-first_net10.0_20261126165905.trx`。

`ufnLeadingZeros_native` は、整数の varchar(8) 変換とゼロ埋めを C# の文字列演算にする。SQL Server ではネイティブコンパイルを維持し、NULL、負数、幅8の値、収まらない値のアスタリスクを原本と照合した。非ネイティブ関数を参照する計算列も回帰確認した。証跡は `native-padding-regression_net10.0_20261126171236.trx`。

`ufnToRawJsonArray` の `CONCAT`、`LEN`、`REPLACE`、`SUBSTRING` を公開 C# から復元した。NULL、Unicode、8,000文字を超える入力、短すぎる入力のエラー537を原本と照合した。注文追跡の手続き2件では、一致・該当なし・NULL の結果セット、列型と行順が原本と一致した。データ投入手続きでは起動・投入・片付けの呼び出し順、注文の有無による開始日、終了日と名前付き引数を隔離 DB で照合した。証跡は `tracking-simulation-verified_net10.0_20261126170946.trx`。

`HumanResources.sp_GetEmployee_Person_Info_AsOf` は、公開 C# から時点の省略と明示 NULL の両方で現在のビューを読み、時点指定時に履歴を読む分岐を復元する。WideWorldImporters の車両温度手続きは、`OPENJSON` の対象パスと列型、元の JSON 断片、所有者実行、無効時のエラー状態を保持する。隔離 DB で100 ns 精度の日時、空の配列、JSON 構文エラー、列不足による一括取り消しを確認した。証跡は `temporal-read-vehicle-regression_net10.0_20261126172718.trx`。

AdventureWorks2016_EXT の注文追跡追加は、既存の追跡番号の再利用、新規時の採番、書き込み失敗時の取消とログ手続き呼び出しを復元する。従業員と連絡先の更新では、NULL の代入と保持、引数省略時の smallint の既定値、親より先に子を削除する順序を G の隔離 DB で確認した。行レベルポリシーでは、担当者に担当地域だけ、管理者に全地域、無所属の利用者に0件となった。ネイティブの会計日付関数2件は原本と値とネイティブ設定が一致した。証跡は `native-policy-temporal-final_net10.0_20261126174103.trx`。

WideWorldImporters の `Application.Configuration_ApplyColumnstoreIndexing` は、公開 C# から非クラスター化列ストア2件、クラスター化列ストア1件、主キーの付け直しと履歴表のページ圧縮を生成する。G の隔離 DB で実行権限のみの利用者が2回実行し、索引、圧縮方法、既存行を確認した。証跡は `columnstore-native-metadata-probe_net10.0_20261126175047.trx`。

AdventureWorks2016_EXT のネイティブ表形式関数2件は、行型のビット列と `ISNULL` を含む出力の型・NULL 許容性を復元する。 `CONVERT` を `ISNULL` の外に置くと SQL Server が結果列を NULL 許容と扱うため、出力へ適用する変換を `ISNULL` の引数に適用する。G の隔離 DB で割引を含む2注文と、その列定義・ネイティブコンパイル・スキーマバインドを原本と照合した。TableRules と行レベルポリシーの回帰を含む6試験が合格。証跡は `columnstore-native-metadata-verified_net10.0_20261126175543.trx`。

同 DB の出荷更新手続き3件は、ディスク表のトランザクション、メモリ表のアトミックブロック、競合時の再試行条件を公開 C# の型付き定義から復元する。G の隔離 DB で必須引数を名前で指定して残りを省略し、出荷日時の補完、税率0、両方の表の更新を確認した。メモリ表で二つ目の更新がオーバーフローした場合は一つ目の更新も取り消された。発注デモの初期化・リセットは、カーソル、採番値の保持、統計更新の指定、既定引数での行生成を同じ隔離 DB で確認した。証跡は `ship-wrappers-patched_net10.0_20261126180854.trx` と `aw-ext-demo-routines-probe_net10.0_20261126181257.trx`。

| 追加した公開型 | 根拠 |
|---|---|
| `ImportedDatabaseParameterDefaultAttribute` | SQL Server の出荷更新手続きには既定値の後に必須引数がある。受注登録にも、SQL の既定値と C# 型の既定値の表現が異なる引数がある。公開 C# で NULL・ビット・整数の既定値を引数ごとに保持し、同じ引数順と既定値を復元する。 |
| `SecurityFunctions.RestorePolicyApplication` | WideWorldImporters の行レベルポリシー再作成を、公開 C# にある判定関数と型付きポリシーから復元する。 |

AdventureWorks2016_EXT の受注登録手続き2件では、`OUTPUT`、読み取り専用テーブル値引数、ネイティブ手続きの `NOT NULL` と分離レベルを復元する。G の隔離 DB に公開 C# から書き戻し、同じテーブル型で明細を渡して採番結果、既定値、2件の明細を確認した。証跡は `sales-order-insert-tvp-probe_net10.0_20261126182204.trx`。

WideWorldImporters の冷蔵室の記録は、読み取り専用の `Website.SensorDataList` とその採番順を維持する。G の隔離 DB で空の引数、同一センサーの複数測定、100 ns 精度、エラー番号と途中更新の取消を確認した。証跡は `cold-room-tvp-patched_net10.0_20261126181820.trx`。

| 公開 C# の呼び出し | SQL Server に復元する操作 |
| --- | --- |
| `SecurityFunctions.RestoreTemporalDeactivation` | 履歴の保持を止め、期間を外し、読み込み中の旧行を履歴に書くトリガーを組み立てる。 |
| `SecurityFunctions.RestoreTransactionPartitionMaintenance` | パーティション関数・構成と、そこに配置する索引・キーを組み立てる。 |
| `SecurityFunctions.RestoreFullTextConfiguration` | 全文索引の構成と、検索手続きが作る結果を組み立てる。 |
| `SecurityFunctions.RestoreAuditMaintenance` | SQL Server の監査構成を型付きの定義から組み立てる。 |
| `SecurityFunctions.RestoreSimulationInstallation` | データ生成用の関数1件と手続き19件を、個別の構文モデルから組み立てる。 |
| `SecurityFunctions.RestoreWarehouseInMemoryConfiguration` | 倉庫の温度テーブル2件、Web 用テーブル型4件と手続き3件をメモリ最適化構成へ切り替える定義を組み立てる。 |
| `SecurityFunctions.RestoreDiagramObjectFlags` | データベース図の構成オブジェクトに対応する機能フラグを復元する。 |

時系列の解除では、期間を外した後のデータ読み込み、トリガーによる旧行の保存を G の隔離 DB で確認した。分割構成では、実行権限だけの主体が再実行しても範囲・索引・キー・既存行が保持された。全文検索は4索引と5検索手続きの SQL 生成まで確認した。現在の SQL Server インスタンスには全文検索機能がないため、索引の構築と検索結果比較は未検証。証跡は `wwi-partition-fulltext-routine-probe_net10.0_20261126190435.trx`。

監査の検証は、原本の定義読み取りと、生成したファイルの照合で行った。サーバー全体の監査を作成・削除する実機試験は自動承認で拒否された。証跡は `wwi-readonly-entire-plan.trx` と `wwi-readonly-entire-plan.log`。

この事前検証で残った `Application.Configuration_EnableInMemory` と `DataLoadSimulation.Configuration_ApplyDataLoadSimulationProcedures` の動的 SQL を解析した。公開 C# ではデータ生成用の20モジュール、メモリ最適化用の29コマンドを構文モデルで保持し、動的 SQL が必要な位置では、書き戻し時にモデルから文を組み立てる。メモリ最適化コンテナーのパスは原本と同じ変数参照を保つ。両手続きの全体を再生成し、構文エラーがないことを読み取り試験で確認した。

SQL Server の主キーが一様な ROW または PAGE 圧縮を使う場合、その設定も公開 C# に保持する。データ付きの復元では圧縮されたクラスター化主キーを行の投入後に作る。既存の非クラスター化主キーと同様に外部キーを作る前に確定する。

G の隔離 DB で、データ生成設定を実行して関数1件と手続き19件を作り、時系列解除と再開の呼び出し順を確認した。メモリ最適化設定は SQL Server が手続きの宣言を受け付けるところまで確認した。元の定義は既定のデータ領域へ固定名のコンテナーを作るため、この設定手続きの実行は検証対象から外した。ROW・PAGE 圧縮を持つ各1表の定義、8,192行の全値と、SQL Server の圧縮設定を実機で照合した。AdventureWorks2019 と WideWorldImporters は、同じ候補で全定義の事前検証に合格。証跡は `wide-world-config-full-plan-verified_net10.0_20261126194821.trx`。

SQL Server の直接書き出しと復元スクリプトの生成では、SeamlessDB の読み取り開始時点を固定して行を読む。ディスクに退避された範囲があるコレクションでは、ログの順序で行をたどり、確認読みをまとめて発行して最新の行だけを渡す。この指定は書き出し中の列挙に限定する。F の隔離ストアで更新と削除を含む5万キーのうち有効な33,333行を照合し、G の隔離 SQL Server DB で圧縮主キーと TableRules の実機回帰2件に合格した。証跡は `F:/Seamless/verification/non-northwind-routine-assignments/sequential-export-focused` の `store-compare/run.log` と `sequential-export-focused.trx`。

WideWorldImporters の `Website.Suppliers` は `geography` 列を射影する。通常の集合の `Select` を書き戻すと `DISTINCT` が生成され、SQL Server は非比較型を含むビューの作成を拒否する。SQL Server から取り込む射影が `geography` を含み、元の射影が重複を除去しない場合は、公開 C# の `SqlProjection.ProjectRows` にその性質を明示する。SeamlessDB 上のビューは既存の集合契約で評価し、SQL Server へ書き戻す際はこの呼び出しから重複を除去しない射影を生成する。

G の隔離 DB で、同じ座標値2行と NULL 2行が、復元したビューにそれぞれ残ることを確認した。WideWorldImporters のスキーマ試験では48表と3ビューを復元し、手続き・関数44件を照合した。試験の引数比較はテーブル値引数の型スキーマ、型名、順序、`READONLY` を SQL Server の目録から読み取る。作れなかったオブジェクトは0件。通常ビューも含む3試験の証跡は `F:/Seamless/verification/non-northwind-routine-assignments/wwi-spatial-and-routine-shape_net10.0_20261126214820.trx`。

同じ候補の全データ試験で、保存済みの WideWorldImporters のストアから48表・4,713,833行と3ビューの結果を照合した。書き出せなかったオブジェクトは0件。試験用 SQL Server DB と MDF・LDF の消失を確認した。証跡は `F:/Seamless/verification/non-northwind-routine-assignments/wide-world-all-data-with-config/sequential-retry/data-geography.trx`。

AdventureWorksDW2016_EXT は保存済みストアから33表・24,400,096行を復元し、行値、列ストア索引、PAGE 圧縮の主キー、手続き・関数3件の定義を照合した。書き出せなかったオブジェクトは0件。試験用 SQL Server DB と MDF・LDF の消失を確認した。証跡は `F:/Seamless/verification/non-northwind-routine-assignments/adventureworks-dw2016-ext-sealed-copy/data-sequential.trx`。当初失敗した16件のうち10件がデータ試験に合格し、全文カタログと索引を持つ AdventureWorks 系6件は全文検索を使える SQL Server での復元と照合が残る。

AdventureWorks 系6件のデータ試験では、原本と復元先の全文索引3件の作成完了を確認し、製品レビュー、文書の要約、履歴書の検索を実行する。履歴書検索は語形変化と類義語の組み合わせ4通りと一致しない語を試す。検索結果は重複を含む一致キーを比較する。SQL Server の索引統計で変化する関連度スコアは、列の型と値域を確認する。全件とも元の全文索引と試験の検索語は目録・データで確認した。全文検索の実行と復元先の照合には、全文検索機能が利用できる環境が必要。

2026-11-27 の指示により、SQL Server への直接書き戻しでは、接続先にネイティブ全文検索がない場合に AdventureWorks の全文索引を作らず、履歴書検索を全行走査へ切り替える。公開 C# から生成した手続きの全文表参照を、各行の Resume XML のテキストノードを検索する副問い合わせへ置換する。大文字・小文字とアクセントを区別しない部分一致とし、語形変化・類義語の展開は省略して全一致を同順位にする。全行走査の使用は書き出し結果に `FULLTEXT_SCAN` で記録する。公開 C# には元の索引定義が残り、全文検索のある接続先では元の手続きと索引を復元する。任意の全文検索 SQL、文書バイナリ内の検索、SQL ファイルへの書き出しはこの切り替えの対象外。

同 DB の行レベルポリシー作成手続きは、公開 C# の判定関数から関数の SQL を生成し、設定手続きに使う。G の隔離 DB で実行権限だけ付けた利用者が無効なポリシーを再適用し、2回目の実行、署名、ロール別の行制限、対象外行への UPDATE の拒否を確認した。証跡は `wwi-policy-application-patched_net10.0_20261126182635.trx`。

同 DB の受注・請求はテーブル値引数、シーケンス、単価計算、請求明細、JSON の配送イベント、在庫と入金待ち残高の変更を公開 C# から SQL Server に復元する。G の隔離 DB で、明細の数量エラーで受注ヘッダーも取り消されること、未ピッキングと二重請求が拒否されること、請求後の税・明細金額・在庫・残高を確認した。証跡は `wwi-website-invoices-patched_net10.0_20261126184224.trx`。

`Application.Configuration_PopulateLargeSaleTable` は件数の `bigint` 引数と既定値、取り外すキーと索引、検証付きで付け直す参照先と索引列を公開 C# に保持する。日付表の生成、列ストア構成、採番、日ごとの売上行生成、行グループの圧縮、履歴更新を元と同じ順で復元する。G の隔離 DB で原本の売上1行から365行を生成し、日付範囲、取込履歴、外部キー7件、副索引6件、列ストアと後片付けを確認した。証跡は同じ領域の `wide-world-dw-large-sale-first_net10.0_20261126075859.trx`。
