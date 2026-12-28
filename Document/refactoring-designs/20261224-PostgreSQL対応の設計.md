# PostgreSQL・MySQL・Oracle を足す実装の設計

2026-12-24 に PostgreSQL 向けに書き、2026-12-25 に MySQL と Oracle も受け止められる形へ直した。段A は枝 `db/root` で実装した（画面の A4 は作りだけ済み）。段B の B1 は始めたところ。「案」は未決で、試して合わなければ変える。決まりの設計書は
`G:\GitHub\Seamless\Document\refactoring-designs\20261224-素直なCSharpへの変換.md`。
この文書はその「進め方」5 と 6 を、担当者に分けられる大きさまで割ったもの。

- **事実**: 2026-12-24 の作業ツリーのソースを読んで確かめたこと。行番号はその時点のもの。その後の変更でずれる。
- **下調べ**: 5つの下調べの報告にあり、私は実行して確かめていないこと。
- **案**: 私の設計判断。試していない。
- この設計のための組み立て、試験、SQL の実行、DB への接続は行っていない。

`…\` は `G:\GitHub\Seamless\Seamless\` を表す。

---

## 1. 結論

1. 作業は3段に分ける。**段A** は今の動きを変えずに差し込み口を作る（ルートの担当だけが行う）。**段B** は製品ごとの新しいファイルだけを書く（製品ごとの担当が、枝 `db/postgresql`、`db/mysql`、`db/oracle` で行う）。**段C** で登録し、画面に出す。
2. 段A が終わるまで段B の組み立ては通らない。ただし段B は、4章の型の署名が決まれば書き始められる。
3. 段A は、1つ分けるごとに7つの見本の DB の出力（SQL 全文、断った理由、取り込んだ C#）を前と比べ、1文字も変わらないことを確かめる。動きを変える直し（失敗の理由の文、登録済み接続のパスワードなど）は混ぜず、後で別のコミットにする。
4. どの製品も、取り込みと書き出しの両方が合格するまで登録の配列に入れない。途中の状態は画面に出ない。
5. 始める前に要る許可が2つある。部品 pgsqlparser の取得と、試験用 PostgreSQL の用意（8章）。

---

## 2. 下調べの食い違いと解決

| # | 食い違い | コードで確かめた事実 | 解決（案） |
|---|---|---|---|
| 1 | 製品1つを表す型の名前が3通り（ExternalDatabaseProduct、ExternalVendor、小さな一覧） | 画面の契約 `…\SeamlessManager\ExternalTransferContracts.cs` は Client に入り、Database からは見えない。`…\Database\Server\Server.csproj:28` は `…\SeamlessManager\Server\**` を Server に入れ、Database の内部の型は Server に公開済み（`…\Database\Database.csproj:15`） | 登録は Server 側の **`ExternalVendor`** 1つだけ。目録の読み取り、行の読み取り、方言、書き出しは Database 側に置き、`ExternalVendor` が束ねる |
| 2 | 製品の列挙が2つ | `SqlVendor{SqlServer,MySql}`（`…\Database\Rdbms\NativeDatabaseDefinition.cs:225`）と `SqlDialect{SqlServer,MySql,PostgreSql}`（`…\Database\Query\SqlSyntax.cs:3`） | `SqlVendor` に PostgreSql と Oracle、`SqlDialect` に Oracle を足す（済み）。まだ書けない製品は理由を出して断り、ほかの製品の形で代用しない。書く側は SqlVendor、読む側は SqlDialect。`SqlVendor` は多くの試験が使うので、1つにまとめるのは後の片付けにする |
| 3 | 照合順序の扱い（名前を足す／列に付けない） | 下の 2-1 | 列には必ず名前を付ける。後ろの空白も区別する **`Ordinal`** を SqlCollation に1つ足す |
| 4 | timestamptz は取り込めるが、書き出しは datetimeoffset を断る | 書き出しは DB の C# の型から目録を作り直す（`…\Database\Transfer\SeamlessCatalogReader.cs:517-572`）。元の製品 `SqlOrigin` を入れるのは SqlServerCatalogReader.cs:137 だけで、SeamlessCatalogReader は入れない。つまり今は元の型が分からない | 列に元の製品の型名を付けない。真ん中の C# は製品を知らないままにする。元の型の名前は取り込みの記録と下見のお知らせにだけ残す。`DateTimeOffset` の列を時差の無い型へ書くと時差が消えるので、書けるかどうかは製品ごとの書き手が決め、消えるなら断る（利用者の判断が要る。7章） |
| 5 | 同じ意味の並びを各製品へ書けばよい、という前提 | `…\Database\Compilation\NativeDatabaseCompiler.PlainExpressions.cs` は、SQL Server が自分で切り捨てる桁と同じなら C# の `Math.Round` を消して `Divide` だけにする | 意味の並びは **SQL Server の型規則で定義されたもの**と明記する。PostgreSQL の書き手は式の型を求め直し、切り捨てを足す。だから `NativeExpressionTypes` は必須 |
| 6 | 小数の割り算の書き方が2通り | 下調べ pg-semantics の計算 | `a の全桁 + b の小数桁 + 結果の桁 ≦ 16` なら `trunc(a/b,桁)`。それ以外は `div(a*10^桁,b)*10^-桁` |
| 7 | TRY/CATCH の扱い（2形だけ／文ごとに分ける） | PostgreSQL の EXCEPTION は、その区間の書き込みを全部取り消す（下調べ） | 最初は2形だけ。(a) 書き込みが最大1文で、それが TRY の最後。(b) TRY の中で始めた取引を、CATCH の最初で全部取り消す。文ごとに分ける形は後で足す |
| 8 | 手続きの訳の差し込み口 | `…\Database\Rdbms\CSharpDatabaseGenerator.cs:108-131` と `.Views.cs:50,67,107-111` が `Translator is SqlServerViewTranslator` で分かれ、`.Views.cs:502` 付近が `ProcedureTranslator.Translate` を直に呼ぶ | `IViewTranslator` に内部の口を足し、型の名前での分岐をなくした（4-6） |
| 9 | 途中まで取り込む一時表を、読み取り専用の取引の中に作る | 今の SqlServerImportSource は1つの取引の中で `SELECT … INTO #表` をする | PostgreSQL の読み取り専用の取引では表を作れない（一時表への追加と削除はできる）。**一時表は取引を始める前に作る**。私の知識なので、実物で最初に確かめる |
| 10 | SqlParserCS で SQL を読む／pgsqlparser で読む | 下調べの実測で SqlParserCS は22例中19例。PL/pgSQL は読めない | SQL は pgsqlparser、PL/pgSQL は字句だけ pgsqlparser に任せて自作の読み取り器で読む。取得の許可が出なければ、ビューも手続きも止まる |

### 2-1. 文字の比べ方（一番危ない所）

**事実**

- 主キーは保存したバイト列で比べる（`…\Database\CanonicalKeyComparer.cs`）。`'a'` と `'a '` は別のキーになる。PostgreSQL の text、varchar と同じ。
- 一意索引は `SqlCollation` を通る（`…\Database\Gateway\Hosting\InProcessDatabaseAdapter.EqualityIndexes.cs:53`）。列に名前が無ければ `Latin1_General_BIN2` を使う。`SqlCollation` は `_BIN2` でも**後ろの空白を落とす**（`…\Database\SqlServer\Functions\SqlCollation.cs` の GroupKey と GetEqualitySortKey）。
- C# の書き出しも、文字の比較の前に必ず `TrimEnd(' ')` を付ける（`…\Database\SqlTranslation\Emit\CSharpEmitter.Plain.cs` の CompareText）。
- 比べ方の型は、名前が無いと `SQL_Latin1_General_CP1_CI_AS` を既定にする（`…\Database\SqlTranslation\Emit\TextRuleSource.cs`）。大文字と小文字を区別しない比較になる。

したがって「名前を付けずに取り込む」と、PostgreSQL では別の値である `'a'` と `'a '` が一意索引でぶつかる。文字の比較も黙って大小を区別しなくなる。

**案**

- `SqlCollation` に `Ordinal` を足す。`IsBinary=true`、`IgnoresTrailingSpaces=false`、文字コードは UTF-8。空白を落とす3か所（Comparer、GroupKey、GetEqualitySortKey）と CompareText は、この性質を見る。今ある照合順序はすべて `IgnoresTrailingSpaces=true` のままで、動きは変わらない。
- PostgreSQL の text、varchar の列には必ず `Collation="Ordinal"` を付ける。DB の既定も `Ordinal` にする。
- char(n) の列は、比較で後ろの空白を無視する。`Latin1_General_BIN2` を付ければ今の仕組みのまま合う。
- SSMS などへ照合順序を伝える所（`…\Database\Gateway\Tds\TdsValueWriter.cs:37-43`）は、`Ordinal` を `Latin1_General_BIN2` として伝える。伝える名前だけの話で、比較には使わない。
- 大小の比較と MIN、MAX は、照合順序が C、POSIX、C.UTF-8、ucs_basic の列だけ訳す。ほかは「言語ごとの並び順に依存する」と理由を出して断る。等しいかどうかは、決定的な照合順序ならすべて訳せる。
- 非決定的な照合順序の列は、比較も一意の制約も断る。
- C# の `string.CompareOrdinal` は UTF-16 の順、PostgreSQL の C は UTF-8 のバイトの順。補助文字（絵文字など）と U+E000〜U+FFFF を比べるときだけ逆になる。大小の比較を訳した DB には、この違いを1件だけ知らせる。

---

## 3. 全体の形

```
画面(VS Code / Visual Studio)
   │ externalConnect / previewSchema / importSchema / previewExport / export
ExternalTransferService(Server)
   │ ExternalVendor.Get(provider)          ← 製品の分岐はここだけ
   ├─ SqlServerVendor
   └─ PostgreSqlVendor                     ← 段C で配列に入れる
        ├─ 取り込み: PostgreSqlCatalogReader → DatabaseCatalog → CSharpDatabaseGenerator
        │            PostgreSqlViewTranslator(IViewTranslator) → Bound の木 → CSharpEmitter
        │            PostgreSqlImportSource(IExternalImportSource)
        └─ 書き出し: PostgreSqlDatabaseExporter(DatabaseExporter)
                     PublishedSqlObjects → NativeDatabaseCompiler → SqlWriter(PostgreSqlWriter)
```

- 読む側で共有するのは `Bound` の木から後ろ。書く側で共有するのは `NativeExpression` から前。
- `Bound` の計算と変換は SQL Server の型規則で書かれる。PostgreSQL から来た式で使ってよい型の組は、`PgTypeRules` の表に載せたものだけにする。桁なし numeric と、numeric どうしの割り算は断る。

---

## 4. 先に決める共通の型

段A の担当がこの署名で作る。段B は変えない。変える必要が出たら、署名の持ち主に戻す。

### 4-1. 書く側（持ち主 A1）

実装したもの（`…\Database\Compilation\SqlWriter.cs`）。

- `SqlWriter` には、どの製品でも同じ組み立て方だけを置く。`SqlServerWriter`（`…\Database\SqlServer\`）、`MySqlWriter`（`…\Database\MySql\`）が、違う所だけを書く。書けない形は `NotSupportedException` で断る。
- 書き方の違いは、上書きするメソッドにする。`Quote`、`Relation`、`Type`、`Literal`、`Parameter`、`Conversion`、`Operator`、`Compare`（文字の比べ方）、`SameText`、`RowLimit`（先頭の行。前に書く文と後ろに書く文の組）、`As`（Oracle は表の別名に AS を付けられない）、`NullOrder`（NULL の並ぶ位置）、`CountFunction`、`AggregateFunction`。
- 書けるかどうかの違いは `Supports(SqlFeature)` で答える（結合、集合演算、ROLLUP、先頭の行の指定など）。
- `Routine` と `Scalar` は**文の並び**を返す。1つの定義が複数の文になる製品がある（PostgreSQL の制約の後付け、Oracle のパッケージと本体、MySQL の決まりの指定など）。
- SQL Server 専用の手続き26種（`VendorSqlGenerator.ObjectSql` の前半）は、ほかの製品では「SQL Server 専用」と断る。

`…\Database\Compilation\NativeExpressionTypes.cs` は、意味の並びの式ごとに「SQL Server で計算したときの型」を求める。PostgreSQL・MySQL・Oracle の書き手が共通に使う。2026-12-25 の時点では書いただけで、組み立ては通るが、試験はまだ無く、どこからも使っていない。

- `NativeTypeSource`: 列の本当の型を目録から引く。`NativeColumn` だけでは、money、文字の長さ、日時の桁が足りない。目録の無い `VendorSqlGenerator.Generate` では、分かる分だけを使う。
- `NativeExpressionTypes`: 先に `Variables`（引数と変数の型）を入れ、`Query`・`Rows`・`Of` で定義を1回たどる。書くときは `Find` か `Get` で引く。`Get` は、型が決まらなければ理由を付けて断る。
- 文字の照合順序は、列から決まるものだけに付ける。定数、引数、関数で作った文字には付けない。

### 4-2. 書き出し（実装済み）

- 型は `Seamless/Database/Transfer/DatabaseExporter.cs`。`DatabaseExporter` が、名前の確認、下見（`Prepare`）、DB への書き出し（`ExportAsync`）、SQL ファイルへの書き出し（`WriteScriptAsync`）を持つ。
- 下見では、書けない物を1件ずつ `ExportFailure` に入れて続ける。書けるが動きが変わる所は `DatabaseExportPlan.Differences` に入れる。値を見ないと書けるか決まらない製品（Oracle の空の文字列など）は、受け取った DB の行もここで調べる。
- SQL Server の実装は `SqlServerExporter`。公開の `SqlServerDatabaseExporter` を呼ぶ。
- 公開した表の行は `ExportRowReader` で読む。どの製品も、同じ時点の中身を1行ずつ受け取れる。

### 4-3. 行の取り込み（実装済み）

- 型は `Seamless/Database/Transfer/IExternalImportSource.cs`。途中で止めたときに、そこまでの行だけを取り込むための操作を含む。
- 行を先に写す場所は、その接続だけが使い、接続を閉じれば消える所にする（SQL Server では一時表）。

### 4-4. 製品の登録（実装済み）

- 型は `Seamless/SeamlessManager/Server/ExternalVendor.cs`。接続の確認、DB の一覧、目録、行数の目安、大きさの見積もり、行の読み取り、書き出し、書き出し先の確認を、製品ごとに実装する。
- 画面で選べる製品は `ExternalVendor.All` に入れた物だけ。取り込みと書き出しの両方が合格するまで入れない。試験では、`ExternalTransferService` に製品の一覧を渡して使う。
- `ExternalEndpoint.ConnectionString` だけがパスワードを含む。下見のしるしには `PublicText` を使う。
- 目録を読んだときに取り込めないと分かった所は、`DatabaseCatalog.ImportIssues` に理由を入れる。黙って落とさない。
- 1行の大きさの見積もりは、`SqlServerImportSizer.Calculate` に、符号化した行の上限と行数を渡して作る。

### 4-5. 画面との契約

- 要求の形は変えない。`ExternalConnectionRequest` の `Provider` で製品を選び、`ConnectionString` にパスワードを除いた接続の文、`Password` にパスワードを入れる。
- 製品ごとの入力欄と、接続の文の組み立ては、`tools/vscode-rel/ui/connection.js` に1か所で持つ。今も SQL Server の接続の文はここで作っている。
- Server は、受け取った接続の文を `ExternalVendor.Resolve` で必ず調べる。パスワードが入っていれば断る。
- 公開済みの古い Server は、知らない製品を「対応している製品は … だけです。」と断る。画面はその文をそのまま出す。

### 4-6. 取り込みの訳（実装済み）

- 型は `Seamless/Database/Rdbms/ViewTranslation.cs` の `IViewTranslator`。ビュー、値を返す関数、行の集まりを返す関数、手続きを、それぞれ C# の本体へ訳す。訳せなければ理由を返す。
- 部品は、目録の `SqlOrigin` の製品で選ぶ（`IViewTranslator.For`）。Gateway が目録から C# を作り直すときも同じ部品になる。製品を足したら、ここへ1行足す。
- **既定値、CHECK、計算列は、訳の部品では扱わない。** 製品ごとの目録の読み取り部が、自分の SQL を `SqlServerConstraintExpression`（式の木）へ直し、`DefaultExpression`・`Expression`・`ComputedExpression` に入れる。対応する `…Definition` の文字には、式の木の `ToSql()` を入れる。式の木で書けない物は `ImportIssues` に入れて外す。こうすると、C# を作る側と、公開後の検査は、どの製品でも同じになる。
- SQL Server だけの専用の読み取り（手続きのひな形など）は、`Dialect` が SQL Server のときだけ動く。

### 4-7. 目録

- `SqlTypeName` には、今までどおり SeamlessDB の中での型名（SQL Server の型名）を入れる。元の製品の型名は目録にも C# にも持たせない。
- 目録は `SqlOrigin=new(DB名,その製品の SqlDialect)` を必ず入れる。PostgreSQL の目録は `DefaultCollation="Ordinal"`。MySQL と Oracle の比べ方は、それぞれの担当が実物で確かめて決める。

### 4-8. 文字の比べ方（実装済み）

- `SqlCollation` に、SQL Server には無い `Ordinal` を足した。文字の符号単位の順に比べ、後ろの空白も区別する。
- 後ろの空白を無視するかは `IgnoresTrailingSpaces` で決まる。SQL Server の照合順序はすべて `true`、`Ordinal` だけ `false`。

### 4-9. 製品ごとに違う性質

書き出しの共通の流れは、製品の名前を見ない。次の性質を `DatabaseExporter` に答えさせ、流れがそれに合わせる。

| 性質 | SQL Server | PostgreSQL | MySQL | Oracle | 共通の流れの合わせ方 |
|---|---|---|---|---|---|
| 1つの定義が複数の文になる | 無い | ある | ある | ある | 定義は常に文の並びで持つ。単一ファイルの区切り（`GO`、`;`、`DELIMITER`、`/`）は製品が書く |
| 表を作る文が取引を確定する | しない | しない | する | する | 「全部を1つの取引で取り消す」を前提にしない。失敗したら、この処理が作った入れ物だけを消す |
| 作る単位（書き出し先の入れ物） | DB | DB | DB（スキーマと同じ） | 利用者（スキーマ） | 「新しい入れ物を作る」「作った物だけ消す」を製品が行う。前からある物は消さない |
| 空の文字列が NULL になる | ならない | ならない | ならない | なる | 行を書く前に、空の文字列を持つ列を製品が見つけて知らせる。止めるか変えるかは利用者の判断（7章） |
| 行の集まりを返す関数 | ある | ある | 無い | ある（型の定義が先に要る） | 無い製品は、その関数と、それを読む定義を理由を出して断る |
| スキーマの分け方 | DB の中 | DB の中 | 無い | 利用者ごと | 名前の作り方は `Relation` が決める。名前がぶつかる、長すぎるときは書く前に断る |
| 取引の入れ子 | 数を数える。内側の確定は、外側に響かない | 無い。手続きの中の保存点で表す | 無い。取引の中で取引を始めると、外側が確定する | 無い。別の取引にする指定はある | 取引の数を見る手続きと、取引の中から呼ばれて自分も取引を始める手続きは、同じ結果にできないときに断る |
| 手続きの戻り値 | 整数を1つ返す | 無い。出力の引数で返す | 無い | 無い（推測） | 0 以外を返す手続きだけ、製品が書き方を決める。呼び方が変わるときは、違いとして知らせる |
| 引数の既定値 | ある | ある | 無い | ある | 無い製品では、呼ぶときに省略できないことを知らせる。ほかの定義が省略して呼んでいれば断る |
| 一意の制約と NULL | NULL も1つの値と数える | `NULLS NOT DISTINCT` を付ければ同じ | 何個でも入る。式の索引にすれば同じ | 1列だけなら何個でも入る | 同じ決まりにできる書き方が無い製品では、NULL を許す列の一意の制約を断る |
| 1つの UPDATE の中で、書き換える列を読む（`SET a=b,b=a`） | 元の値を読む | 元の値を読む | 左から順に効く | 元の値を読む（推測） | エラーにならずに答えが変わる。製品の書き手が、元の値を読む形にする。できなければ断る |
| 小数の割り算と平均の桁 | 型だけで決まる | 書き手が丸める | 同じ式でも、置く場所（表か変数か）で変わる | 書き手が丸める | 桁は C# の型で決め、どの製品でもその桁にそろえて書く |
| 型に入らない引数 | 数はエラー。文字は切る | 数はエラー。文字の長さは見ない | 呼ぶ側の `sql_mode` しだいで、黙って別の値に替わる | 確かめていない | 手続きの中からは見えない。呼ぶときの設定を、書き出しの知らせに書く |

確かめていない製品の欄は、4つの担当の実物での確認で直す。

---

## 5. 作業の分け方

**段A の A1〜A6 は、触る既存ファイルが重ならない。** 段B は新しいファイルだけを作る。
行番号は 2026-12-24 時点のもの。

### 段0: 始める前（1人）

1. 別の担当の変更はコミット済み（`e4b3ded28`）。
2. 7つの DB（AdventureWorks2016、AdventureWorks2016_EXT、Northwind、pubs、TPC_C、WideWorldImporters、WideWorldImportersDW）について、今の SQL Server 向けの出力（表、ビュー、関数、手続きの SQL 全文と、断った理由の一覧）を リポジトリの外（`F:\Seamless\baseline\`）に保存する。
3. 同じ7つについて、取り込みで作る C# の全文も保存する。
4. 段A の各作業は、終わるたびに 2 と 3 が**1文字も変わらない**ことを確かめる。これが段A の合格条件。

### 段A: 動きを変えずに分ける（並行できる）

#### A1・A2・A3（実装済み）

- A1: SQL の書き手を `SqlWriter` と製品ごとの実装に分けた（4-1）。
- A2: 取り込んだ C# を作る側の製品の違いを `IViewTranslator` にまとめた（4-6）。
- A3: 取り込みと書き出しのサービスを `ExternalVendor` に分けた（4-2〜4-4）。
- 7つの DB で、取り込みの C#、目録、書き出しの SQL、断りの理由を分ける前と比べ、1文字も変わらないことを確かめた。
- 製品の失敗は `ExternalVendor.Explain` が平易な日本語へ直す。`ExternalVendor.AskAsync` が `ManagementException` にするので、IDE とブリッジはその文をそのまま出す。
- 書けない表とビュー・関数・手続きは、`DatabaseExporter.Prepare` が `ExportFailure` に名前と理由を入れて返す。利用者が確かめると、その物だけを外して書き出す。
- 見本の製品だけを登録した試験（`Tests/Management.Tests/ExternalVendors.cs`）で、取り込み、途中で止める取り込み、失敗の知らせ、書き出しを確かめる。

#### A4 画面（作りは実装済み。実際の画面は未確認）

- 選べる製品は Server が決める。画面は `externalVendors` で、`ExternalVendor.All` の製品の id と名前を受け取る。取り込みと書き出しの両方が合格した製品だけを、この一覧に足す。
- 接続の入力と接続の文は、`tools/vscode-rel/ui/connection.js` の `接続の形` に製品ごとに1つ書く。製品を足すときは、ここと `ExternalVendor` の実装を足す。
- 通信の暗号化は、証明書まで確かめるのを初期値にする。確かめない指定と、PostgreSQL の暗号化しない指定は、利用者が選ぶ。
- SQL ファイルへ書き出すときも、製品を選ぶ。
- Visual Studio の登録済み接続は、SQL Server の物だけを出す。
- **残り**: PostgreSQL を一覧に足した後に、両方の IDE の実際の画面で、接続から取り込みと書き出しまで通す。

#### A5 文字の比べ方と、公開後の実行（実装済み）

- 4-8 の比べ方を足し、後ろの空白を落とす所を `SqlCollation` に通した。
- 公開後にビューの定義を T-SQL として調べるのは、元の製品が SQL Server のときだけにした。
- TDS で返す照合順序は、`Ordinal` を `Latin1_General_100_BIN2_UTF8` に当たる値にする。

#### A6 SQL を読む側の共通部分の切り出し（実装済み）

- `SqlTranslation/Binding/BoundTree.cs`: 束縛済みの木を調べて整える所。どの製品の SQL から作った木でも同じ。
- `SqlTranslation/Emit/ViewWriter.cs`: ビューの行の型と、読み取りの入口の C# を書く所。
- 名前の検索は、大小を区別しないままにした。元の DB が検査済みの定義だけを読むので、区別しなくても違う物を指さない。例外は、大小だけが違う名前が2つある DB。これは目録を読むときに見つけ、理由を `ImportIssues` に入れて外す。
- 既定の比べ方が分からない目録は、SQL Server の既定で代用しない。製品ごとの目録の読み取り部が、必ず `DefaultCollation` を入れる。

#### A7 部品の追加（小さいが、許可が要る）

- **触る既存ファイル**: `…\Database\Database.csproj`、`…\Seamless.nuspec`、`…\Database\Query\ThirdPartyNotices.txt`
- **すること**
  - Npgsql 10.0.4 は足した（2026-12-24、利用者の許可）。
  - pgsqlparser 2.1.0 を足した（2026-12-25、利用者の許可）。Google.Protobuf 3.36.2 は、その部品が連れてくる。
  - Compile の追加は要らない。Database.csproj の最初の `**/*.cs` は `PostgreSql\` を除いていないので、新しいフォルダーは自動で入る（事実）。足すと二重になる。

### 段B: PostgreSQL の中身（新しいファイルだけ。並行できる）

置き場は `…\Database\PostgreSql\`。段B は既存ファイルに触らない。

| 作業 | 担当する新しいファイル | 先に要るもの |
|---|---|---|
| B1 式と問い合わせを書く | `PostgreSqlWriter.cs`、`PostgreSqlWriter.Expressions.cs`、`NativeExpressionTypes.cs` の中身（A1 から引き継ぐ） | A1 |
| B2 手続きを書く | `PostgreSqlWriter.Procedures.cs`（B1 と partial で分ける） | A1、B1 の Expression |
| B3 表と行を書き出す | `PostgreSqlSchemaScript.cs`、`PostgreSqlExporter.cs` | A1、A3 |
| B4 目録と行を読む | `PostgreSqlCatalogReader.cs`、`PostgreSqlTypes.cs`、`PostgreSqlImportSource.cs` | A2、A3、A5 |
| B5 SQL を読む | `PgSyntax.cs`、`PgType.cs`、`PgBinder.cs`、`PgBinder.Expressions.cs`、`PgBinder.Functions.cs`、`PgRoutineTranslator.cs`、`PgRules.cs`、`PostgreSqlFunctions.cs`、`PostgreSqlViewTranslator.cs` | A2、A6、A7 |
| B6 PL/pgSQL を読む | `PlpgsqlSyntax.cs`、`PlpgsqlTranslator.cs` | B5 の PgBinder |
| B7 接続と登録の中身 | `…\SeamlessManager\Server\PostgreSqlVendor.cs`（配列にはまだ入れない） | A3、B3、B4、B5 |

`PostgreSqlViewTranslator.cs` は B5 が持つ。手続きの呼び出しは、B6 の `PlpgsqlTranslator.Translate(RoutineCatalog,RoutineTranslationRequest)` を1回呼ぶだけにする。

#### B1 の要点

- 名前は常に二重引用符。スキーマは dbo も含めて必ず書く。63バイトを超える表と列の名前は断る。制約と索引の名前は短くして知らせる。
- 割り算は 2章の6。`real` と整数の掛け算は整数側を `real` にする。整数の平均は `sum(x)::bigint/count(x)` を元の型へ戻す。`SUM` は結果の型へ戻す。
- 並べ替えは昇順に `NULLS FIRST`、降順に `NULLS LAST`。NULL を等しいとみなす比較は `IS NOT DISTINCT FROM`。
- 文字の比較は `TextRules` の決まりごとに ICU の照合順序を1つ作って使う。`_BIN2` は後ろの空白を落として `COLLATE "C"`。`IgnoresTrailingSpaces=false` は落とさない。
- 今の時刻は `clock_timestamp() AT TIME ZONE '…'` を1文に1回。
- 断る: `[a-c]` の形の LIKE、XML、階層、空間型、datetimeoffset（7章の判断しだい）、sql_variant、rowversion。

#### B1 の作り（実装済み。PostgreSQL 18 と 19 で確かめた）

**確かめた範囲（PostgreSQL 16.16 の実物。2026-12-24）**

- 共通の正解のうち、C# に変換でき、版18では比べられる147回、版16では138回の呼び出しで同じ答えになった（手続きの23回を含む）。日時の7桁目が答えに出る2件（`AllDates`、`ExtremeDate`）は、6桁までが同じ。7桁目の扱いは7章の判断を待つ。
- 版16に無い機能を使う9件（`CaseText`、`ReplaceText`、`FindText`、`LikeAnywhere`、`LikeOne`、`LikeUnicodeTail`、`LikeTail`、`LikeEscape`、`LikeNot`）は、PostgreSQL 18.7 と 19.0 で同じ答えになることを確かめた。
- 照合順序 `Latin1_General_100_CI_AS_NOPAD` と `Latin1_General_100_CI_AI_NOPAD` は、後ろの空白の違いを区別したまま、C# と同じ比べ方になる（PostgreSQL 19 以上）。形の違う引用符を分ける `rules` を付けると、PostgreSQL 18 は大小を区別しない設定を使わず、`a` と `A` が違う文字になる。`rules` を外すと、引用符の答えが変わる。どちらも同じにならないので、18 へは理由を出して止める（18.7 の実物で確かめた）。MySQL の既定の照合順序が、この形に当たる。
- 断る物: 手続きの一部（B2）、SQL Server の図の機能を調べる関数（`fn_diagramobjects`）。
- 試験は `Tests/Database.Query.Tests/PostgreSql/`。環境変数 `SEAMLESS_POSTGRESQL_TEST_CONNECTION` に接続を入れると、使い捨ての DB を作って流す。接続の部品が無いので `psql` を使う。

**基本の約束**

- 意味の並びは「`SqlServerWriter` が書く T-SQL の意味」である。PostgreSQL の書き手は、型の付いた T-SQL の式を PostgreSQL の式へ直す。
- 型 T の式を書いた文は、いつも PostgreSQL の対応する型で、値も T の桁に合っている。足りない所で型の変換を付ける。
- 型の対応: bit→boolean、tinyint→`seamless.tinyint`（smallint の領域型。0〜255）、int→integer、decimal(p,s)→numeric(p,s)、money→numeric(19,4)、smallmoney→numeric(10,4)、real→real、float→double precision、varchar(n)・nvarchar(n)→varchar(n)、max→text、char(n)→character(n)、varbinary→bytea、uniqueidentifier→uuid、datetime→timestamp(3)、datetime2(n)→timestamp(6まで)、smalldatetime→timestamp(0)。
- char(n) を文字の値として使うときは `rpad(x,n)`、比べるときは `rtrim(x)` にする。

**補助の物（`…\Database\PostgreSql\PostgreSqlSupport.cs`。C# の関数と同じ答えになることを、実物で確かめた）**

- 書き出し先の DB にスキーマ `seamless` を作り、使う物だけを置く。書いた文の中の `seamless.` の名前を探して選ぶ。
- 照合順序は、SQL Server と同じ名前で作る。`_CI_AS` は ICU の `ks-level2`、`_CI_AI` は `ks-level1`、`_CS_AS` は `ks-level3` に、.NET がかなの種類と幅を区別しないために足している決まりを加える（`ks-level2-kc-true` では、①と1、²と2が同じになってしまう）、`_BIN2` と `Ordinal` は `C`。列には必ず COLLATE を付ける。
- 文字数は UTF-16 の数え方にする（絵文字は2）。1文字の途中で切れるときは、PostgreSQL の文字にできないのでエラーにする。

**式**

| 形 | 書き方 |
|---|---|
| 文字の比較 | 両側の後ろの空白を落とす（定数は書く前に落とす）。片方が望む照合順序の列で、もう片方が定数か引数なら COLLATE を省く |
| `_BIN2` の大小 | `seamless.utf16_order` を通す。PostgreSQL は文字の番号の順、SQL Server は UTF-16 の順なので、絵文字と半角カナの前後が違う |
| 小数の割り算 | `div(a*10^桁,b)*10^-桁`。いつもこの形でよい。整数の定数は、書いた桁数の小数として数える（3 は decimal(1,0)） |
| float から小数へ | `seamless.to_exact`。PostgreSQL の変換は先に15桁へ丸めるので、そのまま使わない |
| 足し算・引き算・掛け算 | そのまま。結果の精度が38で切れるときだけ `numeric(38,桁)` にする |
| real の入る計算 | もう片方を real にする |
| 整数への変換 | 小数は `trunc` してから。money は `round` してから |
| 文字から数へ | 補助の関数。PostgreSQL の変換は `0x1F` や `1_000` も受け取るので、そのまま使わない |
| `ROUND` | 結果を元の桁へ戻す。戻さないと、文字にしたときの桁が変わる |
| `SUM`・`COUNT`・`AVG` | 結果を SQL Server の型へ戻す。整数の平均は `sum/count`、小数の平均は `div` の形 |
| 日付の足し算 | 9999年を超えないかを補助の関数で確かめる |
| 大文字・小文字への変換 | `COLLATE "pg_c_utf8"` を使う。ICU は `ß` を `SS` にするので、SQL Server と違う |
| `LIKE` | 文字の番号で比べる照合順序では、PostgreSQL の LIKE に `ESCAPE ''` を付ける。ほかは補助の関数 `seamless.like_text`。`[ ]` も書ける。番号の付く照合順序（`_100_`、`_140_`）では、`か%` が、か と結合文字の濁点で書いた値にも合う。varchar の値は、後ろの空白を無視する |
| `CHARINDEX`、`REPLACE` | 補助の関数。同じ探し方のできない文字（別の文字で付けた濁点、制御文字、ß や ㈱ のように2文字と等しい文字など）が値にあれば、違う答えを返さずエラーで止まる |
| 今の時刻 | `(SELECT clock_timestamp() AT TIME ZONE '…')` |

**問い合わせ**

- 文字の列があるとき、DISTINCT は `SELECT DISTINCT ON (rtrim(列),…)`、UNION は UNION ALL の外側に同じ形を付ける。INTERSECT と EXCEPT は、EXISTS と `IS NOT DISTINCT FROM` で書く。
- 文字のキーの GROUP BY は `rtrim(キー)` でまとめ、値は `any_value(キー)` で取る。
- 文字の列で並べるときは、外側に SELECT を1つ足す。PostgreSQL の ORDER BY は、結果の列の名前を式の中で使えない。
- 選ぶ列は、列そのものと型変換のほかは、結果の型へ変換して書く。集約などを通ると、桁と長さの情報が消えるため。文字の列には COLLATE も付ける。
- SQL の関数の引数は `$1::型` と書く。PostgreSQL は、引数の長さと桁を無視するため。

**共通の部分に要る差し込み口（`SqlWriter`）**: 選ぶ列の仕上げ、結合のキーの等しさ、DISTINCT、集合演算、GROUP BY のキーと値、ORDER BY、集約。どれも初期の動きを今と同じにし、SQL Server と MySQL の出力を変えない。

**版**: 大文字と小文字を区別しない照合順序での LIKE と文字の検索は、PostgreSQL 18 から使える（公式の文書で読んだこと）。`any_value` は 16 から、`pg_c_utf8` は 17 から。どこまでの版に対応するかは利用者が決める（7章）。

#### B2 の作り（実装済み）

**確かめた範囲（PostgreSQL 16.16 の実物。2026-12-24）**

- 共通の正解の手続き20本のうち、11本を書き、全部同じ答えになった: `SortNumbers`、`SortNumbersDown`、`SortExact`、`SortIgnoresCase`、`TopRows`、`AddWorkCounted`、`AssignFromRows`、`MoveStock`、`RemoveWork`、`ThrowOwn`、`UndoPart`。
- `AddWork`、`AddJournal`、`AddAndReturn` は、共通の解析部がまだ C# を読めない。意味の並びを試験の中で直接作り、同じ答えになることを確かめた。解析部が読めるようになれば、そのまま書ける見込み。
- 断る6本: `CatchFailure`、`ChangeStock`、`FailBetweenUpdates`、`FailInMiddle`、`ShiftKeys`、`UndoAll`。理由は下の「断る形」。
- 作りは `PostgreSqlWriter.Procedures.cs`（書く）と `PostgreSqlProcedureFlow.cs`（断る形を見つける）。試験は `PostgreSqlProcedures.cs`。

**書き方**

| 形 | 書き方 |
|---|---|
| 行を返さない手続き | `CREATE PROCEDURE`。呼ぶときは `CALL` |
| 1種類の行を返す手続き | `CREATE FUNCTION … RETURNS TABLE`。呼ぶときは `SELECT * FROM` |
| 結果の表を2つ以上返すことがある手続き、行と 0 でない戻り値の両方を返す手続き | `CREATE FUNCTION … RETURNS SETOF refcursor`。呼び方は下 |
| 0 でない戻り値 | 最後に出力引数 `@@return` を足す。0 しか返さない手続きには足さない |
| 引数の既定値 | そのまま `DEFAULT`。後ろの出力引数には `DEFAULT NULL` が要る |
| 変数への代入（SELECT） | `FOR 行 IN 問い合わせ LOOP`。`SELECT INTO` は、行が無いときに変数が NULL になるので使わない |
| `@@ROWCOUNT` | 行を読み書きする文のすぐ次で変数に入れる形だけ |
| 列へ入れる文字 | 長すぎれば、切らずにエラー。`varchar(n)` へのただの型変換は、黙って切るので使わない |
| 全体を1つの取引にする手続き | BEGIN と COMMIT を書かない。PostgreSQL では、呼び出しの全体が1つの取引になる |
| 必ず取り消す区間（BEGIN…ROLLBACK、SAVE…ROLLBACK TO） | 内側の `BEGIN … EXCEPTION` の区間の終わりで、専用のエラー `SL001` を起こして受け取る。変数と、返した行は残る |
| `TRY…CATCH` | `BEGIN … EXCEPTION WHEN OTHERS`。CATCH の最初の ROLLBACK は書かない |
| `SET ROWCOUNT n` の後の SELECT | 問い合わせの最後に `LIMIT n`。TOP と両方ある物は断る |
| 再帰の問い合わせ（`OPTION (MAXRECURSION n)`） | `WITH RECURSIVE`。PostgreSQL には段の数の上限が無いので、行に段の番号を持たせ、上限を超えた段に行があれば、SQL Server と同じ文のエラーにする。前の段の行をまとめる形と、列の型が段で変わる形は断る。INSERT と変数への代入の中の再帰も同じ |
| カーソル | PL/pgSQL のカーソル。開いた時の行を読むので、`STATIC` と同じになる。行が無ければ変数を変えずに、繰り返しを抜ける。作りは `PostgreSqlWriter.WorkTables.cs` |
| 一時表と表変数 | 呼び出しの初めに一時表を作り、終わる所で消す。名前に手続きの名前を付け、ほかの手続きの物とぶつからないようにする。主キーと一意は `NULLS NOT DISTINCT` の一意の索引 |
| 一時表と表変数の、番号の列 | 一時の順序（SEQUENCE）と `DEFAULT nextval(…)`。整数でない型にも番号を付けるので、列の番号の機能は使わない。取り消しても番号が戻らないのは、SQL Server と同じ。`SET IDENTITY_INSERT` は印の変数にし、合わない INSERT は 544 と 545 のエラーにする。書いた番号のほうが先なら、`setval` で続きを合わせる。作りは `PostgreSqlWriter.Numbers.cs` |
| `SCOPE_IDENTITY()`、`@@IDENTITY` | INSERT の直後に `currval` を変数へ入れる。番号の列が無い表へ入れたら NULL にする。読まない手続きには、この行を書かない |
| `MERGE` | 1つの SQL の中で、相手の行と書く値を全部求めてから、消す、直す、足すの順に書く。PostgreSQL の `MERGE` は、一意の値の入れ替えと、同じ行を2回消すことができないので使わない。一意の列を直すときは、行を消してから、直した行を入れる。外部キーは文の終わりに調べるので、残った値だけで決まる。同じ行を2回直すと、8672 のエラーにする。選んだ行は `FOR UPDATE` で押さえ、ほかの接続の確定を待ってから新しい値で直す。作りは `PostgreSqlWriter.Merge.cs` |
| 引数を直してから読む手続き | PL/pgSQL の `IF` で変数を直してから、`RETURN QUERY` |
| 行が無ければ知らせて止める手続き | `IF NOT FOUND THEN RAISE NOTICE …; RAISE EXCEPTION …` |
| ほかの手続きの呼び出し | 行を返さない先は `CALL`、行を返す先は `RETURN QUERY SELECT * FROM`。引数は `名前 => 値` で渡し、省いた引数は書かない。出力引数と戻り値は、別の変数で受け取ってから元の変数へ入れる |
| 変数や問い合わせを使う関数 | PL/pgSQL の関数。計算を1つの式にまとめられる物は `RETURN 式` |
| `THROW` | `RAISE EXCEPTION`。番号と状態は、補足の欄（DETAIL）に `Number 50010, State 4` と入れる |

**断る形**

- 取引の外で書き込んだ後に、失敗しうる文があるもの。失敗したとき、SQL Server では前の書き込みが残り、PostgreSQL では消える。断ることは利用者が決めた（7章）。
- TRY の中で、CATCH に来たときに残る書き込みがありうるもの。始めた取引を CATCH の最初で取り消さないもの。
- 場合によって返す列や回数が変わるもの（カーソルで返す手続きは除く）。行と出力引数の両方を返すもの。繰り返しの中で行を返すもの。
- カーソルで返す手続きを、ほかの手続きから呼ぶもの。取り消す取引の中で行を返し、カーソルで返すもの（取り消すとカーソルが閉じる）。
- 一意の列を、行ごとに違う値へ変える UPDATE。PostgreSQL は1行ごとに確かめるので、途中でぶつかるとエラーになる。1行だけと分かる更新は書ける。
- 取引の入れ子、取引や TRY の中の TRY、`ERROR_NUMBER()` など、`RAISERROR`、`PRINT`、`OUTPUT` の付いた UPDATE、`EXECUTE AS OWNER`。
- `MERGE` のうち、次の形: トリガーのある表、主キーの無い表、手続きの中だけの表へ書く。列を書かずに行を足す。自分自身を使う `WITH` を相手にする。一意の列を変え、参照する側の行も一緒に消えるか変わることがある。
- 本物の表への `SET IDENTITY_INSERT`。手続きの前か、呼び出した先か、トリガーで付けた番号になることのある `@@IDENTITY`。番号の列のある表へ `MERGE` で足すか、トリガーのある、番号の列のある表へ足した後の `SCOPE_IDENTITY()`。
- 取り消す取引の中で表変数へ書くもの（SQL Server では行が残る）。繰り返しか TRY の中で一時表を作るもの。
- カーソルの繰り返しの中で書き込み、全体を1つの取引にしていないもの。2周目が失敗したときに、1周目の書き込みが残るかどうかが違う。
- 手続きの呼び出しのうち、次の形: 先を書き出せない、自分か互いを呼び合う、取引の中で取引を使う手続きを呼ぶ、取引を使う手続きを TRY の中で呼んで CATCH の最初で取り消さない。呼び出しは、先が書き込むなら書き込む文として、いつも失敗しうる文として、残る行を調べる。

**結果の表をカーソルで返す手続き（決定 2026-12-27、利用者。ルート経由）**

返し方は経路ごとの結果の表の数で決める。2つ以上になる経路があるか、行と 0 でない戻り値の両方を返すときだけ、この形にする。ほかの手続きの呼び方は変わらない。

呼ぶ側のプログラムは、次のように直す。下見の違い `POSTGRESQL_PROCEDURE_CALL` にも同じことを出す。

1. 取引を始める。取引の外では、呼び出しの直後にカーソルが閉じる。
2. `SELECT * FROM "スキーマ"."名前"(引数)` で呼ぶ。1行が1つのカーソルの名前で、順番は SQL Server の結果の表の順番。
3. 返った名前の順に `FETCH ALL FROM "名前"` で読む。名前は呼ぶたびに変わるので、`"` で囲んでそのまま使う。
4. 戻り値がある手続きでは、最後の表が `@@return` の1行。
5. 取引を確定する。同じ取引の中でもう一度呼ぶ前には、前の呼び出しのカーソルを `CLOSE` する。

- 表はカーソルを開いた時点の行を読むので、後の書き込みの影響を受けない。
- 開いた直後に最後まで読んで先頭へ戻す（`MOVE`）。行を読むときのエラーは、後の `FETCH` ではなく、呼び出しで起きる。
- 一時表と表変数のある手続きは、返すときに表を消せないので、`ON COMMIT DROP` にして、次の呼び出しの初めに消す。

**残る違い**

- TRY の無い取引の途中で失敗すると、SQL Server では取引が開いたまま残る。PostgreSQL では取り消される。表の中身を読む側から見た答えは、呼んだ側が取り消せば同じ。
- 呼んだ側がすでに取引を始めているとき、SQL Server の ROLLBACK は呼んだ側の分まで取り消す。PostgreSQL では、手続きの中の分だけを取り消す。
- `StatementProcedure` の本数（131本中37本という下調べの数）は、見本の DB で数え直していない。

#### B3 の作り（実装済み。PostgreSQL 18.7 で確かめた）

| ファイル | 役目 |
|---|---|
| `PostgreSqlWriter.Tables.cs` | 列の型、既定値、計算列、CHECK の式。問い合わせと同じ書き手と型の決め方を使う |
| `PostgreSqlSchemaScript.cs` | スキーマ、番号、表、索引、制約、外部キーの文。名前の長さと重なり |
| `PostgreSqlExportRows.cs` | 1つの表の行を COPY の文字にする。同じ値で入れられない値を見つける |
| `PostgreSqlExporter.cs` | 下見、DB への書き出し、SQL ファイル |

- 出力先は新しい DB だけ。版18以上。DB の比べ方の既定は、サーバーの設定に左右されないように `builtin` の `C.UTF-8` に決める。列と式には、比べ方を必ず書く。
- DB を作った後は、全部を1つの取引で行う。失敗と取り消しでは、**この処理が作った DB だけ**を消す。同じ名前の別の DB を消さないように、番号（oid）が同じことを確かめる。
- 順番: 補助の物、スキーマ、番号、表、行、索引と主キー、CHECK、外部キー、番号の位置、ビューと関数と手続き。行を入れた後に件数を照合する。
- 行は**文字の COPY** で送る。初めの案の二進の COPY は使わない。DB への書き出しと SQL ファイルで値の直し方を1つにできることと、Npgsql が 0001-01-01 を黙って無限の過去に変えるのを避けられることが理由。
- 文は、文字の定数に入れて `DO` で実行させる。Npgsql は、関数の本体の中の `;` でも文を分けてしまう。
- 作る順番は、書き手がいつも `"スキーマ"."名前"` と書くことを使い、書いた文から拾って決める。
- 主キーは普通の主キー。文字の列があれば、後ろの空白だけが違うキーを断るために `rtrim(列)` の一意の索引も足す。一意の制約と一意の索引は `NULLS NOT DISTINCT`。文字は `rtrim(列)` の一意の索引にし、外部キーの参照先のときだけ、列そのものの一意の決まりも足す。
- 止めてある CHECK と外部キーは `NOT ENFORCED`、信頼していない物は `NOT VALID`。
- 番号の列は `GENERATED ALWAYS AS IDENTITY`。tinyint は 0〜255 の CHECK を付けた smallint。次の番号は、行のいちばん先の番号の次。
- 計算列は `STORED`。今の時刻、日付を文字にする式のように、答えの変わりうる式は PostgreSQL が断るので、表ごと断る。
- 桁を宣言していない `decimal` の計算列は、SQL Server の決まりで式から求めた桁にする。38 桁を超える答えなどで小数の桁が削られる所は、C# の計算も同じ桁に丸めてある。丸めの無い C# の計算は、共通の読み取り（`SeamlessCatalogReader`）が理由を出し、表ごと断る。途中の答えが C# の `decimal`（28 桁ほど）に収まらない行があるときも、列の名前と行の数を示して断る（`ComputedDecimalCheck`）。
- SQL ファイルは `psql -f` で流す。空の DB、版18以上、UTF8 を初めに確かめ、`BEGIN` から `COMMIT` まで1つの取引で行う。1つでも失敗したら何も残らない。

**表ごと断る形**: hierarchyid、geography、geometry、sql_variant、rowversion、datetimeoffset の列。暗号化した列。時制の表。止めると消えるメモリ上の表。書けない形のトリガー（下の節）。整数でない番号の列。長さの変わるバイト列の主キーと一意。重なる行を黙って捨てる索引。書けない式の CHECK と計算列。書けない既定値の列に、参照先が変わったときに既定値を入れる外部キー。途中の答えが 38 桁を超え、丸めない桁を宣言した計算列（B5 の計算列の項）。名前が `pg_` で始まるスキーマ、`information_schema`、`seamless`。

**書けない既定値**: 既定値だけを外し、列ごとに `POSTGRESQL_DEFAULT` として下見に出す。元の値と、書けない理由も出す。表、行、ビュー、外部キーは残る（利用者が Oracle の書き出しで決めた形に、3製品をそろえた。2026-12-26）。

- 外す例は、言葉や日付の並びの設定で答えが変わる日付（`datetime` の列の `'2026-01-02'`、`'01/02/2026'`、`'Jan 2 2026'`）、時刻の定数でない `time` の列の既定値、式の木にできない既定値。
- 外した列を省く INSERT（MERGE の中も）のある手続きとトリガーは、黙って NULL が入るので断る。その列に値を書く物と、書ける既定値の列だけを省く物は、今までどおり書く。
- 書けるかどうかは `PostgreSqlWriter.DefaultProblem` の1か所で決め、表、手続き、トリガーが同じ答えを使う。

**行があると断る値**: 宣言（`<?xml …?>`）か改行で始まる xml（PostgreSQL が読むときに先頭を落とす。下見で件数まで出す）、日時の7桁目が0でない（下見で件数まで出す）、番号0の文字、対になっていないサロゲート、列の桁や長さに入らない値、小数の桁が削られて答えの変わる計算列（下見で件数まで出す）、キーの長さが索引の1件の上限（2704バイト）を超える行。文字の2つは、書いている途中で見つけて止める。

**番号の続き**: 番号の列（IDENTITY）は、公開した後に使った番号まで読み（`SeamlessCatalogReader.Read(DatabaseContainer)`）、その次から続ける。行を消した表でも、同じ番号を2度使わない。どの製品への書き出しも同じ。

**書き出すが、違いを知らせる所**: 独立した番号は、取り込んだときの位置から続ける。今の時刻の既定値は1つの INSERT の中でも行ごとに少しずつ違う。文字の外部キーは後ろの空白の違いも区別する。バイト列には長さの上限が付かない。長すぎるか重なる索引と制約の名前は短くする。索引の1件に入りきらないおそれのある INCLUDE の列は、索引から外す（値と答えは変わらない）。列ごとにまとめる索引、全文検索の索引、DB のトリガー、止めてあるトリガーは作らない。行を返す手続きは関数になる。文字の列があれば、並び順が SQL Server と違うことがあるのも知らせる（`POSTGRESQL_TEXT_ORDER`）。

**LIKE と文字の検索**（`PostgreSqlSupport.Texts.cs`）

- C# は1文字ずつ比べ、PostgreSQL は文字の並びどうしを比べる。英数字、かな、漢字、絵文字などのふつうの文字では答えが同じなので、PostgreSQL の LIKE をそのまま使う。
- ほかの文字があれば、`like_text` が C# と同じ手順で1文字ずつ比べる。前の文字に付く濁点などの範囲は、C# の数え方（`StringInfo`）から作る。
- 「ー」「ゝ」は、日本語の照合順序では前の文字で値が変わる。検索と置き換えでは、前の文字と合わせた値で比べる。
- 照合順序10種類と文字14組の乱数で、約9万3千件の答えが C# と同じことを確かめた（`PostgreSqlSupportFunctions.SearchesGiveTheAnswersOfCSharp`）。同じにできない文字では、エラーで止まる。

**JSON の計算列と CHECK**（見本の `Sales.Invoices`、`Warehouse.StockItems` の形）

- `ISJSON`、`JSON_VALUE`、`JSON_QUERY`、`TRY_CONVERT(datetime2(n),…,126)` は、補助の関数で書く。読む場所は `$.名前` の形だけ。
- 答えは C# の `JsonFunctions` と同じ。同じ名前が2つあれば最初の物を読む。取り出したオブジェクトと配列は、元の文字のまま返す。
- PostgreSQL は、計算列を行の書き込みのときに計算する。JSON の形が正しくない値は、書き込みがエラーになる（SQL Server では、読むときにエラーになる）。違い `POSTGRESQL_JSON_COLUMN` として知らせる。
- エラーで止まる値: 1文字の半分だけを書いた `\ud83d` など（PostgreSQL の文字にできない）、`\u0000`、日時の7桁目が 0 でない値、9999年の最後で丸めると範囲の外になる値、ISO でない日時の書き方。日時にならない文字は NULL。
- 乱数で作った JSON と日時の約1万5千件で、違う答えが無いことを確かめた（`PostgreSqlSupportFunctions.JsonGivesTheAnswersOfCSharp`）。

**計算列から呼ぶ関数**（見本の `Sales.Customer` の `ufnLeadingZeros`）

- 計算列から呼ぶ関数は、表より先に作る。PostgreSQL の計算列は、いつも同じ値になる印（`IMMUTABLE`）の付いた関数だけを呼べる。
- PostgreSQL は印が正しいかを確かめない。表を読む関数と、設定や時刻で答えの変わりうる式を使う関数は、書く側が断る。式の見分け方が PostgreSQL の判断と合うことは、`PostgreSqlExpressions` の全部の式で確かめる。
- CHECK から関数を呼ぶ形は、共通の部分が C# の決まりにできないので、まだ断る。

**xml の列**

- PostgreSQL の xml は、入れた文字を1文字も変えずに返す。変わるのは、先頭の宣言と先頭の改行だけなので、その行だけを断る。
- 根が1つの決まり（DOCUMENT）は `CHECK (列 IS DOCUMENT)` にする。中身の形の決まり（XML スキーマ）は、確かめる物が PostgreSQL に無いので、違いとして知らせる。
- xml の索引は作らず、違いとして知らせる。答えは変わらない。
- ビューでは、列をそのまま返す形だけを書ける。比べる、重複を除く、ほかの型から変える、中の値を取り出す形は断る。
- 取り込みでは、DTD のある値を断る。

**トリガー**（`PostgreSqlWriter.Triggers.cs`）

- 公開した C# の宣言（`SqlServerTriggerProgram`）から、PL/pgSQL の関数と、文ごとに1回動くトリガーを書く。書いた行は `REFERENCING` の `inserted` と `deleted` で読む。これは操作が1つのトリガーでしか使えないので、操作ごとに分ける。
- 0行の書き込みでも動く。複数のトリガーは、PostgreSQL では名前の順に動く。元の順と違うときは、`trigger_0001` のような名前にして順を守る。
- 自分が直接起こしたトリガーだけは動かさない（SQL Server の既定と同じ）。関数に付けた設定 `seamless_trigger.running` を `WHEN` で見る。
- `UPDATE(列)` は、値が変わったかではなく、文に書かれた列かを答える。`AFTER UPDATE OF 列` のトリガーを直前に動かし、印を渡す。
- 失敗と、RAISERROR の後の ROLLBACK は、`RAISE EXCEPTION` にする。書き込みは全部取り消される。
- 必ず取り消す `INSTEAD OF DELETE` は、行ごとの `BEFORE DELETE` にする。
- 知らせる違い `POSTGRESQL_TRIGGER_ERROR_LOG`: 失敗を記録する手続き（uspLogError など）を呼ぶトリガー。PostgreSQL は、取り消した後に記録の行だけを残せない。
- 断る形: xml を書き換える文、どの行の値になるかが決まらない UPDATE、一意の列を行ごとに変える UPDATE、番号や計算列への書き込み、書き出さない表を使う文、計算列の `UPDATE()`、ほかの `INSTEAD OF`、SeamlessDB の中でも動かせない形。
- トリガーのある表へ TRY の中で書き込み、CATCH の最初で取り消さない手続きは断る。SQL Server は取引の全体を取り消し、PostgreSQL は TRY の中だけを取り消すため。
- 確かめ方: 同じ書き込みを、公開した DB と実物の PostgreSQL 18.7 の両方で順に流し、1つごとに全部の表の中身とエラーの文を比べた（`Tests/Management.Tests/ExternalPostgreSql.cs`）。AdventureWorks の本物のトリガーは、本文がクラウドに無いため、似た形を自作して確かめた。

**確かめたこと**（`PostgreSqlExports.cs` と `Tests/Management.Tests/ExternalPostgreSql.cs`）

- PostgreSQL → SeamlessDB → 新しい PostgreSQL の往復で、表の型、キー、外部キー、番号の続き、全行が同じ。DB への書き出しと、SQL ファイルを psql で流した DB の両方。
- SQL Server の形の表で、既定値、一意、CHECK、外部キー、番号、計算列の動き。
- CHECK の条件24個を300行で、計算列8個を300行で、C# の答えと比べて全部同じ。
- 見本の AdventureWorks2017 の71表のうち、54表を行の無い形で作れた。17表は上の理由で断る。
- 失敗、取り消し、同じ名前の DB。どれも、作りかけの DB とファイルは残らず、前からある DB は変わらない。

**見本の DB を行ごと書き出した結果**（2026-12-25、この PC の SQL Server 2025 と PostgreSQL 19。`ExternalProductRoundTrip.cs`）

取り込んだ DB を PostgreSQL へ書き出し、表とビューの全行を元の答えと比べた。

| 見本 | 書いた行 | 答えが同じ表とビュー | 理由を出して断った物 | 答えの違い |
|---|---|---|---|---|
| Northwind | 3,308 | 29 | 4 | 0 |
| pubs | 181 | 9 | 5 | 0 |
| TPC_C | 599,274 | 10 | 6 | 0 |
| WideWorldImportersDW | 805,998 | 20 | 15 | 0 |
| WideWorldImporters | 4,602,782 | 24 | 40 | 0 |
| AdventureWorks2016 | 486,699 | 64 | 40 | 0（2026-12-28 に流し直し） |
| AdventureWorks2016_EXT | 1,064,190 | 79 | 62 | 0（2026-12-28 に流した） |

AdventureWorks2016 と AdventureWorks2016_EXT は 2026-12-28 に流し、合格した。ほかの5つは 2026-12-25 の結果で、流し直していない。関数と手続きは、書き出せた物も結果を比べていない。

**共通の部分に残ること**

- 独立した番号は、取り込んだときの位置から始まる。公開した後の C# は、この番号を進めない。
- 管理画面の取り込みは、キーと索引に使わない文字の列の長さ、char と varchar の違いを C# に残さない。書き出すと text になる。値は変わらない。SQL Server への書き出しも同じ決まり。
- 小数の -0 は、SeamlessDB に入れた時点で 0 になる。

#### B4 の作り（目録と行の読み取りを実装済み）

**確かめた範囲（PostgreSQL 16.16 の実物。2026-12-24）**

- 型、番号、既定値、主キー、一意の制約と索引、外部キー、分割表、継承、名前の付いた型を持つ DB を作り、目録と、断った理由の全部を確かめた。読んだ目録から取り込みの C# も作れた。試験は `PostgreSqlCatalogs.cs`。
- 目録は1つの JSON の文字で受け取る（`PostgreSqlCatalogReader.Query`）。製品は Npgsql で、試験は psql で読む。版16、18、19 で確かめた。15 と 17 では、まだ流していない。

**決めたこと**

- 読めない物は、必ず理由を `ImportIssues` に入れる。列が1つでも読めない表は、表ごと外す。
- 一意の**制約**は `UniqueKeys`、一意の**索引**は `AdditionalIndexes` に入れる。
- IDENTITY と serial は、番号の列にする。1つの表の2つ目からと、範囲や折り返しを変えた物は、独立した番号（`ImportedSqlSequences`）と `NEXT VALUE FOR` の既定値にする。`RESTART WITH` の後でまだ使っていない番号も、次の番号として正しく引き継ぐ。
- 既定値は、数、文字、真偽、日時の定数、NULL、`gen_random_uuid()`、`nextval` だけを読む。日時の定数は、年月日の順の書き方へ直して残す。`infinity`、紀元前、`24:00:00`、列より細かい桁の定数は外して知らせる。ほかは外して知らせる。`now()` は取引の始めの時刻なので、SQL Server の今の時刻とは違う。
- 名前の付いた型（domain）は、元の型へ直す。型に付いた CHECK は、その型の列ごとの CHECK（名前は `表_列_元の名前`、63バイトまで）にする。書き戻すと、型は無くなり、列の CHECK が残る。断る行は同じ。読めない条件は、ふつうの CHECK と同じく、理由を付けて外す。関数の引数と答えには確かめる所が無いので、CHECK の付いた型を使う関数は断る。`seamless.tinyint` だけは、書き出しで自分が作った物なので tinyint に戻す。

- 外部キーは、参照先の列に、残した主キーか一意の決まりがあるときだけ残す。一意の決まりの方を外したときは（NULL を許す列の UNIQUE、条件の付いた索引など）、外部キーも理由を付けて外す。

**行の読み取り**（`PostgreSqlImportSource.cs`）と**行の数・大きさ**（`PostgreSqlImportSizer.cs`）

- どちらも `DbConnection` だけを使い、Npgsql の型を書かない。`PostgreSqlVendor.cs` が Npgsql の接続を渡す。
- 1つの読むだけの取引の中で読む。始めに全部の表を `ACCESS SHARE` で押さえる。押さえないと、読む前に `TRUNCATE` された表が、空に見えてしまう。押さえている間、表の読み書きは止めない。表の作り直しや `TRUNCATE` は、読み終えるまで待たせる。
- 途中で止められる取り込みは、一時表を取引の前に作り、保存されている場所（ctid）の順に2 MB ずつ写す。止めたときは、写し終えた所までが残る。
- 同じ値にできない値があれば、表、列、理由、行の場所（ctid）を示して、取り込み全体を止める。値を変えたり、切ったり、行を飛ばしたりはしない。

| 止める値 | 理由 |
| --- | --- |
| numeric の `NaN`、real と double precision の `NaN` と無限 | 取り込む先の型に無い |
| date、timestamp、timestamptz の無限、紀元前、9999年より後 | 同上。timestamptz は UTC に直した値で見る |
| time の `24:00:00`（`time(0)` で 23:59:59.9 が丸められた物も同じ） | 同上。`00:00:00` とは違う値 |
| varchar(n)、char(n) で、UTF-16 の長さが n を超える文字 | 下のとおり |

- varchar(n) の長さは n のままにする。PostgreSQL は文字の数、取り込んだ後は UTF-16 の数で数えるので、絵文字などは2つになる。長さを 2n に広げると、元の DB が断る長い文字を、取り込んだ後は受け付けてしまう。書き出しても元の宣言に戻らない。長さいっぱいに絵文字の入った値は少ないと見て、その値があるときだけ止める方を選んだ。
- char(n) の後ろの空白は、UTF-16 の長さで n にそろえ直す。後ろの空白は比べるときに無視するので、同じ値である。
- 行の数の目安は `pg_class.reltuples`。分割表は、分けた先だけを足す。`ANALYZE` をしたことの無い表は、目安を出さない。
- 確かめ方: `PostgreSqlImports.cs` が、Npgsql で実物から読み、全部の型の端の値、止める値19通り、途中で止めた後の行、不足する参照の数を確かめる。UTF-8 でない DB では、長さを SQL ではなく読んだ後に確かめる。この道は、まだ試験していない。

**試験の結果（2026-12-24、Linux、PostgreSQL 18.7。試験用の DB の時間帯は `Asia/Tokyo`。`Database.Query.Tests` の全体）**

- 合格 914件。このうち PostgreSQL の試験は46件で、全部合格。
- 不合格 2件。SQL Server の接続が無いため（`AdventureWorksSalesPersonViewsMatchSqlServer`）。
- 飛ばされた物 71件。
- 別に、`Management.Tests` の `ExternalVendors` 7件が合格。
- 未実行: Npgsql を通した読み取りの、版19と Windows での確かめ。UTF-8 でない DB。版15と17。Manager の画面からの取り込み。

#### B7 の作り（接続、取り込み、書き出しを実装済み）

`Seamless/SeamlessManager/Server/PostgreSqlVendor.cs`。`ExternalVendor.All` には、画面（A4）を直す段C で入れる。それまで画面には出ない。

- 接続文字列に `SSL Mode` が無ければ `VerifyFull` にする（7章の決定）。パスワードを保存する指定は断る。Npgsql の初期値は、証明書を確かめない。
- パスワード（証明書の鍵のパスワードも）が接続文字列にあれば断る。サーバーを2つ以上並べた指定も断る。続けて開く接続が別のサーバーへ行くと、表の形と行が食い違うため。
- 失敗の文: ログインできない、DB が無い、pg_hba.conf が断った、権限が足りない、相手がいない、証明書を確かめられない、暗号化を受け付けない、接続の数が上限、起動中、時間の上限。サーバーの文の言葉は設定で変わるので、番号で見分ける。
- 確かめたこと（版18.7 の実物、使い捨ての試験）: 接続文字列の組、上の失敗のうち7つ、20000行の表2つと空の表の取り込み（途中で止められる形と普通の形）、行ごとの権限で見えない行がある利用者、NaN のある表。サーバーの設定を変えずに確かめられる物は、`Tests/Management.Tests/ExternalPostgreSql.cs` に入れた。
- 書き出し先の確認は、版、同じ名前の DB、DB を作る権限を見る。

- スキーマ `public` のように、C# の予約語と同じ名前の DB・スキーマ・表も取り込める。`ImportedTableRules.DatabasesNamedLikeKeywordsWork` が、取り込み、SQL、書き出す定義までを確かめる。PostgreSQL 18.7 の実物でも、`public.class`（列 `namespace`、外部キー付き）を取り込み、新しい DB へ書き出して、行と外部キーが同じことを確かめた（`ExternalPostgreSql.TablesComeInAndGoOutAgain`）。

**まだできないこと**: 手続きの公開（下の B6 の「残ること」）。式の索引と、一部の行だけの索引は、受け皿が無いので取り込まない（10章）。

#### B4 の要点

- 長さの上限のある文字の列は、キーや索引に使わなくても、C# の列に `[MaxLength]` を付ける（2026-12-27）。

- 1つの `REPEATABLE READ READ ONLY` の取引で目録を読む。`search_path=pg_catalog`、`row_security=off`、TimeZone は UTC。この3つは `SET LOCAL` にせず、取引の前に決める。先に写した行は取引の後で読むので、`SET LOCAL` だと元の設定に戻り、日時が元の DB の時間帯の文字で返る。試験用の DB は、時間帯を `Asia/Tokyo` にしてある。
- `row_security=off` で権限が足りなければ PostgreSQL が失敗を返す。行が黙って減ることはない。この失敗は `Explain` で日本語にする。
- 型の対応は下調べ pg-import の表のとおり。対応の無い型の列を持つ表は、表ごと外して理由を出す。
- 途中まで取り込む機能は、一時表を先に作ってから読み取りの取引を始める。一時表を作る権限が無い接続では、この機能だけ使えないと知らせる。
- 無限大の日付は、読む SQL の側で `isfinite` を調べて止める。NaN、紀元前、24:00:00 も同じ場所で止める。
- 一意の制約に NULL を許す列があり、`NULLS NOT DISTINCT` でないもの。PostgreSQL は NULL を何個でも許す。SeamlessDB の一意索引は NULL も1つの値として数え、2個目を断る（`InProcessDatabaseAdapter.EqualityIndexes.cs:173`、`:252`）。行が入らなくなるので、この制約は取り込まずに知らせる。
- 大文字と小文字だけが違う名前が同じスキーマにあれば断る。

#### B5 でできたこと（2026-12-25）

- **方針**: 答えが同じになる所は、普通の C# の式にする。違う所だけ、`PostgreSqlFunctions` の小さな関数を呼ぶ（割り算の桁、四捨五入、浮動小数の丸め、文字の数え方、日付の切り捨てなど）。
- **ビュー**: 結合（FULL、NATURAL、USING、結合の別名も）、WHERE、GROUP BY、HAVING、DISTINCT、UNION、INTERSECT、EXCEPT、副問い合わせ、WITH、ORDER BY と LIMIT、CASE、COALESCE、3値の論理、集約（count、sum、avg、min、max、bool_and、bool_or、FILTER、DISTINCT）を訳す。
- **関数**: LANGUAGE sql で、中身が1つの SELECT か式の物。1つの値を返す物と、行を返す物の両方。スキーマの付いていない名前は、関数の `SET search_path` か、元の DB の設定の順で探す。取り込まない物と同じ名前があって取り違えるおそれがあれば断る。
- **CHECK**: 列と定数の比較、AND、OR、NOT、IS NULL、IN、BETWEEN、LIKE、IS DISTINCT FROM、空の文字かどうかを見る `length(列)>0` の形。C# が行を書くときに確かめられる形だけを取り込む。
- **計算列**: 整数と numeric の足し算・引き算・掛け算、NULL にならない文字の連結、`IS NOT NULL`。読めない式があれば、表ごと外す。
  - PostgreSQL の計算列には、式の答えと違う桁を宣言できる。違うときだけ、その桁を C# の `ColumnRules` に `Precision` と `Scale` で書く。書き戻すと元の桁に戻る（`numeric(20,4)` の `a+1` は `numeric(20,4)` のまま）。SQL Server へ書き出すときだけは、計算列に型を書けないので、式から決まる桁の列になる（値は同じ）。
  - **断る。値の誤りではなく、断りすぎ**: 途中の答えが 38 桁を超える計算に、丸めない桁を宣言した計算列。例は `numeric(20,10)` どうしの掛け算を `numeric(28,20)` と宣言した列。取り込みはできるが、PostgreSQL へ書き戻すときも表ごと断る。PostgreSQL どうしなら値は変わらない。通すには、丸めない印を、計算列を読む全部の場所（画面のクエリ、SQL Server・MySQL・Oracle の書き出し、トリガー）に渡す必要があり、1か所でも漏れると値が黙って変わる。
- **今の日時の既定値**: `now()` などを取り込む。元は取引の始まり、取り込んだ後は文の始まりの時刻なので、違いを知らせる。
- **形を変えて訳す物**（`PgBinder.From.cs` と `PgBinder.Grouping.cs`。共通の部分は変えていない）:

| 元の形 | 訳した形 | 限り |
|---|---|---|
| FULL JOIN | 左外部結合の行と、相手の無い右の行を UNION ALL でつなぐ。左の行には印の列を付け、値が全部 NULL の行と、相手の無い行を見分ける | — |
| GROUPING SETS、ROLLUP、CUBE、GROUPING(…) | 組ごとの集計を UNION ALL でつなぐ | 組は64個まで |
| VALUES、定数の `generate_series` と `unnest(ARRAY[…])`、WITH ORDINALITY | 1行ずつの SELECT を UNION ALL でつなぐ | `generate_series` は整数の定数だけで、1000行まで |
| LATERAL | 左を使わない物は、ふつうの派生表。使う物は、1つの SELECT なら中身を外へ出し、集約だけの物と主キーまで並べた `LIMIT 1` は、列ごとの副問い合わせ | GROUP BY、UNION、2行以上の LIMIT は断る |
| 定数でない LIMIT、LIMIT NULL | `PostgreSqlFunctions.LimitCount`。負の数は、元の DB と同じくエラー | — |
| 組の比べ方 `(a,b)<(c,d)`、`(a,b) IN(…)`、`(a,b) IS NULL` | 列ごとの条件 | — |

- **断る形**: DISTINCT ON、再帰の WITH、OFFSET、WITH TIES、INTERSECT ALL、EXCEPT ALL、string_agg（ここまでの受け皿は10章）、上の表の限りを超える物、配列、interval、今の日時、upper と lower、ILIKE、正規表現、to_char、文字の大小（COLLATE "C" が無いもの）、並べ替えの無い LIMIT、桁の決まらない numeric の割り算、日時から文字への変換。どれも理由を出す。
- **OVER（2026-12-27。`PgBinder.Windows.cs`）**: `row_number`、`rank`、`dense_rank`、`lag`、`lead` と、`count`、`sum`、`avg`、`min`、`max`、`bool_and`、`bool_or` を、素直な C# の `SqlWindow.Over` にする。`WINDOW` 句の名前も読む。まとめた値（`sum(sum(x)) OVER()`）と、LIMIT との組み合わせは、派生表に分ける。
  - **断る形**: 行の順番が1つに決まらない `row_number`・`lag`・`lead`・`ROWS`、`GROUPS`、`EXCLUDE`、値の差を書いた `RANGE`、`ntile` や `first_value` などほかの関数、定数でない `lag` のずらし幅、GROUPING SETS との組み合わせ。
  - **確かめたこと**: 版18.7 の実物で、ビュー16個の答えが、元の DB、取り込んだ C#、書き戻した DB で同じ。書き戻しでは `lag`・`lead` の代わりの値を読む値の型へ直す（直さないと、日付の列が日時になった）。
- **確かめたこと**: 版18.7 の実物で、ビュー52個、乱数で作った1500行の計算、CHECK 31種と計算列9種の400行、関数の呼び出し31通りの答えを比べて、すべて同じ。取り込んだ物を PostgreSQL へ書き戻す往復も確かめた。
- **広げた後に確かめたこと（2026-12-25、版18.7 の実物）**: ビューの見本を90個、CHECK の条件を50種、手続きを29個と77回の呼び出しに増やした。元の DB、取り込んだ C#、書き戻した DB の3つの答えが同じ（書き戻せない物は下の表）。名前の付いた型の CHECK は、150行を1行ずつ入れて、元の DB が断る行だけを断ることを確かめた。
- **LIKE**: 共通の `SqlLike` で書く。変数や列の型だけは、`[` を直す `PostgreSqlFunctions.LikePattern` を通す。`\` で終わる型は、比べる前に止まる（番号は 8179）。元の DB は、型の終わりまで比べたときだけ止まる。
- **書き戻し**: `PostgreSqlFunctions` の呼び出しは、`PostgreSql.<名前>` という製品の名前の付いた演算として読み、`PostgreSqlWriter.Own.cs` が元の PostgreSQL の式で書く。割り算は、両方を元の桁の numeric にそろえて `/` で書くので、答えの桁も同じになる。C# の側は変えていない。
  - **ほかの製品**: SQL Server、MySQL、Oracle へは、`PostgreSql.<名前>` の名前と理由を日本語で出して断る。小数の四捨五入と剰余も断る。答えの桁や、桁があふれたときの動きまで同じとは言い切れないため。
  - **確かめたこと**: 版18.7 の実物で、元の DB の答えと、書き戻した DB の答えが同じ。DB への書き出しと SQL ファイルの両方。ビュー50個、乱数と限りの値の計算のビュー、失敗する計算（同じ SQLSTATE）、関数17個、4000文字を超える文字と28桁の小数。取り込んだ C# の答えは、同じ見本を使う取り込みの試験が元の DB と比べている（`PostgreSqlWriteBacks`）。
  - **書き戻せない物**: 下の表。どれも書き出しの下見で、名前と理由が出る。

| 名前 | 種類 | 理由 |
|---|---|---|
| `moments` | ビュー | 時差の付いた日時（`timestamptz`）の列を使う。7章の決定のとおり断る |
| `order_kinds` | ビュー | 同じ |
| `orders` の `moment` のような列を持つ表 | 表 | 同じ。その表を読むビューと関数も書けない |
| `clocked` | 手続き | `timestamptz` の変数に `now()` を入れて使う。同じ |
| `value_rows`、`value_top`、`unnest_list`、`grouping_top` | ビュー | 2列以上の行の中に NULL と書いた物（NULL のある VALUES、並べ替えた ROLLUP など）を、共通の読み取りがまだ読めない（10章の1）。取り込みはできる |

#### B6 の作り（PL/pgSQL の関数を実装済み。手続きは訳せるが、公開は共通の部分を待つ。2026-12-25）

- **部品**: `PlpgsqlSyntax`（本体の読み取り。中の SQL は `pgsqlparser` で読む）、`PlpgsqlTranslator`（文を C# の文にする）、`PlpgsqlFunctions`（C# の文だけでは同じ動きにならない所）。
- **関数**: 宣言、代入、IF、CASE、LOOP、WHILE、FOR（整数と問い合わせ）、EXIT、CONTINUE、RETURN、RETURN NEXT、RETURN QUERY、PERFORM、SELECT INTO（STRICT も）、record と行の型、RAISE EXCEPTION、FOUND、GET DIAGNOSTICS の ROW_COUNT。
- **手続き**: 上に加えて INSERT、UPDATE、DELETE、番号の列の RETURNING、CALL、OUT と INOUT、RAISE NOTICE、EXCEPTION、COMMIT、ROLLBACK。LANGUAGE sql の手続きも訳す。全体を1つの取引にし、エラーなら何も残さない。EXCEPTION の区間は、書き込みがあるときだけ保存点を使う。
- **断る形**: EXECUTE、カーソル、配列、ASSERT、FOREACH、SQLERRM と SQLSTATE、RAISE の USING と条件名、関数の中の書き込みと NOTICE、トリガー関数、SECURITY DEFINER の手続き、繰り返しの中の書き込みのある EXCEPTION、EXCEPTION の区間の中の CALL・COMMIT・ROLLBACK、下の表の限りを超える ON CONFLICT と UPDATE の FROM、UPDATE と DELETE の RETURNING、一意のキーを行の値から変える UPDATE、番号の列・計算列・ビューへの書き込み、取り込めなかったトリガー・規則・既定値のある表への書き込み、CALL の引数の省略と名前付き、COMMIT か今の日時を含む手続きの CALL。どれも理由と場所（行と文字目）を出す。
- **形を変えて訳す書き込み**（`PlpgsqlTranslator.Rewrites.cs`）:

| 元の形 | 訳した形 | 限り |
|---|---|---|
| DELETE の USING | `WHERE EXISTS(…)`。何行に当たっても、消えるのは1回 | — |
| UPDATE の FROM | `WHERE EXISTS(…)` と、値を読む副問い合わせ | FROM は表1つだけ。その主キーの全部の列を `=` で結ぶこと。結ばないと、どの行の値が入るかが元の DB でも決まらない |
| INSERT の ON CONFLICT | 重なる行があるかを先に調べ、足すか、直すか、何もしない | 1行の VALUES で、値は変数か定数。番号の列を省いた表と CHECK のある表は断る。重なって足されない行でも、元の DB は番号を1つ進め、CHECK と列の型を確かめるため |

  - ON CONFLICT は、ほかの利用者が同時に同じキーを足したときの動きが違う。元の DB は待ってから直す。取り込んだ後は、エラーになる見込み（同時に動かす試験は、まだしていない）。1人で使うときの答えは同じ。
- **小数の桁**: 桁の違う numeric を CASE や COALESCE で混ぜると、PostgreSQL は値ごとに桁を残す。`coalesce(price,0)` は `0` と `1.50` になりうる。文字にする所と、答えの桁が変わりうる割り算で断る。
- **公開の時の検査（SDB010）**: DB を読む途中の行は、許された部品にしか渡せない。`PlpgsqlFunctions` へは、`ToArray` で読み終えた行を渡す。ビュー、関数、手続きの比較の試験は、公開の時と同じ検査も通す。
- **確かめたこと**: 版18.7 の実物で、関数31個の約70通りの呼び出しと、手続き21個の約50回の呼び出しの答えが同じ。手続きは、OUT の値、通知、エラー、呼び出しごとの4つの表の中身を、取引の2つの方式の両方で比べた。ビューと関数のある DB を管理画面と同じ口から公開し、動かした答えも比べた。
- **公開**: 手続きの引数は、SQL Server では定義の文と、ほかの製品では目録の引数だけと照合する（`AuthorProcedure.BindImported`）。
- **書き戻し**: 取り込んだ C# を、文の流れのまま読み（`NativeDatabaseCompiler.Plpgsql.cs`）、PL/pgSQL に戻す（`PostgreSqlWriter.Plpgsql.cs`）。エラーを受ける区間、行の繰り返し、名札の付いた EXIT と CONTINUE、RETURN QUERY、途中の COMMIT と ROLLBACK も戻る。
  - **元が PostgreSQL の DB だけ**: 文字の列の比べ方の決まりか、`PostgreSqlFunctions` の呼び出しから見分ける。ほかの製品から取り込んだ DB の本体は、今までどおりの読み方だけを使う。
  - **手で直した C#**: 取り込みが書く形（保存点、止まる決まりの切り替え、すぐ後の `try`、取り消し、最後の確定と出力）から外れていたら断る。外れると、失敗したときに残る行が C# と PostgreSQL で変わるため。
  - **ほかの製品**: 今までの読み方で読めない本体は、「PostgreSQL の文としてだけ読めます」と名前を付けて断る。
  - **変わる物**: `RAISE INFO` と `RAISE WARNING` は、文は同じまま `NOTICE` になる。取り込んだ C# に、知らせの重さを持つ所が無いため。関数の `STABLE` と `IMMUTABLE` の印は、表の決まりで使う関数のほかは付けない。答えは変わらない。
  - **確かめたこと**: 版18.7 の実物で、関数36個と、まだ行の入っていない record・使わない計算の失敗・重なる繰り返しを飛び越える形の4個、手続き20個の約50回の呼び出しが、書き戻した DB でも同じ。手続きは、OUT の値、通知の文、エラーの SQLSTATE、呼び出しごとの4つの表の中身を比べた。書き戻せないのは `clocked` だけ（B5 の表）。
- **残ること**: 手続きの中から取り込んだ関数を呼ぶ形は、手続き用の目録に関数が入っていないので断る。

#### B5・B6 の要点

- 訳した列の型を、PostgreSQL が記録する列の型（pg_attribute）と最後に比べる。違えばそのビューを断る。型の読み違いを黙って通さないための止め。
- 文字の列の `ORDER BY` は、LIMIT や OVER があっても断らず、文字の番号の順に並ぶことを知らせる（`PGT_TEXT_ORDER`。決定 2026-12-27、利用者。ルート経由）。書き出しの下見にも `POSTGRESQL_TEXT_ORDER` を出す。
- PL/pgSQL で最初に訳すもの: 宣言、代入、IF、WHILE、FOR の整数と問い合わせ、RETURN、RETURN QUERY、PERFORM、INSERT、UPDATE、DELETE、CALL、RAISE、COMMIT、ROLLBACK。
- 断るもの: EXECUTE（文字列の SQL）、カーソル、配列、トリガー関数、多重定義、SQL と PL/pgSQL 以外の言語。
- EXCEPTION は「区間の書き込みを取り消してから処理する」。SeamlessDB 側は `SaveTransaction` と `RollbackTransaction(名前)`（`…\Database\StoredProcedure.cs:158` からの IProcedureExecution）で書ける。

#### 段B の確かめ方

| 作業 | 実物が無い間 | 実物があるとき |
|---|---|---|
| B1 | 共通の例を書き出し、期待する文と比べる。pgsqlparser で構文を読む。式の型は手計算の表で確かめる | 意味の違いを確かめる SQL を捨ててよい UTF-8 の DB で流す。式130件、文15件、文字41語の全組。スキーマ `seamless_check` を作り、COMMIT もする |
| B2 | 37本を書き出し、構文が読めること。断った94本の理由の一覧 | SQL Server と PostgreSQL で同じ入力を流し、結果、書き込み後の表、エラーを比べる |
| B3 | 7つの DB の表の SQL の構文。名前の長さ、順番、数の境目 | 7つの DB を書き出し、件数と全行を比べる |
| B4 | 目録の SQL の構文。読んだ行を固定の値にして目録を作る試験。型の対応の全組 | 型、NULL、最大値、空の表、複合キー、自己参照を持つ DB を取り込む |
| B5、B6 | PostgreSQL の例から C# を作り、組み立てて、小さな行で手計算の答えと比べる | 同じ問い合わせを両方で流し、結果を比べる |
| B7 | 欄から接続文字列を作る試験。パスワードが外に出ないこと | つながる、パスワード違い、DB なし、証明書の理由、相手なしの5通りの文 |

### 段C: つなげて出す（1人）

- `ExternalVendor.All` に `PostgreSqlVendor` を足す。
- 共通の試験 `G:\GitHub\Seamless\Tests\Database.Query.Tests\Verification\ExternalProductRoundTrip.cs` を作る。例は製品に依らない1組にし、製品を引数で切り替える。
  1. SQL Server → SeamlessDB → PostgreSQL
  2. PostgreSQL → SeamlessDB → PostgreSQL
  3. PostgreSQL → SeamlessDB → SQL Server
- 3 は `Ordinal` の列を SQL Server へ出す道になる。`Ordinal` という照合順序は SQL Server に無いので、列は `Latin1_General_100_BIN2` で作る。どの照合順序も後ろの空白の違いを無視するので、次のようにする（2026-12-26、実物で確かめた）。
  - 等しい・等しくないの比較、結合、まとめ、重複の除去、`UNION`、並べ替え、CHECK：長さも比べるなどして、同じ答えになる形で書く。
  - `MIN`・`MAX`、`INTERSECT`・`EXCEPT`、大小の比較（CHECK を除く）、`IN`、手続きの中の並べ替え：理由を出して断る。MySQL の `_NOPAD` の列では、等しい比較なども断る。
  - 主キーと一意の制約：残して、後ろの空白だけが違う値を2つ入れられないことを知らせる。今ある行がもう重なっていれば、書き出す前に断る。
  - 長さの決まっていない列（`text`）のキー：SQL Server では作れないので外し、確認の欄で知らせる。それを参照する外部キーも外す。副索引は作らず、違いとして知らせる。
- 実物へのつなぎ方は環境変数 `SEAMLESS_POSTGRESQL_TEST_CONNECTION`。今の SQL Server の試験と同じ作法。無ければ「飛ばした」と記録し、合格に数えない。
- 画面を両方の IDE で通し、配布の説明を直す。

### 順番

```
段0 → A5 → A6 ─┐
     → A1 ─────┼→ B1 → B2
     → A2 ─────┤   B3 ─┐
     → A3 ─────┤   B4 ─┼→ B7 → 段C
               │   B5 → B6
     → A7(許可)┘
```

- A4 の作りは済み。実際の画面の確認は段C と一緒に行う。

---

## 6. 危ない点

1. **共通の部分を2人で直さない。** 共通の部分はルートだけが直す。製品ごとの担当は、足りない所をルートへ頼む。
2. **「SQL Server の出力が変わらない」だけでは足りない。** 段A の比較は7つの DB に出てくる形しか見ない。分岐46か所のうち、7つの DB が通らない所は比較で見つからない。通らなかった分岐を数え、足りない所に小さな例を足す。
3. **数値が黙って違う。** 書く側は型を求め直して補う。型が1つでも違えば、値だけが違う SQL になる。型を決められない式は必ず断る。推測で書かない。
4. **文字の比べ方が黙って違う。** 2-1 の `Ordinal` を付け忘れた列が1つでもあると、大小を区別しない比較になる。PostgreSQL 由来で照合順序の無い文字の列は、C# を作る前に例外にする。
5. **.NET と PostgreSQL の ICU の版の差。** `_CI_AS` などの比較は、同じ決まりでも版で結果が変わりうる（推測）。41語の全組で確かめるまで「同じ」と言わない。
6. **読み取り器の部品が C の部品を含む。** pgsqlparser は約9MB で、Windows、Linux、x64、ARM の部品が要る（下調べ）。配布先の OS ごとに読み込めるか確かめる。
7. **PostgreSQL 側の途中の失敗。** DB を作った後は1つの取引にするので、大きな DB では長い取引になる。途中で止めたときの後始末を試験に入れる。
8. **権限の見え方。** PostgreSQL は、読めない表も目録には見える。下見の時点で全表の SELECT の権限を調べ、足りない表の名前を出す。

## 7. 利用者の判断が要る点

どれも、決まらなければ「私の案」で進められる。上の3つは結果に大きく効く。

| 点 | 私の案 | ほかの選び方と影響 |
|---|---|---|
| 桁の決まっていない numeric の列 | **決定（2026-12-27、利用者）: 表ごと断る。** | decimal(28,10) などへ丸める。便利だが値が変わりうる |
| 取引の無い手続きで書き込みが2文以上 | **決定（2026-12-24、利用者）: 断る。** 理由を出し、書き込みを1つの取引に入れるよう伝える | 書き出して違いを知らせる案は採らない。失敗したときに残る行が変わるため |
| datetime2 の7桁目 | **決定（2026-12-25、利用者）: 0でない行があれば止めて知らせる。** | 切り捨てて件数を知らせる |
| 対応する PostgreSQL の版 | **決定（2026-12-27、利用者）: 18 以上へ書き出す。取り込みは 15 以上。** | 17 以下へも書き出すと、大文字と小文字を区別しない LIKE と文字の検索を断ることになる |
| 文字の並び順 | **決定（2026-12-27、利用者）: 先頭の1件を取る形も含めて、知らせて書き出す。断らない。** 文字のキーは残して知らせる | 行が変わりうる形は断る |
| json、配列、enum などの型 | 今回は断る | enum だけ文字として取り込む |
| 複数の結果を返す手続き、行と戻り値を返す手続き | **決定（2026-12-27、利用者）: 呼び方を変えて書き出す**（5章の B3） | 断る |
| パスワードの保存 | **決定（2026-12-27、利用者）: 保存しない。** 保存の指定は断る | 資格情報マネージャーに保存する |
| 暗号化の初期値 | **決定（2026-12-27、利用者）: 証明書まで確かめる（VerifyFull）。** | localhost の PostgreSQL は証明書が無いことが多く、初期値のままでは失敗する。失敗の文で選び直し方を示す |
| Oracle の空の文字列 | 空の文字列がある列を行の書き出しの前に見つけ、表と列を示して止める | NULL に変えて件数を知らせる。便利だが、`= ''` などの答えが変わりうる |
| 時差の付いた日時（datetimeoffset） | 時差が残らない型へは断る。**決定（2026-12-25、利用者）: PostgreSQL へは断る。** | UTC に直して書く。時刻は同じだが、元の時差は消える |
| 行の集まりを返す関数が無い MySQL | その関数と、それを読む定義を断る | 手続きへ変える。呼び方が変わる |
| THROW の番号 | **決定（2026-12-25、利用者）: 番号は補足の欄（DETAIL）に入れる。** 5文字の SQLSTATE には入らない | メッセージの先頭に付ける。文が変わる |
| MySQL の既定の照合順序（`…_NOPAD`）を使う DB の、版18への書き出し | **決定（2026-12-25、利用者）: 止める。** 19 以上へは書き出せる | 18 へも書き出すと、`a` と `A` が違う文字になる |
| トリガーの失敗の記録（ErrorLog） | **決定（2026-12-25、利用者）: PostgreSQL では残らないことを知らせて、書き出す。** | そのトリガーを断る |

## 8. 許可が要る点

1. **pgsqlparser 2.1.0 と、それが要る版の Google.Protobuf の取得。** 2026-12-25 に許可が出て、取得した。どちらも nuget.org にある。pgsqlparser 2.1.0 は約9.5MB、MIT。Google.Protobuf は 3.36.2 が要り、約0.7MB、BSD-3-Clause（2026-12-24 に公開の説明で確かめた）。
2. **試験用の PostgreSQL。** どちらかが要る。
   - 利用者が環境変数 `SEAMLESS_POSTGRESQL_TEST_CONNECTION` に、捨ててよい DB への接続を入れる。
   - 手元の `C:\Program Files\PostgreSQL\19\bin\` の部品で、`F:\Seamless\` の下に使い捨ての PostgreSQL を作る。別のポート、localhost だけ。終わったら自分が起動した分だけ止めて消す。

実物が無い間に「合格」と言えるのは、段A と、段B の構文と型の試験まで。**「結果が同じ」は言えない。**

## 9. まだ確かめていないこと

- 4-6 の関数の訳の型。今の生成部の戻り値に合わせて A2 が固める。
- 一意の**制約**の検査。今の生成部は、行の変更で重複を断る検査は未対応と知らせている（`CSharpDatabaseGenerator.cs:345`）。一意の**索引**とは扱いが違う。PostgreSQL の UNIQUE 制約をどちらへ入れるかは B4 が決める。
- 主キーの大小の比較や範囲検索が、文字のキーで何を使うか。等しいかどうかだけを読んだ。
- 下調べの件数（手続き131本中37本、式130件）は数え直していない。

## 10. ルートへの頼み（PostgreSQL の担当から。2026-12-25）

**決定（2026-12-25、利用者）: 今断っている形は、断るままでよい。** この章は急ぎの頼みではなく、対応すると決めたときに共通の部分に要る物の記録。

**その後の決定（2026-12-27、利用者。ルート経由）: OVER（下の表の2）は取り込む。** 共通の受け皿ができたので、PostgreSQL の読み手だけで作った（5章の B4）。ほかの行は断るまま。

取り込みで今も断る物を見直した結果。PostgreSQL の側だけで直せる物は直した（5章の B4〜B6）。残りは、共通の部分に受け皿が要る。上から大事な順。**どれも、無いときは理由を出して断るか、外したことを知らせる。黙って答えが変わる物は無い。**

| # | 場所 | 困ること | 要る形 | 無いと断る例 |
|---:|---|---|---|---|
| 1 | `NativeDatabaseCompiler.cs` の `ProjectionColumns` | 書き戻しで、行の組の中に `null` とだけ書いた C#（`((int?,string?))(null,"a")`）を読めない。元の組に型が無く、型が一致しないと見なすため。`NATIVE_UNSUPPORTED_EXPRESSION … CastExpression` になる | 組の要素が `null` の定数のときは、型を直した先の型の NULL として読む。今は断っている形なので、SQL Server の出力は変わらない | `VALUES(1,'a'),(2,NULL)`、`GROUP BY ROLLUP(a,b) ORDER BY …` のビューの書き戻し |
| 2 | `SqlTranslation` の Bound の木と `CSharpEmitter` | 窓関数の受け皿が無い（**2026-12-26 に共通の受け皿ができた**。C# は `SqlWindow.Over`、書き出しも済み。取り込みの読み手が残る。[2段目の設計の10章](20261225-手続き変換の2段目の設計.md)） | 区切り（PARTITION BY）、並び、`row_number`・`rank`・`dense_rank`・`lag`・`lead`・集約を持つ式。DISTINCT ON も、`row_number` があれば書ける。相関副問い合わせで代わりに書くと、行の数の2乗の時間がかかるので採らない | `row_number() OVER(PARTITION BY a ORDER BY b)`、`sum(x) OVER(ORDER BY d)`、`DISTINCT ON(a)` |
| 3 | `BoundTop` と `SqlTop.Take` | 先頭から取るだけで、飛ばす行の数と、同じ順位の行を持てない | 飛ばす行の数（式）と WITH TIES の印 | `ORDER BY id LIMIT 10 OFFSET 20`、`FETCH FIRST 3 ROWS WITH TIES` |
| 4 | `SqlBinder.UseNames` と `NamedRecursion` | 再帰の WITH は手続きの訳でしか使えない | ビューと関数の訳でも使える再帰の問い合わせ | `WITH RECURSIVE t AS(… UNION ALL …)` のビュー |
| 5 | `SqlAdditionalIndexDefinition` と、一意の決まりを確かめる所 | 一部の行だけの一意の索引を持てない。NULL を何個でも許す一意の制約も、同じ受け皿が要る（`WHERE 列 IS NOT NULL` の一意の索引と同じ意味） | 索引に入れる行の条件。NULL を許す UNIQUE を外すと、その列を指す外部キーも外れるので、影響が広い | `email text UNIQUE`（NULL を許す列）、`CREATE UNIQUE INDEX … WHERE deleted IS NULL` |
| 6 | `TriggerCatalog.Program` | 本体が SQL Server 専用の形（`SqlServerTriggerProgram`）だけ | 行ごとのトリガー（変わる前の行と後の行、BEFORE で行を書き換える、書き込みをやめる）を持てる形。MySQL も同じ所で断っている | `BEFORE UPDATE … FOR EACH ROW` で更新日時を入れるトリガー。そのトリガーのある表へ書く手続きも断る |
| 7 | `SqlServerImportedTableChecks.Supported` | CHECK で比べられるのが、整数、小数、日付、文字の等しさだけ | 真偽の列だけの条件、浮動小数と定数、日時（timestamp）と定数、列どうしの足し算と引き算 | `CHECK(rate>=0)`（double precision）、`CHECK(is_open OR closed_at IS NOT NULL)`、`CHECK(made>'2000-01-01')` |
| 8 | `BoundAggregate` | 集約の中の並び順を持てない | 集約に並び順を付ける | `string_agg(name,',' ORDER BY id)` |
| 9 | `BoundNodesFrom` | 左の行を使う FROM が xml だけ | 左の行を使える派生表 | `CROSS JOIN LATERAL(SELECT … ORDER BY … LIMIT 3)` |
| 10 | 集合演算 | 重なりを数える形が無い | INTERSECT と EXCEPT に、ALL の印 | `EXCEPT ALL` |
| 11 | 索引 | 式の索引を持てない | 計算列のように式を持てる索引。一意でない物は、外しても答えは変わらない（速さだけ） | `CREATE UNIQUE INDEX … (lower(email))`。`lower` は言語の設定で変わるので、別に決めが要る |

PostgreSQL の決まりで、受け皿があっても断る物: 言語の設定で変わる `upper`・`lower`・ILIKE・文字の大小、正規表現、書式を渡す `to_char`、interval、配列、timestamptz の書き戻し（7章の決定）。
