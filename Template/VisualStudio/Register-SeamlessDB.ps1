[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TemplatePackage,
    [switch]$BuildOnly,
    # VSIX の版。同じ版は入れ直せないので、省くと作るたびに大きくなる値にする。
    [string]$VsixVersion
)
$ErrorActionPreference='Stop'
$package=Get-Item -LiteralPath $TemplatePackage
$vsix=Join-Path $package.DirectoryName 'SeamlessDB.vsix'
if(!$VsixVersion){
    $now=Get-Date
    $VsixVersion='1.0.{0}.{1}' -f ($now.Date-[datetime]'2026-01-01').Days,[int][math]::Floor($now.TimeOfDay.TotalSeconds/2)
}
$manifest=Join-Path $package.DirectoryName 'vsix-manifest/extension.vsixmanifest'
[void][IO.Directory]::CreateDirectory((Split-Path $manifest -Parent))
$source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'extension.vsixmanifest'))
$marker='Id="SeamlessDB.ProjectTemplates" Version="1.0.0"'
if(!$source.Contains($marker)){throw 'テンプレートの VSIX の版の指定がありません。'}
[IO.File]::WriteAllText($manifest,$source.Replace($marker,"Id=`"SeamlessDB.ProjectTemplates`" Version=`"$VsixVersion`""),[Text.UTF8Encoding]::new($false))
$locator=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if(!(Test-Path -LiteralPath $locator)){
    if($BuildOnly){throw '配布用 VSIX の作成には Visual Studio SDK が必要です。'}
    return
}
# Windows PowerShell 5.1 の ConvertFrom-Json は配列を1個の値として渡すので、変数に受けてから1件ずつに分ける。
# 説明の日本語がコンソールの文字コードで化けると JSON として読めないので、両方を UTF-8 にそろえる。
$consoleEncoding=[Console]::OutputEncoding
try{
    [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
    $found=& $locator -products '*' -version '[18.0,19.0)' -requires Microsoft.VisualStudio.Component.CoreEditor -format json -utf8 | Out-String | ConvertFrom-Json
}finally{[Console]::OutputEncoding=$consoleEncoding}
$instances=@($found)
foreach($instance in $instances){
    if(!$instance.installationPath){continue}
    $registryTool=Join-Path $instance.installationPath 'Common7/IDE/VsRegEdit.exe'
    $registration=& $registryTool read local HKLM 'TemplateEngine\Templates\SeamlessDB' InstalledPath string
    if(!$BuildOnly -and $LASTEXITCODE -eq 0 -and "$registration" -match 'Value: (.+)$'){
        $installed=Join-Path $Matches[1].Trim() $package.Name
        if((Test-Path -LiteralPath $installed) -and (Get-FileHash -LiteralPath $installed).Hash -eq (Get-FileHash -LiteralPath $package.FullName).Hash){
            continue
        }
    }
    $tool=Join-Path $instance.installationPath 'VSSDK/VisualStudioIntegration/Tools/Bin/VsixUtil.exe'
    $msbuild=Join-Path $instance.installationPath 'MSBuild/Current/Bin/amd64/MSBuild.exe'
    if(!(Test-Path -LiteralPath $tool)){throw 'VSIX の作成には Visual Studio SDK が必要です。作成済みの SeamlessDB.vsix は単独でインストールできます。'}
    & $msbuild (Join-Path $PSScriptRoot 'Package.proj') "-p:TemplatePackage=$($package.FullName)" "-p:Feed=$($package.DirectoryName)" "-p:VSIXTool=$tool" "-p:VsixManifest=$manifest" -nologo -verbosity:minimal -nr:false
    if($LASTEXITCODE -ne 0){throw 'VSIX のパッケージ作成に失敗しました。'}
    if($BuildOnly){return}
    $exe=Join-Path $instance.installationPath 'Common7/IDE/VSIXInstaller.exe'
    $log=Join-Path $package.DirectoryName ('SeamlessDB-'+$instance.instanceId+'.log')
    $start=[Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute=$false
    $start.CreateNoWindow=$true
    # Windows PowerShell 5.1 には ArgumentList が無いので、1つの文字列で渡す。
    $start.Arguments='/quiet "/instanceIds:{0}" "/logFile:{1}" "{2}"' -f $instance.instanceId,$log,$vsix
    $process=[Diagnostics.Process]::Start($start)
    try{$process.WaitForExit();if($process.ExitCode -ne 0){throw "Visual Studio 登録に失敗しました ($($process.ExitCode)): $log"}}
    finally{$process.Dispose()}
}
if($BuildOnly){throw 'VSIX を作成できる Visual Studio 18 が見つかりません。'}
