# 行の更新方法の比較

独自の保存先で、メモリの上の行をどう更新するかを決めるための測定（2026-12-26）。製品のコードは使わず、変えてもいない。結果と考察は [独自の保存先の技術選び](../../../Document/table-store-technology-review.html) の第2章と付録にある。採否は未決定。

## 比べる方法

- **A**: 新しい行を後ろに足す。不要な行には印を付け、後で詰め直す。
- **B**: その場で上書きし、古い版を残さない。読み始めた時点の内容は見せられないので、参考として測る。
- **C**: その場で上書きし、前の行を丸ごと別に残す。
- **D**: その場で上書きし、変わった列だけを別に残す。渡された行と前の行を比べて、変わった列を探す。

索引、区画の数、錠、読み取りの保証は A・C・D で同じ。A・C・D は更新のたびに64ビットの番号を1つ取る。

## 実行

```bash
dotnet build Benchmark/Experiments/Experiments.csproj -c Release -p:ExperimentMode=UpdateMethods
```

測るときは、起動直後の遅いコードが混ざらないように `DOTNET_TieredCompilation=0` を付ける。

```bash
DOTNET_TieredCompilation=0 dotnet Benchmark/Experiments/bin/UpdateMethods/Release/net10.0/UpdateMethods.dll check
```

| 引数 | 内容 |
| --- | --- |
| `check` | 手本との照合と、複数の人が同時に使う照合 |
| `single <行数> <fixed\|text> <even\|hot> <回数>` | 1人で、行数の0・1・10倍を更新した後の速さとメモリ |
| `long <行数> <fixed\|text> <even\|hot> <回数>` | 読み取りを開いたまま更新する |
| `threads <行数> <fixed\|text> <even\|hot> <回数> [間隔]` | 複数の人が同時に使う |

`fixed` は固定長の行、`text` は文字列が伸びる行。`even` は均等、`hot` は更新の9割を1%の行に集める。`間隔` は、何回の更新ごとに番号を取るか。番号の取り合いの影響だけを見るためのもので、1より大きいと読む時点が正しく分かれない。

資料の値は、50万行を `single` と `threads` は5回、`long` は3回測った真ん中の値。間隔を変えた測定は64を使った。
