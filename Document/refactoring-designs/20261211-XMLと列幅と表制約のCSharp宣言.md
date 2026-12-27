# XML・列幅・表制約を C# で宣言する

## 変更前の構成

新規インポートの C# は、通常の列や関数の型をすでに C# で表す。XML と索引付き文字列は `__SqlColumns`、採番・キー・制約は `__SqlTableRules` に補足情報を持つ。SQL エクスポートはこれらを読み、SQL Server 用の目録と DDL を作る。

- 通常の `xml` も SQL Server の型付き XML も、現状の生成 C# では `string` になる。XML 演算は列の種別、型付き XML の検証は XML スキーマを使う。
- `[Key]` と `[ForeignKey<T>]` は C# の行型から主キー・外部キーを構成できる。既定の主キー名・昇順と既定の `NO_ACTION` 外部キーは、この宣言から出力できる。`__SqlTableRules` にある採番の整数型では、採番の有無、開始値、増分を判別できない。`InitialIdentityValue` は移行元の採番の最終値であり、現在は Seamless 側の採番の開始判断にも使われる。既存の SQL 出力の DDL は開始値と増分を使う。

## 採用済みの方針

現行の公開 C# を SQL 出力の正本とする。文字列の照合順序は既存の `[Collation]` を使う。製品リリース前の旧ソース・旧成果物との互換性は要件に含めない。独自の属性を追加する必要が生じた場合は用途と候補を提示して確認する。既存の DB を変更する作業はこの設計に含めない。

## 提案設計

- 検証先を指定しない XML は `SqlXmlValue` で宣言する。Manager はスキーマ付きの保存列を `SqlXmlDocument<TSchema>` または `SqlXmlContent<TSchema>` で宣言する。文書は根の要素が1つであり、内容は断片を許す。スキーマ型は `IXmlSchema.Definition` で XSD を提供し、取り込みでは `XmlSchemas` 名前空間の下にスキーマごとにまとめる。書き込み検証と公開版の SQL 書き出しは同じ型宣言を読む。
- 2026-12-25 の利用者決定で、文字列の幅は .NET 標準の `[MaxLength(n)]` で宣言し、キーも含めて列の型は `string` のままにする。根拠は、キーの上限が SQL Server の制約であって速さのためではないこと、公開した DB の保存形式では `FixedText<TBuffer>` のほうが読み書きが遅いこと、普通の文字列の操作が使えないこと。`n` は 1〜4000 の文字数。生成器は、文字列以外への指定、範囲外の値、`ColumnRules` の `Length` との二重の指定を SDB003 で止める。C# と SQL のどちらから書いても、長すぎる値はエラー 8152 にする。公開前の写しへ行を移すときも確かめるので、上限を短くした定義へ、入らない値を黙って移さない。長すぎる値で探したときは、見つからないだけで例外にしない。長さの決まった文字の型 `FixedText<TBuffer>` は、同じことを2つの書き方で書けて間違えやすいため削除した（同日の利用者決定）。取り込みの生成も `string` と `[MaxLength(n)]` を書く。保存の形が変わるので、前に取り込んだ DB は取り込み直す。
- 索引に必要な文字列の幅を、生成した列の `[MaxLength(n)]` で表す。SQL エクスポートも同じ値を読む。変換時は UTF-16 コード単位の長さ、照合順序、NULL、既存の外部 SQL Server 入出力を確認する。
- 2026-12-12 の見直しで、通常の文字列列に元の SQL 宣言を再現するための幅・固定幅の区別・別名型を生成することをやめる。`nchar(10)` は索引などが幅を必要としない場合、NULL を許す列なら `string?` として取り込む。書き出しでは文字列を `nvarchar` に対応付け、幅は列に `[MaxLength(n)]` があるときだけ使う。照合順序、キーと外部キー、採番など、Seamless の比較・制約・実行に使う情報は C# 宣言に残す。
- Manager の通常の保存列で `datetime` と `smalldatetime` は `DateTime` または `DateTime?` に対応付ける。元の格納型・バイト幅・精度を列ルールへ追加せず、書き出し時は C# の型から `datetime2(7)` を選ぶ。`GETDATE()` のように変換できる既定値は C# の既定値宣言で表現する。
- Unicode 文字列列の定数パターンを使う対応済みの `LIKE` / `NOT LIKE` 制約は、C# の CHECK メソッドに置く。公開メソッド `SqlLike.IsUnicodeMatch` は SQL Server の Unicode の比較で必要になる末尾空白を保持し、既存の照合処理と3値の真偽値を使う。公開 C# から SQL の CHECK 式を導出する。
- 同じ規則を Manager のスカラー関数の `DateTime` 引数・戻り値に適用する。関数に追加指定がなければ `RoutineRules` を生成せず、手書きの関数と同じように C# のシグネチャから名前と型を導出する。スキーマ結合や、C# の識別子と異なる引数名などの指定は保持する。
- 整数引数と ASCII のリテラルから `TruncateAnsi` などで幅を確定できるスカラー関数では、C# の式から `varchar(n)` とスキーマ結合を導出する。表や別の DB 関数を参照する場合はこの推定の対象外とする。
- スカラー関数のシグネチャで `decimal` は表の行と同じく `money`、`string` は `nvarchar(max)` に対応する。Manager の取り込みでは、返す文字列がすべて元の幅に収まると翻訳で確認した定数の条件分岐から、Unicode 文字列の戻り値の幅を省く。入力側の幅の制限は引き続き考慮する。
- Manager に取り込むビューの結果列は、通常の文字列・日時などを行の C# 型から判断する。固定幅と可変幅の Unicode 文字列を `string` で表し、照合順序はプロパティで宣言する。TDS は幅を指定していない文字列を `nvarchar(max)` として返す。XML の値を `DecimalValue` で直接読む列は、その呼び出しの精度と小数桁数から SQL の `decimal(p,s)` を生成する。金額型、ANSI の文字列や、明示された日時の桁数など、変換に必要な列情報は保持する。
- Manager に取り込むビューの XML 結果型は `SqlXmlValue?` とする。ビューや手続きが結果を読むときは型付きの XML 値からテキストを取り出す。書き出しでは XML 列をそのまま投影できる形を復元し、テキストから XML に変換する式には SQL の XML 変換を使う。表の XML スキーマコレクションは、書き込みの検証に使う箇所に保持する。
- Manager は `PK_<表名>_<キー列名を順に連結>` という制約名で、昇順・既定クラスター化・圧縮指定なしの主キーを `[Key]` だけで宣言する。SQL に書き出す制約名は `PK_<表名>` とする。表・制約などの名前や同じ表の索引名と衝突する場合、独自名や索引の非既定設定がある場合は `PrimaryKeyRule` を生成する。
- Manager に取り込む計算列は getter として記述し、元の SQL Server の `PERSISTED` を記録する列ルールは生成しない。書き出し時に索引のキー列・追加列、主キー、一意キー、外部キーの参照元列を調べ、該当する計算列を SQL Server 上で永続化する。
- SQL Server 固有の値を C# の型で表現する方針に従い、Manager で取り込む `smallmoney` の保存列とビューの結果列には `Seamless.Database.SqlServer.Types.SmallMoney` を使う。小数4桁を保持できる符号付き32ビットの単位数を持ち、作成時には既存の SQL Server 用の丸めと範囲検査を使う。C# の値から `decimal` へ変換して計算できる。書き出しでは保存列のプロパティ型とビューの C# の変換式から `smallmoney` を導出する。
- ビューの `money` は `Seamless.Database.SqlServer.Types.Money` で返す。SQL Server 固有の値を C# の型で表現する利用者指示に基づく値型で、符号付き64ビットの単位数で小数4桁を保持する。別のビューが読むときは `decimal` に変換でき、SQL に書き出すときは C# の変換式から `money` を導く。
- Manager は総桁数1〜28の `decimal(p,s)` の保存列を `FixedDecimal<TFormat>` で宣言する。`TFormat` の `Precision` と `Scale` が値の範囲、丸め、SQL 書き出しの精度を決める。同じ桁数の列は同じ型を使う。計算では `decimal` に変換できる。
- 翻訳ビューの結果行は C# の `record struct` で宣言する。FLinq は、主キー探索や非相関 `AVG` の再利用をビューの C# 本体、保存列、実行時の読取スナップショットから判断する。同じ形を手書きしたビューにも同じ証明を適用する。
- 同じ基準で、SQL Server が自動採番した制約名と、その自動命名を示すフラグ、SQL Server 固有の物理配置、書き出し専用の手続き構文を生成ソースから外せるかを点検する。計算列の保存方式と索引の関係、型精度を使う比較・変換、エクスポートで対象を解決する依存関係を確認してから、C# 側で意味を持たない項目を外す。
- SQL Server の定義を厳密に復元する直接書き出しでは、`[MaxLength(n)]` を付けない `nvarchar(n)` 列を `string` と `TableColumnRule.Length` で表す。Manager の取り込みでは、通常の文字列を `string` として宣言する上記の規則を適用する。
- 例の `DimAccount.AccountKey` は `[Key]`、`ParentAccountKey` は既存の `[ForeignKey<DimAccount>]` で表す。SQL 出力で表・列・参照先と既定の制約名を導出する。主キーのない表の内部行キーと公開主キーは区別する。複合キーの列順序は明示された C# の順序から決める。
- 採番の開始値と増分はオブジェクトの実行に使う型付き C# 宣言へ移す。採番の最終値はデータとともに扱う実行状態として切り出す。

| 公開宣言 | 根拠 | 用途 |
| --- | --- | --- |
| `SqlXmlValue` | XML の列を C# の型で区別する利用者指示 | XML の文書・断片を行の値として保持する |
| `SqlXmlDocument<TSchema>`、`SqlXmlContent<TSchema>`、`IXmlSchema` | XML の種類と制約を手書き可能な C# の型で表す利用者指示 | XML の文書・内容とスキーマを列の型で指定し、XSD を実際の書き込み検証と SQL 復元に使う |
| .NET 標準の `MaxLengthAttribute`（独自の属性は足さない） | 文字列の幅を `string` のまま宣言する利用者決定（2026-12-25） | 文字数の上限を書き込み時に確かめ、SQL の `nvarchar(n)` に使う |
| `ConversionFunctions.FitString(値,n)` | 複文テーブル値関数の戻り列の幅を C# の実行でも確かめる | 後ろの空白だけが入らなければ切り、それ以外で入らなければ 2628 で止める。NULL はそのまま |
| `ConversionFunctions.FitString(値,"varchar",n,照合順序)` | 同じ戻り列が `varchar(n)`・`char(n)`・`nchar(n)` のとき | 止め方は上と同じ。`varchar` と `char` の長さは照合順序の文字コードのバイト数で数え、無い文字は `?` にする。`char` と `nchar` は後ろを空白で埋める |
| `TableIdentity` | 採番を SQL 情報の写しから C# 宣言へ移す利用者指示 | 列と採番の開始値・増分を定義する |
| `TablePrimaryKey`、`TableKeyColumn`、`TableKeyLayout`、`TableKeyCompression` | 既存の `[Key]` で表せない動作も C# に明示する利用者決定 | 複合順序・索引・圧縮を持つ主キーを定義する |
| `TableForeignKey`、`TableForeignKeyColumn`、`ForeignKeyAction` | `CASCADE` などを C# に明示して維持する利用者決定 | 参照列・連鎖動作・検証状態を定義する |
| `TableUniqueKey` | 一意制約を手書きできる型付き C# で表す合意 | 行の C# プロパティを `nameof` で指定し、一意制約の列順と向きおよび制約名を定義する |
| `TableDefaultRule`、`TableCheckRule`、`TableAfterTriggerRule` | 手書きの C# 定義から SQL を復元し、表の匿名配列を廃止する合意 | C# の既定値プロパティ・検査メソッド・トリガーメソッドに名前や列の指定を添える。式や処理本体は宣言元の C# を読む |
| `TableColumnRule`、`SqlColumnStorage` | SQL の型名を複製せず、C# の型と宣言から列を復元する合意 | 型から導けない幅・精度・保存方式・XML スキーマだけを列の `nameof` に結び付ける |
| `TableTriggerRule`、`TableTriggerEvent` | 表の規則を C# の型・宣言に置く利用者指示 | トリガーの C# メソッド参照と実行条件を結び付け、同じ本体を実行と SQL 生成に使う |
| `TableIndexRule`、`TableIndexKind`、`TableXmlIndexKind` | 表の規則と列参照を型付きの C# で宣言する利用者指示 | `[Index]` のキー宣言に追加の設定を関連付け、XML・列ストア索引も C# の宣言から生成する |
| `TableForeignKey.ReferencedRow` | 特殊な外部キーも C# の行型と列の宣言に結び付ける合意 | `typeof` で相手の行型を指定し、同じ DB 内の表プロパティから実際の SQL 名を決める |
| `SqlRoutineType` と `SqlRoutineSignature` の型付き引数・戻り値 | SQL 固有のルーチン署名を型付き C# で表す合意 | C# メソッドだけで決まらない幅・精度・型付き XML・テーブル値引数などを宣言する |
| `ResultSet.WithoutRowCountNotification()` | SQL へ復元する動作を、実行にも使う手書き可能な C# の宣言に置く利用者指示 | 読み取り手続きが返す行に対する TDS の行数通知を抑え、SQL Server への復元時には `SET NOCOUNT ON` を生成する |
| `ISqlProcedureControl.SuppressRowCountNotification()` | 結果セットを返さない手続きでも、SQL へ復元する動作を実行に使う C# の本体に置く利用者指示 | 手続き内の行数通知を抑え、先頭の呼び出しから `SET NOCOUNT ON` を復元する |
| `FixedDecimal<TFormat>` と `IFixedDecimalFormat` | SQL Server 固有の型と制約を手書き可能な C# の型で表す利用者指示 | 保存可能な精度と小数桁数を型に置き、代入時の桁数検査と SQL への書き出しに使う |

## 影響範囲と検証

主な入口はインポート処理、生成された行型、レコードの保存・読み込み、Gateway の SQL 実行、C# からの目録読み取り、SQL スクリプトと直接出力。文字列容量の読み取り、XML の NULL と断片、XML スキーマによる検証、単一・複合・自己参照キー、採番の初期化と再開をそれぞれ試す。生成 C# に同じ型・キーを示す隠し定義が重複しないことと、SQL に出る型と制約が C# の編集に追随することを確認する。

## 合意状態

XML と文字列幅を C# で表し、SQL 出力を公開 C# から組み立てる方針は利用者が指定済み。外部キーの連鎖操作や特殊なキーの設定など、既存の C# 宣言で表せない動作も型付きの C# 宣言へ移して保持することを確認した。

## 手書きと SQL インポートの共通化

手書きの表と SQL インポート後の表は同じ C# 宣言から実行用のコードを生成する。公開済みの C# を直接エクスポートと復元用スクリプトで共有する。

1. 主キーが一列の場合は外部キーの参照列を省略する。既存の自動名と異なる制約名は `Name` で保持し、複合外部キーは参照列の組を明示する。1列だけの外部キーが慣例名 `FK_子_親` で、ほかの外部キーと名前が衝突しないときは `Name` を省く（2026-12-12）。このとき、書き出す名前は `FK_子_親_列` になる。
2. 採番、特殊な主キー・外部キーは、コレクション式とターゲット型のある `new` で書けるようにする。既定値は C# の型に置き、列の参照は `nameof`、型の参照は `typeof` から解決する。
3. 残る列・表・関数の重複情報を、C# の型や宣言へ移す。DEFAULT、CHECK、トリガーは既存の型付き C# の入口を使う。計算列はプロパティの式を使う。型で表せない入力は対象と理由を下見に表示する。追加の属性は利用者の確認を受ける。
4. 旧形式専用の生成と読み取りは、現行経路と試験の置き換え後に削除する。実行結果は統合仕様書と作業ツリーへ反映する。

検証は宣言のコンパイル、公開、SQL Server 実機での直接出力とスクリプト復元、Manager の右ペインの順に行う。標準の自己参照、名前付き・複合外部キー、連鎖動作、採番の次の値、照合順序と文字列幅、XML と地理型のデータを代表入力で照合する。

## 検証結果

実 SQL Server 連携2件を含む対象回帰18件に合格した。生成された C# から主キーの既定・非既定の構成、外部キーの連鎖操作、採番の開始値・増分を復元した。SQL Server と SeamlessDB の往復では XML の値2行と NULL 2行、索引付き文字列の `nvarchar(7)` を確認した。ビューの復元用 SQL ファイルからの復元も確認した。[試験ログ](../../Seamless/Database/Server/work/verification/typed-xml-live-sql-4/stdout.log)

別の診断で地理型の実データ取り込みは canonical の汎用保存コーデックが `SqlGeography` を解決できず停止した。地理型のテーブルとビューの定義は対象回帰で復元し、地理値は復元先 SQL Server で照合した。[地理型データの診断](../../Seamless/Database/Server/work/verification/typed-xml-live-sql-3/stdout.log)

手書き宣言の共通化では、単一列への外部キーから参照列の指定を省き、自動名と異なる名前だけを明示する。採番・主キー・外部キー・一意制約のコレクション式を出力し、コンパイラーは C# の定数評価で生成結果と手書きの両方を読む。SQL Server の空間型には DB の Canonical V1 保存から既存のバイナリーコーデックへ接続した。移行元の地理値2行と NULL 2行を SeamlessDB 経由で別の SQL Server DB へ直接出力し、SRID・緯度・経度と NULL を照合した。型付き一意制約、XML、固定幅の文字列、計算プロパティを含む近接9件が合格した。[試験ログ](../../bin/handwritten-csharp-20261211/r4/stdout.log)

空の `__SqlTableRules` を持たない標準表と、採番対象を誤った手書き宣言の診断を追加で確認した。文字列 CHECK の SQL 復元では列の型名を省略した場合に失敗したため、C# の `string` から `nvarchar` を導出する規則を比較式の読み取りにも適用した。実 SQL Server に直接出力した DB と復元用 `.sql` を適用した DB の両方で地理値・XML・NULL・文字列幅を照合し、CHECK の編集後の復元と書き込みも含む対象10件が合格した。[試験ログ](../../bin/handwritten-csharp-20261211/r6/stdout.log)

Manager の最初の実行では隔離データ領域を未指定のまま起動し、領域を使う3件が失敗した。同じビルドに隔離領域と生成器を指定した再試験では、15件が合格した。表グループの右ペイン、SQL 名を明示した関連、定義のみ・行込みの直接出力と復元ファイルを確認した。[Manager の試験ログ](../../bin/handwritten-csharp-20261211/manager-isolated/stdout.log)

## 列・ルーチンと対応済みの表ルール

複文テーブル値関数の戻り列で幅が指定された `nvarchar(n)` は、`string` と `[property:MaxLength(n)]` で生成する。関数の行は表への書き込みを通らないので、値を `ConversionFunctions.FitString(値,n)` に通して C# 実行でも長さを確かめる。SQL Server の実物で、長すぎる値は 2628、後ろの空白だけなら切って通ることを確かめて合わせた。書き出しは、呼び出しの長さが列の長さと同じときだけこの呼び出しを外し、違えば診断で止める。`varchar(n)`・`char(n)`・`nchar(n)`・`sysname` の列も同じ形で確かめ、列の型は戻り列の署名に残す（2026-12-25。前は明示の CONVERT と同じく黙って切っていて、戻した T-SQL にもその CONVERT が付いていた）。数え方は、手続きの一時表へ入れるときと同じ処理を使う。SQL エクスポートは戻り行型のコンストラクターとプロパティから列名・順序・幅・NULL 許容を取得し、列挙本体から分岐と戻り行を復元する。引数と戻り列の指定を C# から導出できる場合、別の署名を生成しない。

対応する DEFAULT・CHECK・挿入後トリガーは C# の本体と型付き指定に移した。特殊な外部キーは行型と列の C# 名で参照し、列の `SqlName` が C# の識別子と異なるケースを確認した。列宣言は `ColumnRules` に移し、AdventureWorks の試験用ソース71ファイルも同じ書き方に更新した。ルーチン署名は `RoutineRules` で幅・精度・テーブル値引数を型付きで表す。型付き XML の検証で XSD の改行を文字列リテラルへ変換する処理と、XML 値を MemoryPack の行として保存する処理を修正した。ローカル SQL Server を含む DB の対象14件が合格した。[試験ログ](../../bin/typed-remaining-rules-20261211/r7/stdout.log)

特殊索引・テンポラル表などのオプションと、対応する C# 本体を生成できていない表の規則では、匿名の `__SqlTableRules` が残る。

列と外部キーの変更後に Manager をビルドし、表の定義表示、元の SQL 名を含む関連表示、SQL Server への直接出力と復元用 SQL を含む15件が合格した。[Manager 試験ログ](../../bin/typed-remaining-rules-20261211/manager/stdout.log)

## 数を短い文字の型へ変換するとき

`CONVERT(varchar(3),12.34)` のように、数の文字が型の長さに入りきらないとき、SQL Server は切らない。型ごとに次のように決まっていて、C# も同じ番号で止める。`TRY_CONVERT` は変換の対象に入っていない。

| 元の型 | `varchar`・`char` | `nvarchar`・`nchar` |
|---|---|---|
| `decimal`・`numeric` | 8115 | 8115 |
| `money` | 234 | 234 |
| `smallmoney` | 292 | 292 |
| `float`・`real` | 232 | 8115 |
| `tinyint`・`smallint`・`int` | `*` になる | 8115 |
| `bigint` | 8115 | 8115 |
| `uniqueidentifier`（36文字に足りないとき） | 8170 | 8115 |

- 小数・金額・浮動小数・`uniqueidentifier` は、`ConversionFunctions.DecimalToString(値,2,"varchar",3)` のように、文字にする関数へ SQL の型の名前と長さを渡す。`char` と `nchar` の空白もここで埋める。金額だけは右に寄せ、前を空白で埋める（SQL Server の実物で確認）。PostgreSQL・MySQL・Oracle へ書き出すときも同じ。
- SQL の文を直接受け取る側も、`CONVERT`・`CAST`・`CONCAT` と、文字を受け取る関数（`LEFT`・`REPLACE`・`LEN` など）で、この同じ関数を使う。日時は `datetime` が `Jul  1 2004  3:04PM`、`datetime2` が `2004-07-01 15:04:05.1234567` の形になる。
- 長さの無い `DecimalToString(値,2)` を `TruncateAnsi` や `FixedAnsi` で包んだ C# は、文字にしてから切る。T-SQL でも、`nvarchar(max)` にしてから短い型へ変換する2つの `CONVERT` に戻す。
- 文字を `char(n)` にする関数は `FixedAnsi`、`nchar(n)` は `FixedUnicode` に分ける。1つの `Fixed` だったときは、`nchar` のビューや関数が T-SQL で `char` になり、文字コードに無い文字が `?` に変わった。
- PostgreSQL・MySQL・Oracle の「長ければ切る」変換は、足りる長さの文字にしてから `LEFT` などで切るので、この決まりでエラーになることはない。書き出したときの「入らなければエラー」は、取り込み直しても同じくエラーになる。
