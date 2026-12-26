# 製品をまたぐ試験の正解

どの DB 製品でも同じ1組を使う。答えは SQL Server の実物で作った。手で書いた答えは無い。**読むだけなら SQL Server は要らない。**

| ファイル | 中身 | 作り方 |
|---|---|---|
| `tables.json` | 表の定義と行。`tableTypes` は、表の形の引数に使う表の型（行は無い） | 手で書く |
| `objects.sql` | 元の定義（SQL Server のビュー・関数・手続き）と、呼び方 | 手で書く |
| `CSharp/*.cs.txt` | 元の定義を変換した、素直な C# の全文 | 自動 |
| `answers.json` | 期待する答え。答えを作った SQL Server の版と照合順序は、先頭の `madeBy` | 自動 |
| `answers.組の名前.json`、`CSharp/組の名前/` | 表を変えた組の答えと C#（下の「表を変えた組」） | 自動 |

## 別の製品で使う手順

1. `CrossProductFiles.Tables()` で表を読み、その製品に作って行を入れる。文字の比べ方は列の `compare`（無ければ問わない）に合わせる。
2. `CrossProductFiles.CSharp()` の C# から、その製品の SQL を作る。`refused` のある物は C# が無いので飛ばす。
3. `CrossProductFiles.Answers().Cases` の `calls` を順に呼ぶ。手続きは、呼ぶ前に毎回 `Work` と `Journal` を初めの行に戻す。
4. 結果を `CrossAnswer` に入れ、`CrossProductFiles.Difference(期待, 実際)` で比べる。`null` なら同じ。`differs` のある物は、違いを表示するだけにし、合否に入れない。

作れない形は、理由を出して断った物として別に数える。合格に入れない。

## 表を変えた組

空の文字列と NULL を分けられない製品（Oracle）のために、文字の表 `Texts` だけを変えた組を2つ足してある。`tables.json` の `sets` に、元の組との違いだけを書く。元の組と答えは変わらない。

| 組 | 違い | C# |
|---|---|---|
| `TextsWithoutEmpty` | 空の文字列の行（Id 4）が無い。空白1つの行（Id 5）と NULL の行（Id 6）はある | 表の形が同じなので、元の組と同じ |
| `TextsRequired` | 文字の4列が NULL を許さない（C# では `string`）。NULL の行（Id 6）が無く、空の文字列の行はある | `CSharp/TextsRequired/` |

- 使うときは、`Tables`・`CSharp`・`Answers` に組の名前を渡す。渡さなければ元の組。
- 答えがあるのは、`Texts` を直接か、別の定義を通して読む定義だけ。C# には、ほかの定義も入っている。
- 決まった空の文字（`N''`）や、結果が空になる計算（`LEFT(Name,0)`、空白だけの文字の `TRIM` など）は、どちらの組にも残る。

## 値の書き方

- 値はすべて文字。`null` は NULL で、空の文字 `""` とは別。形は列の `type` で決まる（`CrossValue` が読み書きする）。
- 日付は `2024-02-29`、日時は `2024-02-29T12:34:56.1234567`、バイト列は16進、`bool` は `true`・`false`。小数の後ろの0は落とす。
- `sqlServer` は SQL Server での型。参考であり、比べない。

## 答えの読み方

- `ordered` が `false` の結果は、行の順番を問わない（文字の順に並べて保存してある）。重なった行の数は問う。
- `error.kind` がエラーの種類で、これを比べる。`error.number` は SQL Server の番号で、比べない。種類は `divideByZero`・`overflow`・`duplicate`・`check`・`foreignKey`・`notNull`・`tooLong`・`conversion`・`manyRows`・`mergeTwice`（`MERGE` が1つの行を2回直す）・`numberGiven`（自動で付く番号の列へ、許されていないのに値を書く）・`numberMissing`（番号を自分で書くことにしたのに書かない）・`numberTwoTables`（2つの表で同時に番号を自分で書こうとする）・`missingTable`（取り消しで無くなった一時表を使う）・`recursionLimit`（再帰が上限を超える）・`rowLimit`（`TOP` の件数が NULL）・`user`。
- 失敗したときは、それまでに返した行を比べない。手続きが終わった後の表の行と、開いたままの取引の数は比べる。
- 手続きの戻り値 `returned` の負の数（`-4`、`-6` など）は、手続きの中で失敗があったときに SQL Server が決める値なので、比べない。
- 手続きの `stopped` は、最初のエラーで止めたときの答え。SQL Server はエラーの後も次の文へ進むが、C# はそこで止まる。C# と別の製品は `stopped` に合わせる。無ければ `answer` と同じ。
- `differs` は、SQL Server と C# で答えが違うと分かっている理由。
- `refused` は、C# へまだ変換できない理由。答えだけがあり、C# は無い。手続き変換の2段目で作る形（一時表、カーソル、`MERGE` など）の答えを、先に用意してある。
- 表の形の引数は `calls` に書けない。渡さない呼び方（空の表になる）だけを使い、行を渡す形は、ほかの手続きから呼んで確かめる。

## 答えの作り直し

`tables.json` か `objects.sql` を変えたら作り直す。環境変数 `SEAMLESS_SQLSERVER_TEST_CONNECTION` に接続を入れ、`SEAMLESS_CROSS_PRODUCT_WRITE=1` を付けて `SqlServerGivesTheSameAnswersAgain` を流す。表の組も、すべて作り直す。使い捨ての DB を2つ作り、2回の答えが同じときだけ書く。付けなければ、保存した答えと同じかを確かめるだけで、書かない。

見本の一時表の文字の列には、`COLLATE DATABASE_DEFAULT` を付ける。付けないと SQL Server 本体の照合順序になり、答えが環境で変わる。表変数と `SELECT … INTO` の列は DB の照合順序なので、付けなくてよい。

## 試験（`CrossProductAnswers`）

SQL Server を使う試験は、使った版と本体の照合順序を結果に書く。正解を作ったときと違えば、それも書く。

どの試験も、元の組と、表を変えた組のそれぞれで流す。

| 試験 | SQL Server | 確かめること |
|---|---|---|
| `FilesDescribeTheSameCases` | 不要 | ファイルがそろっている |
| `CSharpPassesTheAnalyzersUsedWhenPublishing` | 不要 | C# に、公開するときの解析器の指摘が無い |
| `CSharpGivesTheAnswersOfSqlServer` | 不要 | C# のビュー・関数・読むだけの手続きが、答えと同じ |
| `SqlServerGivesTheSameAnswersAgain` | 要る | 答えと C# を作り直しても同じ |
| `CSharpPassesTheAccessCheck` | 不要 | 保存した C# が、公開前の DB アクセスの検査を通る |
| `ReturnedSqlGivesTheSameAnswers` | 要る | C# から戻した T-SQL が、書く手続きも含めて答えと同じ |
| `TableNumbersAreTheSameAfterReturning` | 要る | 本物の表への `SET IDENTITY_INSERT` が、T-SQL へ戻しても同じ番号とエラーになる |
| `DeletesFromJoinsAreTheSameAfterReturning` | 要る | `DELETE … FROM` と、`WITH` の名前から消す `DELETE` が、T-SQL へ戻しても同じ行を1回だけ消す |
| `JoinedWorkRowsAreTheSameAfterReturning` | 要る | 一時表と表変数の行を、ほかの表と結び付けて直す文と消す文が、T-SQL へ戻しても同じ行とエラーになる |
| `WorkMergesAreTheSameAfterReturning` | 要る | 一時表と表変数へ書く `MERGE` が、T-SQL へ戻しても同じ行とエラーになる |
| `TruncatesAreTheSameAfterReturning` | 要る | 本物の表の `TRUNCATE TABLE` が、T-SQL へ戻しても同じ行と番号になる |
| `WorkTruncatesAreTheSameAfterReturning` | 要る | 一時表の `TRUNCATE TABLE` が、T-SQL へ戻しても同じ行と番号になる |
| `NamedWorkColumnsAreTheSameAfterReturning` | 要る | 空白などのある列名の一時表と表変数が、T-SQL へ戻しても同じ列の名前と同じ行になる |
| `SteppedFunctionsAreTheSameAfterReturning` | 要る | 途中で値を返すか、くり返しのあるスカラー関数が、C# でも、T-SQL へ戻しても、同じ値とエラーになる |
| `TimesAreTheSameAfterReturning` | 要る | 文字から `time` への変換と、桁の違う `time` どうしの変換が、T-SQL へ戻しても同じ丸め方とエラーになる。書式の番号を付けた変換は、理由を出して断る |
| `SequencesAreTheSameAfterReturning` | 要る | `NEXT VALUE FOR` が、T-SQL へ戻しても同じ番号とエラーになる。変換しない形は、理由を出して断る |
| `BranchedFunctionsAreTheSameAfterReturning` | 要る | 1つの式にまとめられない分岐のある関数が、T-SQL へ戻しても同じ値になる |
| `UnlistedColumnsAreTheSameAfterReturning` | 要る | 番号と計算列のある表へ、列を書かずに入れる `INSERT` と `MERGE` が、T-SQL へ戻しても同じ列へ入る |
| `TemporaryTextIsTheSameAfterReturning` | 要る | 照合順序を書いていない一時表の文字が、データベースではなくサーバーの照合順序で比べられる |
| `DefaultRowsAreTheSameAfterReturning` | 要る | 本物の表への `INSERT DEFAULT VALUES`（`MERGE` の中も）が、T-SQL へ戻しても同じ行とエラーになる |
| `TableTypesAreTheSameAfterReturning` | 要る | 照合順序、番号、既定値、索引のある表の型を使う手続きと、受け取った表を別の手続きへ渡す手続きが、T-SQL へ戻しても同じ結果になる |
| `TableTypesThatDifferAreRefused` | 要る | 検査制約の付いた型、別のスキーマの型、どれか決まらない型の名前を、理由を出して断る |
| `WindowsAreTheSameAfterReturning` | 要る | `OVER` を使うビュー・関数・手続きが、T-SQL へ戻しても同じ値とエラーになる |
| `WindowShapes.SqlServerGivesTheAnswersOfCSharp` | 要る | `OVER` を使う問い合わせの見本が、元の T-SQL、C#、戻した T-SQL で同じ答えになる。見本は、ほかの製品の試験と一緒に使う |
| `UpdateWithTwoValuesStops` | 要る | 入れる値が2つに食い違う `UPDATE … FROM` が、戻した T-SQL ではエラーで止まる |
