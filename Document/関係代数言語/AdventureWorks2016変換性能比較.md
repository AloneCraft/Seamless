# AdventureWorks2016 の C# と関係代数の性能比較

2026-12-09 に、同じ定義から公開した `AdventureWorks2016` と `AdventureWorks2016Rel` の版1で `Person.vStateProvinceCountryRegion` を比較した。合成データ6条件すべてで、読み取った全行の7列が一致した。両版とも `dbo.ufnGetAccountingStartDate()` は `2003-07-01` を返した。

Debug と Release の両方で、一致行がある4条件では `.rel` の中央値が短く、都道府県が空の2条件では長かった。Release では前者で17〜45%短く、後者で国・地域64件の場合は3.22倍、4,096件の場合は122.85倍だった。構成ごとに公開成果物を作り、各構成の中で C# と `.rel` を比較した。

## 測定結果

各時間はビューを1回開いて全行を列挙し、読み取りを閉じるまでのミリ秒。角括弧は12標本の最小値と最大値を示す。割り当て量は、呼び出し元スレッドでの1実行あたりの中央値。

### Release

| 国・地域 | 一致する都道府県 | C# の時間 ms | `.rel` の時間 ms | `.rel` / C# | C# の割り当て KiB | `.rel` の割り当て KiB |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 0 | 0.012 [0.012, 0.017] | 0.039 [0.038, 0.053] | 3.22 | 5.96 | 28.34 |
| 64 | 128 | 0.239 [0.189, 0.308] | 0.132 [0.117, 0.288] | 0.55 | 90.59 | 70.15 |
| 64 | 2,048 | 2.058 [1.910, 5.771] | 1.163 [1.082, 4.933] | 0.56 | 1,147.55 | 814.86 |
| 4,096 | 0 | 0.018 [0.012, 0.032] | 2.194 [1.467, 5.985] | 122.85 | 6.15 | 1,504.52 |
| 4,096 | 128 | 3.286 [2.277, 9.895] | 2.738 [1.584, 5.487] | 0.83 | 1,598.25 | 1,546.34 |
| 4,096 | 2,048 | 7.019 [4.732, 8.343] | 4.605 [2.602, 7.747] | 0.66 | 2,655.21 | 2,291.06 |

同じ6条件で全行の7列とスカラー関数の値が一致した。.NET 10.0.16、8論理 CPU、affinity `0xFF`、段階的コンパイル無効で測定した。xUnit が報告した試験時間は3分25秒だった。[公開結果](F:/Seamless/manager-relation-browser-release-f303f43a54ce40c5b4d88bb1f4081e44/conversion-publication-proof.json)・[生データ](F:/Seamless/rel-performance-release-a39ad4132fca43b48cd6c0106340875d/comparison.json)・[試験ログ](F:/Seamless/rel-performance-release-a39ad4132fca43b48cd6c0106340875d/test/stdout.log)

### Debug

| 国・地域 | 一致する都道府県 | C# の時間 ms | `.rel` の時間 ms | `.rel` / C# | C# の割り当て KiB | `.rel` の割り当て KiB |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 0 | 0.043 [0.041, 0.047] | 0.171 [0.164, 0.328] | 4.01 | 7.17 | 46.30 |
| 64 | 128 | 0.494 [0.477, 0.680] | 0.438 [0.430, 0.665] | 0.89 | 140.26 | 120.12 |
| 64 | 2,048 | 6.426 [5.010, 8.534] | 4.473 [4.357, 6.157] | 0.70 | 1,677.25 | 1,344.84 |
| 4,096 | 0 | 0.049 [0.041, 0.054] | 8.355 [6.132, 12.118] | 169.28 | 7.36 | 2,530.50 |
| 4,096 | 128 | 8.607 [7.443, 10.204] | 7.671 [6.612, 11.309] | 0.89 | 2,655.93 | 2,604.34 |
| 4,096 | 2,048 | 14.310 [12.935, 17.556] | 12.996 [11.632, 15.743] | 0.91 | 4,192.90 | 3,829.04 |

一致行がある4条件では両版の時間の範囲が重なった。0行で国・地域が4,096件の条件では、`.rel` 版の実行時間と割り当てが明確に増えた。どの内部処理が空の入力に対する費用を生んだかは、この試験では分解していない。

## 入力と実行経路

- 新規の隔離ストアを両版に用意し、国・地域を64件または4,096件、都道府県を0件、128件、または2,048件生成した。元の定義の外部キーを満たすよう、国・地域コードは3桁の数字と英大文字で作り、都道府県の行を存在するコードに順番に割り当てた。全条件で入力件数と一致件数を記録した。照合順序の違いで一致関係が変わる文字や空白は含めていない。
- 同じ名前付きビューの `DatabaseQuery.Execute` を使い、生成済みの読取入口から実行した。カタログ上で元のビューと `.rel` 由来のビューを識別し、公開マニフェストと共有依存 DLL のハッシュを製品の読み込み経路で照合した。
- 事前照合では全行を `StateProvinceID` 順に並べ、7列の値と行数を比較した。計測前に各版を4回実行した。計測中は値の照合と整列を外し、型付きの列挙で全行を読み、各呼び出しの行数を検査した。各標本は6実行、各条件は12標本で、各ペアの実行順を交互にした。
- 計測環境は Core i7-14700F、Windows 10.0.26300、.NET 10.0.15、Debug ホスト、論理 CPU 8個、affinity `0xFF`。段階的コンパイルを無効にし、各 DB の最大クエリワーカー数は1にした。事前に作ったストレージ DB をウォームアップして測定し、DB の準備、合成行の書き込み、Gateway の SQL 通信、DataGrip の描画を計時から外した。
- 公開時と測定時には同じ構成の共有依存 DLL が必要。Release の比較では Release の Manager でスキーマを取り込み直し、元と変換先をそれぞれ公開した。両構成とも世代向けの隔離ストレージを使った。

## 再現

Manager でスキーマのみを取り込んだ `AdventureWorks2016` と、その変換結果 `AdventureWorks2016Rel` の公開版1を用意する。公開に使用した Manager と同じ構成の試験ホストを使う。下記の `SEAMLESS_REL_PERF_GENERATIONS` には専用ストアの `generations` ディレクトリーを指定する。試験は出力先に合成行を生成する。

```powershell
$configuration = 'Release'
$env:SEAMLESS_REL_PERF_GENERATIONS = 'F:\Seamless\manager-relation-browser-release-6d8027bf64504107ae51a95ca27b8d0c\store\generations'
$env:SEAMLESS_REL_PERF_OUTPUT = Join-Path 'F:\Seamless' ('rel-performance-' + [guid]::NewGuid().ToString('N'))
$env:DOTNET_TieredCompilation = '0'
$root = Join-Path (Resolve-Path 'bin').Path ('aw-perf-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$env:TMP = $root
$env:TEMP = $root
$env:DOTNET_CLI_HOME = $root
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:MSBuildEnableWorkloadResolver = 'false'
$dotnet = (Get-Command dotnet).Source
$project = (Resolve-Path 'Tests/Management.Tests/Management.Tests.csproj').Path
$build = & ./TestSeamless/Invoke-LocalProcess.ps1 -Executable $dotnet -Arguments @('msbuild',$project,'-t:Build',"-p:Configuration=$configuration",'-nr:false','-m:1','-p:UseSharedCompilation=false') -WorkingDirectory $PWD.Path -ArtifactDirectory (Join-Path $root 'build') -TimeoutSeconds 650
if ($build.Outcome -ne 'Passed') { throw $build.Error }
$dll = (Resolve-Path "Tests/Management.Tests/bin/$configuration/net10.0/Management.Tests.dll").Path
$result = & ./TestSeamless/Invoke-LocalProcess.ps1 -Executable $dotnet -Arguments @('vstest',$dll,'/TestCaseFilter:FullyQualifiedName~ComparePublishedAdventureWorksViewsUsingSyntheticRows',"/ResultsDirectory:$root") -WorkingDirectory $PWD.Path -ArtifactDirectory (Join-Path $root 'test') -TimeoutSeconds 480
if ($result.Outcome -ne 'Passed') { throw $result.Error }
Get-Content -LiteralPath (Join-Path $env:SEAMLESS_REL_PERF_OUTPUT 'comparison.json')
```

生の計時・割り当て・行数と公開成果物のハッシュは各構成の `comparison.json` に保存した。Debug の試験は約3分33秒で終了した。[Debug の生データ](F:/Seamless/rel-performance-5c7bbf78fb064a8192763d54e1186172/comparison.json)・[Debug の試験ログ](../../bin/mr-448bf1305fad4485a3a3895d41a041e3/test/stdout.log)・[計測コード](../../Tests/Management.Tests/RelationalConversionPerformance.cs)
