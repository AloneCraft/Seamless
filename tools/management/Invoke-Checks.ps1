[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration='Debug',[string]$Label='unit',[switch]$BuildUI,[switch]$WithUI,[ValidateSet('Management','Execution','Transactions','TransactionCore','Gateway')][string]$Suite='Management',[string]$Filter,[ValidateRange(1,2147483)][int]$TimeoutSeconds=900,[string]$WorkRoot,[string]$PackageFallbackRoot,[switch]$AllowCancellation)
$ErrorActionPreference='Stop'
$guard=& 'C:\Python314\python.exe' -B 'G:\AI\Skills\MachineMemoryGuard\MemoryGuard.py' --status | ConvertFrom-Json
if(!$guard.healthy -or !$guard.lastStatus.codingActive -or $guard.currentUsedPercent -ge 85){throw 'Unavailable: メモリ監視が非アクティブ、またはメモリ使用率が85%以上です。'}
$repository=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$isolated=$PSBoundParameters.ContainsKey('WorkRoot')
$work=Join-Path $repository 'Work/Management'
if($isolated){
    if(![IO.Path]::IsPathRooted($WorkRoot)){throw 'WorkRootは絶対パスを指定してください。'}
    $work=[IO.Path]::GetFullPath($WorkRoot)
    if(!$work.StartsWith('F:\Seamless\',[StringComparison]::OrdinalIgnoreCase)){throw '分離するWorkRootはF:\Seamless配下を指定してください。'}
}
$logs=Join-Path $work ($Label+'-'+$Configuration+'-'+[guid]::NewGuid().ToString('N'))
$packages=Join-Path $work 'packages';$http=Join-Path $work 'http';$temporary=Join-Path $work 'temp'
New-Item -ItemType Directory -Path $work,$logs,$packages,$http,$temporary -Force | Out-Null
$env:TEMP=$temporary;$env:TMP=$temporary;$env:DOTNET_CLI_HOME=$work
$env:NUGET_PACKAGES=$packages
$env:NUGET_HTTP_CACHE_PATH=$http
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1';$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false';$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false';$env:MSBUILDDISABLENODEREUSE='1'
$env:SEAMLESS_MANAGEMENT_TEST_ROOT=Join-Path 'F:\Seamless' ('m'+[guid]::NewGuid().ToString('N').Substring(0,12))
$env:SEAMLESS_SOURCE_REPOSITORY=$repository
$env:SEAMLESS_TEST_DATA_ROOT=Join-Path 'F:\Seamless' ('t'+[guid]::NewGuid().ToString('N').Substring(0,12))
$env:SEAMLESS_TEST_CACHE_ROOT=Join-Path 'F:\Seamless' ('c'+[guid]::NewGuid().ToString('N').Substring(0,12))
if((Test-Path -LiteralPath $env:SEAMLESS_MANAGEMENT_TEST_ROOT) -or (Test-Path -LiteralPath $env:SEAMLESS_TEST_DATA_ROOT) -or (Test-Path -LiteralPath $env:SEAMLESS_TEST_CACHE_ROOT)){throw '検証領域が既に存在します。新しい実行IDで再実行してください。'}
# 試験ごとの使い捨て領域を消す。rd は中のリンクをたどらず、リンク先を消さない。
function Remove-TestRoots([string[]]$Roots){
    foreach($root in $Roots){
        if($root -notmatch '^F:\\Seamless\\[mtc][0-9a-f]{12}$'){throw "使い捨て領域ではないため削除しません: $root"}
        for($attempt=0;$attempt -lt 10 -and (Test-Path -LiteralPath $root);$attempt++){
            if($attempt -gt 0){Start-Sleep -Milliseconds 500}
            & "$env:SystemRoot\System32\cmd.exe" /d /c "rd /s /q `"\\?\$root`" >nul 2>&1"
        }
        if(Test-Path -LiteralPath $root){Write-Warning "使用中のファイルなどがあり、試験の使い捨て領域を削除できませんでした: $root"}
    }
}
$testRoots=@($env:SEAMLESS_MANAGEMENT_TEST_ROOT,$env:SEAMLESS_TEST_DATA_ROOT,$env:SEAMLESS_TEST_CACHE_ROOT)
$uiResult=$null;$result=$null
try{
New-Item -ItemType Directory -Path $env:SEAMLESS_MANAGEMENT_TEST_ROOT,$env:SEAMLESS_TEST_DATA_ROOT,$env:SEAMLESS_TEST_CACHE_ROOT -Force | Out-Null
$env:SEAMLESS_MANAGEMENT_TEST_LOG=$logs
Remove-Item Env:SEAMLESS_MANAGEMENT_UI_TEST_EXE -ErrorAction SilentlyContinue
if($isolated){Copy-Item -LiteralPath (Join-Path $repository 'global.json') -Destination (Join-Path $work 'global.json') -Force}
& (Join-Path $repository 'TestSeamless/Invoke-LocalProcess.ps1') -InitializeOnly | Out-Null
$target=Join-Path $repository 'Tests/Management.Tests/Management.Tests.csproj'
if($Suite -eq 'Execution'){$target=Join-Path $repository 'Tests/Seamless.Core.Tests/Seamless.Core.Tests.csproj'}
if($Suite -eq 'Transactions'){$target=Join-Path $repository 'Tests/Database.Query.Tests/Database.Query.Tests.csproj'}
if($Suite -eq 'TransactionCore'){$target=Join-Path $repository 'Tests/Seamless.Core.Tests/Seamless.Core.Tests.csproj'}
if(!$Filter -and $Suite -eq 'Transactions'){$Filter='FullyQualifiedName~Seamless.Database.Transactions.Tests'}
if(!$Filter -and $Suite -eq 'TransactionCore'){$Filter='FullyQualifiedName~Seamless.Transactions.Tests'}
if(!$Filter -and $Suite -eq 'Gateway'){$Filter='FullyQualifiedName~Seamless.Database.Gateway.Tests'}
$buildOptions=@('-p:UseSharedCompilation=false','-m:1')
if($isolated){$buildOptions+=@('--artifacts-path',(Join-Path $work 'artifacts'))}
if($PackageFallbackRoot){
    if(![IO.Path]::IsPathRooted($PackageFallbackRoot) -or !(Test-Path -LiteralPath $PackageFallbackRoot -PathType Container)){throw 'PackageFallbackRootは既存キャッシュの絶対パスを指定してください。'}
    $PackageFallbackRoot=[IO.Path]::GetFullPath($PackageFallbackRoot)
    $buildOptions+=('-p:RestoreFallbackFolders='+$PackageFallbackRoot)
}
$env:SEAMLESS_TEST_GENERATOR_ASSEMBLY=Join-Path $repository ('Seamless/Database/Generator/bin/'+$Configuration+'/net10.0/Seamless.Database.Generator.dll')
if($isolated){$env:SEAMLESS_TEST_GENERATOR_ASSEMBLY=Join-Path $work ('artifacts/bin/Generator/'+$Configuration.ToLowerInvariant()+'/Seamless.Database.Generator.dll')}
function Get-LatestMemoryPackGenerator([string]$PackageRoot){
    $root=Join-Path $PackageRoot 'memorypack.generator'
    if(-not(Test-Path -LiteralPath $root)){return $null}
    $latest=Get-ChildItem -LiteralPath $root -Directory|Where-Object{$_.Name -match '^\d+\.\d+\.\d+$'}|Sort-Object{[version]$_.Name} -Descending|Select-Object -First 1
    if($null -eq $latest){return $null}
    return $latest.FullName
}
# MemoryPack は 1.* で常に最新を使うので、生成器も置き場にある一番新しい版を使う。
$generatorPackage=Get-LatestMemoryPackGenerator $packages
if($null -eq $generatorPackage -and $PackageFallbackRoot){$generatorPackage=Get-LatestMemoryPackGenerator $PackageFallbackRoot}
if($generatorPackage){$env:SEAMLESS_TEST_MEMORYPACK_GENERATOR_ASSEMBLY=Join-Path $generatorPackage 'analyzers/dotnet/cs/MemoryPack.Generator.dll'}
if(!$env:SEAMLESS_TEST_FLINQ_GENERATOR_ASSEMBLY){
    $env:SEAMLESS_TEST_FLINQ_GENERATOR_ASSEMBLY=if($isolated){
        Join-Path $work ('artifacts/bin/Compiler/'+$Configuration.ToLowerInvariant()+'/Seamless.FLinq.Generator.dll')
    }else{
        Join-Path $repository ('Seamless/FLinq/Generator/bin/'+$Configuration+'/netstandard2.0/Seamless.FLinq.Generator.dll')
    }
}
$arguments=@('test',$target,'-c',$Configuration,'--logger','trx;LogFileName=checks.trx','--results-directory',$logs)
if($Filter){$arguments+=@('--filter',$Filter)}
# 試験から起動する SDK は外側の MSBuild のプロパティを引き継がない。
if($PackageFallbackRoot -and !$BuildUI){$arguments+=@('--environment',('RestoreFallbackFolders='+$PackageFallbackRoot))}
if($BuildUI){$target=Join-Path $repository 'Seamless/Database/Server/Server.csproj';$arguments=@('build',$target,'-c',$Configuration)}
$arguments+=$buildOptions
[ordered]@{StartedUtc=[DateTime]::UtcNow.ToString('o');Repository=$repository;WorkRoot=$work;IsolatedArtifacts=$isolated;Configuration=$Configuration;Suite=$Suite;Filter=$Filter;TimeoutSeconds=$TimeoutSeconds;AllowCancellation=[bool]$AllowCancellation;BuildUI=[bool]$BuildUI;WithUI=[bool]$WithUI;ManagementTestRoot=$env:SEAMLESS_MANAGEMENT_TEST_ROOT;TestDataRoot=$env:SEAMLESS_TEST_DATA_ROOT;TestCacheRoot=$env:SEAMLESS_TEST_CACHE_ROOT;PackageRoot=$packages;PackageFallbackRoot=$PackageFallbackRoot;GeneratorAssembly=$env:SEAMLESS_TEST_GENERATOR_ASSEMBLY;MemoryPackGeneratorAssembly=$env:SEAMLESS_TEST_MEMORYPACK_GENERATOR_ASSEMBLY;FLinqGeneratorAssembly=$env:SEAMLESS_TEST_FLINQ_GENERATOR_ASSEMBLY;UiExecutable=$env:SEAMLESS_MANAGEMENT_UI_TEST_EXE;ScriptSha256=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $logs 'execution-input.json') -Encoding utf8
if($WithUI -and !$BuildUI){
    $uiArguments=@('build',(Join-Path $repository 'Seamless/Database/Server/Server.csproj'),'-c',$Configuration)+$buildOptions
    $uiResult=& (Join-Path $repository 'TestSeamless/Invoke-LocalProcess.ps1') -Executable (Get-Command dotnet).Source -Arguments $uiArguments -WorkingDirectory $repository -ArtifactDirectory (Join-Path $logs 'ui-build') -TimeoutSeconds 900 -AllowCancellation:$AllowCancellation
    if($uiResult.Outcome -eq 'Cancelled'){Write-Output $logs;exit 2}
    if($uiResult.Outcome -ne 'Passed'){Get-Content -LiteralPath (Join-Path $logs 'ui-build/stdout.log') -Tail 20;throw 'Managerを配信するWebホストのビルドが失敗しました。'}
}
$result=& (Join-Path $repository 'TestSeamless/Invoke-LocalProcess.ps1') -Executable (Get-Command dotnet).Source -Arguments $arguments -WorkingDirectory $repository -ArtifactDirectory $logs -TimeoutSeconds $TimeoutSeconds -AllowCancellation:$AllowCancellation
if($result.Outcome -ne 'Passed' -and !(Test-Path -LiteralPath (Join-Path $logs 'stdout.log'))){
    throw "Invoke-LocalProcess failed ($($result.Outcome)): $($result.Error)"
}
Get-Content -LiteralPath (Join-Path $logs 'stdout.log') -Tail 30
Get-Content -LiteralPath (Join-Path $logs 'stderr.log') -Tail 10
Write-Output $logs
if($result.Outcome -eq 'Cancelled'){exit 2}
if($result.Outcome -ne 'Passed'){exit 1}
if(!$BuildUI){
    [xml]$trx=Get-Content -LiteralPath (Join-Path $logs 'checks.trx') -Raw
    if([int]$trx.TestRun.ResultSummary.Counters.total -eq 0){throw 'テストが0件のため合格として扱いません。Filterと対象成果物を確認してください。'}
}
}finally{
    # 試験の停止を確認できないときは、動作中の試験の領域を消さない。
    if(($uiResult -and $uiResult.Outcome -eq 'Unknown') -or ($result -and $result.Outcome -eq 'Unknown')){
        Write-Warning "試験の停止を確認できないため、使い捨て領域を残します: $($testRoots -join ', ')"
    }else{
        Remove-TestRoots $testRoots
    }
}
