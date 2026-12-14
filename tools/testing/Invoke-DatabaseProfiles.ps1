# REL サンプルの開発用ソリューションを、IDE と同じ2プロジェクトからビルドして検査する。
# 例  ./tools/testing/Invoke-DatabaseProfiles.ps1 -DevelopmentRoot 'G:\...\開発' -EvidenceDirectory 'G:\...\bin\構成試験'
# 同じ成果物をもう一度検査するときは別の証跡先と -VerifyOnly を指定する。
# -DefaultsOnly は標準設定を選ぶ開発時 (Debug-O0) と発行時 (Release-O3) の2組を検査する。
# -Ordered は隔離した REL サンプルの Server/Database に tools/testing/OrderedQueries.cs をコピーしてから指定する。
# -Measure -VerifyOnly は既存の Release-O0～O3 / C# On を使い、通常の読み取りを反復測定する。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DevelopmentRoot,
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [string]$Packages,
    [ValidateRange(1,8)][int]$MaxLogicalProcessors=4,
    [switch]$DefaultsOnly,
    [switch]$Ordered,
    [switch]$Measure,
    [switch]$VerifyOnly
)
$ErrorActionPreference='Stop'
if($DefaultsOnly -and $Measure){throw '標準設定の確認と C# 最適化オン固定の性能比較は別々に実行してください。'}
$repository=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$runner=Join-Path $repository 'TestSeamless/Invoke-LocalProcess.ps1'
$dotnet=(Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$root=(Resolve-Path -LiteralPath $DevelopmentRoot).Path
if($Ordered -and !(Test-Path -LiteralPath (Join-Path $root 'Server/Database/OrderedQueries.cs') -PathType Leaf)){
    throw '隔離した REL サンプルの Server/Database に tools/testing/OrderedQueries.cs を追加してください。'
}
$logs=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceDirectory)
if(!$Packages){$Packages=Join-Path $logs 'packages'}
$Packages=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Packages)
foreach($path in $root,$logs,$Packages){
    if([IO.Path]::GetPathRoot($path) -in 'C:\','D:\'){throw "出力先には使用できません。 $path"}
}
if(Test-Path -LiteralPath $logs){throw "新しい証跡先を指定してください。 $logs"}
$solutions=@(Get-ChildItem -LiteralPath $root -File -Filter '*.slnx')
if($solutions.Count -ne 1){throw '開発フォルダー直下にあるソリューションが1つではありません。'}
$solution=$solutions[0].FullName
$projects=([xml][IO.File]::ReadAllText($solution)).Solution
$profiles=@($projects.Configurations.BuildType.Name)
if(($profiles -join ';') -cne 'Debug-O0;Debug-O1;Debug-O2;Debug-O3;Release-O0;Release-O1;Release-O2;Release-O3'){throw 'ソリューションの構成名または並び順が異なります。'}
if(($projects.Project.Path -join ';') -cne 'Server/Server.csproj;Client/Client.csproj'){throw 'Server と Client の開発ソリューションを指定してください。'}
$platforms=[ordered]@{Default='C# Default (標準)';On='C# On (オン)';Off='C# Off (オフ)'}
if(($projects.Configurations.Platform.Name -join ';') -cne ($platforms.Values -join ';')){throw 'C# 最適化の選択肢または並び順が異なります。'}
foreach($project in $projects.Project){
    foreach($mode in $platforms.Keys){
        $mapping=@($project.Platform | Where-Object Solution -CEQ ('*|'+$platforms[$mode]))
        if($mapping.Count -ne 1 -or $mapping[0].Project -cne "CSharp$mode"){throw "$($project.Path) の $mode への構成対応が異なります。"}
    }
}
$compilers=@('Off','On')
if($DefaultsOnly){
    $profiles=@('Debug-O0','Release-O3')
    $compilers=@('Default')
}elseif($Measure){
    $profiles=@($profiles | Where-Object { $_.StartsWith('Release-') })
    $compilers=@('On')
}
$target=([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.targets'))).Project
$package=@($target.ItemGroup.PackageReference | Where-Object Include -eq 'Seamless')
if($package.Count -ne 1 -or $package[0].Version -notmatch '^\[([^,\]]+)\]$'){throw 'Seamless パッケージの固定バージョンが必要です。'}
$version=$Matches[1]
$config=Join-Path $root 'NuGet.Config'
$sources=([xml][IO.File]::ReadAllText($config)).configuration.packageSources.add
$feed=($sources | Where-Object key -eq 'SeamlessLocal').value
if(!$feed){throw 'SeamlessLocal フィードが見つかりません。'}
$archive=Join-Path ([IO.Path]::GetFullPath($feed,$root)) "Seamless.$version.nupkg"
$hash=[Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($archive)))
$work=Join-Path $logs 'work'
[void][IO.Directory]::CreateDirectory($work)
function Invoke-ProfileStep([string]$Name,[string]$Directory,[string[]]$CommandArguments){
    $guard=& 'C:\Python314\python.exe' -B 'G:\AI\Skills\MachineMemoryGuard\MemoryGuard.py' --status | ConvertFrom-Json
    if(!$guard.healthy -or !$guard.lastStatus.codingActive -or $guard.currentUsedPercent -ge 85){throw "メモリ監視または空きメモリを確認してください。 $Name"}
    $attempt=Join-Path $logs $Name
    Write-Host "$Name  dotnet $($CommandArguments -join ' ')"
    $run=& $runner -Executable $dotnet -Arguments $CommandArguments -WorkingDirectory $Directory -ArtifactDirectory $attempt -MaxLogicalProcessors $MaxLogicalProcessors -AllowCancellation
    if($run.Outcome -ne 'Passed'){
        foreach($file in 'stdout.log','stderr.log'){
            $path=Join-Path $attempt $file
            if(Test-Path -LiteralPath $path){Get-Content -LiteralPath $path -Encoding UTF8 -Tail 25 | Write-Host}
        }
        throw "$Name $($run.Outcome) $($run.Error) $attempt"
    }
}
$variables=@{
    TEMP=$work; TMP=$work; NUGET_PACKAGES=$Packages
    NUGET_FALLBACK_PACKAGES=(Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages')
    NUGET_HTTP_CACHE_PATH=(Join-Path $logs 'http')
    DOTNET_CLI_TELEMETRY_OPTOUT='1'; MSBUILDDISABLENODEREUSE='1'
}
$saved=@{}
try{
    foreach($name in $variables.Keys){
        $saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process')
        [Environment]::SetEnvironmentVariable($name,$variables[$name],'Process')
    }
    if(!$VerifyOnly){
        Invoke-ProfileStep 'restore' $root @('restore',$solution,'--configfile',$config,'-p:Configuration=Debug-O0',"-p:Platform=$($platforms.Default)",'-m:1')
    }
    foreach($name in 'Server','Client'){
        $assets=Get-Content -LiteralPath (Join-Path $root "$name/obj/project.assets.json") -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
        if($assets.libraries["Seamless/$version"].sha512 -cne $hash){throw "$name の復元パッケージと $archive の SHA-512 が異なります。"}
    }
    $receipt=[ordered]@{solution=$solution;package=$archive;version=$version;sha512=$hash;verifyOnly=[bool]$VerifyOnly;measure=[bool]$Measure;ordered=[bool]$Ordered;profiles=$profiles;platforms=$platforms;compilers=$compilers}
    $receipt | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $logs 'solution.json') -Encoding UTF8
    if(!$VerifyOnly){
        foreach($configuration in $profiles){
            foreach($compiler in $compilers){
                # 最適化の値を直接上書きすると、ソリューションから両プロジェクトへの対応付けの誤りを見逃す。
                Invoke-ProfileStep "$configuration-$compiler" $root @('build',$solution,'--no-restore','--nologo','-m:1','-p:UseSharedCompilation=false','-c',$configuration,"-p:Platform=$($platforms[$compiler])")
            }
        }
    }
    foreach($name in 'DOTNET_TieredCompilation','DOTNET_TieredPGO','DOTNET_ReadyToRun'){
        $saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process')
        [Environment]::SetEnvironmentVariable($name,'0','Process')
    }
    $env:DOTNET_ReadyToRun='1'
    $tool=Join-Path $PSScriptRoot 'VerifyDatabaseProfiles.cs'
    $verifyArguments=@('run','--disable-build-servers','--file',$tool,'--',$root,(Join-Path $logs 'results'),'--solution',$version)
    if($DefaultsOnly){$verifyArguments+='--defaults-only'}
    if($Measure){$verifyArguments+='--measure'}
    if($Ordered){$verifyArguments+='--ordered'}
    Invoke-ProfileStep 'verify' $repository $verifyArguments
    Get-Content -LiteralPath (Join-Path $logs 'verify/stdout.log') -Encoding UTF8
    if($Measure){
        $records=foreach($configuration in $profiles){
            $data=Get-Content -LiteralPath (Join-Path $logs "results/$configuration-On.json") -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
            foreach($item in $data.samples.GetEnumerator()){
                $sample=$item.Value
                [pscustomobject]@{
                    Configuration=$configuration;Compiler=$data.compiler;Query=$item.Key;Rows=$sample['count']
                    MedianMicroseconds=$sample.medianUs;MedianThreadAllocatedBytes=$sample.medianAllocatedBytes
                    Route=$data.routes[$item.Key];Joins=($sample.joins.actualRoute -join ',')
                    GeneratedSources=$data.generatedSources;ResultHash=$data.resultHash
                }
            }
        }
        $records | Sort-Object Query,Configuration | Export-Csv -LiteralPath (Join-Path $logs 'comparison.csv') -Encoding utf8BOM
    }
}finally{
    foreach($name in $saved.Keys){[Environment]::SetEnvironmentVariable($name,$saved[$name],'Process')}
}
