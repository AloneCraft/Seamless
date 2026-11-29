# 整数10万件の LINQ 比較

.NET SDK 10.0.404 を用意し、展開したディレクトリで実行します。

    dotnet run -c Release

固定の配列に対して正の要素を2倍し、long で合計します。正解は 2,499,950,000 です。
標準 LINQ、ZLinq 1.5.6、Seamless FLinq 0.1.0 を BenchmarkDotNet 0.15.8 の
ウォームアップ3回・計測12回で計測します。結果は BenchmarkDotNet.Artifacts/results に出力します。

Seamless のパッケージは GitHub の v0.1.0 リリースから取得したものです。
packages/SHA256SUMS.txt に出典とハッシュを記載しています。
残りの依存パッケージは NuGet.org から復元します。
