[CmdletBinding()]
param(
    # 入れる先の拡張機能のフォルダ。既定は VS Code の拡張機能のフォルダ(%USERPROFILE%\.vscode\extensions)。
    [string]$ExtensionsRoot=(Join-Path $env:USERPROFILE '.vscode\extensions'),
    [string]$ServerPath,
    # 入れた物を消す。
    [switch]$Uninstall
)
# 関係代数言語(.rel)の文法と LSP クライアントを VS Code に入れる。
# VS Code の公式の文書(Publishing Extensions の「Your extension folder」)にある、拡張機能のフォルダへコピーする方法を使う。
# マーケットには出さない。入れた後は VS Code を開き直す。
$ErrorActionPreference='Stop'
$source=$PSScriptRoot
$package=Get-Content -LiteralPath (Join-Path $source 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$prefix=$package.publisher+'.'+$package.name+'-'
$target=Join-Path $ExtensionsRoot ($prefix+$package.version)
if($Uninstall){
    if(Test-Path -LiteralPath (Join-Path $target 'package.json')){
        $installed=Get-Content -LiteralPath (Join-Path $target 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        if($installed.name -ne $package.name -or $installed.publisher -ne $package.publisher){throw "別の拡張機能です: $target"}
        Remove-Item -LiteralPath $target -Recurse -Force
    }
    return
}
$prepared=Test-Path -LiteralPath (Join-Path $source 'editor-kit.json')
if(!$ServerPath){
    $ServerPath=if($prepared){Join-Path $source 'LanguageServer/Server.dll'}else{Join-Path $source '../../Seamless/Database/Server/bin/Debug/net10.0/Server.dll'}
}
$dll=(Get-Item -LiteralPath $ServerPath).FullName
if(-not (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($dll,'runtimeconfig.json')))){throw '実行可能な Server.dll を指定してください。'}
New-Item -ItemType Directory -Force -Path (Join-Path $target 'syntaxes') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $target 'snippets') | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'package.json') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'package-lock.json') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'extension.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'profile.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'attach.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'localGuard.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'managementBridge.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'explorer.js') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'dataGridPanel.js') -Destination $target
Set-Content -LiteralPath (Join-Path $target 'server-path.txt') -Value $dll -Encoding UTF8
if($prepared){
    Copy-Item -LiteralPath (Join-Path $source 'node_modules') -Destination $target -Recurse -Force
}else{
    & npm ci --prefix $target --ignore-scripts --no-audit --no-fund
    if($LASTEXITCODE -ne 0){throw 'LSP クライアントの依存関係を復元できませんでした。'}
}
Copy-Item -LiteralPath (Join-Path $source 'language-configuration.json') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'syntaxes\rel.tmLanguage.json') -Destination (Join-Path $target 'syntaxes')
Copy-Item -LiteralPath (Join-Path $source 'snippets\seamless-csharp.json') -Destination (Join-Path $target 'snippets')
Copy-Item -LiteralPath (Join-Path $source 'snippets\seamless-rel.json') -Destination (Join-Path $target 'snippets')
Write-Output ('入れました: '+$target)
Write-Output 'VS Code を開き直して .rel の編集を開始してください。'
