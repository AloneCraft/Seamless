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
    "$ide\CommonExtensions\Microsoft\Editor\Microsoft.VisualStudio.Editor.dll",
    "$ide\CommonExtensions\Microsoft\Editor\Microsoft.VisualStudio.Text.Data.dll",
    "$ide\PublicAssemblies\Microsoft.VisualStudio.Interop.dll",
    "$ide\PublicAssemblies\Microsoft.VisualStudio.Shell.Framework.dll",
    "$ide\PublicAssemblies\StreamJsonRpc.2.x\StreamJsonRpc.dll",
    "$ide\PrivateAssemblies\Newtonsoft.Json.dll",
    "$ide\PublicAssemblies\Microsoft.VisualStudio.Threading.17.x\Microsoft.VisualStudio.Threading.dll",
    'System.ComponentModel.Composition.dll','System.Drawing.dll','System.Windows.Forms.dll',
    "$env:windir\Microsoft.NET\Framework\v4.0.30319\netstandard.dll"
)
$stage=Join-Path $target 'package'
New-Item -ItemType Directory -Force -Path $stage | Out-Null
if($prepared){
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessRelClient.dll') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessDebug.dll') -Destination $stage
}else{
    $relSources=@('SeamlessRelClient.cs','RelationalWorkspaceEdit.cs','RelationalChanges.cs') | ForEach-Object {Join-Path $source "VisualStudio\$_"}
    $relReferences=@($libs | ForEach-Object {"/reference:$_"})
    & $compiler /nologo /target:library "/out:$stage\SeamlessRelClient.dll" $relReferences $relSources
    if($LASTEXITCODE -ne 0){throw 'Visual Studio の言語クライアントをビルドできませんでした。'}
    # VS の更新でホスト用 DLL の修正版と CPS のコンパイル時参照版が異なることがある。
    # 参照版だけを解決し、実行時には VS 自身のバインド設定と DLL を使う。
    $cps="$ide\CommonExtensions\Microsoft\Project\Microsoft.VisualStudio.ProjectSystem.dll"
    $immutable="$ide\PublicAssemblies\System.Collections.Immutable.dll"
    $required=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes($cps)).GetReferencedAssemblies() |
        Where-Object { $_.Name -eq 'System.Collections.Immutable' }
    if(!$required){throw 'CPS の System.Collections.Immutable 参照版を特定できません。'}
    if([Reflection.AssemblyName]::GetAssemblyName($immutable).FullName -ne $required.FullName){
        $version=$required.Version
        $packageVersion='{0}.{1}.{2}' -f $version.Major,$version.Minor,$version.Revision
        $refDir=(New-Item -ItemType Directory -Force -Path (Join-Path $target 'BuildReferences')).FullName
        $refProject=Join-Path $refDir 'CompileReference.csproj'
        $packages=Join-Path $refDir 'packages'
        @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>netstandard2.1</TargetFramework></PropertyGroup>
  <ItemGroup><PackageDownload Include="System.Collections.Immutable" Version="[$packageVersion]" /></ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $refProject -Encoding UTF8
        & dotnet restore $refProject --source https://api.nuget.org/v3/index.json --packages $packages --disable-parallel -nr:false -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false
        if($LASTEXITCODE -ne 0){throw "CPS のビルド用参照を復元できません。$($required.FullName)"}
        $immutable=Join-Path $packages "system.collections.immutable\$packageVersion\lib\net462\System.Collections.Immutable.dll"
        if(!(Test-Path -LiteralPath $immutable) -or [Reflection.AssemblyName]::GetAssemblyName($immutable).FullName -ne $required.FullName){
            throw "復元したビルド用参照が CPS の参照と一致しません。$($required.FullName)"
        }
    }
    $debugLibs=@(
        $immutable,
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Interop.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Shell.Framework.dll",
        $cps,
        "$ide\CommonExtensions\Microsoft\Project\Microsoft.VisualStudio.ProjectSystem.VS.dll",
        "$ide\Extensions\Microsoft\ManagedProjectSystem\Microsoft.VisualStudio.ProjectSystem.Managed.dll",
        "$ide\Extensions\Microsoft\ManagedProjectSystem\Microsoft.VisualStudio.ProjectSystem.Managed.VS.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Threading.17.x\Microsoft.VisualStudio.Threading.dll",
        'System.ComponentModel.Composition.dll','System.Windows.Forms.dll','System.Web.Extensions.dll',
        "$env:windir\Microsoft.NET\Framework\v4.0.30319\netstandard.dll"
    )
    $debugSources=@((Join-Path $source 'VisualStudio\SeamlessAttach.cs'),(Join-Path $source 'VisualStudio\SeamlessAttachBuild.cs'))
    $debugReferences=@($debugLibs | ForEach-Object {"/reference:$_"})
    & $compiler /nologo /target:library "/out:$stage\SeamlessDebug.dll" $debugReferences $debugSources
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
