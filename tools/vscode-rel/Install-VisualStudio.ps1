[CmdletBinding()]
param(
    # 入れる先。既定は Visual Studio が TextMate の文法を読むフォルダ(%USERPROFILE%\.vs\Extensions)。
    [string]$ExtensionsRoot=(Join-Path $env:USERPROFILE '.vs\Extensions'),
    [string]$ServerPath,
    [string]$VisualStudioPath,
    [switch]$BuildOnly,
    # 入れた物を消す。
    [switch]$Uninstall
)
# 関係代数言語(.rel)の文法と MEF 言語クライアントを Visual Studio に入れる。
# Microsoft Learn の「Add Visual Studio editor support for other languages」にある置き場所(<言語名>\Syntaxes)を使う。
# 文法の fileTypes(rel)で .rel のファイルに当てる。括弧・コメントの設定(language-configuration.json)を Visual Studio が読むかは文書に書かれていないので入れない。
# 入れた後は、開いている .rel のファイルを閉じて開き直す。
$ErrorActionPreference='Stop'
$source=$PSScriptRoot
$target=Join-Path $ExtensionsRoot 'SeamlessRel'
if(-not $VisualStudioPath){
    $locator=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
    $VisualStudioPath=& $locator -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
}
if(-not $VisualStudioPath){throw 'Visual Studio と MSBuild が必要です。'}
$ide=Join-Path $VisualStudioPath 'Common7\IDE'
$installer=Join-Path $ide 'VSIXInstaller.exe'
if($Uninstall){
    if(-not $BuildOnly){
        & $installer /quiet /uninstall:Seamless.Rel.Editor
        if($LASTEXITCODE -ne 0){throw "VSIX の削除に失敗しました: $LASTEXITCODE"}
    }
    if(Test-Path -LiteralPath (Join-Path $target 'Syntaxes\rel.tmLanguage.json')){
        Remove-Item -LiteralPath (Join-Path $target 'Syntaxes\rel.tmLanguage.json')
    }
    return
}
$prepared=Test-Path -LiteralPath (Join-Path $source 'editor-kit.json')
if(!$ServerPath){
    $ServerPath=if($prepared){Join-Path $source 'LanguageServer/Server.dll'}else{Join-Path $source '../../Seamless/Database/Server/bin/Debug/net10.0/Server.dll'}
}
$dll=(Get-Item -LiteralPath $ServerPath).FullName
if(-not (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($dll,'runtimeconfig.json')))){throw '実行可能な Server.dll を指定してください。'}
$compiler=Join-Path $VisualStudioPath 'MSBuild\Current\Bin\Roslyn\csc.exe'
$libs=@(
    "$ide\CommonExtensions\Microsoft\LanguageServer\Microsoft.VisualStudio.LanguageServer.Client.dll",
    "$ide\CommonExtensions\Microsoft\Editor\Microsoft.VisualStudio.CoreUtility.dll",
    "$ide\PublicAssemblies\Microsoft.VisualStudio.Threading.17.x\Microsoft.VisualStudio.Threading.dll",
    'System.ComponentModel.Composition.dll',
    "$env:windir\Microsoft.NET\Framework\v4.0.30319\netstandard.dll"
)
$stage=Join-Path $target 'package'
New-Item -ItemType Directory -Force -Path $stage | Out-Null
if($prepared){
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessRelClient.dll') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessDebug.dll') -Destination $stage
}else{
    & $compiler /nologo /target:library "/out:$stage\SeamlessRelClient.dll" ($libs | ForEach-Object {"/reference:$_"}) (Join-Path $source 'VisualStudio\SeamlessRelClient.cs')
    if($LASTEXITCODE -ne 0){throw 'Visual Studio の言語クライアントをビルドできませんでした。'}
    $debugLibs=@(
        "$ide\CommonExtensions\Microsoft\Project\Microsoft.VisualStudio.ProjectSystem.dll",
        "$ide\CommonExtensions\Microsoft\Project\Microsoft.VisualStudio.ProjectSystem.VS.dll",
        "$ide\Extensions\Microsoft\ManagedProjectSystem\Microsoft.VisualStudio.ProjectSystem.Managed.dll",
        "$ide\Extensions\Microsoft\ManagedProjectSystem\Microsoft.VisualStudio.ProjectSystem.Managed.VS.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Threading.17.x\Microsoft.VisualStudio.Threading.dll",
        'System.ComponentModel.Composition.dll','System.Windows.Forms.dll','System.Web.Extensions.dll',
        "$env:windir\Microsoft.NET\Framework\v4.0.30319\netstandard.dll"
    )
    & $compiler /nologo /target:library "/out:$stage\SeamlessDebug.dll" ($debugLibs | ForEach-Object {"/reference:$_"}) (Join-Path $source 'VisualStudio\SeamlessAttach.cs')
    if($LASTEXITCODE -ne 0){throw 'Visual Studio のアタッチ処理をビルドできませんでした。'}
}
Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\extension.vsixmanifest') -Destination $stage
Set-Content -LiteralPath (Join-Path $stage 'server-path.txt') -Value $dll -Encoding UTF8
@'
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="vsixmanifest" ContentType="text/xml" />
  <Default Extension="dll" ContentType="application/octet-stream" />
  <Default Extension="txt" ContentType="text/plain" />
</Types>
'@ | Set-Content -LiteralPath (Join-Path $stage '[Content_Types].xml') -Encoding UTF8
Add-Type -AssemblyName System.IO.Compression.FileSystem
$vsix=Join-Path $target 'SeamlessRel.vsix'
$package=[IO.Compression.ZipArchive]::new([IO.File]::Create($vsix),[IO.Compression.ZipArchiveMode]::Create)
try{
    foreach($name in @('[Content_Types].xml','extension.vsixmanifest','SeamlessRelClient.dll','SeamlessDebug.dll','server-path.txt')){
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($package,(Join-Path $stage $name),$name) | Out-Null
    }
}finally{$package.Dispose()}
Write-Output ('作成しました: '+$vsix)
if($BuildOnly){return}
& $installer /quiet $vsix
if($LASTEXITCODE -ne 0){throw "VSIX の登録に失敗しました: $LASTEXITCODE"}
New-Item -ItemType Directory -Force -Path (Join-Path $target 'Syntaxes') | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'syntaxes\rel.tmLanguage.json') -Destination (Join-Path $target 'Syntaxes')
Write-Output 'Visual Studio を開き直して .rel の編集を開始してください。'
