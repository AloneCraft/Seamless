param(
    [Parameter(Mandatory)][string]$PairedRun,
    [Parameter(Mandatory)][string]$CostedRun
)
$ErrorActionPreference='Stop'
foreach($name in @($PairedRun,$CostedRun)){
    if($name -notmatch '^[a-z0-9-]+$'){throw '試験名を確認してください。'}
}
$repo=(Resolve-Path "$PSScriptRoot/../../..").Path
$pairedRoot=Join-Path $repo "bin/$PairedRun"
$costRoot=Join-Path $repo "bin/$CostedRun"
if(Test-Path -LiteralPath "$costRoot/attempt"){throw '校正試験には新しい出力先が必要です。'}
$end=(Get-Date).AddHours(12)
while(!(Test-Path -LiteralPath "$pairedRoot/attempt/receipt.json")){
    if((Get-Date) -ge $end){throw '先行計測の終了記録を取得できませんでした。'}
    Start-Sleep -Seconds 15
}
$runResult=Get-Content -Raw -LiteralPath "$pairedRoot/attempt/receipt.json" | ConvertFrom-Json
$folder="F:/Seamless/$PairedRun/linux-accepted-measure-AdventureWorksDW2016/AdventureWorksDW2016"
$logs=@(Get-ChildItem -Path "$folder/native-query-performance-*/measurements.txt")
if($logs.Count -ne 1){throw '全試行を記録したファイルを特定できませんでした。'}
& C:/Python314/python.exe -B "$PSScriptRoot/paired_report.py" $logs[0].FullName "$pairedRoot/paired-summary.json"
if($LASTEXITCODE -ne 0){throw '対応試行の照合に失敗しました。'}
$s=Get-Content -Raw -LiteralPath "$pairedRoot/paired-summary.json" | ConvertFrom-Json
if(!$s.fullMultiset.current -or !$s.fullMultiset.fixed){throw '全行一致の証拠がありません。'}
$scope=if($s.fixedFasterInBothOrders){'manual-and-measured'}else{'manual'}
[IO.File]::WriteAllText("$costRoot/validation-scope.txt",$scope)
$profile=Join-Path $logs[0].DirectoryName 'join-training.json'
Copy-Item -LiteralPath $profile -Destination "$costRoot/join-training.json" -ErrorAction Stop
& "$costRoot/Run.ps1"
