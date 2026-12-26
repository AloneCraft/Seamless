# OR マッパーとの相違

商品コード `P001` の在庫を調べるとき、アプリと DB が別プロセスなら、その間を要求と結果が往復します。Seamless の型付き DB をアプリ内に開いた場合、生成された読み取り口から同じプロセスのテーブルにアクセスできます。図では主キー `Id = 1` の商品を例にします。

## 読むとき、何がアプリに届くか

「次へ」で両方の経路を一段ずつ進められます。各列の上がアプリ、下が保存先です。矢印に沿って SQL、引数、行のバイト列、戻り値の札が動きます。形式が変わる場面では、到着した箱で札が切り替わり、図の下に変換前後が表示されます。ファイル I/O が必要な場合は、ファイルに要求が着く場面と、ファイルからストアへバイトが戻る場面を続けて示します。札には運んでいる値を表示します。「実測したバイト」の位置は、通信メッセージの種別バイトまたはファイルの先頭を 0 として数えています。Seamless 側の空白はドライバーに対応する段です。点線の箱はコンパイル時の生成を示します。実行時のストアへの矢印は箱の横を通ります。ファイルまでの経路は各図のファイル用ボタンから直接開けます。**点線は同じメモリの参照、二重線は別領域へのバイトコピー**です。「送信」「同期」「書き出す」は通信・ファイル I/O の境界を示します。OS 内部のコピー回数は計測していません。

<figure class="fig db-flow" data-operation="read"><figcaption><strong>主キー 1 を指定し、在庫 3 を受け取る</strong></figcaption><div class="flow-lanes">
<section><h3>PostgreSQL 17</h3><ol><li><div class="flow-node"><b>アプリ</b><small>主キー 1</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>SQL と引数を渡す</span></div><div class="flow-node"><b>DB ドライバー</b><small>SELECT と主キーパラメーター</small></div></li><li><div class="flow-edge io"><i aria-hidden="true"></i><span>通信形式で送信</span></div><div class="flow-node"><b>SQL サーバー</b><small>SQL を解析、または準備済み計画を使用</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>計画を実行</span></div><div class="flow-node"><b>ストレージ</b><small>キーで検索。必要ならファイルから読む</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>結果を符号化</span></div><div class="flow-node"><b>送信バッファ</b><small>結果の列を通信形式に変換</small></div></li><li><div class="flow-edge io"><i aria-hidden="true"></i><span>結果を受信</span></div><div class="flow-node"><b>DB ドライバー</b><small>受信データから列の値を取り出す</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>列を型に対応づける</span></div><div class="flow-node"><b>アプリ</b><small>在庫 3。ORM を使う場合はここでマッピング</small></div></li></ol></section>
<section><h3>Seamless</h3><ol><li><div class="flow-node"><b>アプリ</b><small>scope.Products[1]</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>型付きで直接呼ぶ</span></div><div class="flow-node"><b>生成された読み取り口</b><small>DB ドライバー・通信・SQL 解析を省く</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>キーを符号化して検索</span></div><div class="flow-node"><b>Tsavorite の候補レコード</b><small>必要ならストレージから取得</small></div></li><li><div class="flow-edge copy"><i aria-hidden="true"></i><span>コピー ｜ ToArray()</span></div><div class="flow-node"><b>読み取り用の配列</b><small>キーと履歴値をそれぞれ複製</small></div></li><li><div class="flow-edge view"><i aria-hidden="true"></i><span>参照 ｜ AsSpan(21)</span></div><div class="flow-node"><b>行本体の範囲</b><small>履歴値と同じ配列。先頭のヘッダーを除く</small></div></li><li><div class="flow-edge copy"><i aria-hidden="true"></i><span>コピー ｜ ToArray()</span></div><div class="flow-node"><b>行本体の別配列</b><small>キーと版を照合。対象の版がまだ見つからなければ前の候補へ</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>可視版の行を復号</span></div><div class="flow-node"><b>アプリ</b><small>Product.Stock は 3。削除版なら行なし</small></div></li></ol></section>
</div></figure>

### どの処理を省けるか

| 処理 | 組み込みの型付きアクセス |
| --- | --- |
| 外部 DB ドライバー、接続、通信プロトコル | **実行時に不要。** 同じプロセスのテーブルを呼ぶ。外部 DB 向けに SQL やパラメーターを送る区間がない。 |
| SQL の構文・意味解析、実行計画の作成 | **この主キー検索では不要。** キーを受け取る型付きメソッドが検索を行う。キー照合と取引の可視性判定は必要。 |
| ORM による列名とプロパティの対応づけ | **不要。** 読み取り口の戻り値は行型として決まる。永続化したバイトから行型を復元する処理は残る。 |
| C# のソース生成器・診断アナライザー | **ビルド時に使用。** 検証用プロジェクトは DB 生成器を `OutputItemType="Analyzer"` で読み込む。`DatabaseContainerGenerator` が型付きの入口を生成し、`DatabaseAccessPolicyAnalyzer` が同じ取引の並行操作などを検査する。各行の読み書きでこれらを起動する必要はない。 |

左の図は PostgreSQL 17 の拡張問い合わせプロトコルを使う例です。SQL と引数は Parse と Bind で別々に渡します。更新は同期コミットを想定し、WAL を同期しても、テーブルのページを書き出す時点は別に選べます。図は PostgreSQL の公開実装に沿った概略です。Manager からアクセスする場合には、画面と管理サービスの間で行データを受け渡す区間があります。

## 書くとき、どこで形式が変わるか

商品を `new Product(1, "P001", 5)` に更新する履歴付きの例です。取引中の代入は書き手に見えます。独立した読み取りから新版が見えるのは確定後です。

<figure class="fig db-flow" data-operation="write"><figcaption><strong>同じ商品の在庫を 5 に更新する</strong></figcaption><div class="flow-lanes">
<section><h3>PostgreSQL 17</h3><ol><li><div class="flow-node"><b>アプリ</b><small>主キー 1、在庫 5</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>SQL と引数を渡す</span></div><div class="flow-node"><b>DB ドライバー</b><small>UPDATE とパラメーター</small></div></li><li><div class="flow-edge io"><i aria-hidden="true"></i><span>通信形式で送信</span></div><div class="flow-node"><b>SQL サーバー</b><small>SQL を解析、または準備済み計画を使用</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>計画を実行</span></div><div class="flow-node"><b>書き込み取引</b><small>対象行を更新。変更済みページは別途データファイルへ書き出す</small></div></li><li><div class="flow-edge io"><i aria-hidden="true"></i><span>ログを書いて同期</span></div><div class="flow-node"><b>WAL ファイル</b><small>永続コミットを行う WAL 方式の例</small></div></li><li><div class="flow-edge io"><i aria-hidden="true"></i><span>確定結果を返信</span></div><div class="flow-node"><b>ドライバー → アプリ</b><small>更新の成否を受け取る</small></div></li></ol></section>
<section><h3>Seamless</h3><ol><li><div class="flow-node"><b>アプリ</b><small>tx.Products[1] = product</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>型付きで直接代入</span></div><div class="flow-node"><b>書き込み取引</b><small>更新を保留。DB ドライバー・SQL 解析を省く</small></div></li><li><div class="flow-edge io"><i aria-hidden="true"></i><span>確定時にログを同期</span></div><div class="flow-node"><b>確定処理</b><small>取引フレームを WAL に書き、同期完了を待つ</small></div></li><li><div class="flow-edge "><i aria-hidden="true"></i><span>取引のキーと行を符号化</span></div><div class="flow-node"><b>行のバイト列</b><small>P001・在庫 5 の行本体は実測 21 バイト</small></div></li><li><div class="flow-edge view"><i aria-hidden="true"></i><span>参照 ｜ ReadOnlySpan</span></div><div class="flow-node"><b>履歴ストアの入口</b><small>同じ行バッファの範囲を渡す</small></div></li><li><div class="flow-edge copy"><i aria-hidden="true"></i><span>コピー ｜ CopyTo</span></div><div class="flow-node"><b>Tsavorite の新版</b><small>ヘッダー付きの別配列を RMW に渡す。旧版を保持し、新版を公開</small></div></li><li><div class="flow-edge io"><i aria-hidden="true"></i><span>チェックポイントで書き出す</span></div><div class="flow-node"><b>ストアファイル</b><small>更新後のスナップショットで在庫 3 と 5 を確認</small></div></li></ol></section>
</div></figure>

確定時には取引ログ（WAL）を書きます。ストアのファイルで新版を観測できる時点とは区別できます。次の図では、操作を切り替えると、古い版が残る様子と、削除が読み手とファイルに反映される時点を比較できます。

[在庫の更新・削除を図で追う](データベースエンジン内部構造.md#stock-history)

### 商品 P001 の実測比較

隔離した Windows x64 の PostgreSQL 17.12 に主キー `1`、商品コード `P001`、在庫 `3` を登録しました。バイナリー形式の `Bind` で在庫を `5` に更新し、`SELECT id, stock FROM products WHERE id=$1` で読み直しました。`CHECKPOINT` 後、テーブルファイルの第0ページと `pageinspect` の取得結果が一致することを確かめ、行の位置を照合しました。以下はこの実行のオフセットです。

| 観測対象 | 主キー1 | 在庫5 |
| --- | --- | --- |
| PostgreSQL `Bind`（更新要求） | 17 · `00 00 00 01` | 25 · `00 00 00 05` |
| PostgreSQL `DataRow`（更新後の再読取） | 11 · `00 00 00 01` | 19 · `00 00 00 05` |
| PostgreSQL テーブルファイル（第0ページ） | 8136 · `01 00 00 00` | 8148 · `05 00 00 00` |
| Seamless `hlog.0`（履歴版2の行本体） | 170 · `01 00 00 00` | 186 · `05 00 00 00` |

PostgreSQL の通信欄は今回指定したバイナリー形式の整数です。テーブルファイルでは、今回の実行環境のリトルエンディアンで格納されていました。書き込みの5段目で Span がストアの入口に届き、6段目で別配列にコピーした行が履歴版2としてストア内に設置されます。最終場面では、両側のファイルへの矢印と実測した位置を表示します。

### PostgreSQL の参照先

- [拡張問い合わせプロトコル（Parse、Bind、Execute）](https://www.postgresql.org/docs/17/protocol-flow.html#PROTOCOL-FLOW-EXT-QUERY)
- [WAL の先行書き込みと同期](https://www.postgresql.org/docs/17/wal-intro.html)
- [バッファ管理の実装（bufmgr.c）](https://github.com/postgres/postgres/blob/REL_17_STABLE/src/backend/storage/buffer/bufmgr.c)

<script type="module" src="../images/db-flow.js?v=dock"></script>
