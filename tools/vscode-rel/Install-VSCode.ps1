[CmdletBinding()]
param(
    # 入れる先の拡張機能のフォルダ。既定は VS Code の拡張機能のフォルダ(%USERPROFILE%\.vscode\extensions)。
    [string]$ExtensionsRoot=(Join-Path $env:USERPROFILE '.vscode\extensions'),
    # 入れた物を消す。
    [switch]$Uninstall
)
# 関係代数言語(.rel)の色分けと、括弧・コメントの設定を VS Code に入れる。
# VS Code の公式の文書(Publishing Extensions の「Your extension folder」)にある、拡張機能のフォルダへコピーする方法を使う。
# マーケットには出さない。入れた後は VS Code を開き直す。
$ErrorActionPreference='Stop'
$source=$PSScriptRoot
$package=Get-Content -LiteralPath (Join-Path $source 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$prefix=$package.publisher+'.'+$package.name+'-'
# 前に入れた版は消す(この拡張の名前で始まるフォルダだけ)。
if(Test-Path -LiteralPath $ExtensionsRoot){
    Get-ChildItem -LiteralPath $ExtensionsRoot -Directory | Where-Object{$_.Name.StartsWith($prefix,[StringComparison]::Ordinal)} | ForEach-Object{
        Remove-Item -LiteralPath $_.FullName -Recurse -Force
        Write-Output ('消しました: '+$_.FullName)
    }
}
if($Uninstall){return}
$target=Join-Path $ExtensionsRoot ($prefix+$package.version)
New-Item -ItemType Directory -Force -Path (Join-Path $target 'syntaxes') | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'package.json') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'language-configuration.json') -Destination $target
Copy-Item -LiteralPath (Join-Path $source 'syntaxes\rel.tmLanguage.json') -Destination (Join-Path $target 'syntaxes')
Write-Output ('入れました: '+$target)
Write-Output 'VS Code を開き直すと、.rel のファイルに色が付きます。'
