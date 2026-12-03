[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$memoryGuardPython = 'C:\Python314\python.exe'
$memoryGuardScript = 'G:\AI\Skills\MachineMemoryGuard\MemoryGuard.py'
$memoryStatus = $null
$memoryError = $null
try {
    $memoryOutput = & $memoryGuardPython -B $memoryGuardScript --status
    if ($LASTEXITCODE -ne 0) {
        throw "MemoryGuard status exited with code $LASTEXITCODE."
    }
    $memoryStatus = $memoryOutput | ConvertFrom-Json
    if ($null -eq $memoryStatus.currentUsedPercent -or
        $memoryStatus.currentUsedPercent -lt 0 -or $memoryStatus.currentUsedPercent -gt 100) {
        throw 'The host physical memory reading is unavailable.'
    }
} catch {
    $memoryStatus = $null
    $memoryError = $_.Exception.Message
}

$docker = Get-Command docker -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$dockerAvailable = $false
$dockerError = $null
$dockerOs = $null
$dockerCpus = $null
$dockerMemory = $null
if ($null -ne $docker) {
    $dockerOutput = & $docker.Source info --format '{{.OSType}} {{.NCPU}} {{.MemTotal}}' 2>&1
    $dockerExitCode = $LASTEXITCODE
    $infoLines = @($dockerOutput | Where-Object { $_ -is [string] -and $_ -match '^\w+ \d+ \d+$' })
    if ($dockerExitCode -eq 0 -and $infoLines.Count -eq 1 -and $infoLines[0] -match '^(\w+) (\d+) (\d+)$') {
        $dockerAvailable = $true
        $dockerOs = $Matches[1]
        $dockerCpus = [int]$Matches[2]
        $dockerMemory = [long]$Matches[3]
    } else {
        $dockerError = ($dockerOutput | ForEach-Object { $_.ToString() }) -join "`n"
    }
} else {
    $dockerError = 'Docker CLI was not found.'
}

$checks = [ordered]@{
    HostMemoryReadable = $null -ne $memoryStatus
    HostMemoryBelowStartThreshold = $null -ne $memoryStatus -and $memoryStatus.currentUsedPercent -lt 85
    DockerLinuxEngineReadable = $dockerAvailable -and $dockerOs -eq 'linux'
}
$passed = $false -notin $checks.Values

[ordered]@{
    CheckedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
    PrerequisitesPassed = $passed
    Checks = $checks
    HostPhysicalMemoryUsedPercent = $memoryStatus.currentUsedPercent
    HostMemoryReadError = $memoryError
    SharedMemoryGuardHealthy = $memoryStatus.healthy
    DockerOperatingSystem = $dockerOs
    DockerLogicalCpuCount = $dockerCpus
    DockerTotalMemoryBytes = $dockerMemory
    DockerReadError = $dockerError
} | ConvertTo-Json -Depth 3

if (!$passed) { exit 1 }
