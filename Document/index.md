# Seamless ドキュメントポータル (Documentation Portal)

**Seamless** は、C# のプログラムの中に置けるデータベースと、データ探しの文（LINQ）を速いコードに変える道具です。

- **データベースを別に用意しなくてよい**: 表の形も質問も C# で書き、同じプログラムの中で動かします。
- **LINQ の書き方はそのまま**: 組み立てのときに、対応する文を 1 本のループへ置き換えます。置き換わらない書き方もあります。
- **メモリに載り切らないデータも扱える**: ファイルやディスクへ移せる保存先を選べます。

はじめての方は、<strong><a href="guide.html">図で分かる Seamless</a></strong> から読んでください。仕組み、工夫、妥協したこと、限界を、動かせる図で説明します。

## 目的から選ぶ

- 何をする物かを、図で知りたい → <a href="guide.html">図で分かる Seamless</a>
- DB ドライバーや SQL 解析をどこで省けるか知りたい → [組み込み DB の読み書きを比較する](architecture/ORマッパーとの相違.md)
- まず動かしたい → [5分で始める Seamless](guides/はじめに.md)
- 型やメソッドを調べたい → [API リファレンス](api/index.md)
- データベースの使い方を知りたい → [型付き DB アクセス入門](guides/型付きDBアクセス入門.md)
- 内部の仕組みを知りたい → [全体アーキテクチャ](architecture/全体アーキテクチャ.md)
- パッケージやサンプルを入手したい → [最新版をダウンロード](https://github.com/AloneCraft/Seamless/releases/latest)
- ソースコードを読みたい → [GitHub](https://github.com/AloneCraft/Seamless)

### Seamless の開発に加わる人へ

- 開発時の判断基準を確認する → [統合仕様と設計上の教訓](https://github.com/AloneCraft/Seamless/blob/main/Document/20261114Argon.md)
- プロジェクトの依存関係を調べる → [製品のビルド単位と配布](https://github.com/AloneCraft/Seamless/blob/main/Document/refactoring-designs/20261118-%E8%A3%BD%E5%93%818%E3%83%97%E3%83%AD%E3%82%B8%E3%82%A7%E3%82%AF%E3%83%88%E7%B5%B1%E5%90%88.md)
- Manager の設計判断と関連試験を探す → [設計と回帰試験の対応](https://github.com/AloneCraft/Seamless/blob/main/Document/refactoring-designs/20261115-Manager%E3%81%AE%E8%A8%AD%E8%A8%88%E3%81%A8%E5%AE%9F%E8%A3%85%E3%81%AE%E7%85%A7%E5%90%88.md)

<!-- benchmark-examples:start -->

## 整数10万件を絞り込み、合計する

同じ配列から正の整数を選び、各値を long で2倍して合計します。3実装とも 2,499,950,000 を返します。

<div class="benchmark-bars" aria-label="平均実行時間の比較">
<div><span>標準 LINQ</span><meter min="0" max="90596.103922526" value="90596.103922526" aria-label="標準 LINQの平均実行時間 90.60 マイクロ秒"></meter></div>
<div><span>ZLinq</span><meter min="0" max="90596.103922526" value="54276.412963867" aria-label="ZLinqの平均実行時間 54.28 マイクロ秒"></meter></div>
<div><span>Seamless FLinq</span><meter min="0" max="90596.103922526" value="35502.986283736" aria-label="Seamless FLinqの平均実行時間 35.50 マイクロ秒"></meter></div>
</div>

| 実装 | 平均時間（µs） | 誤差（±µs） | 割り当て（B/回） |
| --- | ---: | ---: | ---: |
| 標準 LINQ | 90.60 | 13.05 | 104 |
| ZLinq | 54.28 | 2.21 | 0 |
| Seamless FLinq | 35.50 | 1.24 | 0 |

Intel Core i7-14700F · Windows 11 (10.0.26300.9974) · .NET SDK 10.0.404／.NET 10.0.15 (10.0.15, 10.0.1526.53008) · 2026-11-30 · Seamless 0.1.0。
誤差は BenchmarkDotNet の 99.9% 信頼区間の半幅です。短時間の計測のため、差は測定誤差と併せて読んでください。

- [このベンチマークを再計測する（ZIP）](downloads/benchmarks/linq-comparison.zip)
- [測定結果（JSON）](downloads/benchmarks/linq-results.json)
- [測定条件・SHA-256・ビューの再現手順](performance/トップページの比較を再現する.md)

## 同じ営業担当者ビューを SQL と C# で読む

AdventureWorks2016 の Sales.vSalesPerson と、Seamless が同じ基表から組み立てた型付きビューを比較しました。

```sql
SELECT BusinessEntityID, SalesQuota, SalesYTD
FROM Sales.vSalesPerson;
```

```csharp
await using var reader = await db.BeginReadOnlyTransactionAsync();
var rows = reader.SalesPeopleView().ToArray();
```

**全17行が一致**。売上目標が NULL の行は 3 行ありました。

| 担当者ID | 売上目標 | 年間累計売上 |
| ---: | ---: | ---: |
| 274 | NULL | 559697.5639 |
| 275 | 300000.0000 | 3763178.1787 |
| 276 | 250000.0000 | 4251368.5497 |

[ビュー照合の再現手順](performance/トップページの比較を再現する.md#ビュー照合を再現する)

<!-- benchmark-examples:end -->

## 何が変わり、何が変わらないか

<a href="guide.html#trick">図で分かる Seamless の 4 章</a>では、この違いを動かして確かめられます。

| 見る所 | ふつうの LINQ・別プロセスの DB | Seamless |
| :--- | :--- | :--- |
| LINQ の動き | 選ぶ係、変える係、足す係が、値を 1 つずつ受け渡す | 対応する書き方なら、組み立てのときに 1 本のループへまとめる |
| 途中で使うメモリ | 上の例では 1 回に 104 バイト | 上の例では 0 バイト。結果をリストに入れる分などは必要 |
| DB への質問 | SQL の文を送り、返事を型に詰め直す | 型付きのメソッドを、同じプログラムの中で呼ぶ |
| 間違いに気付く時 | SQL の文は、動かしたとき | 表の名前や型の間違いは、組み立てのとき |
| 向かない場面 | 小さな処理で、手軽さを優先したいときは十分に使える | 何台もの機械で分け合う DB、SQL をすべてそのまま動かす用途 |

`virtual` のメソッドなど、置き換わらない書き方もあります。<a href="guide.html#tradeoff">書き方ごとの結果</a>と<a href="guide.html#limit">使う前に知っておくこと</a>を先に確かめてください。

---

## 📚 ドキュメント ナビゲーション

<div class="row row-cols-1 row-cols-md-2 g-4 my-3">
  <div class="col">
    <div class="card h-100 border-primary shadow-sm">
      <div class="card-body">
        <h4 class="card-title"><a href="guides/はじめに.md" class="text-decoration-none">📘 ガイド (Guides)</a></h4>
        <p class="card-text text-muted">初めての導入から、型付きDBアクセス、FLinq の使い方、サーバー・クライアント共通設計までをステップバイステップで解説します。</p>
        <ul class="list-unstyled mb-0 small">
          <li class="py-1">👉 <a href="guides/はじめに.md">5分で始める Seamless</a></li>
          <li class="py-1">👉 <a href="guides/型付きDBアクセス入門.md">型付きDBアクセス入門</a></li>
          <li class="py-1">👉 <a href="guides/ゼロアロケーションLINQ入門.md">ゼロアロケーション LINQ (FLinq) 入門</a></li>
          <li class="py-1">👉 <a href="guides/サーバー・クライアント共通設計.md">サーバー・クライアント共通アーキテクチャ</a></li>
          <li class="py-1">👉 <a href="guides/永続化ストレージの選び方.md">永続化ストレージの選び方</a></li>
        </ul>
      </div>
    </div>
  </div>

  <div class="col">
    <div class="card h-100 border-info shadow-sm">
      <div class="card-body">
        <h4 class="card-title"><a href="architecture/全体アーキテクチャ.md" class="text-decoration-none">🏛️ アーキテクチャ (Architecture)</a></h4>
        <p class="card-text text-muted">2層構造のシステム設計、データライフサイクル、ORマッパーとの根本的相違、WAL エンジンの内部原理を深く理解します。</p>
        <ul class="list-unstyled mb-0 small">
          <li class="py-1">👉 <a href="architecture/全体アーキテクチャ.md">全体アーキテクチャ (2層構造)</a></li>
          <li class="py-1">👉 <a href="architecture/ORマッパーとの相違.md">ORマッパーとの根本的相違</a></li>
          <li class="py-1">👉 <a href="architecture/コレクション内部構造とメモリモデル.md">コレクション内部構造とメモリモデル</a></li>
          <li class="py-1">👉 <a href="architecture/共通ストアと実行スコープ.md">共通ストアと実行スコープ (資源予算管理)</a></li>
          <li class="py-1">👉 <a href="architecture/データベースエンジン内部構造.md">データベースエンジン内部構造 (WAL)</a></li>
          <li class="py-1">👉 <a href="architecture/FLinq内部設計とパイプライン融合.md">FLinq 内部設計とパイプライン融合</a></li>
        </ul>
      </div>
    </div>
  </div>

  <div class="col">
    <div class="card h-100 border-danger shadow-sm">
      <div class="card-body">
        <h4 class="card-title"><a href="performance/構造体LINQを超えた理由.md" class="text-decoration-none">⚡ 性能とハードウェア適合 (Performance)</a></h4>
        <p class="card-text text-muted">C# を速くする技術、CPU とメモリの配置に合わせる方法、開発で得た知見と落とし穴を解説します。</p>
        <ul class="list-unstyled mb-0 small">
          <li class="py-1">👉 <a href="performance/構造体LINQを超えた理由.md">先行の構造体LINQを超えた理由</a></li>
          <li class="py-1">👉 <a href="performance/CSharpの性能限界を引き出す技術.md">C#の性能限界を引き出す技術</a></li>
          <li class="py-1">👉 <a href="performance/ハードウェア適合とNUMA.md">ハードウェア適合と NUMA / Affinity</a></li>
          <li class="py-1">👉 <a href="performance/メモリアクセスとゼロアロケーション.md">メモリアクセス効率化とゼロアロケーション</a></li>
          <li class="py-1">👉 <a href="performance/Tsavoriteチューニング.md">Tsavorite / FASTER チューニング</a></li>
          <li class="py-1">👉 <a href="performance/技術的知見と落とし穴.md">開発中に得られた技術的知見と落とし穴</a></li>
        </ul>
      </div>
    </div>
  </div>

  <div class="col">
    <div class="card h-100 border-success shadow-sm">
      <div class="card-body">
        <h4 class="card-title"><a href="vision/マルチプラットフォーム展開.md" class="text-decoration-none">🚀 展望とエコシステム (Vision)</a></h4>
        <p class="card-text text-muted">いろいろな環境で動かすための設計と、まだ構想の段階にある案を紹介します。</p>
        <ul class="list-unstyled mb-0 small">
          <li class="py-1">👉 <a href="vision/マルチプラットフォーム展開.md">マルチプラットフォーム展開</a></li>
          <li class="py-1">👉 <a href="vision/将来的な可能性と展望.md">将来的な可能性と次世代データストア像</a></li>
          <li class="py-1">👉 <a href="api/index.md">📚 API リファレンス</a></li>
        </ul>
      </div>
    </div>
  </div>
</div>
