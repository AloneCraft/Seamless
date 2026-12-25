# SQL Server 対応の担当への指示

この文書は作業中だけ使う。SQL Server 対応が終わったら消す。

Seamless を SQL Server、PostgreSQL、MySQL、Oracle の4つの DB に対応させる作業の、SQL Server を担当してください。返答・質問・コミット・文書は、すべて平易な日本語で書きます。

前の担当は、クラウドのチャット「PostgreSQL 対応の前の整理と T-SQL 変換の2段目」です。手続き変換の2段目の設計まで終えて、止まっています。その続きを引き継いでください。

### 最初に行うこと
1. `git fetch origin db/root claude/friendly-lovelace-5iawax` を行い、`origin/db/root` の先端から自分の枝を作る。
2. `origin/claude/friendly-lovelace-5iawax`（`2f8eee4e6`、2段目の設計書の直し。変わったのは文書だけ）を、自分の枝へ取り込む。
3. 次を読む。
   - `AGENTS.md`、`AI_SYNTAX_RULES.md`
   - `Document/refactoring-designs/20261225-手続き変換の2段目の設計.md`（これから作る物）
   - `Document/refactoring-designs/20261224-素直なCSharpへの変換.md`（1段目の決まり。変えない）
   - `Document/refactoring-designs/20261224-PostgreSQL対応の設計.md`（4製品の分け方）
   - `Tests/Database.Query.Tests/CrossProduct/README.md`（4製品共通の正解）
4. .NET 10 SDK が無ければ公式の配布元から入れる。`SEAMLESS_TEST_DATA_ROOT`、`SEAMLESS_MANAGEMENT_TEST_ROOT`、`SEAMLESS_TEST_CACHE_ROOT` に、別々の作業用フォルダーを指定してから試験を流す。
5. 試験用の SQL Server の Developer 版を公式の配布元から入れる。この導入と使用許諾は、利用者が同意済み。同じコンピューターの中からだけつながるようにし、パスワードはその場で作って、記録もコミットもしない。
6. 取り込んだ設計書を、下の「守ること」の手順で `db/root` へ戻す。

### 目標
- SQL Server の表・データ・ビュー・関数・手続きの、取り込みと書き出しができる。
- 真ん中は素直な C# のままにする。製品の都合を C# に持ち込まない。
- 合格の基準は「結果が同じ」。合わない形は、理由を出して断る。似た動きで代用しない。

### 作業
1. **2段目を始める前に、利用者へ「実装を始めてよいか」を聞く。** 1段目の結果は「見本の131件の手続きのうち57件を変換でき、74件は理由を出して断った」。この返事は、まだもらっていない。
2. 返事を待つ間は、実装に入らずにできることを進める。2段目で扱う形ごとに、SQL Server の動きを使い捨ての DB で測る。共通の正解（`CrossProduct`）へ足す例を用意する。
3. 返事をもらったら、設計書の順で作る。一時表と表変数、`WITH`、`UPDATE ... FROM`、表の形の引数、カーソル、`MERGE`、順序の採番。1つの形ごとに、共通の正解へ例を足し、SQL Server の答えと比べ、`db/root` へ戻す。
4. `db/root` に入った物は、ルートが利用者の PC の SQL Server と見本の7つの DB でも確かめる。

### 分担
- 直してよい場所：`Seamless/Database/SqlServer/`、`Seamless/Database/SqlTranslation/`（手続きの変換）、`Seamless/Database/Compilation/` の `NativeDatabaseCompiler.StatementProcedures.cs` と `VendorSqlGenerator.StatementProcedures.cs`、`Tests/Database.Query.Tests/` の手続き変換と `CrossProduct`、`Document/refactoring-designs/` の SQL Server の設計書。
- `Seamless/Database/Compilation/` の `SqlWriter.cs`、`NativeExpressionTypes.cs`、`VendorSqlGenerator.cs`、`PublishedSqlObjects.cs` は、PostgreSQL の担当が直している。触らない。
- ほかの共通の部分は、ルートが直す。変更が要るときは、理由・必要な形・それが無いと断ることになる例を書いて報告する。ほかの製品の子の枝を直さない。

### 利用者に確認してから行うこと
- 2段目の実装の開始。SQL Server のほかの部品の取得と使用許諾への同意。
- 見本の DB をクラウドへ運ぶこと。答えが変わる仕様の選択（案、お勧め、影響を示す）。
- `main` への取り込みは行わない。プルリクエストも作らない。

### 守ること
- コミットとプッシュは自分の枝に行う。強制プッシュはしない。
- 区切りの作業と試験の確認が終わったら、**自分で `db/root` へ戻して完了とする**（利用者の決まり）。`origin/db/root` を取り寄せ、第1親を `db/root`、第2親を自分の枝にして、`--no-ff` でマージし、`db/root` をプッシュする。
- 自分の枝を作ったら、`Document/git-branch-parents.json` に、親 `db/root` と分岐点を記録する。ほかの子の記録とぶつかったら、両方を残す。
- 書き込みは使い捨ての DB で行い、終わったら自分で作った分だけ消す。
- リポジトリは公開設定である。パスワード、接続情報、個人の情報、大きなデータ、見本の DB の SQL 本文をコミットしない。
- 根拠の無い機能を足さない。不合格を、待ち時間、再試行、試験の除外で隠さない。
- 公式の文書で読んだこと、実物で確かめたこと、推測を分けて書く。

### 報告の形
返答の最後に次を書いて止まる。
1. 枝の名前、最後のコミット、`db/root` へ戻したマージコミット
2. できたこと、断る形とその理由
3. 試験の「合格・不合格・飛ばされた・未実行」の数と、不合格の理由
4. 実物で確かめたことと、まだ確かめていないこと
5. ルートへの頼み
6. 利用者に確認したいこと
