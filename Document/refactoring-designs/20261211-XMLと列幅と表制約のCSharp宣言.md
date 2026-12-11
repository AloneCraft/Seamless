# XML・列幅・表制約を C# で宣言する

## 背景と現状

新規インポートの C# は、通常の列や関数の型をすでに C# で表す。XML と索引付き文字列は `__SqlColumns`、採番・キー・制約は `__SqlTableRules` に補足情報を持つ。SQL エクスポートはこれらを読み、SQL Server 用の目録と DDL を作る。

- 通常の `xml` も SQL Server の型付き XML も、現状の生成 C# では `string` になる。XML 演算は列の種別、型付き XML の検証は XML スキーマを使う。
- `FixedText<TBuffer>` は容量を型で表し、既存の構築処理と保存形式を持つ。公開 C# の SQL 出力で幅を型名の数字から読んでいる箇所がある。コンパイラー側はバッファの `InlineArray` 宣言を読んでいる。
- `[Key]` と `[ForeignKey<T>]` は C# の行型から主キー・外部キーを構成できる。既定の主キー名・昇順と既定の `NO_ACTION` 外部キーは、この宣言から出力できる。`__SqlTableRules` にある採番の整数型では、採番の有無、開始値、増分を判別できない。`InitialIdentityValue` は移行元の採番の最終値であり、現在は Seamless 側の採番の開始判断にも使われる。既存の SQL 出力の DDL は開始値と増分を使う。

## 採用済みの方針

現行の公開 C# を SQL 出力の正本とする。文字列の照合順序は既存の `[Collation]` を使う。製品リリース前の旧ソース・旧成果物との互換性は要件に含めない。独自の属性を追加する必要が生じた場合は用途と候補を提示して確認する。既存の DB を変更する作業はこの設計に含めない。

## 提案設計

- XML の値を `SqlXmlValue` で区別する。表の行比較と保存では XML のテキストを保持する値型を使い、SQL の XML 演算にはテキストを渡す。型付き XML の XSD と文書・内容の区別は、XML 列の C# 宣言と関連付ける。
- 索引に必要な文字列の幅を `FixedText<TBuffer>` の容量で表す。構築時の上限と同じ `Capacity` を SQL エクスポートで参照する。既存バッファにない幅では、その幅を表すバッファを生成する。変換時は UTF-16 コード単位の長さ、照合順序、NULL、既存の外部 SQL Server 入出力を確認する。
- 固定容量型を使わない `nvarchar(n)` 列は `string` と `TableColumnRule.Length` で表す。SQL Server 上で `nvarchar(max)` へ広がってしまうことを、Northwind の定義照合で確認した。
- 例の `DimAccount.AccountKey` は `[Key]`、`ParentAccountKey` は既存の `[ForeignKey<DimAccount>]` で表す。SQL 出力で表・列・参照先と既定の制約名を導出する。主キーのない表の内部行キーと公開主キーは区別する。複合キーの列順序は明示された C# の順序から決める。
- 採番の開始値と増分はオブジェクトの実行に使う型付き C# 宣言へ移す。採番の最終値はデータとともに扱う実行状態として切り出す。

| 公開宣言 | 根拠 | 用途 |
| --- | --- | --- |
| `SqlXmlValue` | XML の列を C# の型で区別する利用者指示 | XML の文書・断片を行の値として保持する |
| `FixedText<TBuffer>` と生成される `TextBufferN` | 索引付き文字列の幅を C# で表す利用者指示 | 文字数の上限を型から読む |
| `TableIdentity` | 採番を SQL 情報の写しから C# 宣言へ移す利用者指示 | 列と採番の開始値・増分を定義する |
| `TablePrimaryKey`、`TableKeyColumn`、`TableKeyLayout`、`TableKeyCompression` | 既存の `[Key]` で表せない動作も C# に明示する利用者決定 | 複合順序・索引・圧縮を持つ主キーを定義する |
| `TableForeignKey`、`TableForeignKeyColumn`、`ForeignKeyAction` | `CASCADE` などを C# に明示して維持する利用者決定 | 参照列・連鎖動作・検証状態を定義する |
| `TableUniqueKey` | 一意制約を手書きできる型付き C# で表す合意 | 行の C# プロパティを `nameof` で指定し、一意制約の列順と向きおよび制約名を定義する |
| `TableDefaultRule`、`TableCheckRule`、`TableAfterTriggerRule` | 手書きの C# 定義から SQL を復元し、表の匿名配列を廃止する合意 | C# の既定値プロパティ・検査メソッド・トリガーメソッドに名前や列の指定を添える。式や処理本体は宣言元の C# を読む |
| `TableColumnRule`、`SqlColumnStorage` | SQL の型名を複製せず、C# の型と宣言から列を復元する合意 | 型から導けない幅・精度・保存方式・XML スキーマだけを列の `nameof` に結び付ける |
| `TableForeignKey.ReferencedRow` | 特殊な外部キーも C# の行型と列の宣言に結び付ける合意 | `typeof` で相手の行型を指定し、同じ DB 内の表プロパティから実際の SQL 名を決める |
| `SqlRoutineType` と `SqlRoutineSignature` の型付き引数・戻り値 | SQL 固有のルーチン署名を型付き C# で表す合意 | C# メソッドだけで決まらない幅・精度・型付き XML・テーブル値引数などを宣言する |

## 影響範囲と検証

主な入口はインポート処理、生成された行型、レコードの保存・読み込み、Gateway の SQL 実行、C# からの目録読み取り、SQL スクリプトと直接出力。文字列容量の読み取り、XML の NULL と断片、XML スキーマによる検証、単一・複合・自己参照キー、採番の初期化と再開をそれぞれ試す。生成 C# に同じ型・キーを示す隠し定義が重複しないことと、SQL に出る型と制約が C# の編集に追随することを確認する。

## 合意状態

XML と文字列幅を C# で表し、SQL 出力を公開 C# から組み立てる方針は利用者が指定済み。外部キーの連鎖操作や特殊なキーの設定など、既存の C# 宣言で表せない動作も型付きの C# 宣言へ移して保持することを確認した。

## 手書きと SQL インポートの共通化

手書きの表と SQL インポート後の表は同じ C# 宣言から実行用のコードを生成する。公開済みの C# を直接エクスポートと復元用スクリプトで共有する。

1. 主キーが一列の場合は外部キーの参照列を省略する。既存の自動名と異なる制約名は `Name` で保持し、複合外部キーは参照列の組を明示する。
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

対応する DEFAULT・CHECK・挿入後トリガーは C# の本体と型付き指定に移した。特殊な外部キーは行型と列の C# 名で参照し、列の `SqlName` が C# の識別子と異なるケースを確認した。列宣言は `ColumnRules` に移し、AdventureWorks の試験用ソース71ファイルも同じ書き方に更新した。ルーチン署名は `RoutineRules` で幅・精度・テーブル値引数を型付きで表す。型付き XML の検証で XSD の改行を文字列リテラルへ変換する処理と、XML 値を MemoryPack の行として保存する処理を修正した。ローカル SQL Server を含む DB の対象14件が合格した。[試験ログ](../../bin/typed-remaining-rules-20261211/r7/stdout.log)

特殊索引・テンポラル表などのオプションと、対応する C# 本体を生成できていない表の規則では、匿名の `__SqlTableRules` が残る。

列と外部キーの変更後に Manager をビルドし、表の定義表示、元の SQL 名を含む関連表示、SQL Server への直接出力と復元用 SQL を含む15件が合格した。[Manager 試験ログ](../../bin/typed-remaining-rules-20261211/manager/stdout.log)
