<#
.SYNOPSIS
SeamlessDB をこの PC に入れる、ただ1つの入口。
.DESCRIPTION
SDK とテンプレートのパッケージを作り、dotnet new・Visual Studio への登録と、VS Code・Visual Studio の拡張をまとめて入れる。
版は入れるたびに新しくする。同じ版のままだと、NuGet や VSIX が前の中身を使い続ける。
#>
[CmdletBinding()]
param(
    # 省くと、リポジトリの Work/SeamlessDB/feed。
    [string]$Feed,
    # 版。省くと、入れるときは新しい版を作り、-BuildOnly では nuspec の版を使う。
    [string]$Version,
    # パッケージとテンプレートの VSIX を作るだけで、何も登録しない (配布用)。
    [switch]$BuildOnly,
    [switch]$SkipVisualStudio,
    [switch]$SkipVSCode
)
$ErrorActionPreference='Stop'
# 既定値は param に書かない。Windows PowerShell 5.1 は powershell -File で呼ぶと、param の中の $PSScriptRoot が空になる。
if(!$Feed){$Feed=Join-Path $PSScriptRoot '../Work/SeamlessDB/feed'}
$repository=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$null=& (Join-Path $repository 'TestSeamless/Invoke-LocalProcess.ps1') -InitializeOnly -MaxLogicalProcessors 2
# 開いている Visual Studio には拡張を入れられない。作業中の画面を勝手に閉じないよう、何もする前に止める。
if(!$BuildOnly -and !$SkipVisualStudio -and (Get-Process -Name devenv -ErrorAction SilentlyContinue)){
    throw 'Visual Studio を閉じてから、もう一度実行してください。Visual Studio には入れないときは -SkipVisualStudio を付けます。'
}
$Feed=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Feed)
$Feed=[IO.Path]::GetFullPath($Feed)
[void][IO.Directory]::CreateDirectory($Feed)
$spec=Join-Path $PSScriptRoot 'SeamlessDB.Templates.nuspec'
$baseVersion=([xml](Get-Content -LiteralPath $spec -Raw -Encoding UTF8)).package.metadata.version
$now=Get-Date
if(!$Version){
    $Version=if($BuildOnly){$baseVersion}else{'{0}.d{1:yyyyMMdd}t{1:HHmmss}' -f $baseVersion,$now}
}
# VSIX の版は数字だけ。日数と、その日の秒を2で割った値を使い、後で作ったものほど大きくする。
$vsixBuild='{0}.{1}' -f ($now.Date-[datetime]'2026-01-01').Days,[int][math]::Floor($now.TimeOfDay.TotalSeconds/2)
function Invoke-Dotnet([string[]]$Arguments){
    # 出力を記録へ転送して実行すると、警告の行だけで止まる。成否は終了コードで判断する。
    $ErrorActionPreference='Continue'
    & dotnet @Arguments
    if($LASTEXITCODE -ne 0){throw "dotnet $($Arguments -join ' ') => $LASTEXITCODE"}
}

# テンプレートの中身は、参照する SDK の版を固定で持つ。写しを作り、今回の版に書き換えてから詰める。
$stage=Join-Path $repository 'Work/SeamlessDB/template-stage'
if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}
[void][IO.Directory]::CreateDirectory($stage)
$templateRoot=(Get-Item -LiteralPath (Join-Path $PSScriptRoot 'SeamlessDB')).FullName
foreach($file in Get-ChildItem -LiteralPath $templateRoot -File -Recurse -Force){
    $relative=$file.FullName.Substring($templateRoot.Length+1)
    if($relative -match '(^|\\)(bin|obj|\.vs)\\' -or $relative.EndsWith('.user')){continue}
    $destination=Join-Path (Join-Path $stage 'SeamlessDB') $relative
    [void][IO.Directory]::CreateDirectory((Split-Path $destination -Parent))
    Copy-Item -LiteralPath $file.FullName -Destination $destination
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SeamlessDB.md') -Destination $stage
# 点で始まるファイルはパッケージから外されるので、別の名前で詰め、作成時に .gitignore へ戻す。
Move-Item -LiteralPath (Join-Path $stage 'SeamlessDB/.gitignore') -Destination (Join-Path $stage 'SeamlessDB/gitignore.template')
$utf8=[Text.UTF8Encoding]::new($false)
function Set-StagedText([string]$Source,[string]$Destination,[string]$Old,[string]$New){
    $text=[IO.File]::ReadAllText($Source)
    if(!$text.Contains($Old)){throw "$Source に版の指定がありません: $Old"}
    [IO.File]::WriteAllText($Destination,$text.Replace($Old,$New),$utf8)
}
$props=Join-Path $stage 'SeamlessDB/Directory.Build.props'
Set-StagedText $props $props ">$baseVersion</SeamlessPackageVersion>" ">$Version</SeamlessPackageVersion>"
$stagedSpec=Join-Path $stage 'SeamlessDB.Templates.nuspec'
Set-StagedText $spec $stagedSpec "<version>$baseVersion</version>" "<version>$Version</version>"

Push-Location $repository
try{
    Invoke-Dotnet @('pack','Seamless/Database/Server/Server.csproj','-c','Release','-o',$Feed,"-p:PackageVersion=$Version",'-m:1','-nr:false','-p:UseSharedCompilation=false')
    Invoke-Dotnet @('pack',$stagedSpec,'-o',$Feed,'-p:NoDefaultExcludes=true')
    $templatePackage=Join-Path $Feed "SeamlessDB.Templates.$Version.nupkg"
    $register=Join-Path $PSScriptRoot 'VisualStudio/Register-SeamlessDB.ps1'
    if($BuildOnly){
        & $register -TemplatePackage $templatePackage -BuildOnly -VsixVersion "1.0.$vsixBuild"
        return
    }

    $sources=@(Invoke-Dotnet @('nuget','list','source','--format','Short'))
    if(!($sources | Where-Object {$_.Trim() -eq "E $Feed"})){
        $detailed=@(Invoke-Dotnet @('nuget','list','source','--format','Detailed'))
        if($detailed -match 'SeamlessDB-local'){
            Invoke-Dotnet @('nuget','update','source','SeamlessDB-local','--source',$Feed)
        }else{
            Invoke-Dotnet @('nuget','add','source',$Feed,'--name','SeamlessDB-local')
        }
    }
    # SDK 10.0.405 では同じローカルパッケージの強制再導入で登録が重複し、生成できなくなる。
    $installed=@(Invoke-Dotnet @('new','uninstall'))
    if($installed | Where-Object {$_.Trim() -eq 'SeamlessDB.Templates'}){
        Invoke-Dotnet @('new','uninstall','SeamlessDB.Templates')
    }
    Invoke-Dotnet @('new','install',$templatePackage)

    if(!$SkipVisualStudio){
        & $register -TemplatePackage $templatePackage -VsixVersion "1.0.$vsixBuild"
    }
    if($SkipVisualStudio -and $SkipVSCode){return}

    # 拡張が使う Server は、ビルドの出力を消しても残る場所に置く。
    $server=Join-Path $repository "Work/SeamlessDB/editors/$Version/LanguageServer"
    Invoke-Dotnet @('publish','Seamless/Database/Server/Server.csproj','-c','Release','-o',$server,'-m:1','-nr:false','-p:UseSharedCompilation=false')
    $serverDll=Join-Path $server 'Server.dll'
    $editors=Join-Path $repository 'tools/vscode-rel'
    if(!$SkipVSCode){
        if(Get-Command code -CommandType Application -ErrorAction SilentlyContinue){
            & (Join-Path $editors 'Install-VSCode.ps1') -ServerPath $serverDll
        }else{
            Write-Warning 'VS Code (code コマンド) が見つからないので、VS Code の拡張は入れていません。'
        }
    }
    if(!$SkipVisualStudio){
        $locator=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        if(Test-Path -LiteralPath $locator){
            & (Join-Path $editors 'Install-VisualStudio.ps1') -ServerPath $serverDll -ExtensionVersion "0.3.$vsixBuild"
        }else{
            Write-Warning 'Visual Studio が見つからないので、Visual Studio の拡張は入れていません。'
        }
    }
    Write-Output "SeamlessDB を入れました (版 $Version)。VS Code と Visual Studio を開き直してください。"
}finally{Pop-Location}
