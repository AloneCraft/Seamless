param(
    [Parameter(Mandatory)][string]$MeasureDirectory,
    [Parameter(Mandatory)][string]$SupplierDirectory,
    [Parameter(Mandatory)][string[]]$FiscalDirectories
)

$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../../..").Path
$measure=(Resolve-Path -LiteralPath $MeasureDirectory).Path
$supplier=(Resolve-Path -LiteralPath $SupplierDirectory).Path
$py=(Get-Command python -CommandType Application | Select-Object -First 1).Source
$leaf='linux-accepted-measure-AdventureWorksDW2016'
$build=Get-Content -LiteralPath "$measure/build/receipt.json" -Raw|ConvertFrom-Json
if($build.Outcome -ne 'Passed'){throw '標準145ビューの固定版をコンパイルできていません。'}
if(Test-Path "$measure/attempt/process-start.json"){throw '標準比較の実行記録が既にあります。'}
$source=Get-Item -LiteralPath "$measure/Native.cs"
$executable=Get-Item -LiteralPath "$measure/Compare.dll"
if($source.LastWriteTimeUtc -gt $executable.LastWriteTimeUtc){
    $dotnet=(Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $sdk=& $dotnet --version
    $csc=Join-Path (Split-Path $dotnet) "sdk/$sdk/Roslyn/bincore/csc.dll"
    $rebuild=& "$repo/TestSeamless/Invoke-LocalProcess.ps1" -Executable $dotnet -Arguments @($csc,"@$measure/frozen-compile.rsp") `
        -WorkingDirectory $repo -ArtifactDirectory "$measure/build-updated-diagnostics" -MaxLogicalProcessors 1 -TimeoutSeconds 180
    if($rebuild.Outcome -ne 'Passed'){throw '標準比較用の更新した診断コードをコンパイルできませんでした。'}
}

$argsForManifest=@('-B',"$PSScriptRoot/prepare_adopted_calibrations.py","$measure/adopted-calibrations.json")
$supplierReceipt=Get-Content -LiteralPath "$supplier/attempt/receipt.json" -Raw|ConvertFrom-Json
if($supplierReceipt.Outcome -eq 'Passed'){
    $raw="F:/Seamless/$(Split-Path -Leaf $supplier)/$leaf"
    $summary="$supplier/summary.json"
    & $py -B "$PSScriptRoot/calibration_fixture_report.py" $raw $summary --automatic --suppliers
    if($LASTEXITCODE -ne 0){throw 'Suppliers比較の集計に失敗しました。'}
    $argsForManifest+=@('--suppliers',$summary)
}
foreach($name in $FiscalDirectories){
    $directory=(Resolve-Path -LiteralPath $name).Path
    $receiptPath="$directory/attempt/receipt.json"
    if(!(Test-Path -LiteralPath $receiptPath)){continue}
    $receipt=Get-Content -LiteralPath $receiptPath -Raw|ConvertFrom-Json
    if($receipt.Outcome -ne 'Passed'){continue}
    $raw="F:/Seamless/$(Split-Path -Leaf $directory)/$leaf"
    $summary="$directory/summary.json"
    & $py -B "$PSScriptRoot/fiscal_predicate_report.py" $raw $summary --automatic
    if($LASTEXITCODE -ne 0){throw '年度条件の比較の集計に失敗しました。'}
    $argsForManifest+=@('--fiscal',$summary)
}
if($argsForManifest.Count -eq 3){throw '採否を判定できる専用比較の正常終了がありません。'}
& $py @argsForManifest
if($LASTEXITCODE -ne 0){throw '標準比較へ接続する校正の条件を確認できませんでした。'}
Push-Location -LiteralPath $repo
try{
    & "$measure/Run.ps1"
}finally{
    Pop-Location
    $raw="F:/Seamless/$(Split-Path -Leaf $measure)/$leaf"
    if((Test-Path -LiteralPath "$measure/attempt/receipt.json") -and (Test-Path -LiteralPath $raw)){
        $ledger="$repo/Document/performance/20261130-Seamlessネイティブ最適化のゴールプロンプト.md"
        $history="$repo/bin/view-plan-comparison-results"
        & $py -B "$PSScriptRoot/calibration_coverage.py" $ledger $history "$measure/summary.json" `
            --standard-roster "$measure/views.json" --standard-baseline "$raw/baseline" --standard-results "$raw/selected" `
            --query-regression-trx "$raw/query-tests/regression.trx" --execution-receipt "$measure/attempt/receipt.json"
        if($LASTEXITCODE -ne 0){throw '標準145ビューの証拠を集計できませんでした。'}
    }
}
