[CmdletBinding()]
param(
    # 同一の SDK と一緒に発行した Server が置かれたフォルダー。
    [Parameter(Mandatory)][string]$PublishedDirectory,
    [Parameter(Mandatory)][string]$Destination,
    [string]$VisualStudioPath
)
$ErrorActionPreference='Stop'
$published=(Get-Item -LiteralPath $PublishedDirectory).FullName
foreach($name in 'Server.dll','Server.deps.json','Server.runtimeconfig.json'){
    if(!(Test-Path -LiteralPath (Join-Path $published $name) -PathType Leaf)){throw "発行済み Server に $name がありません。"}
}
if(Test-Path -LiteralPath $Destination){throw '新しい出力フォルダーを指定してください。'}
$fullPath=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if($fullPath.StartsWith($published+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){
    throw 'Server の発行先とは別に拡張機能の出力先を指定してください。'
}
$stage=(New-Item -ItemType Directory -Path $fullPath).FullName
$server=Join-Path $stage 'LanguageServer'
Copy-Item -LiteralPath $published -Destination $server -Recurse
foreach($name in 'README.md','extension.js','attach.js','localGuard.js','managementBridge.js','explorer.js','appPanel.js','newSolution.js','ui','package.json','package-lock.json','Install-VSCode.ps1','Install-VisualStudio.ps1','language-configuration.json','syntaxes','snippets'){
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $stage -Recurse
}
& npm ci --prefix $stage --ignore-scripts --no-audit --no-fund --omit=dev
if($LASTEXITCODE -ne 0){throw 'VS Code の言語クライアントを復元できませんでした。'}
# 配布先にコンパイラや Node.js を要求しない。VSIX のサーバー参照先は設置時に決まる。
$build=Join-Path $stage 'Build'
& (Join-Path $PSScriptRoot 'Install-VisualStudio.ps1') -BuildOnly -ExtensionsRoot $build -VisualStudioPath $VisualStudioPath -ServerPath (Join-Path $server 'Server.dll')
$vs=(New-Item -ItemType Directory -Path (Join-Path $stage 'VisualStudio')).FullName
foreach($name in 'extension.vsixmanifest','SeamlessRelClient.dll','SeamlessDebug.dll','SeamlessDbPackage.dll','SeamlessDbPackage.pkgdef'){
    Copy-Item -LiteralPath (Join-Path $build "SeamlessRel/package/$name") -Destination $vs
}
if((Get-Item -LiteralPath $build).Parent.FullName -ne $stage){throw '作業フォルダーの場所が変わりました。'}
Remove-Item -LiteralPath $build -Recurse -Force
$package=Get-Content (Join-Path $stage 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
[ordered]@{
    editorVersion=$package.version
    serverSha256=(Get-FileHash -LiteralPath (Join-Path $server 'Server.dll') -Algorithm SHA256).Hash
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stage 'editor-kit.json') -Encoding UTF8
Write-Output "IDE 拡張機能を発行しました。 $stage"
