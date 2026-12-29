[CmdletBinding()]
param(
    # 入れる先。既定は Visual Studio が TextMate の文法を読むフォルダ(%USERPROFILE%\.vs\Extensions)。
    [string]$ExtensionsRoot=(Join-Path $env:USERPROFILE '.vs\Extensions'),
    [string]$ServerPath,
    [string]$VisualStudioPath,
    # 拡張の版。同じ版は VSIXInstaller が入れ直さないので、入れ直すたびに大きくする。
    [string]$ExtensionVersion='0.3.0',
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
function Invoke-SeamlessVsixInstaller([string]$operation){
    # Windows PowerShell は GUI 実行ファイルを待たずに戻るため、直前の $LASTEXITCODE は使えない。
    $process=Start-Process -FilePath $installer -ArgumentList '/quiet', $operation -WindowStyle Hidden -PassThru -Wait
    if($process.ExitCode -ne 0){throw "VSIXInstaller failed: $($process.ExitCode)"}
}
if($Uninstall){
    if(-not $BuildOnly){
        Invoke-SeamlessVsixInstaller '/uninstall:Seamless.Rel.Editor'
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
    'System.ComponentModel.Composition.dll','System.Data.dll','System.Drawing.dll','System.Windows.Forms.dll',
    "$env:windir\Microsoft.NET\Framework\v4.0.30319\netstandard.dll"
)
$stage=Join-Path $target 'package'
New-Item -ItemType Directory -Force -Path $stage | Out-Null
if($prepared){
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessRelClient.dll') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessDebug.dll') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessDbPackage.dll') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessDbPackage.pkgdef') -Destination $stage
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
    $vsct=Join-Path $VisualStudioPath 'VSSDK\VisualStudioIntegration\Tools\Bin\VSCT.exe'
    $vsctInc=Join-Path $VisualStudioPath 'VSSDK\VisualStudioIntegration\Common\Inc'
    $cto=Join-Path $stage 'Menus.ctmenu'
    & $vsct (Join-Path $source 'VisualStudio\SeamlessDbPackage.vsct') $cto "-I$vsctInc"
    if($LASTEXITCODE -ne 0){throw 'VSCT コマンドテーブルをコンパイルできませんでした。'}
    $vsPkgRes=Join-Path $stage 'VSPackage.resources'
    $resWriter=[System.Resources.ResourceWriter]::new($vsPkgRes)
    try{
        $resWriter.AddResource('Menus.ctmenu',[IO.File]::ReadAllBytes($cto))
        $resWriter.Generate()
    }finally{$resWriter.Close()}
    $pkgLibs=@(
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Shell.15.0.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Shell.Framework.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Interop.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.OLE.Interop.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Threading.17.x\Microsoft.VisualStudio.Threading.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Data.Services.dll",
        "$ide\PublicAssemblies\Microsoft.VisualStudio.Data.Core.dll",
        "$ide\PrivateAssemblies\Newtonsoft.Json.dll",
        "$ide\PrivateAssemblies\Microsoft.Web.WebView2.Core.dll",
        "$ide\PrivateAssemblies\Microsoft.Web.WebView2.Wpf.dll",
        'System.ComponentModel.Composition.dll','System.Data.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Xaml.dll',
        "$env:windir\Microsoft.NET\Framework\v4.0.30319\WPF\WindowsBase.dll",
        "$env:windir\Microsoft.NET\Framework\v4.0.30319\WPF\PresentationCore.dll",
        "$env:windir\Microsoft.NET\Framework\v4.0.30319\WPF\PresentationFramework.dll",
        "$env:windir\Microsoft.NET\Framework\v4.0.30319\netstandard.dll"
    )
    $pkgSources=@('SeamlessDbBridgeClient.cs','SeamlessDbAppBridge.cs','SeamlessDbPage.cs','SeamlessDbErrorWindow.cs','SeamlessDbToolWindow.cs','SeamlessDbPackage.cs') | ForEach-Object {Join-Path $source "VisualStudio\$_"}
    $pkgReferences=@($pkgLibs | ForEach-Object {"/reference:$_"})
    & $compiler /nologo /target:library "/out:$stage\SeamlessDbPackage.dll" "/resource:$vsPkgRes,VSPackage.resources" $pkgReferences $pkgSources
    if($LASTEXITCODE -ne 0){throw 'SeamlessDbPackage.dll をビルドできませんでした。'}
    Copy-Item -LiteralPath (Join-Path $source 'VisualStudio\SeamlessDbPackage.pkgdef') -Destination $stage
}
$identity='Id="Seamless.Rel.Editor" Version="'
$manifestText=[IO.File]::ReadAllText((Join-Path $source 'VisualStudio\extension.vsixmanifest'))
if($manifestText -notmatch [regex]::Escape($identity)){throw '拡張の版の指定がありません。'}
$manifestText=$manifestText -replace ([regex]::Escape($identity)+'[^"]*'),($identity+$ExtensionVersion)
[IO.File]::WriteAllText((Join-Path $stage 'extension.vsixmanifest'),$manifestText,[Text.UTF8Encoding]::new($false))
Set-Content -LiteralPath (Join-Path $stage 'server-path.txt') -Value $dll -Encoding UTF8
# 画面は VS Code と同じファイルを使う。前の版にだけあったファイルは残さない。
$ui=Join-Path $stage 'ui'
if(Test-Path -LiteralPath $ui){Remove-Item -LiteralPath $ui -Recurse -Force}
Copy-Item -LiteralPath (Join-Path $source 'ui') -Destination $ui -Recurse
$vsix=Join-Path $target 'SeamlessRel.vsix'
if(Test-Path -LiteralPath $vsix){Remove-Item -LiteralPath $vsix -Force}
$fileNames=@('extension.vsixmanifest','SeamlessRelClient.dll','SeamlessDebug.dll','SeamlessDbPackage.dll','SeamlessDbPackage.pkgdef','server-path.txt')
$fileNames+=@(Get-ChildItem -LiteralPath $ui -File -Recurse | ForEach-Object {$_.FullName.Substring($stage.Length+1).Replace('\','/')})
$manifestFiles=@()
$totalSize=0L
foreach($name in $fileNames){
    $path=Join-Path $stage $name
    $item=Get-Item -LiteralPath $path
    $totalSize+=$item.Length
    $hash=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifestFiles+=[ordered]@{
        fileName="/$name"
        sha256=$hash
    }
}
$manifestId='Seamless.Rel.Editor'
$manifestVersion=$ExtensionVersion
$extensionDir='[installdir]\Common7\IDE\Extensions\SeamlessRel'
$manifestJson=([ordered]@{
    id=$manifestId
    version=$manifestVersion
    type='Vsix'
    vsixId=$manifestId
    extensionDir=$extensionDir
    files=$manifestFiles
    installSize=$totalSize
    dependencies=[ordered]@{
        'Microsoft.VisualStudio.Component.CoreEditor'='[17.0,19.0)'
    }
} | ConvertTo-Json -Depth 10 -Compress)
$catalogJson=([ordered]@{
    manifestVersion='1.1'
    info=[ordered]@{
        id="$manifestId,version=$manifestVersion"
    }
    packages=@(
        [ordered]@{
            id=$manifestId
            version=$manifestVersion
            type='Vsix'
            extension=$true
            extensionDir=$extensionDir
            vsixId=$manifestId
            dependencies=[ordered]@{
                'Microsoft.VisualStudio.Component.CoreEditor'='[17.0,19.0)'
            }
            payloads=@(
                [ordered]@{
                    fileName='SeamlessRel.vsix'
                    size=$totalSize
                }
            )
        },
        [ordered]@{
            id="Component.$manifestId"
            version=$manifestVersion
            type='Component'
            extension=$true
            dependencies=[ordered]@{
                "$manifestId"="$manifestVersion"
                'Microsoft.VisualStudio.Component.CoreEditor'='[17.0,19.0)'
            }
            localizedResources=@(
                [ordered]@{
                    language='en-US'
                    title='Seamless REL'
                    description='Language client and database explorer for SeamlessDB.'
                },
                [ordered]@{
                    language='ja-JP'
                    title='Seamless REL'
                    description='Seamless の関係代数言語を編集するための言語クライアントです。'
                }
            )
        }
    )
} | ConvertTo-Json -Depth 10 -Compress)
Add-Type -AssemblyName WindowsBase
$package=[System.IO.Packaging.Package]::Open($vsix,[System.IO.FileMode]::Create)
try{
    foreach($name in $fileNames){
        $contentType=if($name -like '*.dll'){'application/octet-stream'}elseif($name -like '*.vsixmanifest'){'text/xml'}else{'text/plain'}
        $uri=[System.IO.Packaging.PackUriHelper]::CreatePartUri([Uri]::new($name,[UriKind]::Relative))
        $part=$package.CreatePart($uri,$contentType,[System.IO.Packaging.CompressionOption]::Normal)
        $fs=[IO.File]::OpenRead((Join-Path $stage $name))
        $ps=$part.GetStream()
        try{$fs.CopyTo($ps)}finally{$ps.Close();$fs.Close()}
    }
    foreach($jsonPart in @(@{Name='manifest.json';Text=$manifestJson},@{Name='catalog.json';Text=$catalogJson})){
        $uri=[System.IO.Packaging.PackUriHelper]::CreatePartUri([Uri]::new($jsonPart.Name,[UriKind]::Relative))
        $part=$package.CreatePart($uri,'application/json',[System.IO.Packaging.CompressionOption]::Normal)
        $bytes=[Text.UTF8Encoding]::new($false).GetBytes($jsonPart.Text)
        $ps=$part.GetStream()
        try{$ps.Write($bytes,0,$bytes.Length)}finally{$ps.Close()}
    }
}finally{$package.Dispose()}
Write-Output ('作成しました: '+$vsix)
if($BuildOnly){return}
Invoke-SeamlessVsixInstaller ('"'+$vsix+'"')
New-Item -ItemType Directory -Force -Path (Join-Path $target 'Syntaxes') | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'syntaxes\rel.tmLanguage.json') -Destination (Join-Path $target 'Syntaxes')
Write-Output 'Visual Studio を開き直して .rel の編集を開始してください。'
