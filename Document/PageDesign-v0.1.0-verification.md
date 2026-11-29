# PageDesign v0.1.0 の導入と画面比較

2026年11月30日。比較の基点は Seamless の `5f792dc38`。参照したのは [AloneCraft のトップ](https://alonecraft.com/)、[Omni ドキュメント](https://alonecraft.com/ja/omni/docs/)、[Omni の API リファレンス](https://alonecraft.com/ja/omni/docs/api/)、[PageDesign v0.1.0](https://github.com/AloneCraft/PageDesign/tree/v0.1.0)。

## 取り込んだもの

- `@alonecraft/page-design` は `github:AloneCraft/PageDesign#v0.1.0` を指定し、ロックファイルで `b28d360f92cb815fc1d88bb567747041779bda3e` に固定した。公開ビルドは `npm ci` で取得する。DocFX はインストール済みの `tokens.css` を公開成果物へ含める。インストール元と公開成果物の SHA-256 は一致した。
- 文書トップの製品説明の直後に「目的から選ぶ」を追加した。4リンクをブラウザーで開き、「はじめに」、API の入口、型付き DB アクセス入門、全体アーキテクチャに到達した。
- 元の DocFX 設定にあった10個のプロジェクトパスは、基点で全て消失していた。そのまま実行すると型ページは0件だった。現行の Runtime、Database、Client を指定して、既存の公開手順と同じ DocFX のメタデータ生成から型ページを作った。メタデータ生成前に Client とその参照プロジェクトを Release ビルドする。事前ビルドなしの比較用実行では、生成器や参照 DLL を解決できず失敗した。
- `BlittableList<T>` の長い継承メンバー名を折り返した。長いコード行は欄内で横に送れるようにした。トップの古い「全10パッケージ完全網羅」というリンク表記は、現在の API 生成元に合わせて「API リファレンス」にした。

## Seamless 側の仮の対応

表の明暗トークン名には共通の先頭 `--ac-docs-` を省いた。確認欄はブラウザーで表示した要素または対応を確認した生成 CSS を示す。

| 用途 | DocFX / Bootstrap の変数・要素 | 明 | 暗 | 確認 |
| --- | --- | --- | --- | --- |
| ページ背景 | `--bs-body-bg` | `light-black` | `dark-black` | 4ページの本文背景 |
| 本文 | `--bs-body-color` | `light-gray-1` | `dark-gray-1` | 4ページの本文色 |
| 強調文字 | `--bs-emphasis-color` | `light-white` | `dark-white` | ナビゲーションの製品名 |
| 補助文字 | `--bs-secondary-color` | `light-gray-3` | `dark-gray-3` | API の名前空間・アセンブリ表示 |
| 境界線 | `--bs-border-color` | `light-gray-5` | `dark-gray-5` | ヘッダーの下線 |
| 通常リンク | `--bs-link-color` | `light-accent` | `dark-accent` | トップの本文リンク、API の型参照 |
| リンクのホバー | `--bs-link-hover-color` | `light-accent-high` | `dark-accent-high` | 生成 CSS のホバー規則。操作による撮影は未実施 |
| 行内コード | `--bs-code-color` | `light-accent-high` | `dark-accent-high` | 「はじめに」と API の行内コード |
| ヘッダーの背景 | `--seamless-docs-nav-bg` → `header.bg-body` | `light-gray-7` | `dark-gray-7` | 4ページのヘッダー。暗色は PageDesign でも導出値 |
| ナビゲーション文字 | `--bs-navbar-color`、`--bs-navbar-active-color`、`--bs-navbar-brand-color` | 本文色・強調文字色 | 本文色・強調文字色 | 上部ナビゲーションと製品名 |
| ナビゲーションのホバー | `--bs-navbar-hover-color`、`--bs-navbar-brand-hover-color` | リンクのホバー色 | リンクのホバー色 | 生成 CSS。操作による撮影は未実施 |
| コード欄の背景・通常文字 | `--seamless-docs-code-bg` → `.hljs`、`--bs-body-color` | `light-gray-6`・本文色 | `dark-gray-6`・本文色 | 2件の型宣言とガイドのコード欄 |
| 本文・コードの書体 | `--bs-body-font-family`、`--bs-font-monospace` | `--ac-font-sans`、`--ac-font-mono` | 明と同じ | レンダリング後の本文とコードの CSS 書体指定 |

### 食い違いと PageDesign への要望

- v0.1.0 の Starlight テーマは DocFX の Bootstrap 変数に対応していない。文書トークンの白・黒は Starlight の意味に合わせた名称で、明表示の `black` は白、明表示の `white` は濃色。上の割り当ては画面での役割に基づく。
- 検索欄やフォーカス、状態を示すカードの境界線、コードのキーワード・文字列・コメントの強調には、用途が一致する文書トークンを確認できなかった。DocFX の既存値を用いている。FLinq 図の赤・紫・緑、グラデーション、図中の書体は図自身に指定されている。390px 幅では図全体が収まるものの、図中の文字は小さい。
- PageDesign への要望は、DocFX での配色対応表と、コード強調・状態表示・フォーカスに使う色の扱いをレビューできるようにすること。現時点では Seamless 内の対応でビルドと描画を確認できたため、共通 DocFX テーマは今回の必須条件ではない。DocFX を使う文書サイトが増えた時点で共通テーマ化を検討する。図専用の配色・書体については、PageDesign の図用トークンを適用するかを持ち主が判断する。

## 撮影・計測

Microsoft Edge のヘッドレス表示を使用。ブラウザーの言語は `ja-JP`、画面は1440×1000と390×844。ページ先頭から同じ位置を明・暗で撮影した。変更前16枚、変更後16枚。各比較画像は上段が変更前、下段が変更後。変更前の API 生成には上記の現行プロジェクトを指定した比較用設定を使い、テーマと本文は基点のままとした。

| ページ | 配色・書体、折り返しと表示 | 390px 幅でのページ全体の幅（明暗共通） | 画像 |
| --- | --- | --- | --- |
| 文書トップ | 両テーマで目的別リンクが図の前に表示された。長い日本語リンクは折り返す。代表表の幅は本文内で、図中の色は前後で同じ | 390 → 390px | [前後比較](../../pagedesign-docfx-evidence-20261130/home-comparison.png) |
| はじめに | 日本語の導入と見出し、明暗の本文・コード・ナビゲーションを確認。長いコードは欄内スクロール | 390 → 390px | [前後比較](../../pagedesign-docfx-evidence-20261130/guide-comparison.png) |
| `BlittableList<T>` | 型宣言と継承メンバーを確認。長いメンバー名の折り返しでページ全体のはみ出しが解消。型宣言は欄内スクロール | 431 → 390px | [前後比較](../../pagedesign-docfx-evidence-20261130/collection-comparison.png) |
| `DatabaseContainer` | 日本語の型説明、型参照リンク、型宣言を確認。長い型宣言は欄内スクロール | 390 → 390px | [前後比較](../../pagedesign-docfx-evidence-20261130/database-comparison.png) |

デスクトップでは全4ページとも明暗で1440pxに収まった。変更後のトップと API ページを公開時と同様のサブパスで開き、`main.css` と `tokens.css` の HTTP 200 を確認した。本文背景は明が `#ffffff`、暗が `#070a0e`。本文リンクは明が `#1b6c99`、暗が `#3aa3d6`。コード欄は明が `#eef1f4`、暗が `#141b24`。本文とコードの計算済み書体指定もトークンと照合した。[変更前の計測](../../pagedesign-docfx-evidence-20261130/before/observations.json) · [変更後の計測](../../pagedesign-docfx-evidence-20261130/after/observations.json)

`npm ci`、現行プロジェクトの Release ビルド、`docfx metadata Document/docfx.json`、`docfx build Document/docfx.json` をローカルで確認した。比較用設定と変更後設定でメタデータ生成はそれぞれ警告2件、エラー0件。同じ2件の不正な XML コメントが原因だった。サイト生成は前後とも HTML 981件、警告・エラー0件。Release の `VersionedTable`・`Blittable` に該当する既存試験は77件合格した。初回は `SEAMLESS_TEST_DATA_ROOT` が空で22件失敗したため、隔離領域を指定して同じ77件を再実行した。全製品試験と GitHub Actions の Ubuntu 実行・公開先での動作は未確認。

## デザイン原則の草案との照合

[PRINCIPLES.md](https://github.com/AloneCraft/PageDesign/blob/v0.1.0/PRINCIPLES.md) は v0.1.0 時点の草案。各項目は確認した文書と画面についての記録。

| 柱 | 守れている所 | 守れていない所・未確認 |
| --- | --- | --- |
| 1. 事実と未確認を区別 | この報告では撮影条件、実測値、未確認範囲を記載 | トップの性能図の数値には、その場で測定条件を読める注記がない。数値そのものは再測定していない |
| 2. 状態を正直に出す | この報告ではビルド・撮影・公開の状態を記録 | 「はじめに」のページに検証状態・確認日の表示がない |
| 3. 平易な言葉 | 文書トップは読者の目的を短い言葉で案内 | 「はじめに」に専門用語が続く節があり、該当箇所から用語の定義にたどる仕組みは確認できなかった |
| 4. 困りごとから説明 | 「構造体 LINQ を超えた理由」は制約、対応する仕組み、ベンチマークの順 | 既存文書全体で原因・直し方・確かめ方が揃うかは未確認 |
| 5. 図は結果と原因を示す | トップの FLinq 図は呼び出し、処理の流れ、結果を並べる | 390px 幅では図中の文字が小さい。実際の端末での可読性は未確認 |
| 6. 操作できる図 | FLinq 図から関連解説へのリンクがある | この図はクリックで文書に移動する。変数を動かす試行や単体表示の経路は確認できなかった |
| 7. ページごとの役割 | 文書用トークンと明暗表示を採用し、トップは目的を選び、API ページは型を引ける | 公開後のサイト全体での見え方は未確認 |
| 8. 画面と言語 | 日本語の代表4ページは明暗とも390px幅でページ全体の横スクロールなし | 英日で揃ったページ構成は確認できなかった。確認した生成 HTML には `html lang` 属性がなく、UI に英語表記が残る |
| 9. 正本と生成物 | タグ固定の依存からトークンを取得し、型ページはソースから生成 | トップの SVG には図固有の色・書体の直接指定が残る |
| 10. 軽く、外部配信に頼らない | テーマ用 CSS はサイトと同じ配信元。本文とコードは端末の書体を使う | 既存の全ページの外部依存と読み込み性能は未計測 |

状態表示、用語説明、測定条件、図の可読性、言語属性と多言語構成の見直しは、持ち主の判断事項。比較対象以外のページ、他のブラウザー、実機、長い表の全種類、検索やテーマ切り替えボタンの操作、アクセシビリティ全般は未確認。
