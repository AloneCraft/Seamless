# PostgreSQL 対応の担当への指示

この文書は作業中だけ使う。PostgreSQL 対応が終わったら消す。

Seamless の PostgreSQL 対応の続きを作ってください。返答・質問・コミット・文書は、すべて平易な日本語で書きます。

### 最初に行うこと
1. `git fetch origin db/root` を行い、`origin/db/root`（`db3a2fff4` 以降）から自分の枝 `db/postgresql` を作る。別の名前しか使えないときは、使った名前を報告する。
2. 次を読む。
   - `AGENTS.md`、`AI_SYNTAX_RULES.md`
   - `Document/refactoring-designs/20261224-素直なCSharpへの変換.md`（決まった仕様。変えない）
   - `Document/refactoring-designs/20261224-PostgreSQL対応の設計.md`。特に「B1 の作り」。決めた書き方がすべてここにある
   - `Document/refactoring-designs/PostgreSQLの下調べ/下調べの報告.md`（要る章だけ）
   - `Tests/Database.Query.Tests/CrossProduct/README.md` と、同じ場所の `CrossProductFiles.cs`、`CrossProductServer.cs`、`CrossProductAnswers.cs`（4製品共通の正解159件）
3. .NET 10 SDK が無ければ公式の配布元から入れる。`SEAMLESS_TEST_DATA_ROOT`、`SEAMLESS_MANAGEMENT_TEST_ROOT`、`SEAMLESS_TEST_CACHE_ROOT` に、別々の作業用フォルダーを指定してから試験を流す。

### 今の状態（ルートが確かめたこと）
- `Seamless/Database/Compilation/SqlWriter.cs` が共通の書き手、`SqlServer/SqlServerWriter.cs` と `MySql/MySqlWriter.cs` が製品ごとの書き手。
- `Seamless/Database/Compilation/NativeExpressionTypes.cs`（式ごとの SQL Server の型を求める部品）と `Seamless/Database/PostgreSql/PostgreSqlSupport.cs`（書き出し先に置く補助の型・照合順序・関数）は、組み立てが通るだけ。試験は無く、補助の関数は実物で一度も流していない。
- 下調べの `pg-semantics/check.sql` は、ルートが PostgreSQL 19.0 で流した。式130件、文15件、文字41語の全組で、期待と違ったのは「手続きの RETURN に値は書けない」のエラー番号だけ（42804 ではなく 42601）。流し直さなくてよい。

### 進める順
1. `PostgreSql/PostgreSqlWriter.cs` と `PostgreSqlWriter.Expressions.cs` を作り、`SqlWriter.Create` につなぐ。
2. `Tests/Database.Query.Tests/PostgreSql/` に、共通の正解を PostgreSQL で確かめる試験を作る。`CrossProductServer` と同じ形で、表を作る・行を入れる・定義を作る・答えを聞く。1件ずつ合わせる。
3. 次に、設計書の B3（表と行の書き出し）、B4（目録と行の読み取り）、B7（接続と登録）、B2（手続き）の順に進める。B5 と B6（PostgreSQL の SQL と PL/pgSQL を読む所）は、部品の許可が出てから。

### 直してよい場所
- `Seamless/Database/PostgreSql/`、`Seamless/SeamlessManager/Server/PostgreSqlVendor.cs`、`Tests/Database.Query.Tests/PostgreSql/`
- 今回だけ、次の共通のファイルも直してよい。ルートはその間触らない：`Compilation/SqlWriter.cs`（差し込み口を足す）、`Compilation/NativeExpressionTypes.cs`、`Compilation/VendorSqlGenerator.cs` と `Compilation/PublishedSqlObjects.cs`（書き手を作る呼び出しだけ）。SQL Server と MySQL の出力は1文字も変えない。
- ほかの共通の部分は直さない。変更が要るときは、理由・必要な形・それが無いと断ることになる例を書いて報告し、ほかの作業を進める。

### 利用者に確認してから行うこと
- 試験用の PostgreSQL を入れること。版、入手元、使用条件を示す。大文字と小文字を区別しない照合順序での LIKE が要るので、18 以上がよい。返事を待つ間は、書き手を先に作る。
- 部品の取得（`pgsqlparser` 2.1.0、`Google.Protobuf` 3.36.2 など）。名前、入手元、大きさ、使用条件を示す。
- 答えが変わる仕様の選択。設計書の7章に候補がある。案と影響を示す。
- 見本の DB をクラウドへ運ぶこと。`main` への取り込み。プルリクエストは作らない。

### 守ること
- コミットとプッシュは自分の枝に行う。強制プッシュはしない。
- 区切りの作業と試験の確認が終わったら、**自分で `db/root` へ戻して完了とする**（利用者の決まり）。`origin/db/root` を取り寄せ、第1親を `db/root`、第2親を自分の枝にして、`--no-ff` でマージし、`db/root` をプッシュする。`main` へは戻さない。
- 自分の枝を作ったら、`Document/git-branch-parents.json` に、親 `db/root` と分岐点を記録する。ほかの子の記録とぶつかったら、両方を残す。
- 書き込みは使い捨ての DB で行い、終わったら自分で作った分だけ消す。試験用の DB は、同じコンピューターの中からだけつながるようにする。
- リポジトリは公開設定である。パスワード、接続情報、個人の情報、大きなデータ、見本の DB の SQL 本文をコミットしない。
- 根拠の無い機能を足さない。不合格を、待ち時間、再試行、試験の除外で隠さない。
- 列に元の製品の型名などの付加情報を付けない（設計書の `SourceType` の案は使わない）。

### 報告の形
区切りごとに `db/root` へ戻し、返答の最後に次を書いて止まる。
1. 枝の名前、最後のコミット、`db/root` へ戻したマージコミット
2. できたこと、断る形とその理由
3. 試験の「合格・不合格・飛ばされた・未実行」の数と、不合格の理由
4. 実物で確かめたことと、まだ確かめていないこと
5. ルートへの頼み
6. 利用者に確認したいこと

### 完成の条件
- 共通の正解159件について、SQL Server と結果が同じか、理由を出して断る。
- PostgreSQL → C# → PostgreSQL の一周で、表の行と、ビュー・関数・手続きの結果が元と同じ。
- 途中で止めたとき、自分で作った DB だけが消える。

最初の区切りは、上の「進める順」の 1 と 2 です。

### 背景
Seamless（公開リポジトリ `AloneCraft/Seamless`）を SQL Server、PostgreSQL、MySQL、Oracle のどれとも取り込み・書き出しできるようにする作業の一部。ルートのチャットは利用者の PC で動き、枝 `db/root` を持つ。共通の部分を製品ごとに分ける作業（段A）は `db/root` の `db3a2fff4` まで終わり、見本7つの DB で出力が1文字も変わらないことを確かめた。PostgreSQL の書き手は、式の型を求める部品と補助の関数を書いただけで、まだ動かない。その続きをクラウドで行う。合格の基準は「結果が同じ」。合わない形は理由を出して断り、似た動きで代用しない。
