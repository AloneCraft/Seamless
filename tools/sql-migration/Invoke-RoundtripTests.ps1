[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration='Debug',
    [ValidateSet('Conversion','Verification','Tool','All')][string]$Suite='All',
    [string]$DataRoot='F:/Seamless/RoslynRoundtrip/data',
    [string]$CacheRoot='F:/Seamless/RoslynRoundtrip/cache',
    [string]$Filter
)
$ErrorActionPreference='Stop'
$repository=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
foreach($path in @($DataRoot,$CacheRoot)){
    if(-not [IO.Path]::IsPathFullyQualified($path) -or -not [IO.Path]::GetFullPath($path).StartsWith('F:\Seamless\',[StringComparison]::OrdinalIgnoreCase)){throw 'Use absolute output directories under F:\Seamless.'}
    [IO.Directory]::CreateDirectory($path)|Out-Null
}
$lock=[IO.File]::Open((Join-Path $DataRoot 'build.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try{
    & "$repository/TestSeamless/Initialize-Storage.ps1" -ArchiveRoot $CacheRoot -TemporaryRoot (Join-Path $DataRoot 'tmp')|Out-Null
    $env:MSBUILDDISABLENODEREUSE='1'
    $dotnet=(Get-Command dotnet).Source
    $sdkRoot=Join-Path (Split-Path $dotnet -Parent) 'sdk'
    $sdk=Get-ChildItem -LiteralPath $sdkRoot -Directory | Where-Object Name -Match '^10\.0\.\d+$' | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if(-not $sdk){throw '.NET 10 SDK is required.'}
    [IO.File]::WriteAllText((Join-Path $DataRoot 'global.json'),(@{sdk=@{version=$sdk.Name;rollForward='latestPatch'}}|ConvertTo-Json -Depth 3))
    $projects=[ordered]@{}
    if($Suite -in @('Conversion','Verification','All')){$projects.test="$repository/Tests/Database.Query.Tests/Database.Query.Tests.csproj"}
    if($Suite -in @('Tool','All')){$projects.build="$repository/Seamless/Database/Server/Server.csproj"}
    foreach($command in $projects.Keys){
        $project=$projects[$command]
        $run=Join-Path $CacheRoot ('test-'+[IO.Path]::GetFileNameWithoutExtension($project)+'-'+$Configuration+'-'+[guid]::NewGuid().ToString('N'))
        $arguments=@($command,$project,'-c',$Configuration,'--nologo','-m:1',"-p:DirectoryBuildPropsPath=$repository/tools/build/IsolatedTest.props","-p:SeamlessDataRoot=$DataRoot","-p:SeamlessCacheRoot=$CacheRoot")
        if($command -eq 'test'){
            $arguments+=@('--logger','trx;LogFileName=roundtrip.trx','--results-directory',$run)
            $purpose='FullyQualifiedName~Database.Compilation.Tests|FullyQualifiedName~Database.Verification.Tests'
            if($Suite -eq 'Conversion'){$purpose='FullyQualifiedName~Database.Compilation.Tests'}
            if($Suite -eq 'Verification'){$purpose='FullyQualifiedName~Database.Verification.Tests'}
            if($Filter){$arguments+=@('--filter',"($purpose)&($Filter)")}else{$arguments+=@('--filter',"($purpose)&Category!=LiveSqlServer")}
        }
        $result=& "$repository/TestSeamless/Invoke-LocalProcess.ps1" -Executable $dotnet -Arguments $arguments -WorkingDirectory $DataRoot -ArtifactDirectory $run -TimeoutSeconds 900
        Get-Content -LiteralPath (Join-Path $run 'stdout.log') -Tail 45
        Get-Content -LiteralPath (Join-Path $run 'stderr.log') -Tail 15
        if($result.Outcome -ne 'Passed'){throw "Roundtrip $command failed: $run"}
        if($command -eq 'test'){
            [xml]$trx=Get-Content -LiteralPath (Join-Path $run 'roundtrip.trx') -Raw
            if([int]$trx.TestRun.ResultSummary.Counters.executed -le 0){throw "実行した試験が0件です。Suite と Filter を確認してください。$run"}
        }
        $result|ConvertTo-Json -Depth 6
    }
}finally{$lock.Dispose()}
