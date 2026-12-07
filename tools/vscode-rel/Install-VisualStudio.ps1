[CmdletBinding()]
param(
    # 入れる先。既定は Visual Studio が TextMate の文法を読むフォルダ(%USERPROFILE%\.vs\Extensions)。
    [string]$ExtensionsRoot=(Join-Path $env:USERPROFILE '.vs\Extensions'),
    # 入れた物を消す。
    [switch]$Uninstall
)
# 関係代数言語(.rel)の色分けを Visual Studio に入れる。
# Microsoft Learn の「Add Visual Studio editor support for other languages」にある置き場所(<言語名>\Syntaxes)を使う。
# 文法の fileTypes(rel)で .rel のファイルに当てる。括弧・コメントの設定(language-configuration.json)を Visual Studio が読むかは文書に書かれていないので入れない。
# 入れた後は、開いている .rel のファイルを閉じて開き直す。
$ErrorActionPreference='Stop'
$source=$PSScriptRoot
$target=Join-Path $ExtensionsRoot 'SeamlessRel'
if(Test-Path -LiteralPath $target){
    Remove-Item -LiteralPath $target -Recurse -Force
    Write-Output ('消しました: '+$target)
}
if($Uninstall){return}
New-Item -ItemType Directory -Force -Path (Join-Path $target 'Syntaxes') | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'syntaxes\rel.tmLanguage.json') -Destination (Join-Path $target 'Syntaxes')
Write-Output ('入れました: '+$target)
Write-Output '開いている .rel のファイルを閉じて開き直すと、色が付きます。'
