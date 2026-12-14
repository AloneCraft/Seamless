[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
& (Join-Path $repository 'TestSeamless/Invoke-LocalProcess.ps1') -InitializeOnly
$projectDirectory = Join-Path $repository 'Seamless/Database/Server'
$work = Join-Path $projectDirectory 'work'
$intermediate = Join-Path $projectDirectory 'obj'
$staging = Join-Path $intermediate ('dev-publish-' + [Guid]::NewGuid().ToString('N'))
$stamp = Join-Path $intermediate 'development-server-deploy.json'
$timingEnabled = $env:MANAGER_STARTUP_TIMINGS -eq '1'
$phaseClock = [Diagnostics.Stopwatch]::StartNew()

function Write-StartupTiming([string]$phase) {
    if ($timingEnabled) { Write-Host "[manager-startup] $phase $($phaseClock.ElapsedMilliseconds) ms" }
    $phaseClock.Restart()
}

function Get-FileDigest([string]$path, [Security.Cryptography.SHA256]$algorithm) {
    $stream = [IO.FileStream]::new($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read, 65536, [IO.FileOptions]::SequentialScan)
    try { return [Convert]::ToBase64String($algorithm.ComputeHash($stream)) }
    finally { $stream.Dispose() }
}

$managementFiles = @(
    '.management-initialize.lock', 'management.lock', 'system', 'generations', 'drafts', 'backups',
    'temporary', 'Temp', 'Temp.link', 'Temp.lnk', 'execution-history-tsavorite-v1',
    'server.pfx', 'local-server.cer', 'local-connection.json', 'manager-connection.json',
    'seamless-management.local.json'
)

function Assert-NotLink([string]$path) {
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if ($null -ne $item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "配置先にリンクを使用できません。 $path"
    }
}

function Get-PublishInputFingerprint {
    $directories = [Collections.Generic.Stack[string]]::new()
    foreach ($relative in 'Seamless', 'Shared/Database.Generation', 'Samples/Sample.NetShop.Core', 'Samples/RelationalAlgebra', 'tools/build') {
        $directories.Push((Join-Path $repository $relative))
    }
    $paths = [Collections.Generic.List[string]]::new()
    $paths.Add($PSCommandPath)
    foreach ($name in 'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'NuGet.Config', 'global.json', '.editorconfig', '.gitattributes') {
        $path = Join-Path $repository $name
        if ([IO.File]::Exists($path)) { $paths.Add($path) }
    }
    $userNuGetConfig = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'NuGet/NuGet.Config'
    if ([IO.File]::Exists($userNuGetConfig)) { $paths.Add($userNuGetConfig) }
    while ($directories.Count -gt 0) {
        $directory = $directories.Pop()
        foreach ($entry in [IO.DirectoryInfo]::new($directory).EnumerateFileSystemInfos()) {
            if ($entry -is [IO.DirectoryInfo]) {
                if ($entry.FullName -ieq $work -or $entry.Name -match '^(bin|obj)(-|$)|^(\.git|\.vs|Artifacts)$') { continue }
                # ソースや参照の実体を確認できない場合は、前回の発行物を再利用しない。
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $null }
                $directories.Push($entry.FullName)
            } else {
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $null }
                $paths.Add($entry.FullName)
            }
        }
    }
    $paths.Sort([StringComparer]::OrdinalIgnoreCase)
    $sdkVersion = & dotnet --version
    if ($LASTEXITCODE -ne 0) { return $null }
    $revision = ''
    if ((Test-Path -LiteralPath (Join-Path $repository '.git')) -and (Get-Command git -ErrorAction SilentlyContinue)) {
        $revision = & git -C $repository rev-parse HEAD
        if ($LASTEXITCODE -ne 0) { return $null }
    }
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $signature = [Text.StringBuilder]::new()
        [void]$signature.AppendLine("$((Get-Command dotnet).Source)|$sdkVersion|$revision")
        foreach ($variable in (Get-ChildItem Env: | Where-Object Name -Match '^(DOTNET|MSBUILD|NUGET|Restore|Seamless)' | Sort-Object Name)) {
            [void]$signature.AppendLine("$($variable.Name)=$($variable.Value)")
        }
        foreach ($path in $paths) {
            $stream = [IO.File]::OpenRead($path)
            try { $fileHash = [Convert]::ToBase64String($hash.ComputeHash($stream)) }
            finally { $stream.Dispose() }
            [void]$signature.AppendLine("$path|$fileHash")
        }
        return [Convert]::ToBase64String($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($signature.ToString())))
    } finally {
        $hash.Dispose()
    }
}

function Test-DeployedFiles($files) {
    if (!$files) { return $false }
    $serverFound = $false
    $checkedDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $files) {
        if ($file.Path -ieq 'Server.exe') { $serverFound = $true }
        if ([IO.Path]::IsPathRooted($file.Path) -or $file.Path -match '(^|[\\/])\.\.([\\/]|$)') { return $false }
        $destination = Join-Path $work $file.Path
        $directory = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($destination))
        while ($directory.FullName -ine $work -and $checkedDirectories.Add($directory.FullName)) {
            if (!$directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
            $directory = $directory.Parent
        }
        $item = [IO.FileInfo]::new($destination)
        if (!$item.Exists -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $item.Length -ne $file.Length -or [string]$item.LastWriteTimeUtc.Ticks -cne $file.UtcTicks) { return $false }
    }
    return $serverFound
}

function Open-ManagementLocks {
    Assert-NotLink $work
    $initPath = Join-Path $work '.management-initialize.lock'
    Assert-NotLink $initPath
    $lockPath = Join-Path $work 'management.lock'
    Assert-NotLink $lockPath
    $locks = [pscustomobject]@{ Initialization = $null; Owner = $null }
    try { $locks.Initialization = [IO.File]::Open($initPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] { throw 'work の管理領域を初期化しています。終了後に F5 を実行してください。' }
    if ([IO.File]::Exists($lockPath)) {
        try { $locks.Owner = [IO.File]::Open($lockPath, 'Open', 'ReadWrite', 'None') }
        catch [IO.IOException] {
            $failure = $_.Exception
            $locks.Initialization.Dispose()
            $hresult = '0x{0:X8}' -f $failure.HResult
            throw "work の管理ロックを排他取得できません。サーバー以外のプロセスが使用中の可能性があります。 path=$lockPath HRESULT=$hresult $($failure.Message)"
        }
    }
    return $locks
}

function Close-ManagementLocks($locks) {
    if ($null -eq $locks) { return }
    if ($null -ne $locks.Owner) { $locks.Owner.Dispose() }
    if ($null -ne $locks.Initialization) { $locks.Initialization.Dispose() }
}

Assert-NotLink $work
Assert-NotLink $intermediate
[void][IO.Directory]::CreateDirectory($work)
[void][IO.Directory]::CreateDirectory($intermediate)
$deployment = $null
$locks = $null
try {
    $deploymentPath = Join-Path $intermediate '.development-server-deploy.lock'
    Assert-NotLink $deploymentPath
    try { $deployment = [IO.File]::Open($deploymentPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] { throw '別の Server 発行処理が進行中です。終了後に F5 を実行してください。' }

    Assert-NotLink $stamp
    Write-Host '開発サーバーの発行済みファイルとソースを確認しています。'
    $fingerprint = Get-PublishInputFingerprint
    Write-StartupTiming 'input-fingerprint'
    if ($fingerprint -and [IO.File]::Exists($stamp)) {
        $canReuse = $false
        try {
            $previous = [IO.File]::ReadAllText($stamp) | ConvertFrom-Json
            $canReuse = $previous.Inputs -ceq $fingerprint -and (Test-DeployedFiles $previous.Files)
        }
        catch { Write-Verbose '前回の配置記録を読み取れなかったため、発行します。' }
        Write-StartupTiming 'deployed-files'
        if ($canReuse) {
            $phaseClock.Restart()
            $probe = Open-ManagementLocks
            Close-ManagementLocks $probe
            Write-StartupTiming 'deploy-locks'
            Write-Host "変更がないため Server の発行・配置を省略しました。 $work"
            return
        }
    }
    [IO.File]::Delete($stamp)
    Write-Host '開発サーバーをビルドして発行しています。'
    & dotnet publish (Join-Path $projectDirectory 'Server.csproj') -c Debug -m:1 -p:SeamlessPublishGarnetFromRuntime=true -o $staging
    if ($LASTEXITCODE -ne 0) { throw "Server の発行に失敗しました。終了コード $LASTEXITCODE" }
    Write-StartupTiming 'publish'
    if (!(Test-Path -LiteralPath (Join-Path $staging 'Server.exe') -PathType Leaf)) {
        throw '発行結果に Server.exe がありません。'
    }

    $files = @(Get-ChildItem -LiteralPath $staging -File -Recurse)
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($staging.Length + 1)
        $parts = $relative -split '[\\/]'
        if ($managementFiles -contains $parts[0]) { throw "発行物が管理領域と重なっています。 $relative" }
        $destination = $work
        foreach ($part in $parts) {
            $destination = Join-Path $destination $part
            Assert-NotLink $destination
        }
        if (Test-Path -LiteralPath $destination -PathType Container) {
            throw "発行ファイルの配置先にフォルダーがあります。 $relative"
        }
    }
    # 発行の間に Server が起動されていれば、ここで止まる(動いている Server のファイルは書き換えない)。
    Write-Host '発行済みの開発サーバーを配置しています。'
    $phaseClock.Restart()
    $locks = Open-ManagementLocks
    Write-StartupTiming 'deploy-locks'
    $updated = 0
    $placementHash = [Security.Cryptography.SHA256]::Create()
    try {
        foreach ($file in $files) {
            $destination = Join-Path $work $file.FullName.Substring($staging.Length + 1)
            if ([IO.File]::Exists($destination) -and
                ([IO.FileInfo]::new($destination)).Length -eq $file.Length -and
                (Get-FileDigest $file.FullName $placementHash) -ceq (Get-FileDigest $destination $placementHash)) {
                continue
            }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
            [IO.File]::Copy($file.FullName, $destination, $true)
            $updated++
        }
    } finally { $placementHash.Dispose() }
    # 置き終えたら錠を放す。この後の指紋の再計算と記録は work の発行ファイルを書き換えない。
    Close-ManagementLocks $locks
    $locks = $null
    Write-StartupTiming 'deploy-files'
    Write-Host '発行中にソースが変更されていないか確認しています。'
    $fingerprintUnchanged = $fingerprint -and $fingerprint -ceq (Get-PublishInputFingerprint)
    Write-StartupTiming 'confirm-input-fingerprint'
    if ($fingerprintUnchanged) {
        $deployed = foreach ($file in $files) {
            $relative = $file.FullName.Substring($staging.Length + 1)
            $item = [IO.FileInfo]::new((Join-Path $work $relative))
            @{ Path = $relative; Length = $item.Length; UtcTicks = [string]$item.LastWriteTimeUtc.Ticks }
        }
        $temporaryStamp = Join-Path $staging 'development-server-deploy.json'
        @{ Inputs = $fingerprint; Files = @($deployed) } | ConvertTo-Json -Depth 3 -Compress |
            Set-Content -LiteralPath $temporaryStamp -Encoding UTF8
        [IO.File]::Move($temporaryStamp, $stamp)
    }
    Write-Host "Server を配置しました。更新 $updated / $($files.Count) ファイル。 $work"
} finally {
    Close-ManagementLocks $locks
    if ($null -ne $deployment) { $deployment.Dispose() }
    $resolvedStaging = [IO.Path]::GetFullPath($staging)
    $objPrefix = [IO.Path]::GetFullPath($intermediate) + [IO.Path]::DirectorySeparatorChar
    if ($resolvedStaging.StartsWith($objPrefix + 'dev-publish-', [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Directory]::Exists($resolvedStaging)) {
        Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
    }
}
