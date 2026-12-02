[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Assembly,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [string[]]$Database,
    [ValidateSet('Warm','Spill')][string]$Mode = 'Warm',
    [string]$ManagedBudgetFile,
    [long]$WarmScanBufferBytes,
    [ValidateRange(1,8)][int]$MaxLogicalProcessors = 4,
    [switch]$ProfileMemory,
    [switch]$ProfileAllocations,
    [string[]]$ProfileNativePhaseOf,
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($env:SEAMLESS_SQLSERVER_TEST_CONNECTION)) {
    throw 'SEAMLESS_SQLSERVER_TEST_CONNECTION must be set.'
}
if ($VerifyOnly -and $ProfileNativePhaseOf) {
    throw 'ProfileNativePhaseOf requires timed query execution.'
}
if ($PSBoundParameters.ContainsKey('WarmScanBufferBytes')) {
    if ($Mode -ne 'Warm' -or !$ManagedBudgetFile) {
        throw 'WarmScanBufferBytes requires Warm mode and a managed budget file.'
    }
    if ($WarmScanBufferBytes -le 0 -or ($WarmScanBufferBytes -band ($WarmScanBufferBytes - 1)) -ne 0) {
        throw 'WarmScanBufferBytes must be a positive power of two.'
    }
}

$assemblyPath = (Resolve-Path -LiteralPath $Assembly).Path
$root = [IO.Path]::GetFullPath($ArtifactDirectory)
if ([IO.Path]::GetPathRoot($root) -eq 'C:\') {
    throw 'Use a comparison workspace on G: or F:.'
}

if (!$Database) {
    $Database = @(
        'AdventureWorks2016','AdventureWorks2017','AdventureWorks2019','AdventureWorks2022','AdventureWorks2025',
        'AdventureWorksDW2016','AdventureWorksDW2017','AdventureWorksDW2019','AdventureWorksDW2022','AdventureWorksDW2025',
        'Northwind','pubs','WideWorldImporters','WideWorldImportersDW'
    )
}
if (@($Database | Where-Object { $_ -notmatch '^[A-Za-z0-9][A-Za-z0-9_-]*$' }).Count -ne 0) {
    throw 'Every database name must be a valid comparison folder name.'
}
if (@($Database | Sort-Object -Unique).Count -ne $Database.Count) {
    throw 'Supply each database only once.'
}

$budgets = $null
if ($ManagedBudgetFile) {
    $budgets = Get-Content -Raw -LiteralPath $ManagedBudgetFile | ConvertFrom-Json
    foreach ($name in $Database) {
        $entry = $budgets.PSObject.Properties[$name]
        if (!$entry -or ($entry.Value -isnot [long] -and $entry.Value -isnot [int]) -or $entry.Value -le 0) {
            throw "Missing or invalid managed memory budget for $name."
        }
    }
}

$modePath = Join-Path $root $Mode
if (Test-Path -LiteralPath $modePath) {
    throw 'Choose a new comparison artifact directory for this mode.'
}
[IO.Directory]::CreateDirectory($root) | Out-Null
New-Item -ItemType Directory -Path $modePath | Out-Null
$dotnet = (Get-Command dotnet).Source
$runner = Join-Path $PSScriptRoot 'Invoke-LocalProcess.ps1'
$storeRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'bin/nps'
[IO.Directory]::CreateDirectory($storeRoot) | Out-Null
$binaryDirectory = Split-Path -Parent $assemblyPath
$binaries = @(
    foreach ($name in @((Split-Path -Leaf $assemblyPath),'Database.dll','Runtime.dll','Tsavorite.core.dll')) {
        $binary = Join-Path $binaryDirectory $name
        if (Test-Path -LiteralPath $binary -PathType Leaf) {
            @{Name=$name;Sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $binary).Hash}
        }
    }
)
$manifest = [ordered]@{
    StartedUtc=[DateTimeOffset]::UtcNow.ToString('O')
    Mode=$Mode
    MaxLogicalProcessors=$MaxLogicalProcessors
    ProfileMemory=$ProfileMemory.IsPresent
    ProfileAllocations=$ProfileAllocations.IsPresent
    ProfileNativePhaseOf=@($ProfileNativePhaseOf)
    VerifyOnly=$VerifyOnly.IsPresent
    WarmScanBufferBytes=$WarmScanBufferBytes
    StoreRoot=$storeRoot
    Binaries=$binaries
    Databases=@(
        foreach ($name in $Database) {
            $limit = $null
            if ($budgets) { $limit = [long]$budgets.PSObject.Properties[$name].Value }
            @{Name=$name;ManagedLimitBytes=$limit}
        }
    )
}
[IO.File]::WriteAllText((Join-Path $modePath 'run.json'),($manifest | ConvertTo-Json -Depth 5))
$variableNames = @(
    'SEAMLESS_TEST_DATA_ROOT','SEAMLESS_NATIVE_PERFORMANCE_DATABASE',
    'SEAMLESS_NATIVE_PERFORMANCE_PROFILE_MEMORY','SEAMLESS_NATIVE_PERFORMANCE_SPILL_SCAN',
    'SEAMLESS_NATIVE_PERFORMANCE_PROFILE_ALLOCATIONS',
    'SEAMLESS_NATIVE_PERFORMANCE_PROFILE_PHASES',
    'SEAMLESS_NATIVE_PERFORMANCE_VERIFY_ONLY',
    'SEAMLESS_NATIVE_PERFORMANCE_WARM_SCAN_BUFFER_BYTES',
    'SEAMLESS_NATIVE_PERFORMANCE_MANAGED_LIMIT_BYTES','SEAMLESS_NATIVE_PERFORMANCE_STORE_ROOT','TEMP','TMP'
)
$previous = @{}
foreach ($name in $variableNames) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name,'Process')
}

try {
    $env:SEAMLESS_NATIVE_PERFORMANCE_STORE_ROOT = $storeRoot
    if ($ProfileNativePhaseOf) {
        $env:SEAMLESS_NATIVE_PERFORMANCE_PROFILE_PHASES = ConvertTo-Json -InputObject @($ProfileNativePhaseOf) -Compress
    } else {
        Remove-Item Env:SEAMLESS_NATIVE_PERFORMANCE_PROFILE_PHASES -ErrorAction SilentlyContinue
    }
    if ($WarmScanBufferBytes) {
        $env:SEAMLESS_NATIVE_PERFORMANCE_WARM_SCAN_BUFFER_BYTES = [string]$WarmScanBufferBytes
    } else {
        Remove-Item Env:SEAMLESS_NATIVE_PERFORMANCE_WARM_SCAN_BUFFER_BYTES -ErrorAction SilentlyContinue
    }
    foreach ($name in $Database) {
        $directory = Join-Path $modePath $name
        $temp = Join-Path $directory 'tmp'
        [IO.Directory]::CreateDirectory($temp) | Out-Null
        $env:TEMP = $temp
        $env:TMP = $temp
        $env:SEAMLESS_TEST_DATA_ROOT = $directory
        $env:SEAMLESS_NATIVE_PERFORMANCE_DATABASE = $name
        $env:SEAMLESS_NATIVE_PERFORMANCE_PROFILE_MEMORY = [int]$ProfileMemory.IsPresent
        $env:SEAMLESS_NATIVE_PERFORMANCE_PROFILE_ALLOCATIONS = [int]$ProfileAllocations.IsPresent
        $env:SEAMLESS_NATIVE_PERFORMANCE_VERIFY_ONLY = [int]$VerifyOnly.IsPresent
        $env:SEAMLESS_NATIVE_PERFORMANCE_SPILL_SCAN = [int]($Mode -eq 'Spill')
        if ($budgets) {
            $env:SEAMLESS_NATIVE_PERFORMANCE_MANAGED_LIMIT_BYTES = [string][long]$budgets.PSObject.Properties[$name].Value
        } else {
            Remove-Item Env:SEAMLESS_NATIVE_PERFORMANCE_MANAGED_LIMIT_BYTES -ErrorAction SilentlyContinue
        }
        $result = & $runner -Executable $dotnet -Arguments @(
            'vstest',$assemblyPath,'/TestCaseFilter:FullyQualifiedName~MeasureNativeQueryPerformance',
            "/Logger:trx;LogFileName=$name.trx"
        ) -WorkingDirectory $directory -ArtifactDirectory (Join-Path $directory 'attempt') `
            -TimeoutSeconds 7200 -MaxLogicalProcessors $MaxLogicalProcessors -AllowCancellation
        [pscustomobject]@{Database=$name;Mode=$Mode;Outcome=$result.Outcome;Directory=$directory}
    }
}
finally {
    foreach ($name in $variableNames) {
        [Environment]::SetEnvironmentVariable($name,$previous[$name],'Process')
    }
}
