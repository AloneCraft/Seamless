[CmdletBinding()]
param([Parameter(Mandatory)][string]$ArtifactDirectory,[switch]$SqlTrials,[string]$ReplayFile,[string]$SqlBinaryDirectory,
    [ValidateRange(3,8192)][int]$OuterRows,[ValidateRange(1,1024)][int]$InnerRows)

$ErrorActionPreference='Stop'
if(($ReplayFile -or $SqlBinaryDirectory) -and !$SqlTrials){throw '実表SQL比較を指定してください。'}
if($ReplayFile -and ($OuterRows -or $InnerRows)){throw '再実行の形状は保存済み入力で指定します。'}
if($ReplayFile){$ReplayFile=(Resolve-Path -LiteralPath $ReplayFile).Path}
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$worker=Join-Path $root 'Benchmark/Benchmark.Dynamic.Worker/bin/Release/net10.0/Benchmark.Dynamic.Worker.exe'
$binaryDirectory=Split-Path $worker
$assemblies=@('Benchmark.Dynamic.Worker.dll','Benchmark.Dynamic.Core.dll')
$arguments=@('--db-optimization','--calibrate-membership')
if($PSBoundParameters.ContainsKey('OuterRows') -ne $PSBoundParameters.ContainsKey('InnerRows') -or ($OuterRows -and !$SqlTrials)){
    throw 'SQL比較の左件数と右件数は対で指定してください。'
}
if($SqlTrials){
    $worker=(Get-Command dotnet -CommandType Application).Source
    $binaryDirectory=Join-Path $root 'Tests/Management.Tests/bin/Release/net10.0'
    if($SqlBinaryDirectory){$binaryDirectory=(Resolve-Path -LiteralPath $SqlBinaryDirectory).Path}
    $assemblies=@('Database.dll','Server.dll','Management.Tests.dll')
    $arguments=@('vstest',(Join-Path $binaryDirectory 'Management.Tests.dll'),
        '--TestCaseFilter:FullyQualifiedName~Gateway.Tests.IntegerMembershipTests',
        '--Logger:trx;LogFileName=membership.trx',('--ResultsDirectory:'+$ArtifactDirectory))
}
function Get-AssemblyHashes {
    $hashes=[ordered]@{}
    foreach($assembly in $assemblies){
        $hashes[$assembly]=(Get-FileHash -LiteralPath (Join-Path $binaryDirectory $assembly) -Algorithm SHA256).Hash
    }
    return $hashes
}
$before=Get-AssemblyHashes
$replayAffinity=$null
$distributionProbe=$false
if($ReplayFile){
    $requestInfo=Get-Item -LiteralPath $ReplayFile
    if($requestInfo.Length -gt 2MB){throw 'SQL再生データが2 MiBを超えています。'}
    $request=Get-Content -LiteralPath $ReplayFile -Raw -Encoding utf8 | ConvertFrom-Json
    $distributionProbe=$request.kind -eq 'SqlMembershipDistributionProbe'
    if(($request.kind -ne 'SqlMembershipReplay' -and !$distributionProbe) -or $request.schemaVersion -ne 1 -or $request.candidateId -ne '11'){
        throw '候補11のSQL再生データまたは固定入力の分布比較を指定してください。'
    }
    if($distributionProbe){
        $arguments[2]='--TestCaseFilter:FullyQualifiedName=Seamless.Database.Gateway.Tests.IntegerMembershipTests.CompareFixedRoutesOnTheSameSnapshot'
    }
    foreach($name in @('Database.dll','Server.dll')){
        if($before[$name] -ne $request.codeVersion.$name){throw "元の計測と製品版が異なります。$name"}
    }
    $mask=[Convert]::ToInt64($request.environment.affinity,16)
    $process=[Diagnostics.Process]::GetCurrentProcess()
    if($mask -le 0 -or ($mask -band ($mask-1)) -ne 0 -or ($process.ProcessorAffinity.ToInt64() -band $mask) -ne $mask){
        throw '元の校正と同じ1論理CPUを現在の実行枠で利用できません。'
    }
    $replayAffinity=$process.ProcessorAffinity
}
$oldLog=$env:SEAMLESS_INTEGER_MEMBERSHIP_SQL_TRIALS
$oldRoot=$env:SEAMLESS_TEST_DATA_ROOT
$oldOuter=$env:SEAMLESS_INTEGER_MEMBERSHIP_OUTER_ROWS
$oldInner=$env:SEAMLESS_INTEGER_MEMBERSHIP_INNER_ROWS
$oldReplay=$env:SEAMLESS_INTEGER_MEMBERSHIP_SQL_REPLAY
try{
    if($null -ne $replayAffinity){$process.ProcessorAffinity=[IntPtr]::new($mask)}
    if($SqlTrials){
        $env:SEAMLESS_INTEGER_MEMBERSHIP_SQL_REPLAY=$ReplayFile
        $env:SEAMLESS_INTEGER_MEMBERSHIP_SQL_TRIALS=Join-Path $ArtifactDirectory 'integer-membership.jsonl'
        $env:SEAMLESS_TEST_DATA_ROOT=Join-Path $ArtifactDirectory 'data'
        if($OuterRows){
            $env:SEAMLESS_INTEGER_MEMBERSHIP_OUTER_ROWS=[string]$OuterRows
            $env:SEAMLESS_INTEGER_MEMBERSHIP_INNER_ROWS=[string]$InnerRows
        }else{
            $env:SEAMLESS_INTEGER_MEMBERSHIP_OUTER_ROWS=$null
            $env:SEAMLESS_INTEGER_MEMBERSHIP_INNER_ROWS=$null
        }
    }
    $run=& "$root/TestSeamless/Invoke-LocalProcess.ps1" -Executable $worker -Arguments $arguments -WorkingDirectory $root -ArtifactDirectory $ArtifactDirectory -MaxLogicalProcessors 1 -AllowCancellation -TimeoutSeconds 300
}finally{
    if($null -ne $replayAffinity){$process.ProcessorAffinity=$replayAffinity}
    $env:SEAMLESS_INTEGER_MEMBERSHIP_SQL_TRIALS=$oldLog
    $env:SEAMLESS_TEST_DATA_ROOT=$oldRoot
    $env:SEAMLESS_INTEGER_MEMBERSHIP_OUTER_ROWS=$oldOuter
    $env:SEAMLESS_INTEGER_MEMBERSHIP_INNER_ROWS=$oldInner
    $env:SEAMLESS_INTEGER_MEMBERSHIP_SQL_REPLAY=$oldReplay
}
if($run.Outcome -ne 'Passed'){throw "整数の存在判定の実行が終了しました。$($run.Outcome) $($run.Error)"}
if($SqlTrials -and !(Test-Path -LiteralPath (Join-Path $ArtifactDirectory 'integer-membership.jsonl') -PathType Leaf)){
    throw '指定したSQL比較の生ログがありません。'
}
if($SqlTrials){
    [xml]$trx=Get-Content -Raw -LiteralPath (Join-Path $ArtifactDirectory 'membership.trx')
    $passed=@($trx.TestRun.Results.UnitTestResult | Where-Object outcome -eq 'Passed' | ForEach-Object {$_.testName})
    $expectedTests=if($distributionProbe){@('CompareFixedRoutesOnTheSameSnapshot')}else{
        @('FixedRoutesRespectNullsBudgetAndEarlyDisposal','AutomaticChecksSnapshotVersionAndReservationAtExecution','CompareFixedRoutesOnTheSameSnapshot')
    }
    foreach($name in $expectedTests){
        if($passed -notcontains ('Seamless.Database.Gateway.Tests.IntegerMembershipTests.'+$name)){
            throw "必要な実表試験の成功記録がありません。$name"
        }
    }
}
$after=Get-AssemblyHashes
foreach($assembly in $assemblies){
    if($before[$assembly] -ne $after[$assembly]){throw "測定中に実行物が変わりました。$assembly"}
}
$context=[ordered]@{
    schemaVersion=1
    runId=$run.Task.id
    candidateId='11'
    strategy='IntegerMembership'
    codeVersion=$before
    environment=[ordered]@{osVersion=[Environment]::OSVersion.VersionString;processorIdentifier=$env:PROCESSOR_IDENTIFIER;affinity=$run.Task.affinity}
}
$sourceLog=if($SqlTrials){'integer-membership.jsonl'}else{'stdout.log'}
$context.sourceLog=$sourceLog
$context.sourceSha256=(Get-FileHash -LiteralPath (Join-Path $ArtifactDirectory $sourceLog) -Algorithm SHA256).Hash
if($SqlTrials){
    $profiles=[ordered]@{}
    foreach($file in Get-ChildItem -LiteralPath $ArtifactDirectory -File -Filter 'IntegerMembership-*.json'){
        $profiles[$file.Name]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    if($profiles.Count -eq 0){throw '検証時に読み込んだ校正ファイルがありません。'}
    $context.profileSha256=$profiles
    if($ReplayFile){
        $request=Join-Path $ArtifactDirectory 'sql-replay-input.json'
        $context.replayInputSha256=(Get-FileHash -LiteralPath $request).Hash
        if($context.replayInputSha256 -ne (Get-FileHash -LiteralPath $ReplayFile).Hash){throw '元の再生入力と実際の試行で使ったファイルが異なります。'}
    }
}
$path=Join-Path $ArtifactDirectory 'run-context.json'
$context | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath ($path+'.tmp') -Encoding utf8
[IO.File]::Move($path+'.tmp',$path)
if($distributionProbe){
    & python -B "$PSScriptRoot/compare_membership_distribution.py" summarize $ReplayFile (Join-Path $ArtifactDirectory 'distribution-report.json') --raw (Join-Path $ArtifactDirectory $sourceLog)
    if($LASTEXITCODE -ne 0){throw '分布比較の入力、実経路、校正値または計時結果の照合に失敗しました。'}
}elseif($ReplayFile){
    $report=Join-Path $ArtifactDirectory 'comparison-report.json'
    & python -B "$PSScriptRoot/export_calibration_evidence.py" IntegerMembership $ArtifactDirectory --sql-trials |
        Set-Content -LiteralPath ($report+'.tmp') -Encoding utf8
    if($LASTEXITCODE -ne 0){throw '再実行の入力、実経路、校正値または計時結果の照合に失敗しました。'}
    [IO.File]::Move($report+'.tmp',$report)
}
$run
