[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExtensionsRoot,
    [string]$ServerPath,
    [string]$VisualStudioPath
)
$ErrorActionPreference='Stop'
# ユーザーの VS には登録しない。配布用のビルドと同じコンパイラ、CPS および共通参照を使う。
. (Join-Path $PSScriptRoot 'Install-VisualStudio.ps1') -BuildOnly -ExtensionsRoot $ExtensionsRoot -ServerPath $ServerPath -VisualStudioPath $VisualStudioPath
$exe=Join-Path $target 'AttachTests.exe'
& $compiler /nologo /target:exe "/out:$exe" ($debugLibs | ForEach-Object {"/reference:$_"}) (Join-Path $source 'VisualStudio\SeamlessAttach.cs') (Join-Path $source 'VisualStudio\SeamlessAttach.test.cs')
if($LASTEXITCODE -ne 0){throw 'アタッチ試験のビルドに失敗しました。'}
$search=@($ide,"$ide\PrivateAssemblies","$ide\PublicAssemblies") + @($debugLibs | Where-Object { [IO.Path]::IsPathRooted($_) } | ForEach-Object { Split-Path -Parent $_ })
& $exe @search
if($LASTEXITCODE -ne 0){throw 'アタッチ試験に失敗しました。'}
