[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DataRoot,
    [Parameter(Mandatory)][string]$CacheRoot,
    [Parameter(Mandatory,ParameterSetName='Standalone')][string]$ReadyFile,
    [Parameter(Mandatory,ParameterSetName='Lifecycle')][pscustomobject]$Ready,
    [Parameter(Mandatory,ParameterSetName='Lifecycle')][ValidatePattern('^run-[a-zA-Z0-9-]+-(first|reopen)$')][string]$PhaseDirectory,
    [ValidateSet('Stage1Acceptance','Stage1GuiProbe','Stage2JdbcAcceptance')][string]$TestClass='Stage1Acceptance',
    [string]$BuildRoot
)
$ErrorActionPreference='Stop'
$repository=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
& "$PSScriptRoot/Assert-Stage1Roots.ps1" $DataRoot $CacheRoot $BuildRoot
$standalone=$PSCmdlet.ParameterSetName -eq 'Standalone'
if($standalone){
    $ready=Get-Content -LiteralPath $ReadyFile -Raw | ConvertFrom-Json
}
if($ready.url -cne ('jdbc:seamless://127.0.0.1:'+$ready.port+'/DataGripStage1')){throw 'Refuse a non-fixture URL.'}
$process=Get-Process -Id $ready.pid -ErrorAction Stop
if($process.StartTime.ToUniversalTime().Ticks -ne ([datetime]$ready.creationUtc).ToUniversalTime().Ticks){throw 'Server process identity mismatch.'}
$env:TEMP=Join-Path $DataRoot 'tmp';$env:TMP=$env:TEMP
$classes=Join-Path $DataRoot 'jdbc/classes'
if($BuildRoot -and $BuildRoot -ne $DataRoot){$classes+=';'+(Join-Path $BuildRoot 'jdbc/classes')}
$directory=if($standalone){'jdbc-acceptance-'+[guid]::NewGuid().ToString('N')}else{$PhaseDirectory}
$artifact=Join-Path $CacheRoot "$directory/$TestClass"
$timeout=if($standalone){60}else{30}
$result=& "$repository/TestSeamless/Invoke-LocalProcess.ps1" -Executable (Get-Command java).Source -Arguments @('-XX:ActiveProcessorCount=8','-cp',$classes,('dev.seamless.jdbc.'+$TestClass),$ready.url) -WorkingDirectory $DataRoot -ArtifactDirectory $artifact -TimeoutSeconds $timeout
if(!$standalone){return $result}
$result | ConvertTo-Json -Depth 6
if($result.Outcome -ne 'Passed'){throw ('JDBC acceptance failed: '+$result.Error)}
