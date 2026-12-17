# VS と VS Code が同じ Database を使う仕組み

[テンプレートの構成](../lv1/Overview.md#テンプレートの構成) ｜ [新規作成](空の場所から最初のF5まで.md) ｜ [Client に含める内容](単一Clientと通信契約.md)

利用者が決めたのは、共有プロジェクトに一度書き、Server で実行し、Client から呼び出すこと。次のビルド手順は AI 仮決定。ここでは受注システムで利用者が開く四つのプロジェクトを扱う。

## L4-T10　何を開き、どこからビルドするか

| 対象 | 利用者が見るもの | ビルドでの扱い |
|---|---|---|
| 受注.slnx | Server、Client、Database、Migration | 全体の Development ビルドと正式な公開の入口 |
| Database.shproj | VS の共有プロジェクトに含まれるファイル | 自身は DLL の出力先を持たない。単独の発行や実行対象にしない |
| Database.projitems | 共有するファイルの一覧 | 共有定義を解析する SDK 側から取り込み、同じ一覧を編集にも使用 |
| Server.csproj | 実行側 | 同じ定義を使って DB の実処理と Server の受付を生成。世代別の中間 DLL を Server へ含める |
| Client.csproj | 呼び出し側 | 同じ解析結果から得た転送型と通信処理をコンパイル |
| Migration.csproj | 移行が必要なときに使う式 | 旧版と新版に対応する型を参照。実行側や Client に移行処理を含めない |

共有プロジェクトの GUID と一覧の SharedGUID をそろえ、同じフォルダー内の一覧を Shared として取り込む。VS Code の編集は実ファイルと SDK 側の解析情報から行えるようにする。CLI で共有プロジェクトを単独評価できなくても、ソリューション全体から共有定義を解析できることが必要。共有プロジェクトの表示が利用できない場合にも、未解析のまま補完や診断を成功と表示しない。

**既存構成の静的確認とコマンドの結果**　[台帳](../../../All.slnx#L130) にある [共有プロジェクト](../../../Shared/Database.Generation/Database.Generation.shproj#L10) と [一覧](../../../Shared/Database.Generation/Database.Generation.projitems#L6) は同じ GUID。SDK 10.0.405 で次を確認した。

- dotnet sln All.slnx list に Database.Generation.shproj が出た。Seamless.slnx の ValidateSolutionConfiguration は Debug で成功。プロジェクトのコンパイルは実施していない。
- 同じ SDK で .shproj 自身に対する Compile 項目の取得は CodeSharing の props 不足で MSB4278。これは VS の GUI から共有プロジェクトを開けないことを示さない。
- [Database](../../../Seamless/Database/Database.csproj#L53)、[Generator](../../../Seamless/Database/Generator/Generator.csproj#L28)、[FLinq の Compiler](../../../Seamless/FLinq/Generator/Compiler.csproj#L25) の評価は成功。共有場所の Compile はどれも 19 件、重複 0 件、同じ場所からの AdditionalFiles は 0 件。現行の取り込みをそのまま Client 側に使うと、実装までコンパイル対象になる。

## L4-T11　C# の原本と Client 用の入力を分ける

例として Database/商品.cs が表の定義、公開する検索、原価計算の非公開処理を含む。利用者はファイルを三つに分解する必要がない。

1. 共有一覧を定義のビルド側で一度評価する。対象の C#、REL、参照、条件付きコンパイルの設定と生成器の版を固定する。異なる論理名で同じ実体を二重に読み込まない。解析用の参照に Server の処理が必要なら実行側の参照を使用する。
2. 公開境界は [L4-W02](単一Clientと通信契約.md) の判定を一度だけ行う。Client の対象ランタイムで共有ソースを別解釈しない。実行側の公開宣言、型と転送上の順序から両側を生成する。元の業務実装を Client の Compile に入れない。生成した C# の受け渡しに中間出力を使用する場合は obj の生成物として扱い、利用者の原本や管理用ファイルにはしない。
3. 個別の Client ビルドで共通解析結果が必要なら、同じ入力から共通工程を呼び出す。Server の業務起動、Production の更新や Migration の実行は行わない。ソリューション全体で同じ解析と診断を二重に行わない。
4. 共有定義を編集中は、該当する C# 宣言の位置へ診断を返す。端末に持ち出せない型や片側だけで有効な戻り値ならその位置を示す。元の定義が壊れた場合に以前の通信処理でビルドを通さない。
5. 検査では実際の Client のコンパイル入力、DLL 内の型と参照、通信結果を調べる。非公開処理名を含む文字列が見つからないことだけでは合格にしない。実装しか変えていない場合も承認する実行物の組を照合する。

## L4-T12　複数の C# と一つの DB に対応する REL

共有する .cs は複数に分けられる。[既存の言語仕様](../../関係代数言語/言語仕様.md#L389) に従い、.rel は DB ごとに 0 または 1 ファイル。ファイルの表示位置や C# のファイル数で DB を推測しない。DB を特定する必要があれば完全修飾名で指定する。SeamlessManager.cs に REL を連結しない。

| 状態 | 生成と診断 |
|---|---|
| .rel なし | REL 由来の生成結果なし。削除前の生成結果を使わない |
| 二つの DB にそれぞれ一つ | DB ごとに追加ファイルとして同じ解析入力へ渡す。対象を取り違えない |
| 同じ DB に二つ | 両方に REL0002。片方を採用せず、二つのファイル位置を表示 |
| 同じ .rel の一部だけ構文エラー | 元のファイルの行に診断。正常な部分だけでその DB の生成物を確定しない |
| 表の改名後に古い名前を使用 | 元の式を示す。既に別物に再利用された同名の対象へ機械的に付け替えない |

[現行の追加ファイルの入力](../../../Shared/Database.Generation/DatabaseContainerGeneration.cs#L75) と [FLinq の解析用コンパイル](../../../Shared/Database.Generation/DatabaseAnalysisCompilation.cs#L13) が処理の共用先。IDE で補完できてもビルドの追加ファイルに入っていなければ不合格。REL だけを変更したときも生成、試験済み候補、公開承認の入力を照合する。

ビルド済みの [RelationalCSharpWriter](../../../Tests/Database.Query.Tests/Compilation/Relational/RelationalCSharpWriter.cs#L137) の 5 件が合格。診断位置、二重指定 2 件、ファイルがない場合、生成メンバーの識別を確認。試験が直接渡した AdditionalText と、テンプレートから渡す追加ファイルは区別する。新規作成後の IDE での入力は未検証。

| ID | 操作 | 合格条件 |
|---|---|---|
| T410 | VS と VS Code で同じソリューションを開く。VS の共有プロジェクト用の部品がない CLI でもビルド | 四つの役割が見え、共有定義を一度取り込む。共有 DLL を別途配布する要求 0 件 |
| T411 | 商品.cs の公開型、非公開処理、条件付きコンパイルだけを順に変更。個別と全体を比較 | 最新の同じ定義から通信 API を生成。非公開の原価計算、DB 参照、旧生成物の混入 0 件 |
| T412 | .rel を 0、1、2 ファイルに変更し、別 DB、構文エラー、REL だけの変更を試す | 上表どおりの対象と診断。片側の古い生成物だけで通る候補 0 件 |
