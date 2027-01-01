# 更新のとき、古い版の表へ何を残すかを比べる実験

版付き方式の更新で、前の行を丸ごと残す今の方法と、変わった所だけを残す方法を比べる。
採用したのは C1（違う範囲1か所だけ）で、`Seamless/Collections/Partitioned/HistoryStore.cs` に入れた。ほかの方式を含む試作は `Trial.patch` にある。

## 製品に入れた後の前後比較

変更前を2組、変更後を1組、順番を入れ替えて7回ずつ。クラウドの Linux、4コア、ファイルに保存する DB。表は中央値で、変更前の2組を並べて書く。

| 条件 | DB のメモリの増え方（1更新あたりバイト） | 古い時点の全件読み（ms） | 今の時点の全件読み（ms） |
|---|---|---|---|
| 1,000文字、固定長1列、1回 | 3,269 → 1,496 | 6.97・6.80 → 5.28 | 2.70・2.74 → 2.69 |
| 1,000文字、固定長1列、10回 | 2,146 → 358 | 5.21・5.01 → 3.89 | 2.69・2.57 → 2.41 |
| 24列、固定長1列、1回 | 1,067 → 640 | 8.27・8.28 → 6.94 | 3.53・3.39 → 3.40 |
| 24列、固定長1列、10回 | 605 → 175 | 7.03・6.94 → 5.13 | 3.16・3.19 → 3.09 |
| 24列、文字列が伸びる | 1,067 → 665 | 8.12・8.19 → 7.24 | 3.45・3.44 → 3.74（測り直し 3.42・3.42 → 3.36） |
| 40文字、固定長1列、1回 | 437 → 329 | 13.5・14.0 → 11.1 | 4.17・4.31 → 4.07 |
| 短い行、全部の列、文字列だけの1,000文字の更新 | 変わらない | 差は確認できない（短い行の1列だけ +5%） | 差は確認できない |

確定の時間は、どの条件でも差を確認できない。`Results/judge-product.py` で集計する。この計測のプログラムは `Results/make-product-version.py` で、試作用のプログラムから作った。

| 計測の名前 | 残す物 |
|---|---|
| A、A' | 前の行を丸ごと（今の方法）。A' は揺れを知るための同じ物 |
| A+列 | 丸ごと。ただし変えた列の一覧も作って渡す（一覧の費用を見る） |
| B | 変えた列の前の値だけ |
| C1 | 前後のバイトを比べ、違う範囲1か所だけ |
| C2 | 前後のバイトを比べ、違う範囲を何か所でも |

B、C1、C2 は、64バイト以上減らないときは丸ごと残す。

## 動かし方

`043a5abb` を別の作業ツリーに取り出し、このフォルダーを写してから次を行う。

```
git apply Benchmark/Experiments/UpdatedRows/Trial.patch
dotnet build Benchmark/Experiments/Experiments.csproj -c Release -p:ExperimentMode=UpdatedRows
dotnet Benchmark/Experiments/bin/UpdatedRows/Release/net10.0/UpdatedRows.dll store text1000 64 7
dotnet Benchmark/Experiments/bin/UpdatedRows/Release/net10.0/UpdatedRows.dll database <空のフォルダー> text1000 Storage 7
dotnet Benchmark/Experiments/bin/UpdatedRows/Release/net10.0/UpdatedRows.dll correct <空のフォルダー> 4 Default
```

`Results` に全部の回の結果がある。`python3 judge.py` と `python3 judge2.py` で集計する。
